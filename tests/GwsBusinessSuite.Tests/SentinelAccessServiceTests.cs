using FluentAssertions;
using GwsBusinessSuite.Application.Wiki;
using GwsBusinessSuite.Domain.Entities;
using GwsBusinessSuite.Infrastructure.Data;
using GwsBusinessSuite.Infrastructure.Services;
using Microsoft.Data.Sqlite;
using Microsoft.EntityFrameworkCore;

namespace GwsBusinessSuite.Tests;

public sealed class SentinelAccessServiceTests
{
    [Fact]
    public async Task PublicShare_ShouldStoreOnlyHashAndStopResolvingAfterRevocation()
    {
        await using var fixture = await Fixture.CreateAsync();
        var targetId = Guid.NewGuid();

        var created = await fixture.Service.CreatePublicShareAsync(targetId, false, null, false, null, "owner");

        created.PublicToken.Should().NotBeNullOrWhiteSpace();
        var entity = await fixture.Db.SentinelPublicShares.SingleAsync();
        entity.TokenHash.Should().NotBe(created.PublicToken);
        (await fixture.Service.ResolvePublicShareAsync(created.PublicToken!))!.TargetId.Should().Be(targetId);

        await fixture.Service.RevokePublicShareAsync(created.Id, "owner");
        (await fixture.Service.ResolvePublicShareAsync(created.PublicToken!)).Should().BeNull();
    }

    [Fact]
    public async Task PublicShare_ForAnAutomationWorkflow_ShouldRoundTripTheFlagThroughCreateAndResolve()
    {
        await using var fixture = await Fixture.CreateAsync();
        var workflowId = Guid.NewGuid();

        var created = await fixture.Service.CreatePublicShareAsync(
            workflowId, isDatabase: false, expiresAt: null, allowSearchIndexing: false, password: null, performedBy: "owner", isAutomationWorkflow: true);

        created.IsAutomationWorkflow.Should().BeTrue();
        var resolved = await fixture.Service.ResolvePublicShareAsync(created.PublicToken!);
        resolved!.IsAutomationWorkflow.Should().BeTrue();
        resolved.IsDatabase.Should().BeFalse();
    }

    [Fact]
    public async Task HasDirectPermissionAsync_ShouldGrantOnlyAnExplicitDirectPermission_ForATargetWithNoPageOrDatabaseAncestry()
    {
        await using var fixture = await Fixture.CreateAsync();
        // An automation workflow id - deliberately never added as a WikiPage/WikiDatabase, so
        // CanAccessAsync's page/database ancestry walk would always deny it (see
        // CanAccess_ShouldFailClosedForCyclicOrMissingAncestorChains, whose missingTargetId case
        // is exactly this shape and must stay denied through CanAccessAsync).
        var workflowId = Guid.NewGuid();

        (await fixture.Service.HasDirectPermissionAsync(workflowId, false, "member", SentinelAccessLevels.View)).Should().BeFalse();

        await fixture.Service.SetPermissionAsync(workflowId, false, "member", SentinelAccessLevels.FullAccess, "owner");

        (await fixture.Service.HasDirectPermissionAsync(workflowId, false, "member", SentinelAccessLevels.View)).Should().BeTrue();
        (await fixture.Service.HasDirectPermissionAsync(workflowId, false, "someone-else", SentinelAccessLevels.View)).Should().BeFalse();
        // The pre-existing CanAccessAsync invariant is untouched by the new method.
        (await fixture.Service.CanAccessAsync(workflowId, false, "member", SentinelAccessLevels.View)).Should().BeFalse();
    }

