using System.Collections.Concurrent;
using GwsBusinessSuite.Application.Wiki;
using GwsBusinessSuite.Domain.Entities;
using GwsBusinessSuite.Infrastructure.Data;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Logging;

namespace GwsBusinessSuite.Infrastructure.Services;

// The "who looked" log (12-12-26, Grant). A context per call from the factory: pages, layout islands,
// agent tools and background readers all record through this one singleton.
// - Only another person's look is kept: the owner's own, the app's actors and a blank name aren't.
// - The same look again within 10 minutes isn't repeated (a board redraws, a page re-renders).
// - Kept for a year, then dropped.
// - Recording never stops someone seeing what they're allowed to see: a failure is logged instead.
public sealed class SentinelAccessLogService(
    IDbContextFactory<ApplicationDbContext> dbFactory, ILogger<SentinelAccessLogService> logger,
    string? systemOwnerUsername = null, TimeProvider? timeProvider = null,
    GwsBusinessSuite.Application.AdminPortal.SentinelLookNotifier? lookNotifier = null) : ISentinelAccessLog
{
    public static readonly TimeSpan Repeat = TimeSpan.FromMinutes(10);
    public static readonly TimeSpan Kept = TimeSpan.FromDays(365);
    private readonly ConcurrentDictionary<(string Viewer, Guid Target, string Action), DateTimeOffset> _recent = new();
    private DateTimeOffset _lastPrune = DateTimeOffset.MinValue;

    private DateTimeOffset Now => (timeProvider ?? TimeProvider.System).GetUtcNow();

    public async Task RecordAsync(string? viewer, IReadOnlyCollection<SentinelAccessTarget> targets, string action, CancellationToken cancellationToken = default)
    {
        var person = viewer?.Trim();
        if (string.IsNullOrEmpty(person) || targets.Count == 0) return;
        var now = Now;
        var fresh = targets.Distinct()
            .Where(target => !_recent.TryGetValue((person.ToLowerInvariant(), target.TargetId, action), out var at) || now - at >= Repeat)
            .Take(200)
            .ToList();
        if (fresh.Count == 0) return;
        try
        {
            if (!await IsPersonAsync(person, cancellationToken)) return;
            await using var db = await dbFactory.CreateDbContextAsync(cancellationToken);
            var access = new SentinelAccessService(db, systemOwnerUsername);
            var titles = await TitlesAsync(db, fresh, cancellationToken);
            var added = 0;
            var looks = new List<GwsBusinessSuite.Application.AdminPortal.SentinelLook>();
            foreach (var target in fresh)
            {
                _recent[(person.ToLowerInvariant(), target.TargetId, action)] = now;
                if (await access.GetOwnerAsync(target.TargetId, target.IsDatabase, cancellationToken) is not { } owner
                    || string.Equals(owner, person, StringComparison.OrdinalIgnoreCase)) continue;
                var title = titles.GetValueOrDefault(target.TargetId, "Untitled");
                db.SentinelAccessLog.Add(new SentinelAccessLogEntry
                {
                    Owner = owner, Viewer = person, TargetId = target.TargetId, IsDatabase = target.IsDatabase,
                    Title = title.Length > SentinelAccessLogEntry.MaxTitleLength ? title[..SentinelAccessLogEntry.MaxTitleLength] : title,
                    Action = action, CreatedAt = now, CreatedBy = person
                });
                looks.Add(new(owner, person, target.TargetId, target.IsDatabase, title, action, now));
                added++;
            }
            if (added > 0) await db.SaveChangesAsync(cancellationToken);
            // The owner may want an email as it happens (NotificationEmails.Looks).
            foreach (var look in looks) lookNotifier?.Notify(look);
            await PruneAsync(db, now, cancellationToken);
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            logger.LogWarning(ex, "Couldn't record that {Viewer} {Action} {Count} Sentinel item(s)", person, action, fresh.Count);
        }
    }

    public async Task<IReadOnlyList<SentinelAccessLogView>> ForOwnerAsync(string owner, SentinelAccessTarget? target = null, int take = 200, CancellationToken cancellationToken = default)
    {
        var name = owner?.Trim().ToLowerInvariant();
        if (string.IsNullOrEmpty(name)) return [];
        await using var db = await dbFactory.CreateDbContextAsync(cancellationToken);
        var query = db.SentinelAccessLog.AsNoTracking().Where(entry => entry.Owner.ToLower() == name);
        if (target is { } one) query = query.Where(entry => entry.TargetId == one.TargetId && entry.IsDatabase == one.IsDatabase);
        // SQLite can't order by a DateTimeOffset: materialise, then newest first.
        var rows = await query.Select(entry => new SentinelAccessLogView(entry.Id, entry.Viewer, entry.TargetId, entry.IsDatabase, entry.Title, entry.Action, entry.CreatedAt))
            .ToListAsync(cancellationToken);
        return rows.OrderByDescending(row => row.At.UtcTicks).Take(Math.Clamp(take, 1, 5000)).ToList();
    }

    // Only a signed-in person's look is kept: the app's own actors (automation-engine, email-in) aren't people.
    private async Task<bool> IsPersonAsync(string username, CancellationToken cancellationToken)
    {
        await using var db = await dbFactory.CreateDbContextAsync(cancellationToken);
        var normalized = username.ToLowerInvariant();
        return await db.AppUsers.AsNoTracking().AnyAsync(user => user.Username.ToLower() == normalized, cancellationToken);
    }

    private static async Task<Dictionary<Guid, string>> TitlesAsync(ApplicationDbContext db, List<SentinelAccessTarget> targets, CancellationToken cancellationToken)
    {
        var pageIds = targets.Where(target => !target.IsDatabase).Select(target => target.TargetId).ToList();
        var databaseIds = targets.Where(target => target.IsDatabase).Select(target => target.TargetId).ToList();
        var pages = await db.WikiPages.AsNoTracking().Where(page => pageIds.Contains(page.Id)).Select(page => new { page.Id, page.Title }).ToListAsync(cancellationToken);
        var databases = await db.WikiDatabases.AsNoTracking().Where(database => databaseIds.Contains(database.Id)).Select(database => new { database.Id, database.Title }).ToListAsync(cancellationToken);
        return pages.Concat(databases).GroupBy(item => item.Id)
            .ToDictionary(group => group.Key, group => string.IsNullOrWhiteSpace(group.First().Title) ? "Untitled" : group.First().Title);
    }

    // Once a day, rows past a year go. The cutoff is compared in memory (SQLite and DateTimeOffset).
    private async Task PruneAsync(ApplicationDbContext db, DateTimeOffset now, CancellationToken cancellationToken)
    {
        if (now - _lastPrune < TimeSpan.FromDays(1)) return;
        _lastPrune = now;
        foreach (var key in _recent.Where(pair => now - pair.Value >= Repeat).Select(pair => pair.Key).ToList()) _recent.TryRemove(key, out _);
        var cutoff = now - Kept;
        var old = (await db.SentinelAccessLog.Select(entry => new { entry.Id, entry.CreatedAt }).ToListAsync(cancellationToken))
            .Where(entry => entry.CreatedAt < cutoff).Select(entry => entry.Id).ToList();
        if (old.Count == 0) return;
        await db.SentinelAccessLog.Where(entry => old.Contains(entry.Id)).ExecuteDeleteAsync(cancellationToken);
    }
}
