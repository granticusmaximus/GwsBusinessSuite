using GwsBusinessSuite.Application.Abstractions;
using GwsBusinessSuite.Application.Wiki;
using GwsBusinessSuite.Domain.Entities;
using Microsoft.EntityFrameworkCore;

namespace GwsBusinessSuite.Infrastructure.Services;

// E-001 (03-12-26): which workspace a page or database is in, and who may open content there.
// A sub-page or nested database belongs to its root's workspace: the root's WorkspaceId, or the
// root owner's personal workspace when that is null. Moving a subtree under another page
// therefore moves it with no rewrite of its children.
// Loaded once per access check from small projections, like the access resolver's own tree.
internal sealed class SentinelWorkspaceMap
{
    private readonly Dictionary<Guid, (Guid? Parent, Guid? Workspace, string CreatedBy)> _pages;
    private readonly Dictionary<Guid, (Guid? Parent, Guid? Workspace, string CreatedBy)> _databases;
    private readonly Dictionary<Guid, SentinelWorkspace> _workspaces;
    private readonly Dictionary<string, SentinelWorkspace> _personalByOwner;
    private readonly Func<string, string?> _owner;

    private SentinelWorkspaceMap(
        Dictionary<Guid, (Guid?, Guid?, string)> pages,
        Dictionary<Guid, (Guid?, Guid?, string)> databases,
        List<SentinelWorkspace> workspaces,
        Func<string, string?> owner)
    {
        _pages = pages;
        _databases = databases;
        _workspaces = workspaces.ToDictionary(item => item.Id);
        // The oldest personal workspace wins should two ever exist for one person.
        _personalByOwner = workspaces.Where(item => item.IsPersonal)
            .GroupBy(item => item.OwnerUsername, StringComparer.OrdinalIgnoreCase)
            .ToDictionary(group => group.Key, group => group.OrderBy(item => item.CreatedAt.UtcTicks).ThenBy(item => item.Id).First(), StringComparer.OrdinalIgnoreCase);
        _owner = owner;
    }

    public static async Task<SentinelWorkspaceMap> LoadAsync(IAppDbContext db, Func<string, string?> owner, CancellationToken cancellationToken)
    {
        var pages = (await db.WikiPages.AsNoTracking()
                .Select(item => new { item.Id, item.ParentWikiPageId, item.WorkspaceId, item.CreatedBy })
                .ToListAsync(cancellationToken))
            .ToDictionary(item => item.Id, item => (item.ParentWikiPageId, item.WorkspaceId, item.CreatedBy));
        var databases = (await db.WikiDatabases.AsNoTracking()
                .Select(item => new { item.Id, item.ParentWikiPageId, item.WorkspaceId, item.CreatedBy })
                .ToListAsync(cancellationToken))
            .ToDictionary(item => item.Id, item => (item.ParentWikiPageId, item.WorkspaceId, item.CreatedBy));
        var workspaces = await db.SentinelWorkspaces.AsNoTracking().ToListAsync(cancellationToken);
        return new SentinelWorkspaceMap(pages, databases, workspaces, owner);
    }

    public SentinelWorkspace? Personal(string? username) =>
        username is not null && _personalByOwner.TryGetValue(username, out var workspace) ? workspace : null;

    public SentinelWorkspace? Find(Guid id) => _workspaces.GetValueOrDefault(id);

    // The root item's (explicit workspace, owner). Explicit is null for the personal workspace or
    // when the workspace it named is gone. Owner is the root's resolved owner.
    public (Guid? Explicit, string? RootOwner) Root(Guid targetId, bool isDatabase)
    {
        (Guid? Parent, Guid? Workspace, string CreatedBy) node;
        if (isDatabase)
        {
            if (!_databases.TryGetValue(targetId, out node)) return (null, null);
        }
        else if (!_pages.TryGetValue(targetId, out node))
        {
            return (null, null);
        }
        var visited = new HashSet<Guid> { targetId };
        while (node.Parent is { } parent && visited.Add(parent) && _pages.TryGetValue(parent, out var parentNode))
            node = parentNode;
        var explicitId = node.Workspace is { } id && _workspaces.ContainsKey(id) ? id : (Guid?)null;
        return (explicitId, _owner(node.CreatedBy));
    }

    // The workspace an item is in, or null for a root owner with no personal workspace row yet
    // (content made before workspaces existed, not yet given one at startup).
    public SentinelWorkspace? WorkspaceOf(Guid targetId, bool isDatabase)
    {
        var (explicitId, rootOwner) = Root(targetId, isDatabase);
        return explicitId is { } id ? _workspaces[id] : Personal(rootOwner);
    }
}

internal static class SentinelWorkspaceMemberLookup
{
    // The workspaces a person belongs to: those they own and those they were added to.
    public static async Task<HashSet<Guid>> OfAsync(IAppDbContext db, string username, CancellationToken cancellationToken)
    {
        var normalized = username.Trim().ToLowerInvariant();
        var memberOf = await db.SentinelWorkspaceMemberships.AsNoTracking()
            .Where(item => item.Username.ToLower() == normalized)
            .Select(item => item.WorkspaceId)
            .ToListAsync(cancellationToken);
        var owned = await db.SentinelWorkspaces.AsNoTracking()
            .Where(item => item.OwnerUsername.ToLower() == normalized)
            .Select(item => item.Id)
            .ToListAsync(cancellationToken);
        return [.. memberOf, .. owned];
    }
}

