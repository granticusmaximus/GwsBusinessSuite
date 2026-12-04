using GwsBusinessSuite.Application.Wiki;
using GwsBusinessSuite.Domain.Entities;
using GwsBusinessSuite.Infrastructure.Data;
using Microsoft.EntityFrameworkCore;

namespace GwsBusinessSuite.Infrastructure.Services;

// F-295 request access (03-12-26). A DbContext per call from the factory: the notification bell,
// a layout island, reads requests on the page's circuit.
public sealed class SentinelAccessRequestService(
    IDbContextFactory<ApplicationDbContext> dbFactory, SentinelAccessRequestNotifier? notifier = null, string? systemOwnerUsername = null, TimeProvider? timeProvider = null)
    : ISentinelAccessRequestService
{
    private DateTimeOffset Now => (timeProvider ?? TimeProvider.System).GetUtcNow();

    public async Task<bool> RequestAsync(Guid targetId, bool isDatabase, string requester, string? message, CancellationToken cancellationToken = default)
    {
        await using var db = await dbFactory.CreateDbContextAsync(cancellationToken);
        var access = new SentinelAccessService(db, systemOwnerUsername);
        var normalized = requester.Trim().ToLowerInvariant();
        var person = await db.AppUsers.AsNoTracking().Where(user => user.Username.ToLower() == normalized).Select(user => user.Username).FirstOrDefaultAsync(cancellationToken)
            ?? throw new InvalidOperationException("Sign in to ask for access.");
        var exists = isDatabase
            ? await db.WikiDatabases.AnyAsync(item => item.Id == targetId && item.TrashedAt == null, cancellationToken)
            : await db.WikiPages.AnyAsync(item => item.Id == targetId && item.TrashedAt == null, cancellationToken);
        if (!exists || await access.CanAccessAsync(targetId, isDatabase, person, SentinelAccessLevels.View, cancellationToken)) return false;
        var pending = await db.SentinelAccessRequests.AnyAsync(item => item.TargetId == targetId && item.IsDatabase == isDatabase
            && item.Requester.ToLower() == normalized && item.Status == SentinelAccessRequestStatuses.Pending, cancellationToken);
        if (pending) return false;
        var text = string.IsNullOrWhiteSpace(message) ? null : message.Trim();
        if (text is { Length: > SentinelAccessRequest.MaxMessageLength }) text = text[..SentinelAccessRequest.MaxMessageLength];
        db.SentinelAccessRequests.Add(new SentinelAccessRequest { TargetId = targetId, IsDatabase = isDatabase, Requester = person, Message = text, CreatedAt = Now, CreatedBy = person });
        await db.SaveChangesAsync(cancellationToken);

        if (notifier is not null)
        {
            var managers = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            if (await access.GetOwnerAsync(targetId, isDatabase, cancellationToken) is { } owner) managers.Add(owner);
            managers.UnionWith(await db.SentinelResourcePermissions.AsNoTracking()
                .Where(item => item.TargetId == targetId && item.IsDatabase == isDatabase && item.AccessLevel == SentinelAccessLevels.FullAccess)
                .Select(item => item.Username).ToListAsync(cancellationToken));
            foreach (var manager in managers.Where(name => !SentinelPrincipals.IsDepartment(name))) notifier.Notify(manager);
        }
        return true;
    }

    public async Task<IReadOnlyList<SentinelAccessRequestView>> ListForManagerAsync(string username, CancellationToken cancellationToken = default)
    {
        await using var db = await dbFactory.CreateDbContextAsync(cancellationToken);
        var pending = await db.SentinelAccessRequests.AsNoTracking().Where(item => item.Status == SentinelAccessRequestStatuses.Pending).ToListAsync(cancellationToken);
        return await ViewsAsync(db, pending, username, cancellationToken);
    }

    public async Task<IReadOnlyList<SentinelAccessRequestView>> ListForTargetAsync(Guid targetId, bool isDatabase, string username, CancellationToken cancellationToken = default)
    {
        await using var db = await dbFactory.CreateDbContextAsync(cancellationToken);
        var pending = await db.SentinelAccessRequests.AsNoTracking()
            .Where(item => item.TargetId == targetId && item.IsDatabase == isDatabase && item.Status == SentinelAccessRequestStatuses.Pending)
            .ToListAsync(cancellationToken);
        return await ViewsAsync(db, pending, username, cancellationToken);
    }

    public async Task ApproveAsync(Guid requestId, string accessLevel, string performedBy, CancellationToken cancellationToken = default)
    {
        if (accessLevel is not (SentinelAccessLevels.View or SentinelAccessLevels.Comment or SentinelAccessLevels.Edit))
            throw new ArgumentException("Choose View, Comment or Edit.");
        await using var db = await dbFactory.CreateDbContextAsync(cancellationToken);
        var request = await RequireManagedAsync(db, requestId, performedBy, cancellationToken);
        await new SentinelAccessService(db, systemOwnerUsername).SetPermissionAsync(request.TargetId, request.IsDatabase, request.Requester, accessLevel, performedBy, cancellationToken);
        request.Status = SentinelAccessRequestStatuses.Approved;
        request.ResolvedBy = performedBy;
        request.ResolvedAt = Now;
        await db.SaveChangesAsync(cancellationToken);
    }

    public async Task DeclineAsync(Guid requestId, string performedBy, CancellationToken cancellationToken = default)
    {
        await using var db = await dbFactory.CreateDbContextAsync(cancellationToken);
        var request = await RequireManagedAsync(db, requestId, performedBy, cancellationToken);
        request.Status = SentinelAccessRequestStatuses.Declined;
        request.ResolvedBy = performedBy;
        request.ResolvedAt = Now;
        await db.SaveChangesAsync(cancellationToken);
    }

    private async Task<SentinelAccessRequest> RequireManagedAsync(ApplicationDbContext db, Guid requestId, string performedBy, CancellationToken cancellationToken)
    {
        var request = await db.SentinelAccessRequests.FirstOrDefaultAsync(item => item.Id == requestId, cancellationToken)
            ?? throw new InvalidOperationException("That request isn't there any more.");
        if (request.Status != SentinelAccessRequestStatuses.Pending) throw new InvalidOperationException("That request was already answered.");
        if (!await new SentinelAccessService(db, systemOwnerUsername).CanAccessAsync(request.TargetId, request.IsDatabase, performedBy, SentinelAccessLevels.FullAccess, cancellationToken))
            throw new InvalidOperationException("Only someone who manages this page's sharing can answer.");
        return request;
    }

    private async Task<IReadOnlyList<SentinelAccessRequestView>> ViewsAsync(ApplicationDbContext db, List<SentinelAccessRequest> pending, string username, CancellationToken cancellationToken)
    {
        if (pending.Count == 0) return [];
        var managed = await new SentinelAccessService(db, systemOwnerUsername).GetAccessibleTargetsAsync(
            pending.Select(item => new SentinelAccessTarget(item.TargetId, item.IsDatabase)).Distinct().ToList(), username, SentinelAccessLevels.FullAccess, cancellationToken);
        var mine = pending.Where(item => managed.Contains(new SentinelAccessTarget(item.TargetId, item.IsDatabase))).ToList();
        var pageIds = mine.Where(item => !item.IsDatabase).Select(item => item.TargetId).ToList();
        var databaseIds = mine.Where(item => item.IsDatabase).Select(item => item.TargetId).ToList();
        var titles = (await db.WikiPages.AsNoTracking().Where(item => pageIds.Contains(item.Id)).Select(item => new { item.Id, item.Title }).ToListAsync(cancellationToken))
            .Concat(await db.WikiDatabases.AsNoTracking().Where(item => databaseIds.Contains(item.Id)).Select(item => new { item.Id, item.Title }).ToListAsync(cancellationToken))
            .ToDictionary(item => item.Id, item => string.IsNullOrWhiteSpace(item.Title) ? "Untitled" : item.Title);
        // SQLite can't order by a DateTimeOffset, so the newest are first here.
        return mine.OrderByDescending(item => item.CreatedAt.UtcTicks)
            .Select(item => new SentinelAccessRequestView(item.Id, item.TargetId, item.IsDatabase, titles.GetValueOrDefault(item.TargetId, "Untitled"), item.Requester, item.Message, item.CreatedAt))
            .ToList();
    }
}
