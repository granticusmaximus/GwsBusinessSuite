using GwsBusinessSuite.Application.Intelligence;
using GwsBusinessSuite.Infrastructure.Data;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;

namespace GwsBusinessSuite.Infrastructure.Services.Intelligence;

// People search retention (11-12-26, people search unit 1): what a people search read is removed
// from its owner's graph after PeopleSafeguards.RetentionDays, unless someone kept it: a watch on
// one of its people, a same-person decision, or an alert that points at it. The search log and the
// proof log keep their entries (the purpose and the hashes), and the proof log records each removal.
public sealed class PeopleRetentionService(
    IDbContextFactory<ApplicationDbContext> factory,
    TimeProvider time,
    ILogger<PeopleRetentionService> logger,
    IIntelLedger? ledger = null) : BackgroundService
{
    private static readonly TimeSpan Interval = TimeSpan.FromHours(24);

    public async Task<int> RunAsync(CancellationToken cancellationToken = default)
    {
        var now = time.GetUtcNow();
        var publicCutOff = now.AddDays(-PeopleSafeguards.RetentionDays);
        var privateCutOff = now.AddDays(-PeopleSafeguards.PrivateContactRetentionDays);
        var publicSources = PeopleSafeguards.SearchSources.Except(PeopleSafeguards.PrivateContactSources, StringComparer.Ordinal).ToList();
        var privateSources = PeopleSafeguards.PrivateContactSources.ToList();
        var allSources = PeopleSafeguards.SearchSources.ToList();
        await using var db = await factory.CreateDbContextAsync(cancellationToken);
        var owners = await db.IntelReads.AsNoTracking().Where(r => allSources.Contains(r.Source))
            .Select(r => r.CreatedBy).Distinct().ToListAsync(cancellationToken);
        var removed = 0;
        foreach (var owner in owners.OfType<string>().Order(StringComparer.Ordinal))
        {
            removed += await PruneOwnerAsync(db, owner, publicSources, publicCutOff, PeopleSafeguards.RetentionDays, cancellationToken);
            removed += await PruneOwnerAsync(db, owner, privateSources, privateCutOff, PeopleSafeguards.PrivateContactRetentionDays, cancellationToken);
        }
        await PruneScreeningsAsync(db, publicCutOff, cancellationToken);
        return removed;
    }

    // Screened lists (unit C) go after the same time as the reads, with every row and decision.
    internal static async Task<int> PruneScreeningsAsync(ApplicationDbContext db, DateTimeOffset cutOff, CancellationToken ct)
    {
        var old = (await db.IntelScreeningBatches.AsNoTracking().Select(b => new { b.Id, b.CreatedAt }).ToListAsync(ct))
            .Where(b => b.CreatedAt < cutOff).Select(b => b.Id).ToList();
        if (old.Count == 0) return 0;
        await db.IntelScreeningRows.Where(r => old.Contains(r.BatchId)).ExecuteDeleteAsync(ct);
        await db.IntelScreeningBatches.Where(b => old.Contains(b.Id)).ExecuteDeleteAsync(ct);
        return old.Count;
    }

    private async Task<int> PruneOwnerAsync(ApplicationDbContext db, string owner, List<string> sources, DateTimeOffset cutOff, int retentionDays, CancellationToken ct)
    {
        var reads = (await db.IntelReads.Where(r => r.CreatedBy == owner && sources.Contains(r.Source)).ToListAsync(ct))
            .Where(r => r.ReadAt < cutOff)
            .ToList();
        if (reads.Count == 0) return 0;
        var readIds = reads.Select(r => r.Id).ToList();
        var facts = await db.IntelFacts.Where(f => f.CreatedBy == owner && readIds.Contains(f.ReadId)).ToListAsync(ct);
        var touched = facts.SelectMany(f => f.ObjectId is { } o ? new[] { f.SubjectId, o } : [f.SubjectId]).Distinct().ToList();
        var otherFacts = await db.IntelFacts.AsNoTracking()
            .Where(f => f.CreatedBy == owner && !readIds.Contains(f.ReadId) && (touched.Contains(f.SubjectId) || (f.ObjectId != null && touched.Contains(f.ObjectId.Value))))
            .Select(f => new RetentionFact(f.Id, f.ReadId, f.SubjectId, f.ObjectId))
            .ToListAsync(ct);
        var watched = await db.IntelWatches.AsNoTracking().Where(w => w.CreatedBy == owner && w.EntityId != null).Select(w => w.EntityId!.Value).ToListAsync(ct);
        var decided = await db.IntelMatchDecisions.AsNoTracking().Where(d => d.CreatedBy == owner).Select(d => new { d.EntityA, d.EntityB }).ToListAsync(ct);
        // An entity with the person's own note or correction on it is kept too (unit B).
        var noted = await db.IntelNotes.AsNoTracking().Where(n => n.CreatedBy == owner).Select(n => n.EntityId).ToListAsync(ct);
        var protectedEntities = watched.Concat(decided.SelectMany(d => new[] { d.EntityA, d.EntityB })).Concat(noted).ToHashSet();
        var factIds = facts.Select(f => f.Id).ToList();
        var alerted = (await db.IntelAlerts.AsNoTracking().Where(a => a.CreatedBy == owner && factIds.Contains(a.FactId)).Select(a => a.FactId).ToListAsync(ct)).ToHashSet();

        var plan = PeopleSafeguards.PlanRetention(
            reads.Select(r => new RetentionRead(r.Id, r.Source, r.ReadAt)).ToList(),
            facts.Select(f => new RetentionFact(f.Id, f.ReadId, f.SubjectId, f.ObjectId)).Concat(otherFacts).ToList(),
            protectedEntities, alerted, cutOff);
        if (plan.Reads.Count == 0) return 0;

        db.IntelFacts.RemoveRange(facts.Where(f => plan.Facts.Contains(f.Id)));
        db.IntelReads.RemoveRange(reads.Where(r => plan.Reads.Contains(r.Id)));
        var entityIds = plan.Entities.ToList();
        db.IntelEntities.RemoveRange(await db.IntelEntities.Where(e => e.CreatedBy == owner && entityIds.Contains(e.Id)).ToListAsync(ct));
        await db.SaveChangesAsync(ct);
        if (ledger is not null)
            await ledger.AppendAsync(owner, IntelLedgerKinds.Retention,
                $"Removed {plan.Reads.Count} people-search read(s) older than {retentionDays} days that nothing kept",
                System.Text.Json.JsonSerializer.Serialize(new { reads = plan.Reads.Order().ToList(), facts = plan.Facts.Count, entities = plan.Entities.Count }), null, ct);
        return plan.Reads.Count;
    }

    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        try { await Task.Delay(TimeSpan.FromMinutes(20), stoppingToken); }
        catch (OperationCanceledException) { return; }
        using var timer = new PeriodicTimer(Interval);
        while (!stoppingToken.IsCancellationRequested)
        {
            try
            {
                var removed = await RunAsync(stoppingToken);
                if (removed > 0) logger.LogInformation("People search retention: removed {Count} old read(s).", removed);
                await timer.WaitForNextTickAsync(stoppingToken);
            }
            catch (OperationCanceledException) { return; }
            catch (Exception ex)
            {
                logger.LogError(ex, "People search retention failed.");
                try { await timer.WaitForNextTickAsync(stoppingToken); }
                catch (OperationCanceledException) { return; }
            }
        }
    }
}