    [Fact]
    public async Task HasDirectPermissionAsync_ShouldNotLetAnAdminIntoAnotherPersonsAutomation()
    {
        await using var fixture = await Fixture.CreateAsync();
        fixture.Db.AppUsers.AddRange(
            new AppUser { Username = "root", Role = AppRoles.Admin, IsActive = true },
            new AppUser { Username = "maker", Role = AppRoles.Contributor, IsActive = true });
        var workflow = new AutomationWorkflow { Name = "Maker's flow", CreatedBy = "maker" };
        fixture.Db.AutomationWorkflows.Add(workflow);
        await fixture.Db.SaveChangesAsync();

        (await fixture.Service.HasDirectPermissionAsync(workflow.Id, false, "root", SentinelAccessLevels.View)).Should().BeFalse("an Admin sees only what the owner invites them to");
        (await fixture.Service.HasDirectPermissionAsync(workflow.Id, false, "Maker", SentinelAccessLevels.FullAccess)).Should().BeTrue("the creator owns it");
        (await fixture.Service.GetAccessibleWorkflowsAsync([workflow.Id], "root", SentinelAccessLevels.View)).Should().BeEmpty();

        var share = () => fixture.Service.SetPermissionAsync(workflow.Id, false, "root", SentinelAccessLevels.View, "root");
        await share.Should().ThrowAsync<InvalidOperationException>();
        var link = () => fixture.Service.CreatePublicShareAsync(workflow.Id, false, null, false, null, "root");
        await link.Should().ThrowAsync<InvalidOperationException>();

        await fixture.Service.SetPermissionAsync(workflow.Id, false, "root", SentinelAccessLevels.View, "maker");
        (await fixture.Service.GetAccessibleWorkflowsAsync([workflow.Id], "root", SentinelAccessLevels.View)).Should().Equal(workflow.Id);
        (await fixture.Service.HasDirectPermissionAsync(workflow.Id, false, "root", SentinelAccessLevels.Edit)).Should().BeFalse("they were invited to view only");
    }

    [Fact]
    public async Task PublicShare_WithPassword_ShouldRequireTheCorrectPasswordAndNeverStoreItInPlaintext()
    {
        await using var fixture = await Fixture.CreateAsync();
        var targetId = Guid.NewGuid();

        var created = await fixture.Service.CreatePublicShareAsync(targetId, false, null, false, "hunter2", "owner");

        created.RequiresPassword.Should().BeTrue();
        var entity = await fixture.Db.SentinelPublicShares.SingleAsync();
        entity.PasswordHash.Should().NotBeNullOrWhiteSpace();
        entity.PasswordHash.Should().NotBe("hunter2");

        var resolved = await fixture.Service.ResolvePublicShareAsync(created.PublicToken!);
        resolved!.RequiresPassword.Should().BeTrue();

        (await fixture.Service.VerifySharePasswordAsync(created.Id, "wrong")).Should().BeFalse();
        (await fixture.Service.VerifySharePasswordAsync(created.Id, "hunter2")).Should().BeTrue();
    }

    [Fact]
    public async Task VerifySharePasswordAsync_ShouldHashWithPbkdf2AndStillVerifyLegacySha256Shares()
    {
        await using var fixture = await Fixture.CreateAsync();
        var targetId = Guid.NewGuid();
        var created = await fixture.Service.CreatePublicShareAsync(targetId, false, null, false, "hunter2", "owner");

        var entity = await fixture.Db.SentinelPublicShares.SingleAsync(item => item.Id == created.Id);
        entity.PasswordHash.Should().StartWith("pbkdf2:", "new shares must be stretched, not bare SHA-256");

        // Simulate a share created before this fix, which stored a bare
        // SHA-256(salt+password) hex digest with no algorithm prefix.
        var legacySalt = entity.PasswordSalt!;
        entity.PasswordHash = Convert.ToHexString(
            System.Security.Cryptography.SHA256.HashData(
                System.Text.Encoding.UTF8.GetBytes(legacySalt + "legacy-pass"))).ToLowerInvariant();
        await fixture.Db.SaveChangesAsync();

        (await fixture.Service.VerifySharePasswordAsync(created.Id, "legacy-pass")).Should().BeTrue();
        (await fixture.Service.VerifySharePasswordAsync(created.Id, "wrong")).Should().BeFalse();
    }

