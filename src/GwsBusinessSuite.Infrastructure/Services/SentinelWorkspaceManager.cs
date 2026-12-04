using GwsBusinessSuite.Application.Abstractions;
using GwsBusinessSuite.Application.Wiki;
using GwsBusinessSuite.Domain.Common;
using GwsBusinessSuite.Domain.Entities;
using Microsoft.EntityFrameworkCore;

namespace GwsBusinessSuite.Infrastructure.Services;

// E-001 / F-001 / F-281 (03-12-26): see ISentinelWorkspaceManager for Grant's rules. What a
// member can open is decided in SentinelAccessService; this service manages the workspaces.
public sealed class SentinelWorkspaceManager(IAppDbContext db, string? systemOwnerUsername = null, TimeProvider? timeProvider = null) : ISentinelWorkspaceManager
{
    public const int MaxWorkspacesPerPerson = 50;
    public const int MaxMembers = 200;

    private DateTimeOffset Now => (timeProvider ?? TimeProvider.System).GetUtcNow();

    public async Task<IReadOnlyList<SentinelWorkspaceView>> ListMineAsync(string username, CancellationToken cancellationToken = default)
    {
        var me = await RequirePersonAsync(username, cancellationToken);
        await EnsurePersonalAsync(me, cancellationToken);
        var ids = await SentinelWorkspaceMemberLookup.OfAsync(db, me, cancellationToken);
        var workspaces = await db.SentinelWorkspaces.AsNoTracking().Where(item => ids.Contains(item.Id)).ToListAsync(cancellationToken);
        var counts = (await db.SentinelWorkspaceMemberships.AsNoTracking()
                .Where(item => ids.Contains(item.WorkspaceId) && item.Role != SentinelWorkspaceRoles.Owner)
                .Select(item => item.WorkspaceId)
                .ToListAsync(cancellationToken))
            .GroupBy(id => id).ToDictionary(group => group.Key, group => group.Count());
        return workspaces
            .Select(item => View(item, me, counts.GetValueOrDefault(item.Id)))
            .OrderByDescending(item => item.IsPersonal && item.IsOwner)
            .ThenByDescending(item => item.IsOwner)
            .ThenBy(item => item.Name, StringComparer.OrdinalIgnoreCase)
            .ToList();
    }

    public async Task<SentinelWorkspaceView> GetCurrentAsync(string username, CancellationToken cancellationToken = default)
    {
        var mine = await ListMineAsync(username, cancellationToken);
        var normalized = username.Trim().ToLowerInvariant();
        // SQLite can't order by a DateTimeOffset, so the latest is picked here.
        var opened = (await db.SentinelWorkspaceMemberships.AsNoTracking()
                .Where(item => item.Username.ToLower() == normalized && item.LastOpenedAt != null)
                .Select(item => new { item.WorkspaceId, item.LastOpenedAt })
                .ToListAsync(cancellationToken))
            .Where(item => mine.Any(workspace => workspace.Id == item.WorkspaceId))
            .OrderByDescending(item => item.LastOpenedAt!.Value.UtcTicks)
            .FirstOrDefault();
        return opened is not null ? mine.First(item => item.Id == opened.WorkspaceId) : mine[0];
    }

    public async Task MarkOpenedAsync(Guid workspaceId, string username, CancellationToken cancellationToken = default)
    {
        var me = await RequirePersonAsync(username, cancellationToken);
        await RequireMemberAsync(workspaceId, me, cancellationToken);
        var row = await MembershipAsync(workspaceId, me, cancellationToken);
        if (row is null)
        {
            // The owner has no membership row of their own; one records where they were.
            row = new SentinelWorkspaceMembership { WorkspaceId = workspaceId, Username = me, Role = SentinelWorkspaceRoles.Owner, CreatedAt = Now, CreatedBy = me };
            db.SentinelWorkspaceMemberships.Add(row);
        }
        row.LastOpenedAt = Now;
        await db.SaveChangesAsync(cancellationToken);
    }

    public async Task<SentinelWorkspaceView> CreateAsync(string name, string? icon, string username, CancellationToken cancellationToken = default)
    {
        var me = await RequirePersonAsync(username, cancellationToken);
        var (cleanName, cleanIcon) = Clean(name, icon);
        var normalized = me.ToLowerInvariant();
        if (await db.SentinelWorkspaces.CountAsync(item => item.OwnerUsername.ToLower() == normalized, cancellationToken) >= MaxWorkspacesPerPerson)
            throw new InvalidOperationException($"You can own up to {MaxWorkspacesPerPerson} workspaces.");
        var workspace = new SentinelWorkspace { Name = cleanName, Icon = cleanIcon, OwnerUsername = me, CreatedAt = Now, CreatedBy = me };
        db.SentinelWorkspaces.Add(workspace);
        await db.SaveChangesAsync(cancellationToken);
        return View(workspace, me, 0);
    }

