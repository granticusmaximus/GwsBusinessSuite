using FluentAssertions;
using GwsBusinessSuite.Application.Wiki;
using GwsBusinessSuite.Domain.Entities;
using GwsBusinessSuite.Infrastructure.Data;
using GwsBusinessSuite.Infrastructure.Services;
using Microsoft.Data.Sqlite;
using Microsoft.EntityFrameworkCore;

namespace GwsBusinessSuite.Tests;

// E-001 / F-001 / F-281 workspaces (03-12-26). Grant's rules (02-12-26): a personal workspace
// for everyone plus any they create; the owner alone manages members; membership shows nothing
// by itself and a share opens nothing without membership; existing shares carry over.
public sealed class SentinelWorkspaceTests : IAsyncLifetime
{
    private SqliteConnection _connection = null!;
    private ApplicationDbContext _db = null!;
    private SentinelAccessService _access = null!;
    private SentinelWorkspaceManager _workspaces = null!;
    private SentinelWorkspaceScope _scope = null!;
    private WikiService _wiki = null!;

    public async Task InitializeAsync()
    {
        _connection = new SqliteConnection("Data Source=:memory:");
        await _connection.OpenAsync();
        _db = new ApplicationDbContext(new DbContextOptionsBuilder<ApplicationDbContext>().UseSqlite(_connection).Options);
        await _db.Database.EnsureCreatedAsync();
        _db.AppUsers.AddRange(
            new AppUser { Username = "grant", Role = AppRoles.Admin, IsActive = true },
            new AppUser { Username = "ann", Role = AppRoles.Author, IsActive = true },
            new AppUser { Username = "bea", Role = AppRoles.Admin, IsActive = true });
        await _db.SaveChangesAsync();
        _access = new SentinelAccessService(_db);
        _workspaces = new SentinelWorkspaceManager(_db);
        _scope = new SentinelWorkspaceScope();
        _wiki = new WikiService(_db, workspaceScope: _scope);
    }

    public async Task DisposeAsync()
    {
        await _db.DisposeAsync();
        await _connection.DisposeAsync();
    }

    private Task<WikiPage> PageAsync(string title, string by, Guid? parent = null) =>
        _wiki.SavePageAsync(new WikiPageEditorModel { Title = title, ParentWikiPageId = parent }, by);

    private Task<bool> CanViewAsync(Guid id, string who) => _access.CanAccessAsync(id, false, who, SentinelAccessLevels.View);

    [Fact]
    public async Task Startup_ShouldGiveEveryoneAPersonalWorkspace_AndCarryExistingSharesOverAsMembers()
    {
        var page = await PageAsync("Plans", "grant");
        // A share made before workspaces existed, written straight to the table.
        _db.SentinelResourcePermissions.Add(new SentinelResourcePermission { TargetId = page.Id, IsDatabase = false, Username = "ann", AccessLevel = SentinelAccessLevels.View, CreatedBy = "grant" });
        await _db.SaveChangesAsync();

        (await _workspaces.EnsureAllPersonalWorkspacesAsync()).Should().Be(3);
        (await _workspaces.EnsureAllPersonalWorkspacesAsync()).Should().Be(0, "it runs once per person");

        (await CanViewAsync(page.Id, "ann")).Should().BeTrue("the share keeps working: ann joined grant's workspace");
        (await CanViewAsync(page.Id, "bea")).Should().BeFalse();
        var personal = (await _workspaces.ListMineAsync("grant")).Single(workspace => workspace.IsPersonal && workspace.IsOwner);
        (await _workspaces.ListMembersAsync(personal.Id, "grant")).Select(member => member.Username).Should().Equal("grant", "ann");
    }

    [Fact]
    public async Task AShare_ShouldOpenNothingWithoutMembership_AndOnlyTheOwnerManagesMembers()
    {
        await _workspaces.EnsureAllPersonalWorkspacesAsync();
        var page = await PageAsync("Plans", "grant");
        var personal = (await _workspaces.GetCurrentAsync("grant")).Id;

        // The owner sharing with a non-member adds them as they share.
        await _access.SetPermissionAsync(page.Id, false, "ann", SentinelAccessLevels.View, "grant");
        (await CanViewAsync(page.Id, "ann")).Should().BeTrue();

        // Someone else can't bring anyone in by sharing: only the owner shares (12-12-26).
        await _access.SetPermissionAsync(page.Id, false, "ann", SentinelAccessLevels.Edit, "grant");
        await _access.Invoking(a => a.SetPermissionAsync(page.Id, false, "bea", SentinelAccessLevels.View, "ann"))
            .Should().ThrowAsync<InvalidOperationException>().WithMessage("Only grant, who owns this*");

        await _workspaces.Invoking(w => w.RemoveMemberAsync(personal, "ann", "bea")).Should().ThrowAsync<InvalidOperationException>();
        await _workspaces.Invoking(w => w.AddMemberAsync(personal, "bea", "ann")).Should().ThrowAsync<InvalidOperationException>();
        await _workspaces.Invoking(w => w.RemoveMemberAsync(personal, "grant", "grant")).Should().ThrowAsync<InvalidOperationException>();

        // Removed from the workspace, the share stays on record but opens nothing.
        await _workspaces.RemoveMemberAsync(personal, "ann", "grant");
        (await CanViewAsync(page.Id, "ann")).Should().BeFalse();
        (await _db.SentinelResourcePermissions.CountAsync(item => item.TargetId == page.Id && item.Username == "ann")).Should().Be(1);

        // Membership alone shows nothing either.
        await _workspaces.AddMemberAsync(personal, "bea", "grant");
        (await CanViewAsync(page.Id, "bea")).Should().BeFalse();
    }