    [Fact]
    public async Task VerifySharePasswordAsync_ShouldLockOutAfterRepeatedWrongGuessesEvenWithTheCorrectPasswordLater()
    {
        await using var fixture = await Fixture.CreateAsync();
        var targetId = Guid.NewGuid();
        var created = await fixture.Service.CreatePublicShareAsync(targetId, false, null, false, "hunter2", "owner");

        for (var i = 0; i < 5; i++)
        {
            (await fixture.Service.VerifySharePasswordAsync(created.Id, "wrong")).Should().BeFalse();
        }

        // The 5th wrong guess should have tripped the lockout, so even the correct password
        // is rejected until the lockout window elapses.
        (await fixture.Service.VerifySharePasswordAsync(created.Id, "hunter2")).Should().BeFalse();

        var entity = await fixture.Db.SentinelPublicShares.SingleAsync(item => item.Id == created.Id);
        entity.PasswordLockedUntil.Should().NotBeNull();
    }

    [Fact]
    public async Task RecordShareViewAsync_ShouldIncrementViewCountAndStampLastAccessedAt()
    {
        await using var fixture = await Fixture.CreateAsync();
        var targetId = Guid.NewGuid();
        var created = await fixture.Service.CreatePublicShareAsync(targetId, false, null, false, null, "owner");
        var beforeFirstView = DateTimeOffset.UtcNow;

        await fixture.Service.RecordShareViewAsync(created.Id);
        await fixture.Service.RecordShareViewAsync(created.Id);

        var entity = await fixture.Db.SentinelPublicShares.SingleAsync(item => item.Id == created.Id);
        entity.ViewCount.Should().Be(2);
        entity.LastAccessedAt.Should().NotBeNull();
        entity.LastAccessedAt!.Value.Should().BeOnOrAfter(beforeFirstView);

        var snapshot = await fixture.Service.GetAccessAsync(targetId, false);
        snapshot.Shares.Should().ContainSingle().Which.ViewCount.Should().Be(2);
    }

    [Fact]
    public async Task GetAccessAsync_ShouldOrderPublicSharesNewestFirstOnSqlite()
    {
        await using var fixture = await Fixture.CreateAsync();
        var targetId = Guid.NewGuid();
        var older = await fixture.Service.CreatePublicShareAsync(targetId, false, null, false, null, "owner");
        var newer = await fixture.Service.CreatePublicShareAsync(targetId, false, DateTimeOffset.UtcNow.AddDays(1), true, null, "owner");
        var rows = await fixture.Db.SentinelPublicShares.ToListAsync();
        rows.Single(row => row.Id == older.Id).CreatedAt = DateTimeOffset.UtcNow.AddMinutes(-5);
        rows.Single(row => row.Id == newer.Id).CreatedAt = DateTimeOffset.UtcNow;
        await fixture.Db.SaveChangesAsync();

        var snapshot = await fixture.Service.GetAccessAsync(targetId, false);

        snapshot.Shares.Select(share => share.Id).Should().Equal(newer.Id, older.Id);
        snapshot.Shares[0].AllowSearchIndexing.Should().BeTrue();
    }

    [Fact]
    public async Task CanAccess_ShouldApplyPermissionRanks_AndGiveNoWorkspaceOwnerOverride()
    {
        await using var fixture = await Fixture.CreateAsync();
        var target = AddPage(fixture, "Target");
        await fixture.Service.SetPermissionAsync(target.Id, false, "editor", SentinelAccessLevels.Edit, "owner");
        fixture.Db.SentinelWorkspaceMembers.Add(new SentinelWorkspaceMember
        {
            Username = "owner", Role = SentinelWorkspaceRoles.Owner, CreatedAt = DateTimeOffset.UtcNow, CreatedBy = "system"
        });
        await fixture.Db.SaveChangesAsync();

        (await fixture.Service.CanAccessAsync(target.Id, false, "editor", SentinelAccessLevels.Comment)).Should().BeTrue();
        (await fixture.Service.CanAccessAsync(target.Id, false, "editor", SentinelAccessLevels.FullAccess)).Should().BeFalse();
        // Private Sentinel (12-11-26): a workspace Owner no longer sees everything.
        (await fixture.Service.CanAccessAsync(target.Id, false, "owner", SentinelAccessLevels.View)).Should().BeFalse();
    }