    public async Task RenameAsync(Guid workspaceId, string name, string? icon, string username, CancellationToken cancellationToken = default)
    {
        var workspace = await RequireOwnerAsync(workspaceId, username, cancellationToken);
        (workspace.Name, workspace.Icon) = Clean(name, icon);
        workspace.UpdatedAt = Now;
        workspace.UpdatedBy = username;
        await db.SaveChangesAsync(cancellationToken);
    }

    public async Task DeleteAsync(Guid workspaceId, string username, CancellationToken cancellationToken = default)
    {
        var workspace = await RequireOwnerAsync(workspaceId, username, cancellationToken);
        if (workspace.IsPersonal) throw new InvalidOperationException("Your personal workspace can't be deleted.");
        if (await db.WikiPages.AnyAsync(item => item.WorkspaceId == workspaceId && item.ParentWikiPageId == null, cancellationToken)
            || await db.WikiDatabases.AnyAsync(item => item.WorkspaceId == workspaceId && item.ParentWikiPageId == null, cancellationToken))
            throw new InvalidOperationException("Move this workspace's pages and databases out (or delete them for good) before deleting it.");
        db.SentinelWorkspaceMemberships.RemoveRange(await db.SentinelWorkspaceMemberships.Where(item => item.WorkspaceId == workspaceId).ToListAsync(cancellationToken));
        db.SentinelWorkspaces.Remove(workspace);
        await db.SaveChangesAsync(cancellationToken);
    }

    public async Task<IReadOnlyList<SentinelWorkspaceMemberView>> ListMembersAsync(Guid workspaceId, string username, CancellationToken cancellationToken = default)
    {
        var me = await RequirePersonAsync(username, cancellationToken);
        var workspace = await RequireMemberAsync(workspaceId, me, cancellationToken);
        var members = await db.SentinelWorkspaceMemberships.AsNoTracking()
            .Where(item => item.WorkspaceId == workspaceId && item.Role != SentinelWorkspaceRoles.Owner)
            .Select(item => new { item.Username, item.Role, item.CreatedAt })
            .ToListAsync(cancellationToken);
        return new[] { new SentinelWorkspaceMemberView(workspace.OwnerUsername, SentinelWorkspaceRoles.Owner, workspace.CreatedAt) }
            .Concat(members.OrderBy(item => item.Role == SentinelWorkspaceRoles.Guest).ThenBy(item => item.Username, StringComparer.OrdinalIgnoreCase)
                .Select(item => new SentinelWorkspaceMemberView(item.Username, item.Role, item.CreatedAt)))
            .ToList();
    }

    public async Task AddMemberAsync(Guid workspaceId, string memberUsername, string performedBy, CancellationToken cancellationToken = default, bool asGuest = false)
    {
        var role = asGuest ? SentinelWorkspaceRoles.Guest : SentinelWorkspaceRoles.Member;
        var workspace = await RequireOwnerAsync(workspaceId, performedBy, cancellationToken);
        var member = await CanonicalPersonAsync(memberUsername, cancellationToken)
            ?? throw new ArgumentException($"There's no one called \"{memberUsername.Trim()}\".", nameof(memberUsername));
        if (string.Equals(member, workspace.OwnerUsername, StringComparison.OrdinalIgnoreCase)) return;
        var row = await MembershipAsync(workspaceId, member, cancellationToken);
        if (row is not null)
        {
            if (row.Role == role) return;
            await SetMemberRoleAsync(workspaceId, member, role, performedBy, cancellationToken);
            return;
        }
        if (await db.SentinelWorkspaceMemberships.CountAsync(item => item.WorkspaceId == workspaceId && item.Role != SentinelWorkspaceRoles.Owner, cancellationToken) >= MaxMembers)
            throw new InvalidOperationException($"A workspace can have up to {MaxMembers} members.");
        db.SentinelWorkspaceMemberships.Add(new SentinelWorkspaceMembership
        {
            WorkspaceId = workspaceId, Username = member, Role = role, CreatedAt = Now, CreatedBy = performedBy
        });
        await db.SaveChangesAsync(cancellationToken);
    }