    [Fact]
    public async Task ANewWorkspace_ShouldHoldItsOwnPages_AndKeepThemFromNonMembers()
    {
        await _workspaces.EnsureAllPersonalWorkspacesAsync();
        var team = await _workspaces.CreateAsync("  Launch team ", "🚀", "grant");
        team.Name.Should().Be("Launch team");
        await _workspaces.MarkOpenedAsync(team.Id, "grant");
        (await _workspaces.GetCurrentAsync("grant")).Id.Should().Be(team.Id, "Sentinel reopens the last workspace");

        _scope.CreateIn = team.Id;
        var plan = await PageAsync("Launch plan", "grant");
        var child = await PageAsync("Checklist", "grant", plan.Id);
        _scope.CreateIn = null;
        var diary = await PageAsync("Diary", "grant");

        var all = new[] { plan.Id, child.Id, diary.Id }.Select(id => new SentinelAccessTarget(id, false)).ToList();
        (await _workspaces.FilterToWorkspaceAsync(all, team.Id)).Select(t => t.TargetId).Should().BeEquivalentTo([plan.Id, child.Id]);
        (await _workspaces.WorkspaceOfAsync(child.Id, false)).Should().Be(team.Id);

        // A share written without membership (bypassing the share check) still opens nothing.
        _db.SentinelResourcePermissions.Add(new SentinelResourcePermission { TargetId = plan.Id, IsDatabase = false, Username = "bea", AccessLevel = SentinelAccessLevels.FullAccess, CreatedBy = "grant" });
        await _db.SaveChangesAsync();
        (await CanViewAsync(child.Id, "bea")).Should().BeFalse("cross-workspace requests can't reach another workspace's records");
        await _workspaces.AddMemberAsync(team.Id, "bea", "grant");
        (await CanViewAsync(child.Id, "bea")).Should().BeTrue();

        await _workspaces.Invoking(w => w.DeleteAsync(team.Id, "grant")).Should().ThrowAsync<InvalidOperationException>().WithMessage("*Move this workspace's pages*");
        var personal = (await _workspaces.ListMineAsync("grant")).Single(w => w.IsPersonal && w.IsOwner);
        await _workspaces.Invoking(w => w.DeleteAsync(personal.Id, "grant")).Should().ThrowAsync<InvalidOperationException>();
    }

    [Fact]
    public async Task MovingContent_ShouldKeepOrChangeItsWorkspace_AsTheOwnerChooses()
    {
        await _workspaces.EnsureAllPersonalWorkspacesAsync();
        var team = await _workspaces.CreateAsync("Launch team", null, "grant");
        _scope.CreateIn = team.Id;
        var plan = await PageAsync("Launch plan", "grant");
        var child = await PageAsync("Checklist", "grant", plan.Id);

        // Out to the top level from inside a page: it stays in the page's workspace.
        await _wiki.ReorderPageAsync(child.Id, null, 0, "grant");
        (await _workspaces.WorkspaceOfAsync(child.Id, false)).Should().Be(team.Id);

        // To another workspace: only the owner, only into one they belong to.
        var personal = (await _workspaces.ListMineAsync("grant")).Single(w => w.IsPersonal && w.IsOwner).Id;
        await _workspaces.Invoking(w => w.MoveToWorkspaceAsync(plan.Id, false, personal, "ann")).Should().ThrowAsync<InvalidOperationException>();
        var annPersonal = (await _workspaces.ListMineAsync("ann")).Single(w => w.IsPersonal).Id;
        await _workspaces.Invoking(w => w.MoveToWorkspaceAsync(plan.Id, false, annPersonal, "grant")).Should().ThrowAsync<InvalidOperationException>();
        await _workspaces.MoveToWorkspaceAsync(plan.Id, false, personal, "grant");
        (await _workspaces.WorkspaceOfAsync(plan.Id, false)).Should().Be(personal);
        (await _db.WikiPages.SingleAsync(p => p.Id == plan.Id)).WorkspaceId.Should().BeNull("personal follows its owner");
    }