    // Private Sentinel (12-11-26, Grant): each person has their own Sentinel. What A makes, B can't
    // see, Admin or not, until A shares it; the owner of a page also owns what's added inside it.
    [Fact]
    public async Task PrivateSentinel_ShouldShowEachPersonOnlyWhatTheyOwnOrWasSharedWithThem()
    {
        await using var fixture = await Fixture.CreateAsync();
        var admin = new AppUser { Username = "grant", Role = AppRoles.Admin, IsActive = true, CreatedAt = DateTimeOffset.UtcNow.AddYears(-1) };
        var laterAdmin = new AppUser { Username = "ops", Role = AppRoles.Admin, IsActive = true, CreatedAt = DateTimeOffset.UtcNow };
        fixture.Db.AppUsers.AddRange(admin, laterAdmin,
            new AppUser { Username = "ann", Role = AppRoles.Author, IsActive = true },
            new AppUser { Username = "ben", Role = AppRoles.Contributor, IsActive = true });
        var annPage = AddPage(fixture, "Ann's plans", createdBy: "ann");
        var annDatabase = AddDatabase(fixture, "Ann's tasks", annPage.Id, createdBy: "ann");
        var benPage = AddPage(fixture, "Ben's notes", createdBy: "Ben");
        var guide = AddPage(fixture, "User guide", createdBy: "system");
        await fixture.Db.SaveChangesAsync();

        async Task<bool> Sees(Guid id, string who, bool isDatabase = false) =>
            await fixture.Service.CanAccessAsync(id, isDatabase, who, SentinelAccessLevels.View);

        (await fixture.Service.CanAccessAsync(annPage.Id, false, "ann", SentinelAccessLevels.FullAccess)).Should().BeTrue("the owner has full access");
        (await Sees(annDatabase.Id, "ann", isDatabase: true)).Should().BeTrue();
        (await Sees(annPage.Id, "ben")).Should().BeFalse("not shared");
        (await Sees(annPage.Id, "grant")).Should().BeFalse("Admins don't see other people's pages");
        (await Sees(benPage.Id, "ben")).Should().BeTrue("ownership ignores the case of the name");
        (await Sees(benPage.Id, "ann")).Should().BeFalse();

        (await Sees(guide.Id, "grant")).Should().BeTrue("app-made pages belong to the longest-standing Admin");
        (await Sees(guide.Id, "ops")).Should().BeFalse();
        (await Sees(guide.Id, "ann")).Should().BeFalse();
        (await fixture.Service.GetOwnerAsync(guide.Id, false)).Should().Be("grant");

        await fixture.Service.SetPermissionAsync(annPage.Id, false, "ben", SentinelAccessLevels.Edit, "ann");
        (await Sees(annPage.Id, "ben")).Should().BeTrue("shared");
        (await Sees(annDatabase.Id, "ben", isDatabase: true)).Should().BeTrue("a share reaches what's inside");
        (await Sees(annPage.Id, "grant")).Should().BeFalse("sharing with Ben isn't sharing with everyone");

        // Ben adds a sub-page inside Ann's page: Ann still sees it, and it's Ben's.
        var benInside = AddPage(fixture, "Ben's addition", annPage.Id, createdBy: "ben");
        await fixture.Db.SaveChangesAsync();
        (await fixture.Service.CanAccessAsync(benInside.Id, false, "ann", SentinelAccessLevels.FullAccess)).Should().BeTrue();
        (await fixture.Service.GetOwnerAsync(benInside.Id, false)).Should().Be("ben");

        var configured = new SentinelAccessService(fixture.Db, systemOwnerUsername: "OPS");
        (await configured.CanAccessAsync(guide.Id, false, "ops", SentinelAccessLevels.View)).Should().BeTrue("Sentinel:SystemOwner picks who owns app-made pages");
        (await configured.CanAccessAsync(guide.Id, false, "grant", SentinelAccessLevels.View)).Should().BeFalse();
    }