    public async Task SetMemberRoleAsync(Guid workspaceId, string memberUsername, string role, string performedBy, CancellationToken cancellationToken = default)
    {
        if (role is not (SentinelWorkspaceRoles.Member or SentinelWorkspaceRoles.Guest)) throw new ArgumentException("A member or a guest.");
        var workspace = await RequireOwnerAsync(workspaceId, performedBy, cancellationToken);
        var row = await MembershipAsync(workspaceId, memberUsername, cancellationToken) ?? throw new InvalidOperationException("They aren't in this workspace.");
        if (string.Equals(row.Username, workspace.OwnerUsername, StringComparison.OrdinalIgnoreCase)) throw new InvalidOperationException("The owner stays the owner.");
        row.Role = role;
        row.UpdatedAt = Now;
        row.UpdatedBy = performedBy;
        if (role == SentinelWorkspaceRoles.Guest)
        {
            // A guest holds no more than Comment on this workspace's content.
            var owners = await SentinelOwners.ResolverAsync(db, systemOwnerUsername, cancellationToken);
            var map = await SentinelWorkspaceMap.LoadAsync(db, owners, cancellationToken);
            var normalized = row.Username.ToLowerInvariant();
            var grants = await db.SentinelResourcePermissions.Where(item => item.Username.ToLower() == normalized
                && (item.AccessLevel == SentinelAccessLevels.Edit || item.AccessLevel == SentinelAccessLevels.FullAccess)).ToListAsync(cancellationToken);
            foreach (var grant in grants.Where(grant => map.WorkspaceOf(grant.TargetId, grant.IsDatabase)?.Id == workspaceId))
            {
                grant.AccessLevel = SentinelAccessLevels.Comment;
                grant.UpdatedAt = Now;
                grant.UpdatedBy = performedBy;
            }
        }
        await db.SaveChangesAsync(cancellationToken);
    }

    public async Task RemoveMemberAsync(Guid workspaceId, string memberUsername, string performedBy, CancellationToken cancellationToken = default)
    {
        var workspace = await RequireOwnerAsync(workspaceId, performedBy, cancellationToken);
        if (string.Equals(memberUsername.Trim(), workspace.OwnerUsername, StringComparison.OrdinalIgnoreCase))
            throw new InvalidOperationException("The owner can't be removed from their own workspace.");
        var row = await MembershipAsync(workspaceId, memberUsername, cancellationToken);
        if (row is null) return;
        db.SentinelWorkspaceMemberships.Remove(row);
        await db.SaveChangesAsync(cancellationToken);
    }

    public async Task<Guid?> WorkspaceOfAsync(Guid targetId, bool isDatabase, CancellationToken cancellationToken = default)
    {
        var owners = await SentinelOwners.ResolverAsync(db, systemOwnerUsername, cancellationToken);
        var map = await SentinelWorkspaceMap.LoadAsync(db, owners, cancellationToken);
        var (explicitId, rootOwner) = map.Root(targetId, isDatabase);
        if (explicitId is { } id) return id;
        if (rootOwner is null) return null;
        return (map.Personal(rootOwner) ?? await SentinelPersonalWorkspaces.EnsureAsync(db, rootOwner, owners, Now, cancellationToken)).Id;
    }

    public async Task<IReadOnlySet<SentinelAccessTarget>> FilterToWorkspaceAsync(IReadOnlyCollection<SentinelAccessTarget> targets, Guid workspaceId, CancellationToken cancellationToken = default)
    {
        var owners = await SentinelOwners.ResolverAsync(db, systemOwnerUsername, cancellationToken);
        var map = await SentinelWorkspaceMap.LoadAsync(db, owners, cancellationToken);
        var workspace = map.Find(workspaceId);
        if (workspace is null) return new HashSet<SentinelAccessTarget>();
        return targets.Where(target =>
            {
                var (explicitId, rootOwner) = map.Root(target.TargetId, target.IsDatabase);
                return explicitId is { } id
                    ? id == workspaceId
                    : workspace.IsPersonal && string.Equals(rootOwner, workspace.OwnerUsername, StringComparison.OrdinalIgnoreCase);
            })
            .ToHashSet();
    }

    public async Task MoveToWorkspaceAsync(Guid targetId, bool isDatabase, Guid workspaceId, string username, CancellationToken cancellationToken = default)
    {
        var me = await RequirePersonAsync(username, cancellationToken);
        var destination = await RequireMemberAsync(workspaceId, me, cancellationToken);
        var owners = await SentinelOwners.ResolverAsync(db, systemOwnerUsername, cancellationToken);
        AuditableEntity item = isDatabase
            ? await db.WikiDatabases.FirstOrDefaultAsync(entry => entry.Id == targetId, cancellationToken) ?? throw new InvalidOperationException("That database isn't there.")
            : await db.WikiPages.FirstOrDefaultAsync(entry => entry.Id == targetId, cancellationToken) ?? throw new InvalidOperationException("That page isn't there.");
        if (!string.Equals(owners(item.CreatedBy), me, StringComparison.OrdinalIgnoreCase))
            throw new InvalidOperationException("Only its owner can move this to another workspace.");
        // A page that's personal to its owner goes to that person's personal workspace as null,
        // so it keeps following them; any other workspace is named.
        Guid? stored = destination.IsPersonal && string.Equals(destination.OwnerUsername, me, StringComparison.OrdinalIgnoreCase) ? null : destination.Id;
        switch (item)
        {
            case WikiDatabase database:
                database.ParentWikiPageId = null;
                database.WorkspaceId = stored;
                database.UpdatedAt = Now;
                database.UpdatedBy = me;
                break;
            case WikiPage page:
                page.ParentWikiPageId = null;
                page.WorkspaceId = stored;
                page.UpdatedAt = Now;
                page.UpdatedBy = me;
                break;
        }
        await db.SaveChangesAsync(cancellationToken);
    }

