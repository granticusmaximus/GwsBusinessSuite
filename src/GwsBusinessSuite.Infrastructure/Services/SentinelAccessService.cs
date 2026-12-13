using System.Security.Cryptography;
using System.Text;
using GwsBusinessSuite.Application.Abstractions;
using GwsBusinessSuite.Application.Wiki;
using GwsBusinessSuite.Domain.Entities;
using Microsoft.EntityFrameworkCore;

namespace GwsBusinessSuite.Infrastructure.Services;

public sealed class SentinelAccessService(IAppDbContext dbContext, string? systemOwnerUsername = null,
    GwsBusinessSuite.Application.AdminPortal.SentinelInviteNotifier? inviteNotifier = null) : ISentinelAccessService
{
    private static readonly IReadOnlyDictionary<string, int> AccessRanks = new Dictionary<string, int>(StringComparer.OrdinalIgnoreCase)
    {
        [SentinelAccessLevels.View] = 0,
        [SentinelAccessLevels.Comment] = 1,
        [SentinelAccessLevels.Edit] = 2,
        [SentinelAccessLevels.FullAccess] = 3
    };

    public async Task<SentinelAccessSnapshot> GetAccessAsync(Guid targetId, bool isDatabase, CancellationToken cancellationToken = default)
    {
        var rows = await dbContext.SentinelResourcePermissions.AsNoTracking()
            .Where(item => item.TargetId == targetId && item.IsDatabase == isDatabase)
            .OrderBy(item => item.Username)
            .Select(item => new { item.Id, item.Username, item.AccessLevel })
            .ToListAsync(cancellationToken);
        var departmentNames = await dbContext.Departments.AsNoTracking().Select(d => new { d.Id, d.Name }).ToListAsync(cancellationToken);
        var permissions = rows.Select(row => new SentinelPermissionView(
                row.Id, row.Username, row.AccessLevel,
                SentinelPrincipals.DepartmentId(row.Username) is { } departmentId
                    ? $"{departmentNames.FirstOrDefault(d => d.Id == departmentId)?.Name ?? "Deleted department"} (department)"
                    : row.Username))
            .OrderBy(view => view.IsDepartment ? 0 : 1).ThenBy(view => view.DisplayLabel)
            .ToList();
        var shares = await dbContext.SentinelPublicShares.AsNoTracking()
            .Where(item => item.TargetId == targetId && item.IsDatabase == isDatabase)
            .Select(item => new SentinelShareView(
                item.Id, item.TargetId, item.IsDatabase, null, item.ExpiresAt, item.AllowSearchIndexing,
                item.RevokedAt != null, item.PasswordHash != null, item.ViewCount, item.LastAccessedAt, item.IsAutomationWorkflow,
                item.IncludeSubpages, item.SiteTitle, item.FormViewId, item.IsRoadmap))
            .ToListAsync(cancellationToken);
        // SQLite stores DateTimeOffset as TEXT and cannot translate ORDER BY for it. Keep the
        // bounded resource-share query server-side, then order the already-materialized rows
        // using the source entities' creation order.
        var shareOrder = await dbContext.SentinelPublicShares.AsNoTracking()
            .Where(item => item.TargetId == targetId && item.IsDatabase == isDatabase)
            .Select(item => new { item.Id, item.CreatedAt })
            .ToListAsync(cancellationToken);
        var orderById = shareOrder.ToDictionary(item => item.Id, item => item.CreatedAt);
        return new SentinelAccessSnapshot(
            permissions,
            shares.OrderByDescending(share => orderById[share.Id]).ToList());
    }

    public async Task<SentinelAccessExplanation> ExplainAccessAsync(Guid targetId, bool isDatabase, CancellationToken cancellationToken = default)
    {
        var owners = await OwnerResolverAsync(cancellationToken);
        var map = await SentinelWorkspaceMap.LoadAsync(dbContext, owners, cancellationToken);
        var workspace = map.WorkspaceOf(targetId, isDatabase);
        var owner = await GetOwnerAsync(targetId, isDatabase, cancellationToken);
        Guid? parent = isDatabase
            ? await dbContext.WikiDatabases.AsNoTracking().Where(item => item.Id == targetId).Select(item => item.ParentWikiPageId).FirstOrDefaultAsync(cancellationToken)
            : await dbContext.WikiPages.AsNoTracking().Where(item => item.Id == targetId).Select(item => item.ParentWikiPageId).FirstOrDefaultAsync(cancellationToken);
        var inherited = new List<SentinelInheritedShare>();
        var seen = new HashSet<Guid> { targetId };
        while (parent is { } pageId && seen.Add(pageId) && inherited.Count < 32)
        {
            var page = await dbContext.WikiPages.AsNoTracking().Where(item => item.Id == pageId).Select(item => new { item.Title, item.ParentWikiPageId }).FirstOrDefaultAsync(cancellationToken);
            if (page is null) break;
            var snapshot = await GetAccessAsync(pageId, false, cancellationToken);
            if (snapshot.Permissions.Count > 0)
                inherited.Add(new SentinelInheritedShare(pageId, string.IsNullOrWhiteSpace(page.Title) ? "Untitled" : page.Title, snapshot.Permissions));
            parent = page.ParentWikiPageId;
        }
        return new SentinelAccessExplanation(owner, workspace?.Name, workspace?.IsPersonal ?? true, inherited);
    }

    public async Task SetPermissionAsync(Guid targetId, bool isDatabase, string username, string accessLevel, string performedBy, CancellationToken cancellationToken = default)
    {
        username = username.Trim();
        if (username.Length == 0) throw new ArgumentException("Username is required.", nameof(username));
        if (!AccessRanks.ContainsKey(accessLevel)) throw new ArgumentException("Unknown access level.", nameof(accessLevel));
        // A department isn't a person the owner approved: someone who joins it later never was
        // (12-12-26, Grant). InviteDepartmentAsync invites its members, each by name.
        if (SentinelPrincipals.IsDepartment(username))
            throw new ArgumentException("Share with people by name. Inviting a department invites the people in it now.", nameof(username));
        await RequireOwnerAsync(targetId, isDatabase, performedBy, cancellationToken);
        await RequireWorkspaceMemberAsync(targetId, isDatabase, username, accessLevel, performedBy, cancellationToken);
        var permission = await dbContext.SentinelResourcePermissions
            .FirstOrDefaultAsync(item => item.TargetId == targetId && item.IsDatabase == isDatabase && item.Username == username, cancellationToken);
        var isNewInvite = permission is null || !string.Equals(permission.AccessLevel, accessLevel, StringComparison.OrdinalIgnoreCase);
        if (permission is null)
        {
            permission = new SentinelResourcePermission
            {
                TargetId = targetId, IsDatabase = isDatabase, Username = username,
                CreatedAt = DateTimeOffset.UtcNow, CreatedBy = performedBy
            };
            await dbContext.SentinelResourcePermissions.AddAsync(permission, cancellationToken);
        }
        permission.AccessLevel = accessLevel;
        permission.UpdatedAt = DateTimeOffset.UtcNow;
        permission.UpdatedBy = performedBy;
        await dbContext.SaveChangesAsync(cancellationToken);
        // The invitee hears about it (email notifications, 12-12-26).
        if (isNewInvite && inviteNotifier is not null && await GetOwnerAsync(targetId, isDatabase, cancellationToken) is { } owner
            && !string.Equals(owner, username, StringComparison.OrdinalIgnoreCase))
            inviteNotifier.Notify(new(owner, username, targetId, isDatabase, accessLevel));
    }

    // Everyone in the department now, each with their own invitation from the owner. People who
    // join it later get nothing unless the owner invites them too. Returns who was invited.
    public async Task<IReadOnlyList<string>> InviteDepartmentAsync(Guid targetId, bool isDatabase, Guid departmentId, string accessLevel, string performedBy, CancellationToken cancellationToken = default)
    {
        await RequireOwnerAsync(targetId, isDatabase, performedBy, cancellationToken);
        if (!await dbContext.Departments.AnyAsync(d => d.Id == departmentId, cancellationToken))
            throw new ArgumentException("That department no longer exists.");
        var primary = await dbContext.MemberProfiles.AsNoTracking().Where(item => item.DepartmentId == departmentId).Select(item => item.AppUserId).ToListAsync(cancellationToken);
        var additional = await dbContext.DepartmentMemberships.AsNoTracking().Where(item => item.DepartmentId == departmentId).Select(item => item.AppUserId).ToListAsync(cancellationToken);
        var ids = primary.Concat(additional).Distinct().ToList();
        var owner = await GetOwnerAsync(targetId, isDatabase, cancellationToken);
        var people = (await dbContext.AppUsers.AsNoTracking().Where(user => ids.Contains(user.Id) && user.IsActive).Select(user => user.Username).ToListAsync(cancellationToken))
            .Where(name => !string.Equals(name, owner, StringComparison.OrdinalIgnoreCase))
            .OrderBy(name => name, StringComparer.OrdinalIgnoreCase).ToList();
        foreach (var person in people) await SetPermissionAsync(targetId, isDatabase, person, accessLevel, performedBy, cancellationToken);
        return people;
    }

    // E-001 (Grant, 02-12-26): a share reaches only members of the item's workspace, and only the
    // workspace's owner adds members. So the owner sharing with someone new adds them as they
    // share; anyone else is told to ask the owner first.
    private async Task RequireWorkspaceMemberAsync(Guid targetId, bool isDatabase, string username, string accessLevel, string performedBy, CancellationToken cancellationToken)
    {
        var owners = await OwnerResolverAsync(cancellationToken);
        var map = await SentinelWorkspaceMap.LoadAsync(dbContext, owners, cancellationToken);
        var (explicitId, rootOwner) = map.Root(targetId, isDatabase);
        var workspace = explicitId is { } id ? map.Find(id) : map.Personal(rootOwner);
        if (workspace is null)
        {
            if (rootOwner is null) return;
            workspace = await SentinelPersonalWorkspaces.EnsureAsync(dbContext, rootOwner, owners, DateTimeOffset.UtcNow, cancellationToken);
        }
        if ((await SentinelWorkspaceMemberLookup.OfAsync(dbContext, username, cancellationToken)).Contains(workspace.Id))
        {
            // F-291: a guest gets View or Comment, never more.
            var normalized = username.Trim().ToLowerInvariant();
            var isGuest = await dbContext.SentinelWorkspaceMemberships.AnyAsync(item => item.WorkspaceId == workspace.Id
                && item.Username.ToLower() == normalized && item.Role == SentinelWorkspaceRoles.Guest, cancellationToken);
            if (isGuest && AccessRanks.GetValueOrDefault(accessLevel, 0) > AccessRanks[SentinelAccessLevels.Comment])
                throw new InvalidOperationException($"{username} is a guest in the \"{workspace.Name}\" workspace: guests can view or comment, not edit.");
            return;
        }
        if (!string.Equals(workspace.OwnerUsername, performedBy?.Trim(), StringComparison.OrdinalIgnoreCase))
            throw new InvalidOperationException($"{username} isn't a member of the \"{workspace.Name}\" workspace. Ask its owner, {workspace.OwnerUsername}, to add them first.");
        dbContext.SentinelWorkspaceMemberships.Add(new SentinelWorkspaceMembership
        {
            WorkspaceId = workspace.Id, Username = username, Role = SentinelWorkspaceRoles.Member, CreatedAt = DateTimeOffset.UtcNow, CreatedBy = performedBy!
        });
    }

    public async Task RemovePermissionAsync(Guid permissionId, string performedBy, CancellationToken cancellationToken = default)
    {
        var permission = await dbContext.SentinelResourcePermissions.FirstOrDefaultAsync(item => item.Id == permissionId, cancellationToken)
            ?? throw new InvalidOperationException("Permission not found.");
        // The owner takes a share back, or the person it was shared with gives it up.
        if (!string.Equals(permission.Username, performedBy?.Trim(), StringComparison.OrdinalIgnoreCase))
            await RequireOwnerAsync(permission.TargetId, permission.IsDatabase, performedBy, cancellationToken);
        dbContext.SentinelResourcePermissions.Remove(permission);
        await dbContext.SaveChangesAsync(cancellationToken);
    }

    public async Task<SentinelShareView> CreatePublicShareAsync(
        Guid targetId, bool isDatabase, DateTimeOffset? expiresAt, bool allowSearchIndexing, string? password, string performedBy,
        bool isAutomationWorkflow = false, CancellationToken cancellationToken = default,
        bool includeSubpages = false, string? siteTitle = null, Guid? formViewId = null, bool isRoadmap = false)
    {
        if (formViewId is not null && !isDatabase) throw new ArgumentException("A form link belongs to a database.", nameof(formViewId));
        if (isRoadmap && (!isDatabase || formViewId is not null)) throw new ArgumentException("A roadmap link belongs to a board's database.", nameof(isRoadmap));
        await RequireOwnerAsync(targetId, isDatabase, performedBy, cancellationToken);
        // A site is a page-tree feature; databases and automation status pages are single views.
        includeSubpages = includeSubpages && !isDatabase && !isAutomationWorkflow;
        siteTitle = includeSubpages && !string.IsNullOrWhiteSpace(siteTitle) ? siteTitle.Trim()[..Math.Min(siteTitle.Trim().Length, SentinelPublishedSite.MaxSiteTitleLength)] : null;
        var token = Convert.ToHexString(RandomNumberGenerator.GetBytes(24)).ToLowerInvariant();
        var hasPassword = !string.IsNullOrWhiteSpace(password);
        string? passwordSalt = null;
        string? passwordHash = null;
        if (hasPassword)
        {
            passwordSalt = Convert.ToHexString(RandomNumberGenerator.GetBytes(16)).ToLowerInvariant();
            passwordHash = HashPassword(password!, passwordSalt);
        }
        var entity = new SentinelPublicShare
        {
            TargetId = targetId,
            IsDatabase = isDatabase,
            IsAutomationWorkflow = isAutomationWorkflow,
            IncludeSubpages = includeSubpages,
            SiteTitle = siteTitle,
            FormViewId = formViewId,
            IsRoadmap = isRoadmap,
            TokenHash = HashToken(token),
            ExpiresAt = expiresAt,
            AllowSearchIndexing = allowSearchIndexing,
            PasswordSalt = passwordSalt,
            PasswordHash = passwordHash,
            CreatedAt = DateTimeOffset.UtcNow,
            CreatedBy = performedBy
        };
        await dbContext.SentinelPublicShares.AddAsync(entity, cancellationToken);
        await dbContext.SaveChangesAsync(cancellationToken);
        return new SentinelShareView(entity.Id, targetId, isDatabase, token, expiresAt, allowSearchIndexing, false, hasPassword,
            IsAutomationWorkflow: isAutomationWorkflow, IncludeSubpages: includeSubpages, SiteTitle: siteTitle, FormViewId: formViewId, IsRoadmap: isRoadmap);
    }

    public async Task RevokePublicShareAsync(Guid shareId, string performedBy, CancellationToken cancellationToken = default)
    {
        var share = await dbContext.SentinelPublicShares.FirstOrDefaultAsync(item => item.Id == shareId, cancellationToken)
            ?? throw new InvalidOperationException("Public share not found.");
        await RequireOwnerAsync(share.TargetId, share.IsDatabase, performedBy, cancellationToken);
        share.RevokedAt = DateTimeOffset.UtcNow;
        share.UpdatedAt = DateTimeOffset.UtcNow;
        share.UpdatedBy = performedBy;
        await dbContext.SaveChangesAsync(cancellationToken);
    }

    public async Task<SentinelShareView?> ResolvePublicShareAsync(string token, CancellationToken cancellationToken = default)
    {
        if (string.IsNullOrWhiteSpace(token)) return null;
        var hash = HashToken(token);
        var item = await dbContext.SentinelPublicShares.AsNoTracking()
            .FirstOrDefaultAsync(item => item.TokenHash == hash && item.RevokedAt == null, cancellationToken);
        if (item is null || item.ExpiresAt is { } expiresAt && expiresAt <= DateTimeOffset.UtcNow) return null;
        return new SentinelShareView(item.Id, item.TargetId, item.IsDatabase, null, item.ExpiresAt, item.AllowSearchIndexing, false, item.PasswordHash != null, IsAutomationWorkflow: item.IsAutomationWorkflow,
            IncludeSubpages: item.IncludeSubpages, SiteTitle: item.SiteTitle, FormViewId: item.FormViewId, IsRoadmap: item.IsRoadmap);
    }

    public async Task<bool> VerifySharePasswordAsync(Guid shareId, string password, CancellationToken cancellationToken = default)
    {
        var share = await dbContext.SentinelPublicShares
            .FirstOrDefaultAsync(item => item.Id == shareId && item.RevokedAt == null, cancellationToken);
        if (share?.PasswordHash is null || share.PasswordSalt is null) return false;

        var now = DateTimeOffset.UtcNow;
        if (share.PasswordLockedUntil is { } lockedUntil && lockedUntil > now)
        {
            return false;
        }

        var isCorrect = VerifyPassword(password, share.PasswordSalt, share.PasswordHash);
        if (isCorrect)
        {
            share.FailedPasswordAttempts = 0;
            share.PasswordLockedUntil = null;
        }
        else
        {
            share.FailedPasswordAttempts++;
            if (share.FailedPasswordAttempts >= MaxFailedPasswordAttempts)
            {
                share.PasswordLockedUntil = now.Add(PasswordLockoutDuration);
                share.FailedPasswordAttempts = 0;
            }
        }
        await dbContext.SaveChangesAsync(cancellationToken);
        return isCorrect;
    }

    public async Task RecordShareViewAsync(Guid shareId, CancellationToken cancellationToken = default)
    {
        var share = await dbContext.SentinelPublicShares.FirstOrDefaultAsync(item => item.Id == shareId, cancellationToken);
        if (share is null) return;
        share.ViewCount++;
        share.LastAccessedAt = DateTimeOffset.UtcNow;
        await dbContext.SaveChangesAsync(cancellationToken);
    }

    public async Task<bool> CanAccessAsync(Guid targetId, bool isDatabase, string username, string requiredAccessLevel, CancellationToken cancellationToken = default)
    {
        var target = new SentinelAccessTarget(targetId, isDatabase);
        var accessibleTargets = await GetAccessibleTargetsAsync(
            [target],
            username,
            requiredAccessLevel,
            cancellationToken);
        return accessibleTargets.Contains(target);
    }

    public async Task<bool> HasDirectPermissionAsync(Guid targetId, bool isDatabase, string username, string requiredAccessLevel, CancellationToken cancellationToken = default) =>
        !isDatabase && (await GetAccessibleWorkflowsAsync([targetId], username, requiredAccessLevel, cancellationToken)).Contains(targetId);

    // Automations (12-12-26, Grant): its creator, and whoever the creator invited. Nobody else,
    // Admins included: before this an Admin saw and changed every automation.
    public async Task<IReadOnlySet<Guid>> GetAccessibleWorkflowsAsync(IReadOnlyCollection<Guid> workflowIds, string username, string requiredAccessLevel, CancellationToken cancellationToken = default)
    {
        var name = username?.Trim();
        if (string.IsNullOrEmpty(name) || workflowIds.Count == 0 || !AccessRanks.TryGetValue(requiredAccessLevel, out var requiredRank)) return new HashSet<Guid>();
        var ids = workflowIds.Distinct().ToList();
        var owners = await OwnerResolverAsync(cancellationToken);
        var visible = (await dbContext.AutomationWorkflows.AsNoTracking().Where(item => ids.Contains(item.Id)).Select(item => new { item.Id, item.CreatedBy }).ToListAsync(cancellationToken))
            .Where(item => string.Equals(owners(item.CreatedBy), name, StringComparison.OrdinalIgnoreCase))
            .Select(item => item.Id).ToHashSet();
        var lowered = name.ToLowerInvariant();
        var grants = await dbContext.SentinelResourcePermissions.AsNoTracking()
            .Where(item => !item.IsDatabase && ids.Contains(item.TargetId) && item.Username.ToLower() == lowered)
            .Select(item => new { item.TargetId, item.AccessLevel }).ToListAsync(cancellationToken);
        visible.UnionWith(grants.Where(grant => AccessRanks.GetValueOrDefault(grant.AccessLevel, -1) >= requiredRank).Select(grant => grant.TargetId));
        return visible;
    }

    public async Task<IReadOnlySet<SentinelAccessTarget>> GetAccessibleTargetsAsync(
        IReadOnlyCollection<SentinelAccessTarget> targets,
        string username,
        string requiredAccessLevel,
        CancellationToken cancellationToken = default)
    {
        if (!AccessRanks.TryGetValue(requiredAccessLevel, out var requiredRank) || targets.Count == 0)
        {
            return new HashSet<SentinelAccessTarget>();
        }

        var distinctTargets = targets.ToHashSet();
        // Private Sentinel (12-11-26, Grant): every person has their own Sentinel. A page or
        // database is visible to its owner, to the owner of any page above it, and to whoever it
        // was shared with by name (a grant on it or an ancestor).
        // Nobody else, Admins and workspace Owners included: before this, both saw everything.

        // The batch API is intended for full workspace tree/search filtering. Loading these small
        // projections once avoids an N+1 query per target and gives the resolver enough information
        // to validate the entire ancestry chain before trusting an inherited permission.
        var pageNodes = await dbContext.WikiPages.AsNoTracking()
            .Select(item => new { item.Id, item.ParentWikiPageId, item.CreatedBy })
            .ToListAsync(cancellationToken);
        var databaseNodes = await dbContext.WikiDatabases.AsNoTracking()
            .Select(item => new { item.Id, item.ParentWikiPageId, item.CreatedBy })
            .ToListAsync(cancellationToken);
        var owners = await OwnerResolverAsync(cancellationToken);
        var ownedPages = pageNodes.Where(item => string.Equals(owners(item.CreatedBy), username, StringComparison.OrdinalIgnoreCase)).Select(item => item.Id).ToHashSet();
        var ownedDatabases = databaseNodes.Where(item => string.Equals(owners(item.CreatedBy), username, StringComparison.OrdinalIgnoreCase)).Select(item => item.Id).ToHashSet();
        // Only grants to this person by name count. Department grants count for nobody since
        // 12-12-26 (Grant): the owner approves people, not whoever is in a department later.
        var principals = new List<string> { username };
        var permissionRows = await dbContext.SentinelResourcePermissions.AsNoTracking()
            .Where(item => principals.Contains(item.Username))
            .Select(item => new { item.TargetId, item.IsDatabase, item.AccessLevel })
            .ToListAsync(cancellationToken);

        var pageParents = pageNodes.ToDictionary(item => item.Id, item => item.ParentWikiPageId);
        var databaseParents = databaseNodes.ToDictionary(item => item.Id, item => item.ParentWikiPageId);
        // A personal grant and department grants can both sit on the same item - the highest wins.
        var accessByTarget = permissionRows
            .GroupBy(item => new SentinelAccessTarget(item.TargetId, item.IsDatabase))
            .ToDictionary(
                group => group.Key,
                group => group.MaxBy(item => AccessRanks.GetValueOrDefault(item.AccessLevel, -1))!.AccessLevel);

        // E-001 workspaces (03-12-26, Grant): on top of all that, the person must belong to the
        // workspace the item is in (own it or have been added by its owner). Membership alone
        // opens nothing; a share opens nothing without membership. Content made before
        // workspaces whose owner has no personal workspace yet keeps its old rule until startup
        // gives them one (SentinelWorkspaceManager.EnsureAllPersonalWorkspacesAsync).
        var workspaces = await SentinelWorkspaceMap.LoadAsync(dbContext, owners, cancellationToken);
        var memberOf = await SentinelWorkspaceMemberLookup.OfAsync(dbContext, username, cancellationToken);

        var accessibleTargets = new HashSet<SentinelAccessTarget>();
        foreach (var target in distinctTargets)
        {
            var effectiveAccess = OwnsTargetOrAncestor(target, pageParents, databaseParents, ownedPages, ownedDatabases)
                ? SentinelAccessLevels.FullAccess
                : ResolveEffectiveAccess(target, pageParents, databaseParents, accessByTarget);
            if (effectiveAccess is not null
                && AccessRanks.GetValueOrDefault(effectiveAccess, -1) >= requiredRank
                && (workspaces.WorkspaceOf(target.TargetId, target.IsDatabase) is not { } workspace || memberOf.Contains(workspace.Id)))
            {
                accessibleTargets.Add(target);
            }
        }

        return accessibleTargets;
    }

    // Who owns a page or database, from its CreatedBy: the person who made it. Anything the app or
    // a sync made ("system", an import, a feature) belongs to the Sentinel system owner, Grant's
    // choice on 12-11-26: Sentinel:SystemOwner when set, otherwise the longest-standing Admin.
    private Task<Func<string, string?>> OwnerResolverAsync(CancellationToken cancellationToken) =>
        SentinelOwners.ResolverAsync(dbContext, systemOwnerUsername, cancellationToken);

    public async Task<bool> CanViewFileAsync(Guid fileId, string username, CancellationToken cancellationToken = default)
    {
        var createdBy = await dbContext.SentinelImportedFiles.AsNoTracking()
            .Where(item => item.Id == fileId).Select(item => item.CreatedBy).FirstOrDefaultAsync(cancellationToken);
        if (createdBy is null) return false;
        if (string.Equals(createdBy, username, StringComparison.OrdinalIgnoreCase)) return true;
        var text = fileId.ToString();
        var pageIds = await dbContext.WikiPages.AsNoTracking()
            .Where(item => item.BlocksJson.Contains(text)).Select(item => item.Id).ToListAsync(cancellationToken);
        var databaseIds = await dbContext.WikiDatabaseRows.AsNoTracking()
            .Where(item => item.PropertyValuesJson.Contains(text) || item.BlocksJson.Contains(text))
            .Select(item => item.WikiDatabaseId).Distinct().ToListAsync(cancellationToken);
        var targets = pageIds.Select(id => new SentinelAccessTarget(id, IsDatabase: false))
            .Concat(databaseIds.Select(id => new SentinelAccessTarget(id, IsDatabase: true))).ToList();
        return targets.Count > 0 && (await GetAccessibleTargetsAsync(targets, username, SentinelAccessLevels.View, cancellationToken)).Count > 0;
    }

    public async Task<string?> GetOwnerAsync(Guid targetId, bool isDatabase, CancellationToken cancellationToken = default)
    {
        var createdBy = isDatabase
            ? await dbContext.WikiDatabases.AsNoTracking().Where(item => item.Id == targetId).Select(item => item.CreatedBy).FirstOrDefaultAsync(cancellationToken)
            : await dbContext.WikiPages.AsNoTracking().Where(item => item.Id == targetId).Select(item => item.CreatedBy).FirstOrDefaultAsync(cancellationToken)
              // An automation is owned the same way: by whoever made it (12-12-26).
              ?? await dbContext.AutomationWorkflows.AsNoTracking().Where(item => item.Id == targetId).Select(item => item.CreatedBy).FirstOrDefaultAsync(cancellationToken);
        if (createdBy is null) return null;
        return (await OwnerResolverAsync(cancellationToken))(createdBy);
    }

    // Grant (12-12-26): "if user B wants to see user A's data, user A has to explicitly state that
    // this data can be viewed." So only the owner shares, makes a public link or answers a request:
    // Full Access lets someone edit and arrange a page, not hand it on. A target with no Sentinel
    // owner (an automation workflow, checked by its own editor) keeps its own rules.
    public async Task<bool> MaySetSharingAsync(Guid targetId, bool isDatabase, string username, CancellationToken cancellationToken = default) =>
        await GetOwnerAsync(targetId, isDatabase, cancellationToken) is not { } owner
        || string.Equals(owner, username?.Trim(), StringComparison.OrdinalIgnoreCase);

    private async Task RequireOwnerAsync(Guid targetId, bool isDatabase, string? performedBy, CancellationToken cancellationToken)
    {
        if (await GetOwnerAsync(targetId, isDatabase, cancellationToken) is not { } owner) return;
        if (!string.Equals(owner, performedBy?.Trim(), StringComparison.OrdinalIgnoreCase))
            throw new InvalidOperationException($"Only {owner}, who owns this, can decide who else sees it.");
    }

    // True when the person owns the target or any page above it, so a sub-page someone else
    // added inside your page (with edit access you gave them) stays visible to you.
    private static bool OwnsTargetOrAncestor(
        SentinelAccessTarget target,
        IReadOnlyDictionary<Guid, Guid?> pageParents,
        IReadOnlyDictionary<Guid, Guid?> databaseParents,
        IReadOnlySet<Guid> ownedPages,
        IReadOnlySet<Guid> ownedDatabases)
    {
        Guid? parentPageId;
        if (target.IsDatabase)
        {
            if (ownedDatabases.Contains(target.TargetId)) return true;
            if (!databaseParents.TryGetValue(target.TargetId, out parentPageId)) return false;
        }
        else
        {
            if (ownedPages.Contains(target.TargetId)) return true;
            if (!pageParents.TryGetValue(target.TargetId, out parentPageId)) return false;
        }
        var visited = new HashSet<Guid> { target.TargetId };
        while (parentPageId is { } current && visited.Add(current))
        {
            if (ownedPages.Contains(current)) return true;
            if (!pageParents.TryGetValue(current, out parentPageId)) return false;
        }
        return false;
    }

    private static string? ResolveEffectiveAccess(
        SentinelAccessTarget target,
        IReadOnlyDictionary<Guid, Guid?> pageParents,
        IReadOnlyDictionary<Guid, Guid?> databaseParents,
        IReadOnlyDictionary<SentinelAccessTarget, string> accessByTarget)
    {
        Guid? parentPageId;
        var visitedPageIds = new HashSet<Guid>();
        if (target.IsDatabase)
        {
            if (!databaseParents.TryGetValue(target.TargetId, out parentPageId))
            {
                return null;
            }
        }
        else
        {
            if (!pageParents.TryGetValue(target.TargetId, out parentPageId))
            {
                return null;
            }

            // Including the target detects a parent chain that loops back to the child itself.
            visitedPageIds.Add(target.TargetId);
        }

        // Direct target permission is authoritative. In particular, an explicit view grant on a
        // child narrows an inherited edit/full-access grant from its parent.
        if (accessByTarget.TryGetValue(target, out var directAccess))
        {
            return directAccess;
        }

        var ancestorPageIds = new List<Guid>();
        while (parentPageId is { } currentPageId)
        {
            if (!visitedPageIds.Add(currentPageId)
                || !pageParents.TryGetValue(currentPageId, out parentPageId))
            {
                // Do not accept a grant encountered before discovering malformed ancestry. The
                // whole inheritance path must terminate at a real root before it is trusted.
                return null;
            }

            ancestorPageIds.Add(currentPageId);
        }

        foreach (var ancestorPageId in ancestorPageIds)
        {
            if (accessByTarget.TryGetValue(new SentinelAccessTarget(ancestorPageId, IsDatabase: false), out var inheritedAccess))
            {
                // Nearest explicit ancestor wins, including a weaker level than a more distant
                // ancestor. Unknown/corrupt levels are returned and subsequently rank as denied.
                return inheritedAccess;
            }
        }

        return null;
    }

    private const int MaxFailedPasswordAttempts = 5;
    private static readonly TimeSpan PasswordLockoutDuration = TimeSpan.FromMinutes(15);
    private const int Pbkdf2Iterations = 210_000;
    private const int Pbkdf2HashLengthBytes = 32;
    private const string Pbkdf2Prefix = "pbkdf2:";

    private static string HashToken(string token) => Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(token))).ToLowerInvariant();

    // Every new share password is stretched with PBKDF2-SHA256 (unlike TokenHash above, which
    // hashes an already-high-entropy random token and doesn't need stretching). A share
    // password is user-chosen and low-entropy, so the previous bare SHA-256(salt+password) was
    // crackable at GPU speed once a hash leaked.
    private static string HashPassword(string password, string saltHex)
    {
        var salt = Convert.FromHexString(saltHex);
        var hash = Rfc2898DeriveBytes.Pbkdf2(Encoding.UTF8.GetBytes(password), salt, Pbkdf2Iterations, HashAlgorithmName.SHA256, Pbkdf2HashLengthBytes);
        return $"{Pbkdf2Prefix}{Pbkdf2Iterations}:{Convert.ToHexString(hash).ToLowerInvariant()}";
    }

    // Shares created before this fix stored a bare SHA-256(salt+password) hex digest with no
    // prefix. Verify against that legacy format too so existing share links don't suddenly stop
    // working; HashPassword above always writes the PBKDF2 format for every new/changed share.
    private static bool VerifyPassword(string password, string saltHex, string storedHash)
    {
        if (storedHash.StartsWith(Pbkdf2Prefix, StringComparison.Ordinal))
        {
            var parts = storedHash[Pbkdf2Prefix.Length..].Split(':', 2);
            if (parts.Length != 2 || !int.TryParse(parts[0], out var iterations))
            {
                return false;
            }

            var salt = Convert.FromHexString(saltHex);
            var computed = Rfc2898DeriveBytes.Pbkdf2(Encoding.UTF8.GetBytes(password), salt, iterations, HashAlgorithmName.SHA256, Pbkdf2HashLengthBytes);
            return CryptographicOperations.FixedTimeEquals(computed, Convert.FromHexString(parts[1]));
        }

        var legacyHash = Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(saltHex + password))).ToLowerInvariant();
        return CryptographicOperations.FixedTimeEquals(Encoding.UTF8.GetBytes(legacyHash), Encoding.UTF8.GetBytes(storedHash));
    }
}