    [Fact]
    public async Task PrivateSentinel_OwnershipShouldIgnoreTheCaseOfTheRequestUsername()
    {
        await using var fixture = await Fixture.CreateAsync();
        fixture.Db.AppUsers.AddRange(
            new AppUser { Username = "Ann", Role = AppRoles.Author, IsActive = true },
            new AppUser { Username = "Ben", Role = AppRoles.Admin, IsActive = true });
        var annPage = AddPage(fixture, "Ann's page", createdBy: "ann");
        var annDatabase = AddDatabase(fixture, "Ann's database", annPage.Id, createdBy: "ann");
        var benChild = AddPage(fixture, "Ben's contribution", annPage.Id, createdBy: "Ben");
        await fixture.Db.SaveChangesAsync();

        (await fixture.Service.CanAccessAsync(annPage.Id, false, "ANN", SentinelAccessLevels.FullAccess)).Should().BeTrue();
        (await fixture.Service.CanAccessAsync(annDatabase.Id, true, "ANN", SentinelAccessLevels.FullAccess)).Should().BeTrue();
        (await fixture.Service.CanAccessAsync(benChild.Id, false, "ANN", SentinelAccessLevels.FullAccess)).Should().BeTrue();
        (await fixture.Service.CanAccessAsync(annPage.Id, false, "BEN", SentinelAccessLevels.View)).Should().BeFalse();
    }

    [Fact]
    public async Task Files_ShouldOpenForTheUploader_OrWhoeverCanSeeAPageLinkingThem()
    {
        await using var fixture = await Fixture.CreateAsync();
        var file = new SentinelImportedFile { NotionBlockId = "x", FileName = "a.pdf", ContentType = "application/pdf", Content = [1], CreatedBy = "ann" };
        fixture.Db.SentinelImportedFiles.Add(file);
        var page = AddPage(fixture, "With file", createdBy: "ann");
        page.BlocksJson = $"[{{\"url\":\"/admin/sentinel/files/{file.Id}\"}}]";
        await fixture.Db.SaveChangesAsync();

        (await fixture.Service.CanViewFileAsync(file.Id, "ann")).Should().BeTrue();
        (await fixture.Service.CanViewFileAsync(file.Id, "ben")).Should().BeFalse();
        await fixture.Service.SetPermissionAsync(page.Id, false, "ben", SentinelAccessLevels.View, "ann");
        (await fixture.Service.CanViewFileAsync(file.Id, "ben")).Should().BeTrue("Ben can see a page that links it");
        (await fixture.Service.CanViewFileAsync(Guid.NewGuid(), "ann")).Should().BeFalse();
    }

