using GwsBusinessSuite.Application.Boards;
using GwsBusinessSuite.Application.Wiki;
using GwsBusinessSuite.Domain.Entities;
using Microsoft.EntityFrameworkCore;

namespace GwsBusinessSuite.Infrastructure.Services;

// Who can see and change a board. A board is a Sentinel database, so it follows Sentinel's
// private-per-person rule (12-11-26): its owner (CreatedBy, or the creator's FullAccess grant) and
// whoever it is shared with through a Sentinel View or Edit grant. Nobody else, Admins
// included. Before 03-12-26 an Admin saw and changed every board, and a username that didn't
// match a non-admin account exactly (wrong case, say) got full access too.
// The Admin role still gates what reaches past a board: creating, deleting or publishing boards,
// its email address, and links to contacts, tickets and invoices. On an existing board those also
// need the right level on that board.
// The app's own actors (automation-engine, email-in, ...) aren't people and check their own
// rights, so their writes pass. They never read through these checks, and a blank name gets
// nothing. Every change goes through here, whichever page, panel, agent tool or API asked.
public sealed partial class KanbanBoardService
{
    public async Task<KanbanBoardAccess> GetAccessAsync(Guid databaseId, string username, CancellationToken cancellationToken = default)
    {
        if (access is null) return new KanbanBoardAccess(true, true, true);
        if (await RoleOfAsync(username, cancellationToken) is not { } role) return new KanbanBoardAccess(false, false, false);
        var isAdmin = role == AppRoles.Admin;
        if (await OwnsAsync(databaseId, username, cancellationToken)) return new KanbanBoardAccess(true, true, isAdmin);
        var canEdit = await access.CanAccessAsync(databaseId, true, username, SentinelAccessLevels.Edit, cancellationToken);
        var canView = canEdit || await access.CanAccessAsync(databaseId, true, username, SentinelAccessLevels.View, cancellationToken);
        return new KanbanBoardAccess(canView, canEdit, isAdmin && canView);
    }

    public async Task<IReadOnlyList<KanbanBoardSummary>> ListBoardsForAsync(string username, CancellationToken cancellationToken = default)
    {
        var boards = await ListBoardsAsync(cancellationToken);
        if (access is null) return boards;
        if (boards.Count == 0 || await RoleOfAsync(username, cancellationToken) is null) return [];
        var ids = boards.Select(board => board.DatabaseId).ToList();
        var visible = (await access.GetAccessibleTargetsAsync(
                ids.Select(id => new SentinelAccessTarget(id, IsDatabase: true)).ToList(), username, SentinelAccessLevels.View, cancellationToken))
            .Select(target => target.TargetId)
            .ToHashSet();
        var normalized = username.Trim().ToLower();
        visible.UnionWith(await db.WikiDatabases.AsNoTracking()
            .Where(database => ids.Contains(database.Id) && database.CreatedBy.ToLower() == normalized)
            .Select(database => database.Id)
            .ToListAsync(cancellationToken));
        return boards.Where(board => visible.Contains(board.DatabaseId)).ToList();
    }

    private Task RequireEditAsync(Guid databaseId, string performedBy, CancellationToken cancellationToken) =>
        RequireLevelAsync(databaseId, performedBy, SentinelAccessLevels.Edit, cancellationToken);

    private async Task RequireLevelAsync(Guid databaseId, string performedBy, string level, CancellationToken cancellationToken)
    {
        if (access is null) return;
        if (string.IsNullOrWhiteSpace(performedBy)) throw new InvalidOperationException("Sign in to change this board.");
        if (await RoleOfAsync(performedBy, cancellationToken) is null) return;
        if (await OwnsAsync(databaseId, performedBy, cancellationToken)
            || await access.CanAccessAsync(databaseId, true, performedBy, level, cancellationToken)) return;
        var canView = await access.CanAccessAsync(databaseId, true, performedBy, SentinelAccessLevels.View, cancellationToken);
        throw new InvalidOperationException(canView
            ? "This board is shared with you to look at only - ask its owner for Edit access."
            : "This board isn't shared with you.");
    }

    // The Admin role, and on an existing board the given level on that board too.
    private async Task RequireAdminAsync(string performedBy, CancellationToken cancellationToken, Guid? databaseId = null, string level = SentinelAccessLevels.Edit)
    {
        if (access is null) return;
        if (string.IsNullOrWhiteSpace(performedBy)) throw new InvalidOperationException("Sign in to change this board.");
        var role = await RoleOfAsync(performedBy, cancellationToken);
        if (role is not null && role != AppRoles.Admin) throw new InvalidOperationException("Only an admin can do that.");
        if (databaseId is { } id) await RequireLevelAsync(id, performedBy, level, cancellationToken);
    }

    private Task<bool> OwnsAsync(Guid databaseId, string username, CancellationToken cancellationToken)
    {
        var normalized = username.Trim().ToLower();
        return db.WikiDatabases.AsNoTracking().AnyAsync(database => database.Id == databaseId && database.CreatedBy.ToLower() == normalized, cancellationToken);
    }

    // The person's role, matched without regard to case; null when the name isn't a person.
    private async Task<string?> RoleOfAsync(string username, CancellationToken cancellationToken)
    {
        if (string.IsNullOrWhiteSpace(username)) return null;
        var normalized = username.Trim().ToLower();
        return await db.AppUsers.AsNoTracking()
            .Where(user => user.Username.ToLower() == normalized)
            .OrderBy(user => user.Id)
            .Select(user => user.Role)
            .FirstOrDefaultAsync(cancellationToken);
    }
}