    public async Task<int> EnsureAllPersonalWorkspacesAsync(CancellationToken cancellationToken = default)
    {
        var owners = await SentinelOwners.ResolverAsync(db, systemOwnerUsername, cancellationToken);
        var people = await db.AppUsers.AsNoTracking().Select(item => item.Username).ToListAsync(cancellationToken);
        var have = (await db.SentinelWorkspaces.AsNoTracking().Where(item => item.IsPersonal).Select(item => item.OwnerUsername).ToListAsync(cancellationToken))
            .ToHashSet(StringComparer.OrdinalIgnoreCase);
        var made = 0;
        foreach (var person in people.Distinct(StringComparer.OrdinalIgnoreCase).Where(person => !have.Contains(person)))
        {
            await SentinelPersonalWorkspaces.EnsureAsync(db, person, owners, Now, cancellationToken);
            made++;
        }
        return made;
    }

    private async Task<SentinelWorkspace> EnsurePersonalAsync(string person, CancellationToken cancellationToken) =>
        await SentinelPersonalWorkspaces.EnsureAsync(db, person, await SentinelOwners.ResolverAsync(db, systemOwnerUsername, cancellationToken), Now, cancellationToken);

    private static SentinelWorkspaceView View(SentinelWorkspace item, string me, int memberRows) =>
        new(item.Id, item.Name, item.Icon, item.IsPersonal, string.Equals(item.OwnerUsername, me, StringComparison.OrdinalIgnoreCase), item.OwnerUsername, memberRows);

    private static (string Name, string? Icon) Clean(string name, string? icon)
    {
        var cleanName = (name ?? string.Empty).Trim();
        if (cleanName.Length == 0) throw new ArgumentException("Give the workspace a name.", nameof(name));
        if (cleanName.Length > SentinelWorkspace.MaxNameLength) throw new ArgumentException($"Keep the name to {SentinelWorkspace.MaxNameLength} characters.", nameof(name));
        var cleanIcon = string.IsNullOrWhiteSpace(icon) ? null : icon.Trim();
        if (cleanIcon is { Length: > 16 }) throw new ArgumentException("Use one emoji for the icon.", nameof(icon));
        return (cleanName, cleanIcon);
    }

    private async Task<string?> CanonicalPersonAsync(string username, CancellationToken cancellationToken)
    {
        if (string.IsNullOrWhiteSpace(username)) return null;
        var normalized = username.Trim().ToLowerInvariant();
        return await db.AppUsers.AsNoTracking().Where(item => item.Username.ToLower() == normalized)
            .OrderBy(item => item.Id).Select(item => item.Username).FirstOrDefaultAsync(cancellationToken);
    }

    private async Task<string> RequirePersonAsync(string username, CancellationToken cancellationToken) =>
        await CanonicalPersonAsync(username, cancellationToken) ?? throw new InvalidOperationException("Sign in to use workspaces.");

    private Task<SentinelWorkspaceMembership?> MembershipAsync(Guid workspaceId, string username, CancellationToken cancellationToken)
    {
        var normalized = username.Trim().ToLowerInvariant();
        return db.SentinelWorkspaceMemberships.FirstOrDefaultAsync(item => item.WorkspaceId == workspaceId && item.Username.ToLower() == normalized, cancellationToken);
    }

    private async Task<SentinelWorkspace> RequireMemberAsync(Guid workspaceId, string me, CancellationToken cancellationToken)
    {
        var ids = await SentinelWorkspaceMemberLookup.OfAsync(db, me, cancellationToken);
        if (!ids.Contains(workspaceId)) throw new InvalidOperationException("You aren't a member of that workspace.");
        return await db.SentinelWorkspaces.FirstAsync(item => item.Id == workspaceId, cancellationToken);
    }

    private async Task<SentinelWorkspace> RequireOwnerAsync(Guid workspaceId, string username, CancellationToken cancellationToken)
    {
        var me = await RequirePersonAsync(username, cancellationToken);
        var workspace = await db.SentinelWorkspaces.FirstOrDefaultAsync(item => item.Id == workspaceId, cancellationToken)
            ?? throw new InvalidOperationException("That workspace isn't there.");
        if (!string.Equals(workspace.OwnerUsername, me, StringComparison.OrdinalIgnoreCase))
            throw new InvalidOperationException("Only the workspace's owner can do that.");
        return workspace;
    }
}