    [Fact]
    public async Task ADepartment_ShouldGiveNoAccess_AndInvitingItInvitesOnlyThePeopleInItNow()
    {
        await using var fixture = await Fixture.CreateAsync();
        var engineering = new Department { Name = "Engineering" };
        var sales = new Department { Name = "Sales" };
        fixture.Db.Departments.AddRange(engineering, sales);
        var primaryMember = new AppUser { Username = "ana", Role = AppRoles.Contributor, IsActive = true };
        var extraMember = new AppUser { Username = "ben", Role = AppRoles.Contributor, IsActive = true };
        var outsider = new AppUser { Username = "cal", Role = AppRoles.Contributor, IsActive = true };
        var later = new AppUser { Username = "dan", Role = AppRoles.Contributor, IsActive = true };
        fixture.Db.AppUsers.AddRange(primaryMember, extraMember, outsider, later, new AppUser { Username = "owner", Role = AppRoles.Contributor, IsActive = true });
        fixture.Db.MemberProfiles.Add(new MemberProfile { AppUserId = primaryMember.Id, DepartmentId = engineering.Id });
        fixture.Db.MemberProfiles.Add(new MemberProfile { AppUserId = extraMember.Id, DepartmentId = sales.Id });
        fixture.Db.DepartmentMemberships.Add(new DepartmentMembership { DepartmentId = engineering.Id, AppUserId = extraMember.Id });
        var root = AddPage(fixture, "Runbooks", createdBy: "owner");
        var child = AddPage(fixture, "On-call", root.Id, "owner");
        // An old department grant, from before 12-12-26, counts for nobody.
        fixture.Db.SentinelResourcePermissions.Add(new SentinelResourcePermission { TargetId = root.Id, IsDatabase = false, Username = SentinelPrincipals.Department(engineering.Id), AccessLevel = SentinelAccessLevels.Edit });
        await fixture.Db.SaveChangesAsync();
        (await fixture.Service.CanAccessAsync(child.Id, false, "ana", SentinelAccessLevels.View)).Should().BeFalse("a department grant gives nobody access");

        var direct = () => fixture.Service.SetPermissionAsync(root.Id, false, SentinelPrincipals.Department(engineering.Id), SentinelAccessLevels.Edit, "owner");
        await direct.Should().ThrowAsync<ArgumentException>().WithMessage("*by name*");
        var notOwner = () => fixture.Service.InviteDepartmentAsync(root.Id, false, engineering.Id, SentinelAccessLevels.Edit, "ana");
        await notOwner.Should().ThrowAsync<InvalidOperationException>();

        var invited = await fixture.Service.InviteDepartmentAsync(root.Id, false, engineering.Id, SentinelAccessLevels.Edit, "owner");
        invited.Should().BeEquivalentTo(["ana", "ben"]);
        (await fixture.Service.CanAccessAsync(child.Id, false, "ana", SentinelAccessLevels.Edit)).Should().BeTrue("ana was invited by name");
        (await fixture.Service.CanAccessAsync(child.Id, false, "ben", SentinelAccessLevels.Edit)).Should().BeTrue("an additional department counts when inviting");
        (await fixture.Service.CanAccessAsync(child.Id, false, "cal", SentinelAccessLevels.View)).Should().BeFalse();

        // Someone who joins afterwards gets nothing until the owner invites them.
        fixture.Db.MemberProfiles.Add(new MemberProfile { AppUserId = later.Id, DepartmentId = engineering.Id });
        await fixture.Db.SaveChangesAsync();
        (await fixture.Service.CanAccessAsync(child.Id, false, "dan", SentinelAccessLevels.View)).Should().BeFalse();
    }

    [Fact]
    public async Task CanAccess_ShouldInheritNearestPagePermissionForNestedPagesAndDatabases()
    {
        await using var fixture = await Fixture.CreateAsync();
        var root = AddPage(fixture, "Root");
        var child = AddPage(fixture, "Child", root.Id);
        var grandchild = AddPage(fixture, "Grandchild", child.Id);
        var database = AddDatabase(fixture, "Cases", grandchild.Id);
        await fixture.Db.SaveChangesAsync();
        await fixture.Service.SetPermissionAsync(root.Id, false, "member", SentinelAccessLevels.Edit, "owner");

        (await fixture.Service.CanAccessAsync(grandchild.Id, false, "member", SentinelAccessLevels.Edit)).Should().BeTrue();
        (await fixture.Service.CanAccessAsync(grandchild.Id, false, "member", SentinelAccessLevels.FullAccess)).Should().BeFalse();
        (await fixture.Service.CanAccessAsync(database.Id, true, "member", SentinelAccessLevels.Comment)).Should().BeTrue();
    }

