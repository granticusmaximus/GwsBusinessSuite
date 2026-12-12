using System.Text.Json;
using GwsBusinessSuite.Application.Intelligence;
using GwsBusinessSuite.Domain.Entities;
using GwsBusinessSuite.Infrastructure.Data;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;

namespace GwsBusinessSuite.Infrastructure.Services.Intelligence;

// The ongoing watch on a person (unit C, 11-12-26). The watch itself is an entity tripwire
// (IntelWatchService), so alerts come the usual way; this adds the weekly re-check that feeds it.
public sealed class PersonWatchService(
    IDbContextFactory<ApplicationDbContext> factory,
    IIntelWatchService watches,
    IIntelGraphService graph,
    IAdverseNewsSearch news,
    IServiceScopeFactory scopes,
    TimeProvider time,
    ILogger<PersonWatchService> logger) : IPersonWatchService
{
    public async Task<PersonWatchView?> GetAsync(string owner, Guid entityId, CancellationToken cancellationToken = default)
    {
        await using var db = await factory.CreateDbContextAsync(cancellationToken);
        var watch = await FindAsync(db, owner, entityId, cancellationToken);
        if (watch is null) return null;
        var name = await db.IntelEntities.AsNoTracking().Where(e => e.Id == entityId && e.CreatedBy == owner).Select(e => e.Name).FirstOrDefaultAsync(cancellationToken);
        var alerts = await db.IntelAlerts.AsNoTracking().CountAsync(a => a.WatchId == watch.Id && a.CreatedBy == owner, cancellationToken);
        return View(watch, name ?? watch.Label, alerts);
    }

    public async Task<PersonWatchView> StartAsync(string owner, Guid entityId, string purpose, CancellationToken cancellationToken = default)
    {
        purpose = (purpose ?? string.Empty).Trim();
        if (purpose.Length < PeopleSearchRequest.MinimumPurposeLength)
            throw new ArgumentException($"Say why you're watching this person (at least {PeopleSearchRequest.MinimumPurposeLength} characters). Every re-check is logged with it.");
        await using (var db = await factory.CreateDbContextAsync(cancellationToken))
        {
            var entity = await db.IntelEntities.AsNoTracking().FirstOrDefaultAsync(e => e.Id == entityId && e.CreatedBy == owner, cancellationToken)
                ?? throw new InvalidOperationException("That record isn't in your graph.");
            if (entity.Kind != IntelEntityKinds.Person) throw new InvalidOperationException("Only a person can be watched this way.");
            if (await FindAsync(db, owner, entityId, cancellationToken) is { } existing)
                return View(existing, entity.Name, 0);
        }
        var view = await watches.AddWatchAsync(owner, new IntelWatchInput(IntelWatchKinds.Entity, entityId, Hops: 1), cancellationToken);
        await using (var db = await factory.CreateDbContextAsync(cancellationToken))
        {
            var row = await db.IntelWatches.FirstAsync(w => w.Id == view.Id && w.CreatedBy == owner, cancellationToken);
            row.RecheckPurpose = Clip(purpose, 500);
            await db.SaveChangesAsync(cancellationToken);
            return View(row, view.Label, view.AlertCount);
        }
    }

    public async Task StopAsync(string owner, Guid entityId, CancellationToken cancellationToken = default)
    {
        await using var db = await factory.CreateDbContextAsync(cancellationToken);
        if (await FindAsync(db, owner, entityId, cancellationToken) is { } watch)
            await watches.DeleteWatchAsync(owner, watch.Id, cancellationToken);
    }

    public async Task<PersonRecheck> RecheckAsync(string owner, Guid entityId, CancellationToken cancellationToken = default)
    {
        IntelWatch watch;
        IntelEntity entity;
        await using (var db = await factory.CreateDbContextAsync(cancellationToken))
        {
            watch = await FindAsync(db, owner, entityId, cancellationToken) ?? throw new InvalidOperationException("You aren't watching this person.");
            entity = await db.IntelEntities.AsNoTracking().FirstOrDefaultAsync(e => e.Id == entityId && e.CreatedBy == owner, cancellationToken)
                ?? throw new InvalidOperationException("That record isn't in your graph.");
        }

        var records = 0;
        string? note = null;
        try
        {
            await using var scope = scopes.CreateAsyncScope();
            var profiles = scope.ServiceProvider.GetRequiredService<IPersonProfileService>();
            var result = await profiles.RerunAsync(owner, entityId, "Ongoing watch: " + watch.RecheckPurpose, cancellationToken);
            records = result.Records.Count;
        }
        catch (PeopleSearchReasonRequiredException ex)
        {
            note = ex.Message;
        }

        var mentions = await news.SearchAsync(entity.Name, cancellationToken);
        if (mentions.Count > 0)
        {
            var bar = entity.Key.IndexOf('|');
            var person = new IntelEntityInput("person", entity.Kind, entity.Name, entity.SourceKey, IdentityKey: bar < 0 ? null : entity.Key[(bar + 1)..]);
            await graph.RecordAsync(owner, new IntelReadInput(PeopleSourceNames.AdverseNews, null, JsonSerializer.Serialize(mentions), time.GetUtcNow()),
                [person], mentions.Select(m => new IntelFactInput("person", PersonWatch.NewsRelation, Value: PersonWatch.NewsFact(m), Confidence: 0.4, ValidFrom: m.At)).ToList(),
                cancellationToken);
        }

        await using (var db = await factory.CreateDbContextAsync(cancellationToken))
        {
            var row = await db.IntelWatches.FirstAsync(w => w.Id == watch.Id, cancellationToken);
            row.LastRecheckAt = time.GetUtcNow();
            await db.SaveChangesAsync(cancellationToken);
        }
        return new PersonRecheck(records, mentions.Count, note);
    }

    public async Task<int> RecheckDueAsync(CancellationToken cancellationToken = default)
    {
        var now = time.GetUtcNow();
        List<IntelWatch> due;
        await using (var db = await factory.CreateDbContextAsync(cancellationToken))
        {
            due = (await db.IntelWatches.AsNoTracking()
                    .Where(w => w.RecheckPurpose != null && w.Kind == IntelWatchKinds.Entity && w.EntityId != null)
                    .ToListAsync(cancellationToken))
                .Where(w => PersonWatch.IsDue(w.CreatedAt, w.LastRecheckAt, now))
                .OrderBy(w => w.LastRecheckAt ?? DateTimeOffset.MinValue)
                .Take(PersonWatch.MaxPerPass)
                .ToList();
        }
        var ran = 0;
        foreach (var watch in due)
        {
            try
            {
                await RecheckAsync(watch.CreatedBy!, watch.EntityId!.Value, cancellationToken);
                ran++;
            }
            catch (Exception ex) when (ex is not OperationCanceledException)
            {
                logger.LogWarning(ex, "Person watch: the re-check of watch {WatchId} failed.", watch.Id);
            }
        }
        return ran;
    }

    private static Task<IntelWatch?> FindAsync(ApplicationDbContext db, string owner, Guid entityId, CancellationToken ct) =>
        db.IntelWatches.AsNoTracking()
            .Where(w => w.CreatedBy == owner && w.EntityId == entityId && w.Kind == IntelWatchKinds.Entity && w.RecheckPurpose != null)
            .OrderBy(w => w.Id)
            .FirstOrDefaultAsync(ct);

    private static PersonWatchView View(IntelWatch watch, string name, int alerts) =>
        new(watch.Id, watch.EntityId ?? Guid.Empty, name, watch.RecheckPurpose ?? string.Empty, watch.CreatedAt, watch.LastRecheckAt,
            PersonWatch.NextCheck(watch.CreatedAt, watch.LastRecheckAt), alerts);

    private static string Clip(string text, int max) => text.Length <= max ? text : text[..max];
}

// Runs the due re-checks a few times a day.
public sealed class PersonWatchBackgroundService(IPersonWatchService watches, ILogger<PersonWatchBackgroundService> logger) : BackgroundService
{
    public static readonly TimeSpan Interval = TimeSpan.FromHours(6);

    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        try { await Task.Delay(TimeSpan.FromMinutes(30), stoppingToken); }
        catch (OperationCanceledException) { return; }
        using var timer = new PeriodicTimer(Interval);
        while (!stoppingToken.IsCancellationRequested)
        {
            try
            {
                var ran = await watches.RecheckDueAsync(stoppingToken);
                if (ran > 0) logger.LogInformation("Person watch: re-checked {Count} watched people.", ran);
                await timer.WaitForNextTickAsync(stoppingToken);
            }
            catch (OperationCanceledException) { return; }
            catch (Exception ex)
            {
                logger.LogError(ex, "Person watch re-check failed.");
                try { await timer.WaitForNextTickAsync(stoppingToken); }
                catch (OperationCanceledException) { return; }
            }
        }
    }
}