    [Fact]
    public async Task ABoardInAnotherWorkspace_ShouldStayHiddenFromABoardService_CallerWhoIsntAMember()
    {
        await _workspaces.EnsureAllPersonalWorkspacesAsync();
        var databases = new WikiDatabaseService(_db, workspaceScope: _scope);
        var boards = new KanbanBoardService(_db, databases, _access);
        var team = await _workspaces.CreateAsync("Launch team", null, "grant");
        _scope.CreateIn = team.Id;
        var board = await boards.CreateBoardAsync("Launch", "personal", "grant");
        _db.SentinelResourcePermissions.Add(new SentinelResourcePermission { TargetId = board, IsDatabase = true, Username = "ann", AccessLevel = SentinelAccessLevels.Edit, CreatedBy = "grant" });
        await _db.SaveChangesAsync();

        (await boards.GetAccessAsync(board, "ann")).CanView.Should().BeFalse();
        (await boards.ListBoardsForAsync("ann")).Should().BeEmpty();
        await boards.Invoking(b => b.AddCardAsync(board, null, "Sneaky", "ann")).Should().ThrowAsync<InvalidOperationException>();

        await _workspaces.AddMemberAsync(team.Id, "ann", "grant");
        (await boards.GetAccessAsync(board, "ann")).CanEdit.Should().BeTrue();
    }

    // F-291 / F-126 guests (03-12-26): view or comment only, and becoming a guest lowers Edit.
    [Fact]
    public async Task AGuest_ShouldBeLimitedToViewOrComment()
    {
        await _workspaces.EnsureAllPersonalWorkspacesAsync();
        var team = await _workspaces.CreateAsync("Clients", null, "grant");
        _scope.CreateIn = team.Id;
        var page = await PageAsync("Proposal", "grant");
        await _workspaces.AddMemberAsync(team.Id, "ann", "grant", asGuest: true);

        await _access.Invoking(a => a.SetPermissionAsync(page.Id, false, "ann", SentinelAccessLevels.Edit, "grant"))
            .Should().ThrowAsync<InvalidOperationException>().WithMessage("*guest*");
        await _access.SetPermissionAsync(page.Id, false, "ann", SentinelAccessLevels.Comment, "grant");
        (await _access.CanAccessAsync(page.Id, false, "ann", SentinelAccessLevels.Comment)).Should().BeTrue();
        (await _workspaces.ListMembersAsync(team.Id, "grant")).Should().Contain(member => member.Username == "ann" && member.Role == SentinelWorkspaceRoles.Guest);

        await _workspaces.SetMemberRoleAsync(team.Id, "ann", SentinelWorkspaceRoles.Member, "grant");
        await _access.SetPermissionAsync(page.Id, false, "ann", SentinelAccessLevels.Edit, "grant");
        await _workspaces.SetMemberRoleAsync(team.Id, "ann", SentinelWorkspaceRoles.Guest, "grant");
        (await _access.CanAccessAsync(page.Id, false, "ann", SentinelAccessLevels.Edit)).Should().BeFalse("becoming a guest lowers Edit to Comment");
        (await _access.CanAccessAsync(page.Id, false, "ann", SentinelAccessLevels.Comment)).Should().BeTrue();
        await _workspaces.Invoking(w => w.SetMemberRoleAsync(team.Id, "ann", SentinelWorkspaceRoles.Member, "ann")).Should().ThrowAsync<InvalidOperationException>();
    }

    // D-09 (03-12-26): the Share panel explains owner, workspace and shares from pages above.
    [Fact]
    public async Task ExplainAccess_ShouldNameTheOwnerWorkspaceAndInheritedShares()
    {
        await _workspaces.EnsureAllPersonalWorkspacesAsync();
        var parent = await PageAsync("Projects", "grant");
        var child = await PageAsync("Launch", "grant", parent.Id);
        await _access.SetPermissionAsync(parent.Id, false, "ann", SentinelAccessLevels.Edit, "grant");

        var explained = await _access.ExplainAccessAsync(child.Id, false);

        explained.Owner.Should().Be("grant");
        explained.WorkspaceName.Should().Be("Personal");
        explained.WorkspaceIsPersonal.Should().BeTrue();
        explained.Inherited.Should().ContainSingle().Which.PageTitle.Should().Be("Projects");
        explained.Inherited[0].Permissions.Should().ContainSingle(permission => permission.Username == "ann" && permission.AccessLevel == SentinelAccessLevels.Edit);
    }
}