internal static class SentinelOwners
{
    // Who owns a page or database, from its CreatedBy: the person who made it. Anything the app or
    // a sync made ("system", an import, a feature) belongs to the Sentinel system owner, Grant's
    // choice on 12-11-26: Sentinel:SystemOwner when set, otherwise the longest-standing Admin.
    public static async Task<Func<string, string?>> ResolverAsync(IAppDbContext db, string? systemOwnerUsername, CancellationToken cancellationToken)
    {
        var users = await db.AppUsers.AsNoTracking()
            .Select(item => new { item.Username, item.Role, item.CreatedAt })
            .ToListAsync(cancellationToken);
        var known = users.Select(item => item.Username).ToHashSet(StringComparer.OrdinalIgnoreCase);
        var canonical = users.GroupBy(item => item.Username, StringComparer.OrdinalIgnoreCase)
            .ToDictionary(group => group.Key, group => group.First().Username, StringComparer.OrdinalIgnoreCase);
        // SQLite can't order DateTimeOffset: sorted here, in memory.
        var systemOwner = systemOwnerUsername is { Length: > 0 } configured && known.Contains(configured)
            ? canonical[configured]
            : users.Where(item => item.Role == AppRoles.Admin).OrderBy(item => item.CreatedAt).ThenBy(item => item.Username).FirstOrDefault()?.Username;
        return createdBy => createdBy is not null && canonical.TryGetValue(createdBy, out var owner) ? owner : systemOwner;
    }
}

internal static class SentinelPersonalWorkspaces
{
    public const string DefaultName = "Personal";

    // A person's personal workspace, made the first time it's needed. Making it brings along
    // everyone their content is already shared with as members (E-001 migration, Grant 02-12-26):
    // a person grant makes that person a member; a department grant, the department's members
    // today (later department members are added by the owner). It happens once, when the
    // workspace is made, so a member the owner removes later stays removed.
    public static async Task<SentinelWorkspace> EnsureAsync(IAppDbContext db, string owner, Func<string, string?> owners, DateTimeOffset now, CancellationToken cancellationToken)
    {
        var map = await SentinelWorkspaceMap.LoadAsync(db, owners, cancellationToken);
        if (map.Personal(owner) is { } existing) return existing;
        var workspace = new SentinelWorkspace
        {
            Name = DefaultName, Icon = "🏠", OwnerUsername = owner, IsPersonal = true, CreatedAt = now, CreatedBy = owner
        };
        db.SentinelWorkspaces.Add(workspace);

        var pageIds = await db.WikiPages.AsNoTracking().Select(item => item.Id).ToListAsync(cancellationToken);
        var databaseIds = await db.WikiDatabases.AsNoTracking().Select(item => item.Id).ToListAsync(cancellationToken);
        bool InThisWorkspace(Guid id, bool isDatabase)
        {
            var (explicitId, rootOwner) = map.Root(id, isDatabase);
            return explicitId is null && string.Equals(rootOwner, owner, StringComparison.OrdinalIgnoreCase);
        }
        var mine = pageIds.Where(id => InThisWorkspace(id, false)).Select(id => (id, false))
            .Concat(databaseIds.Where(id => InThisWorkspace(id, true)).Select(id => (id, true)))
            .ToHashSet();
        var grants = (await db.SentinelResourcePermissions.AsNoTracking()
                .Select(item => new { item.TargetId, item.IsDatabase, item.Username })
                .ToListAsync(cancellationToken))
            .Where(item => mine.Contains((item.TargetId, item.IsDatabase)))
            .Select(item => item.Username)
            .Distinct(StringComparer.OrdinalIgnoreCase)
            .ToList();
        var people = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        foreach (var principal in grants)
        {
            if (SentinelPrincipals.DepartmentId(principal) is { } departmentId)
                people.UnionWith(await DepartmentMembersAsync(db, departmentId, cancellationToken));
            else if (!SentinelPrincipals.IsDepartment(principal))
                people.Add(principal);
        }
        people.Remove(owner);
        foreach (var person in people)
            db.SentinelWorkspaceMemberships.Add(new SentinelWorkspaceMembership
            {
                WorkspaceId = workspace.Id, Username = person, Role = SentinelWorkspaceRoles.Member, CreatedAt = now, CreatedBy = "workspace-migration"
            });
        await db.SaveChangesAsync(cancellationToken);
        return workspace;
    }

    private static async Task<List<string>> DepartmentMembersAsync(IAppDbContext db, Guid departmentId, CancellationToken cancellationToken)
    {
        var primary = await db.MemberProfiles.AsNoTracking().Where(item => item.DepartmentId == departmentId).Select(item => item.AppUserId).ToListAsync(cancellationToken);
        var additional = await db.DepartmentMemberships.AsNoTracking().Where(item => item.DepartmentId == departmentId).Select(item => item.AppUserId).ToListAsync(cancellationToken);
        var ids = primary.Concat(additional).Distinct().ToList();
        return await db.AppUsers.AsNoTracking().Where(item => ids.Contains(item.Id)).Select(item => item.Username).ToListAsync(cancellationToken);
    }
}