    [Fact]
    public async Task CanAccess_ShouldLetDirectChildPermissionsNarrowInheritedAccess()
    {
        await using var fixture = await Fixture.CreateAsync();
        var root = AddPage(fixture, "Root");
        var child = AddPage(fixture, "Child", root.Id);
        var grandchild = AddPage(fixture, "Grandchild", child.Id);
        var database = AddDatabase(fixture, "Cases", child.Id);
        await fixture.Db.SaveChangesAsync();
        await fixture.Service.SetPermissionAsync(root.Id, false, "member", SentinelAccessLevels.FullAccess, "owner");
        await fixture.Service.SetPermissionAsync(child.Id, false, "member", SentinelAccessLevels.View, "owner");
        await fixture.Service.SetPermissionAsync(database.Id, true, "member", SentinelAccessLevels.Comment, "owner");

        (await fixture.Service.CanAccessAsync(child.Id, false, "member", SentinelAccessLevels.View)).Should().BeTrue();
        (await fixture.Service.CanAccessAsync(child.Id, false, "member", SentinelAccessLevels.Comment)).Should().BeFalse();
        (await fixture.Service.CanAccessAsync(grandchild.Id, false, "member", SentinelAccessLevels.View)).Should().BeTrue();
        (await fixture.Service.CanAccessAsync(grandchild.Id, false, "member", SentinelAccessLevels.Comment)).Should().BeFalse();
        (await fixture.Service.CanAccessAsync(database.Id, true, "member", SentinelAccessLevels.Comment)).Should().BeTrue();
        (await fixture.Service.CanAccessAsync(database.Id, true, "member", SentinelAccessLevels.Edit)).Should().BeFalse();
    }

    [Fact]
    public async Task CanAccess_ShouldFailClosedForCyclicOrMissingAncestorChains()
    {
        await using var fixture = await Fixture.CreateAsync();
        var cycleA = AddPage(fixture, "Cycle A");
        var cycleB = AddPage(fixture, "Cycle B", cycleA.Id);
        cycleA.ParentWikiPageId = cycleB.Id;

        var missingParentId = Guid.NewGuid();
        var brokenParent = AddPage(fixture, "Broken parent", missingParentId);
        var brokenChild = AddPage(fixture, "Broken child", brokenParent.Id);
        var brokenDatabase = AddDatabase(fixture, "Broken database", brokenParent.Id);
        var missingTargetId = Guid.NewGuid();
        await fixture.Db.SaveChangesAsync();

        // These tempting grants are encountered during traversal, but neither malformed chain
        // reaches a real root, so neither may authorize a descendant.
        await fixture.Service.SetPermissionAsync(cycleB.Id, false, "member", SentinelAccessLevels.FullAccess, "owner");
        await fixture.Service.SetPermissionAsync(brokenParent.Id, false, "member", SentinelAccessLevels.FullAccess, "owner");
        await fixture.Service.SetPermissionAsync(missingTargetId, false, "member", SentinelAccessLevels.FullAccess, "owner");

        (await fixture.Service.CanAccessAsync(cycleA.Id, false, "member", SentinelAccessLevels.View)).Should().BeFalse();
        (await fixture.Service.CanAccessAsync(brokenChild.Id, false, "member", SentinelAccessLevels.View)).Should().BeFalse();
        (await fixture.Service.CanAccessAsync(brokenDatabase.Id, true, "member", SentinelAccessLevels.View)).Should().BeFalse();
        (await fixture.Service.CanAccessAsync(missingTargetId, false, "member", SentinelAccessLevels.View)).Should().BeFalse();
    }

    [Fact]
    public async Task CanAccess_ShouldHonorDirectPermissionBeforeInspectingBrokenAncestry()
    {
        await using var fixture = await Fixture.CreateAsync();
        var child = AddPage(fixture, "Direct child", Guid.NewGuid());
        var database = AddDatabase(fixture, "Direct database", child.Id);
        await fixture.Db.SaveChangesAsync();
        await fixture.Service.SetPermissionAsync(child.Id, false, "member", SentinelAccessLevels.View, "owner");
        await fixture.Service.SetPermissionAsync(database.Id, true, "member", SentinelAccessLevels.Edit, "owner");

        (await fixture.Service.CanAccessAsync(child.Id, false, "member", SentinelAccessLevels.View)).Should().BeTrue();
        (await fixture.Service.CanAccessAsync(database.Id, true, "member", SentinelAccessLevels.Edit)).Should().BeTrue();
    }

