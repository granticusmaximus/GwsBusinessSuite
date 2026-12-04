using GwsBusinessSuite.Application.Abstractions;
using Microsoft.EntityFrameworkCore;

namespace GwsBusinessSuite.Application.Wiki;

// E-001 / F-001 / F-281 workspaces (03-12-26). Grant's rules (02-12-26): everyone has a personal
// workspace and can create more; the owner alone adds and removes members; membership shows
// nothing by itself (a member opens only what's shared with them) and a share opens nothing
// without membership.
public sealed record SentinelWorkspaceView(Guid Id, string Name, string? Icon, bool IsPersonal, bool IsOwner, string OwnerUsername, int MemberCount);

public sealed record SentinelWorkspaceMemberView(string Username, string Role, DateTimeOffset AddedAt);

public interface ISentinelWorkspaceManager
{
    // Every workspace the person owns or belongs to, their personal one first (made if missing).
    Task<IReadOnlyList<SentinelWorkspaceView>> ListMineAsync(string username, CancellationToken cancellationToken = default);
    // The one they opened last, else their personal workspace.
    Task<SentinelWorkspaceView> GetCurrentAsync(string username, CancellationToken cancellationToken = default);
    Task MarkOpenedAsync(Guid workspaceId, string username, CancellationToken cancellationToken = default);

    Task<SentinelWorkspaceView> CreateAsync(string name, string? icon, string username, CancellationToken cancellationToken = default);
    Task RenameAsync(Guid workspaceId, string name, string? icon, string username, CancellationToken cancellationToken = default);
    // Only an empty workspace that isn't personal; move its pages out first.
    Task DeleteAsync(Guid workspaceId, string username, CancellationToken cancellationToken = default);

    Task<IReadOnlyList<SentinelWorkspaceMemberView>> ListMembersAsync(Guid workspaceId, string username, CancellationToken cancellationToken = default);
    Task AddMemberAsync(Guid workspaceId, string memberUsername, string performedBy, CancellationToken cancellationToken = default, bool asGuest = false);
    // Member <-> guest (F-291). Turning a member into a guest lowers their Edit/Full shares in
    // this workspace to Comment.
    Task SetMemberRoleAsync(Guid workspaceId, string memberUsername, string role, string performedBy, CancellationToken cancellationToken = default);
    Task RemoveMemberAsync(Guid workspaceId, string memberUsername, string performedBy, CancellationToken cancellationToken = default);

    // The workspace a page or database is in (its root's); null when it doesn't exist.
    Task<Guid?> WorkspaceOfAsync(Guid targetId, bool isDatabase, CancellationToken cancellationToken = default);
    // The pages and databases in a workspace, from the ids given (a tree already filtered by access).
    Task<IReadOnlySet<SentinelAccessTarget>> FilterToWorkspaceAsync(IReadOnlyCollection<SentinelAccessTarget> targets, Guid workspaceId, CancellationToken cancellationToken = default);
    // Moves a top-level page or database (with everything under it) to another workspace. Only
    // its owner, and only into a workspace they belong to.
    Task MoveToWorkspaceAsync(Guid targetId, bool isDatabase, Guid workspaceId, string username, CancellationToken cancellationToken = default);

    // Startup: gives every person their personal workspace (bringing existing share recipients
    // along as members). Returns how many were made.
    Task<int> EnsureAllPersonalWorkspacesAsync(CancellationToken cancellationToken = default);
}

// The workspace a circuit is working in, so a new top-level page or database lands there.
// Scoped: Sentinel sets it when a workspace is opened. Null - the default everywhere else
// (background jobs, imports, email-in) - means the creator's personal workspace.
public sealed class SentinelWorkspaceScope
{
    public Guid? CreateIn { get; set; }
}

public static class SentinelWorkspacePlacement
{
    // When an item leaves its parent for the top level, it stays in the workspace it was in.
    public static async Task<Guid?> RootWorkspaceAsync(IAppDbContext db, Guid? parentPageId, CancellationToken cancellationToken)
    {
        var visited = new HashSet<Guid>();
        Guid? workspace = null;
        while (parentPageId is { } current && visited.Add(current))
        {
            var node = await db.WikiPages.AsNoTracking()
                .Where(item => item.Id == current)
                .Select(item => new { item.ParentWikiPageId, item.WorkspaceId })
                .FirstOrDefaultAsync(cancellationToken);
            if (node is null) break;
            workspace = node.WorkspaceId;
            parentPageId = node.ParentWikiPageId;
        }
        return workspace;
    }
}

// F-626 (03-12-26): a file on Sentinel's Home - one linked from a page in the open workspace.
public sealed record SentinelHomeFile(Guid Id, string FileName, string ContentType, long SizeBytes, DateTimeOffset AddedAt, string AddedBy, Guid PageId, string PageTitle)
{
    public string Url => $"/admin/sentinel/files/{Id}";
}

public interface ISentinelHomeService
{
    // The newest files linked from the given pages (already filtered to what the person can see
    // in the open workspace), each with the page it's on.
    Task<IReadOnlyList<SentinelHomeFile>> RecentFilesAsync(IReadOnlyCollection<Guid> pageIds, int take = 8, CancellationToken cancellationToken = default);
}
