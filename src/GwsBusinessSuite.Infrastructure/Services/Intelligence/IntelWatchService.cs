using System.Text.Json;
using GwsBusinessSuite.Application.Intelligence;
using GwsBusinessSuite.Domain.Entities;
using GwsBusinessSuite.Infrastructure.Data;
using Microsoft.EntityFrameworkCore;

namespace GwsBusinessSuite.Infrastructure.Services.Intelligence;

// Standing questions (G3) and tripwires (G4), 11-12-26. Every new fact the graph records is checked
// against the owner's watches; an alert keeps the chain of links that ties the fact to what's
// watched, so it explains itself. Owner-only throughout (no Admin bypass). SQLite can't compare or
// order DateTimeOffset, so times are filtered and sorted after loading.
public sealed class IntelWatchService(
    IDbContextFactory<ApplicationDbContext> factory,
    TimeProvider time,
    IntelAlertNotifier? notifier = null,
    IIntelLedger? ledger = null) : IIntelWatchService, IIntelTripwires
{
    public const string SamePerson = "same_person_as";
    private const int MaxEdges = 50_000;
    private const int BackfillFacts = 500;
    private const int MaxPushesPerCheck = 5;
    private static readonly TimeSpan BackfillWindow = TimeSpan.FromDays(90);

    public async Task<IReadOnlyList<IntelRequirementView>> RequirementsAsync(string owner, CancellationToken cancellationToken = default)
    {
        await using var db = await factory.CreateDbContextAsync(cancellationToken);
        var requirements = await db.IntelRequirements.AsNoTracking().Where(r => r.CreatedBy == owner).ToListAsync(cancellationToken);
        if (requirements.Count == 0) return [];
        var watches = await WatchViewsAsync(db, owner, cancellationToken);
        var alerts = await db.IntelAlerts.AsNoTracking()
            .Where(a => a.CreatedBy == owner && a.RequirementId != null)
            .Select(a => new { a.RequirementId, a.IsRead, a.CreatedAt })
            .ToListAsync(cancellationToken);
        return requirements
            .Select(r =>
            {
                var caught = alerts.Where(a => a.RequirementId == r.Id).ToList();
                return new IntelRequirementView(r.Id, r.Question, r.Status, r.Likelihood, r.Assessment, r.AssessedAt,
                    watches.Where(w => w.RequirementId == r.Id).ToList(), caught.Count, caught.Count(a => !a.IsRead),
                    caught.Count == 0 ? null : caught.Max(a => a.CreatedAt), r.CreatedAt);
            })
            .OrderBy(r => r.Status == IntelRequirementStatus.Open ? 0 : r.Status == IntelRequirementStatus.Answered ? 1 : 2)
            .ThenByDescending(r => r.CreatedAt.ToUnixTimeMilliseconds())
            .ToList();
    }

    public async Task<Guid> AddRequirementAsync(string owner, string question, CancellationToken cancellationToken = default)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(owner);
        var text = (question ?? string.Empty).Trim();
        if (text.Length < 10) throw new ArgumentException("Write the question out in full (at least 10 characters).");
        await using var db = await factory.CreateDbContextAsync(cancellationToken);
        var row = new IntelRequirement { Question = Clip(text, 500), CreatedBy = owner, CreatedAt = time.GetUtcNow() };
        db.IntelRequirements.Add(row);
        await db.SaveChangesAsync(cancellationToken);
        await LogAsync(owner, IntelLedgerKinds.Question, $"Asked: {row.Question}", row.Question, row.Id, cancellationToken);
        return row.Id;
    }

    public async Task AssessAsync(string owner, Guid requirementId, double? likelihood, string? assessment, string status, CancellationToken cancellationToken = default)
    {
        if (!IntelRequirementStatus.All.Contains(status)) throw new ArgumentException("Unknown status.");
        await using var db = await factory.CreateDbContextAsync(cancellationToken);
        var row = await db.IntelRequirements.FirstOrDefaultAsync(r => r.Id == requirementId && r.CreatedBy == owner, cancellationToken)
            ?? throw new InvalidOperationException("That question isn't one of yours.");
        var now = time.GetUtcNow();
        row.Likelihood = likelihood is { } p ? Math.Clamp(p, 0, 1) : null;
        row.Assessment = string.IsNullOrWhiteSpace(assessment) ? null : Clip(assessment.Trim(), 2000);
        row.Status = status;
        row.AssessedAt = now;
        row.UpdatedAt = now;
        row.UpdatedBy = owner;
        await db.SaveChangesAsync(cancellationToken);
        var words = row.Likelihood is { } said ? Likelihood.Describe(said) : "not assessed";
        await LogAsync(owner, IntelLedgerKinds.Assessment, $"Assessed “{row.Question}”: {words}, {row.Status}",
            JsonSerializer.Serialize(new { row.Likelihood, row.Assessment, row.Status }), row.Id, cancellationToken);
    }

    public async Task DeleteRequirementAsync(string owner, Guid requirementId, CancellationToken cancellationToken = default)
    {
        await using var db = await factory.CreateDbContextAsync(cancellationToken);
        var row = await db.IntelRequirements.FirstOrDefaultAsync(r => r.Id == requirementId && r.CreatedBy == owner, cancellationToken);
        if (row is null) return;
        db.IntelAlerts.RemoveRange(await db.IntelAlerts.Where(a => a.CreatedBy == owner && a.RequirementId == requirementId).ToListAsync(cancellationToken));
        db.IntelWatches.RemoveRange(await db.IntelWatches.Where(w => w.CreatedBy == owner && w.RequirementId == requirementId).ToListAsync(cancellationToken));
        db.IntelRequirements.Remove(row);
        await db.SaveChangesAsync(cancellationToken);
        await LogAsync(owner, IntelLedgerKinds.Question, $"Deleted the question “{row.Question}” with its indicators and evidence", row.Question, row.Id, cancellationToken);
    }

    public async Task<IReadOnlyList<IntelWatchView>> WatchesAsync(string owner, CancellationToken cancellationToken = default)
    {
        await using var db = await factory.CreateDbContextAsync(cancellationToken);
        return await WatchViewsAsync(db, owner, cancellationToken);
    }

    public async Task<IntelWatchView> AddWatchAsync(string owner, IntelWatchInput input, CancellationToken cancellationToken = default)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(owner);
        await using var db = await factory.CreateDbContextAsync(cancellationToken);
        if (input.RequirementId is { } requirementId
            && !await db.IntelRequirements.AnyAsync(r => r.Id == requirementId && r.CreatedBy == owner, cancellationToken))
            throw new InvalidOperationException("That question isn't one of yours.");

        var hops = Math.Clamp(input.Hops, 0, IntelWatchInput.MaxHops);
        var relation = string.IsNullOrWhiteSpace(input.Relation) ? null : Clip(input.Relation.Trim(), 80);
        IntelWatch watch;
        if (input.Kind == IntelWatchKinds.Entity)
        {
            var entity = input.EntityId is { } id
                ? await db.IntelEntities.AsNoTracking().FirstOrDefaultAsync(e => e.Id == id && e.CreatedBy == owner, cancellationToken)
                : null;
            if (entity is null) throw new InvalidOperationException("Pick something from your own graph to watch.");
            watch = new IntelWatch
            {
                Kind = IntelWatchKinds.Entity, EntityId = entity.Id, Hops = hops, Relation = relation,
                Label = Clip(entity.Name, 300)
            };
        }
        else if (input.Kind == IntelWatchKinds.Text)
        {
            var text = (input.Text ?? string.Empty).Trim();
            if (NameMatcher.Normalize(text).Length < 3) throw new ArgumentException("Watch for at least three letters.");
            watch = new IntelWatch { Kind = IntelWatchKinds.Text, Text = Clip(text, 200), Hops = 0, Relation = relation, Label = Clip($"“{text}”", 300) };
        }
        else throw new ArgumentException("Unknown kind of watch.");

        var now = time.GetUtcNow();
        watch.RequirementId = input.RequirementId;
        watch.CreatedBy = owner;
        watch.CreatedAt = now;
        db.IntelWatches.Add(watch);
        await db.SaveChangesAsync(cancellationToken);
        await LogAsync(owner, IntelLedgerKinds.Watch, $"Watching {watch.Label}" + (watch.RequirementId is null ? string.Empty : " for a standing question"),
            JsonSerializer.Serialize(new { watch.Kind, watch.EntityId, watch.Text, watch.Relation, watch.Hops, watch.RequirementId }), watch.Id, cancellationToken);

        // What the graph already knows counts as evidence at once, stored as read.
        var recent = (await db.IntelFacts.AsNoTracking().Where(f => f.CreatedBy == owner).ToListAsync(cancellationToken))
            .Where(f => f.LearnedAt >= now - BackfillWindow)
            .OrderByDescending(f => f.LearnedAt.ToUnixTimeMilliseconds())
            .Take(BackfillFacts)
            .ToList();
        var found = await CheckCoreAsync(db, owner, recent, [watch], quiet: true, cancellationToken);
        return new IntelWatchView(watch.Id, watch.RequirementId, watch.Kind, watch.EntityId, watch.Text, watch.Relation, watch.Hops,
            watch.Label, found.Count, watch.CreatedAt);
    }

    public async Task DeleteWatchAsync(string owner, Guid watchId, CancellationToken cancellationToken = default)
    {
        await using var db = await factory.CreateDbContextAsync(cancellationToken);
        var watch = await db.IntelWatches.FirstOrDefaultAsync(w => w.Id == watchId && w.CreatedBy == owner, cancellationToken);
        if (watch is null) return;
        db.IntelAlerts.RemoveRange(await db.IntelAlerts.Where(a => a.CreatedBy == owner && a.WatchId == watchId).ToListAsync(cancellationToken));
        db.IntelWatches.Remove(watch);
        await db.SaveChangesAsync(cancellationToken);
        await LogAsync(owner, IntelLedgerKinds.Watch, $"Stopped watching {watch.Label}", watch.Label, watch.Id, cancellationToken);
    }

    public async Task<IReadOnlyList<IntelAlertView>> AlertsAsync(string owner, Guid? requirementId = null, bool unreadOnly = false, int limit = 100,
        CancellationToken cancellationToken = default)
    {
        await using var db = await factory.CreateDbContextAsync(cancellationToken);
        var query = db.IntelAlerts.AsNoTracking().Where(a => a.CreatedBy == owner);
        if (requirementId is { } rid) query = query.Where(a => a.RequirementId == rid);
        if (unreadOnly) query = query.Where(a => !a.IsRead);
        var alerts = (await query.ToListAsync(cancellationToken))
            .OrderByDescending(a => a.CreatedAt.ToUnixTimeMilliseconds())
            .Take(Math.Clamp(limit, 1, 500))
            .ToList();
        return await ViewsAsync(db, owner, alerts, cancellationToken);
    }

    public async Task MarkAlertReadAsync(string owner, Guid alertId, CancellationToken cancellationToken = default)
    {
        await using var db = await factory.CreateDbContextAsync(cancellationToken);
        var alert = await db.IntelAlerts.FirstOrDefaultAsync(a => a.Id == alertId && a.CreatedBy == owner, cancellationToken);
        if (alert is null || alert.IsRead) return;
        alert.IsRead = true;
        await db.SaveChangesAsync(cancellationToken);
    }

    public async Task MarkAllReadAsync(string owner, CancellationToken cancellationToken = default)
    {
        await using var db = await factory.CreateDbContextAsync(cancellationToken);
        foreach (var alert in await db.IntelAlerts.Where(a => a.CreatedBy == owner && !a.IsRead).ToListAsync(cancellationToken)) alert.IsRead = true;
        await db.SaveChangesAsync(cancellationToken);
    }

    public async Task<int> CheckAsync(string owner, IReadOnlyCollection<Guid> factIds, bool quiet = false, CancellationToken cancellationToken = default)
    {
        if (factIds.Count == 0) return 0;
        await using var db = await factory.CreateDbContextAsync(cancellationToken);
        var watches = await db.IntelWatches.AsNoTracking().Where(w => w.CreatedBy == owner).ToListAsync(cancellationToken);
        if (watches.Count == 0) return 0;
        var ids = factIds.ToList();
        var facts = await db.IntelFacts.AsNoTracking().Where(f => f.CreatedBy == owner && ids.Contains(f.Id)).ToListAsync(cancellationToken);
        var raised = await CheckCoreAsync(db, owner, facts, watches, quiet, cancellationToken);
        if (!quiet && notifier is not null && raised.Count > 0)
            foreach (var view in (await ViewsAsync(db, owner, raised, cancellationToken)).Take(MaxPushesPerCheck))
                notifier.Raise(owner, view);
        return raised.Count;
    }

    // Each fact against each watch; one alert per watch and fact, ever.
    private async Task<List<IntelAlert>> CheckCoreAsync(ApplicationDbContext db, string owner, IReadOnlyList<IntelFact> facts,
        IReadOnlyList<IntelWatch> watches, bool quiet, CancellationToken cancellationToken)
    {
        if (facts.Count == 0 || watches.Count == 0) return [];
        var newIds = facts.Select(f => f.Id).ToHashSet();

        // A statement the graph already held (the same search run again, or a second source saying
        // the same) isn't news: only its first sighting can fire. The grade shows the confirmation.
        var subjectIds = facts.Select(f => f.SubjectId).Distinct().ToList();
        var earlier = (await db.IntelFacts.AsNoTracking()
                .Where(f => f.CreatedBy == owner && subjectIds.Contains(f.SubjectId))
                .Select(f => new { f.Id, f.SubjectId, f.Relation, f.ObjectId, f.Value, f.LearnedAt })
                .ToListAsync(cancellationToken))
            .GroupBy(f => (f.SubjectId, f.Relation, f.ObjectId, f.Value))
            // First sighting: the earliest learned; on a tie, one already in the graph before this
            // check, then the lowest id (only to make the choice stable).
            .ToDictionary(g => g.Key, g => g
                .OrderBy(f => f.LearnedAt.ToUnixTimeMilliseconds())
                .ThenBy(f => newIds.Contains(f.Id) ? 1 : 0)
                .ThenBy(f => f.Id)
                .First().Id);
        facts = facts.Where(f => earlier.GetValueOrDefault((f.SubjectId, f.Relation, f.ObjectId, f.Value), f.Id) == f.Id).ToList();
        if (facts.Count == 0) return [];

        IReadOnlyDictionary<Guid, List<IntelEdge>> adjacency = new Dictionary<Guid, List<IntelEdge>>();
        if (watches.Any(w => w.Kind == IntelWatchKinds.Entity))
        {
            // The graph as it stood before these facts, so a path never runs through the fact it explains.
            var links = await db.IntelFacts.AsNoTracking()
                .Where(f => f.CreatedBy == owner && f.ObjectId != null)
                .OrderBy(f => f.Id)
                .Select(f => new { f.Id, f.SubjectId, f.Relation, f.ObjectId })
                .Take(MaxEdges)
                .ToListAsync(cancellationToken);
            var same = await db.IntelMatchDecisions.AsNoTracking().Where(d => d.CreatedBy == owner && d.Same).ToListAsync(cancellationToken);
            adjacency = IntelPaths.Adjacency(links.Where(l => !newIds.Contains(l.Id))
                .Select(l => new IntelEdge(l.Id, l.SubjectId, l.Relation, l.ObjectId!.Value))
                .Concat(same.Select(d => new IntelEdge(Guid.Empty, d.EntityA, SamePerson, d.EntityB))));
        }

        var entityIds = facts.SelectMany(f => new[] { f.SubjectId, f.ObjectId ?? Guid.Empty }).Where(id => id != Guid.Empty).ToHashSet();
        var watchIds = watches.Select(w => w.Id).ToList();
        var factIds = facts.Select(f => f.Id).ToList();
        var already = (await db.IntelAlerts.AsNoTracking()
                .Where(a => a.CreatedBy == owner && watchIds.Contains(a.WatchId) && factIds.Contains(a.FactId))
                .Select(a => new { a.WatchId, a.FactId })
                .ToListAsync(cancellationToken))
            .Select(a => (a.WatchId, a.FactId))
            .ToHashSet();

        var found = new List<(IntelWatch Watch, IntelFact Fact, IReadOnlyList<IntelEdge> Path)>();
        foreach (var watch in watches)
        {
            var parents = watch is { Kind: IntelWatchKinds.Entity, EntityId: { } start } ? IntelPaths.Reach(adjacency, start, watch.Hops) : null;
            foreach (var fact in facts)
            {
                if (already.Contains((watch.Id, fact.Id))) continue;
                if (watch.Relation is { } relation && !SameRelation(relation, fact.Relation)) continue;
                if (parents is not null)
                {
                    var path = IntelPaths.Nearest(parents, fact.SubjectId, fact.ObjectId);
                    if (path is not null) found.Add((watch, fact, path));
                }
                else if (watch.Kind == IntelWatchKinds.Text)
                {
                    found.Add((watch, fact, []));
                }
            }
        }
        if (found.Count == 0) return [];

        foreach (var edge in found.SelectMany(f => f.Path)) { entityIds.Add(edge.From); entityIds.Add(edge.To); }
        var names = await NamesAsync(db, owner, entityIds, cancellationToken);
        var now = time.GetUtcNow();
        var alerts = new List<IntelAlert>();
        foreach (var (watch, fact, path) in found)
        {
            var statement = Statement(names, fact.SubjectId, fact.Relation, fact.ObjectId, fact.Value);
            if (watch.Kind == IntelWatchKinds.Text && !Mentions(statement.Text, watch.Text!)) continue;
            var steps = path.Select(edge => new IntelPathStepView(Name(names, edge.From), IntelPaths.Words(edge.Relation), Name(names, edge.To)))
                .Append(statement.Step)
                .ToList();
            var why = watch.Kind == IntelWatchKinds.Text
                ? $"Mentions {watch.Label}: {statement.Text}"
                : $"Watching {watch.Label}" + (path.Count == 0 ? " (directly): " : $" ({Hops(path.Count)} away): ") + string.Join(" → ", steps.Select(s => $"{s.From} {s.Relation} {s.To}"));
            alerts.Add(new IntelAlert
            {
                WatchId = watch.Id, RequirementId = watch.RequirementId, FactId = fact.Id,
                Title = Clip(statement.Text, 300), Explanation = Clip(why, 2000), PathJson = JsonSerializer.Serialize(steps),
                IsRead = quiet, CreatedBy = owner, CreatedAt = now
            });
        }
        if (alerts.Count == 0) return [];
        db.IntelAlerts.AddRange(alerts);
        await db.SaveChangesAsync(cancellationToken);
        foreach (var alert in alerts)
            await LogAsync(owner, IntelLedgerKinds.Alert, alert.Title, $"{alert.FactId}|{alert.Explanation}", alert.Id, cancellationToken);
        return alerts;
    }

    private async Task<List<IntelAlertView>> ViewsAsync(ApplicationDbContext db, string owner, IReadOnlyList<IntelAlert> alerts, CancellationToken cancellationToken)
    {
        if (alerts.Count == 0) return [];
        var watchIds = alerts.Select(a => a.WatchId).Distinct().ToList();
        var labels = await db.IntelWatches.AsNoTracking().Where(w => w.CreatedBy == owner && watchIds.Contains(w.Id)).ToDictionaryAsync(w => w.Id, w => w.Label, cancellationToken);
        var factIds = alerts.Select(a => a.FactId).Distinct().ToList();
        var facts = await db.IntelFacts.AsNoTracking().Where(f => f.CreatedBy == owner && factIds.Contains(f.Id)).ToDictionaryAsync(f => f.Id, cancellationToken);
        // The same statement from other reads, to grade how well it's confirmed.
        var subjects = facts.Values.Select(f => f.SubjectId).Distinct().ToList();
        var related = await db.IntelFacts.AsNoTracking().Where(f => f.CreatedBy == owner && subjects.Contains(f.SubjectId)).ToListAsync(cancellationToken);
        var readIds = related.Select(f => f.ReadId).Distinct().ToList();
        var reads = await db.IntelReads.AsNoTracking().Where(r => r.CreatedBy == owner && readIds.Contains(r.Id)).ToDictionaryAsync(r => r.Id, cancellationToken);

        return alerts.Select(a =>
        {
            facts.TryGetValue(a.FactId, out var fact);
            var read = fact is not null && reads.TryGetValue(fact.ReadId, out var r) ? r : null;
            var saying = fact is null ? 1 : related
                .Where(f => f.SubjectId == fact.SubjectId && f.Relation == fact.Relation && f.ObjectId == fact.ObjectId && f.Value == fact.Value)
                .Select(f => reads.TryGetValue(f.ReadId, out var other) ? other.Source : null)
                .Where(source => source is not null)
                .Distinct(StringComparer.Ordinal)
                .Count();
            return new IntelAlertView(a.Id, a.WatchId, labels.GetValueOrDefault(a.WatchId, "a watch you removed"), a.RequirementId, a.FactId,
                a.Title, a.Explanation, Steps(a.PathJson), read?.Source, read?.Url, read?.ContentSha256,
                SourceGrades.Grade(read?.Source, fact?.Confidence ?? 0, saying), a.IsRead, a.CreatedAt);
        }).ToList();
    }

    private static async Task<List<IntelWatchView>> WatchViewsAsync(ApplicationDbContext db, string owner, CancellationToken cancellationToken)
    {
        var watches = await db.IntelWatches.AsNoTracking().Where(w => w.CreatedBy == owner).ToListAsync(cancellationToken);
        var counts = (await db.IntelAlerts.AsNoTracking().Where(a => a.CreatedBy == owner).Select(a => a.WatchId).ToListAsync(cancellationToken))
            .GroupBy(id => id).ToDictionary(g => g.Key, g => g.Count());
        return watches
            .OrderByDescending(w => w.CreatedAt.ToUnixTimeMilliseconds())
            .Select(w => new IntelWatchView(w.Id, w.RequirementId, w.Kind, w.EntityId, w.Text, w.Relation, w.Hops, w.Label,
                counts.GetValueOrDefault(w.Id), w.CreatedAt))
            .ToList();
    }

    private static async Task<Dictionary<Guid, string>> NamesAsync(ApplicationDbContext db, string owner, IReadOnlyCollection<Guid> ids, CancellationToken cancellationToken)
    {
        var list = ids.ToList();
        return await db.IntelEntities.AsNoTracking().Where(e => e.CreatedBy == owner && list.Contains(e.Id)).ToDictionaryAsync(e => e.Id, e => e.Name, cancellationToken);
    }

    private static (string Text, IntelPathStepView Step) Statement(IReadOnlyDictionary<Guid, string> names, Guid subject, string relation, Guid? objectId, string? value)
    {
        var to = objectId is { } o ? Name(names, o) : value ?? string.Empty;
        var step = new IntelPathStepView(Name(names, subject), IntelPaths.Words(relation), to);
        return ($"{step.From} {step.Relation} {step.To}".Trim(), step);
    }

    private Task LogAsync(string owner, string kind, string summary, string payload, Guid subject, CancellationToken cancellationToken) =>
        ledger is null ? Task.CompletedTask : ledger.AppendAsync(owner, kind, summary, payload, subject.ToString(), cancellationToken);

    private static string Name(IReadOnlyDictionary<Guid, string> names, Guid id) => names.GetValueOrDefault(id, "an entity");

    private static string Hops(int count) => count == 1 ? "1 link" : $"{count} links";

    private static bool SameRelation(string a, string b) =>
        string.Equals(IntelPaths.Words(a), IntelPaths.Words(b), StringComparison.OrdinalIgnoreCase);

    // Whole words: "acme" finds "Acme Ltd", not "Acmeville".
    public static bool Mentions(string haystack, string text)
    {
        var words = NameMatcher.Normalize(text);
        return words.Length > 0 && $" {NameMatcher.Normalize(haystack)} ".Contains($" {words} ", StringComparison.Ordinal);
    }

    private static IReadOnlyList<IntelPathStepView> Steps(string? json)
    {
        if (string.IsNullOrWhiteSpace(json)) return [];
        try { return JsonSerializer.Deserialize<List<IntelPathStepView>>(json) ?? []; }
        catch (JsonException) { return []; }
    }

    private static string Clip(string value, int max) => value.Length <= max ? value : value[..max];
}