    [Fact]
    public async Task GetAccessibleTargets_ShouldResolveMixedTreeInOneBatch()
    {
        await using var fixture = await Fixture.CreateAsync();
        var root = AddPage(fixture, "Root");
        var inheritedChild = AddPage(fixture, "Inherited", root.Id);
        var narrowedChild = AddPage(fixture, "Narrowed", root.Id);
        var unrelated = AddPage(fixture, "Unrelated");
        var inheritedDatabase = AddDatabase(fixture, "Inherited database", inheritedChild.Id);
        await fixture.Db.SaveChangesAsync();
        await fixture.Service.SetPermissionAsync(root.Id, false, "member", SentinelAccessLevels.Edit, "owner");
        await fixture.Service.SetPermissionAsync(narrowedChild.Id, false, "member", SentinelAccessLevels.View, "owner");

        var inheritedPageTarget = new SentinelAccessTarget(inheritedChild.Id, IsDatabase: false);
        var narrowedPageTarget = new SentinelAccessTarget(narrowedChild.Id, IsDatabase: false);
        var unrelatedPageTarget = new SentinelAccessTarget(unrelated.Id, IsDatabase: false);
        var inheritedDatabaseTarget = new SentinelAccessTarget(inheritedDatabase.Id, IsDatabase: true);
        var missingTarget = new SentinelAccessTarget(Guid.NewGuid(), IsDatabase: false);

        var accessible = await fixture.Service.GetAccessibleTargetsAsync(
            [inheritedPageTarget, narrowedPageTarget, unrelatedPageTarget, inheritedDatabaseTarget, missingTarget, inheritedPageTarget],
            "member",
            SentinelAccessLevels.Edit);

        accessible.Should().BeEquivalentTo([inheritedPageTarget, inheritedDatabaseTarget]);
    }

    private static WikiPage AddPage(Fixture fixture, string title, Guid? parentWikiPageId = null, string createdBy = "system")
    {
        var page = new WikiPage
        {
            Title = title,
            Slug = $"{title.ToLowerInvariant().Replace(' ', '-')}-{Guid.NewGuid():N}",
            ParentWikiPageId = parentWikiPageId,
            CreatedBy = createdBy
        };
        fixture.Db.WikiPages.Add(page);
        return page;
    }

    private static WikiDatabase AddDatabase(Fixture fixture, string title, Guid? parentWikiPageId = null, string createdBy = "system")
    {
        var database = new WikiDatabase
        {
            Title = title,
            ParentWikiPageId = parentWikiPageId,
            CreatedBy = createdBy
        };
        fixture.Db.WikiDatabases.Add(database);
        return database;
    }

    private sealed class Fixture : IAsyncDisposable
    {
        private readonly SqliteConnection _connection;
        private Fixture(SqliteConnection connection, ApplicationDbContext db)
        {
            _connection = connection;
            Db = db;
            Service = new SentinelAccessService(db);
        }

        public ApplicationDbContext Db { get; }
        public SentinelAccessService Service { get; }

        public static async Task<Fixture> CreateAsync()
        {
            var connection = new SqliteConnection("Data Source=:memory:");
            await connection.OpenAsync();
            var db = new ApplicationDbContext(new DbContextOptionsBuilder<ApplicationDbContext>().UseSqlite(connection).Options);
            await db.Database.EnsureCreatedAsync();
            return new Fixture(connection, db);
        }

        public async ValueTask DisposeAsync()
        {
            await Db.DisposeAsync();
            await _connection.DisposeAsync();
        }
    }
}
