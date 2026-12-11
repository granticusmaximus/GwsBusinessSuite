using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using GwsBusinessSuite.Application.Intelligence;
using GwsBusinessSuite.Domain.Entities;
using GwsBusinessSuite.Infrastructure.Data;
using GwsBusinessSuite.Infrastructure.Services;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Logging;

namespace GwsBusinessSuite.Infrastructure.Services.Intelligence;

// The knowledge graph's store (10-12-26, intelligence plan G1), in the app database so it's in
// every backup. A context per call (IDbContextFactory), since pages and background work share it.
// Every query is the owner's alone. SQLite can't compare or order DateTimeOffset, so moments are
// compared after loading.
public sealed class IntelGraphService(
    IDbContextFactory<ApplicationDbContext> factory,
    TimeProvider time,
    IIntelTripwires? tripwires = null,
    ILogger<IntelGraphService>? logger = null,
    IIntelLedger? ledger = null) : IIntelGraphService
{
    public async Task<IntelRecorded> RecordAsync(string owner, IntelReadInput read, IReadOnlyList<IntelEntityInput> entities,
        IReadOnlyList<IntelFactInput> facts, CancellationToken cancellationToken = default)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(owner);
        await using var db = await factory.CreateDbContextAsync(cancellationToken);
        var now = time.GetUtcNow();
        var hash = Sha256(read.Content);
        var readRow = new IntelRead
        {
            Source = Clip(read.Source, 80), Url = read.Url is null ? null : Clip(read.Url, 1000), ContentSha256 = hash,
            ReadAt = read.ReadAt, CreatedBy = owner, CreatedAt = now
        };
        db.IntelReads.Add(readRow);

        var ids = new Dictionary<string, Guid>(StringComparer.Ordinal);
        foreach (var group in entities.Where(e => IntelEntityKinds.All.Contains(e.Kind)).GroupBy(e => (e.Kind, Key: Key(e.Name, e.IdentityKey))))
        {
            if (group.Key.Key.Length == 0 || group.Key.Key[0] == '|') continue;
            var input = group.First();
            var existing = await db.IntelEntities.FirstOrDefaultAsync(
                x => x.CreatedBy == owner && x.Kind == group.Key.Kind && x.Key == group.Key.Key, cancellationToken);
            if (existing is null)
            {
                existing = new IntelEntity
                {
                    Kind = input.Kind, Name = Clip(input.Name.Trim(), 300), Key = group.Key.Key,
                    SourceKey = input.SourceKey is null ? null : Clip(input.SourceKey, 200),
                    AttributesJson = input.Attributes is { Count: > 0 } ? JsonSerializer.Serialize(input.Attributes) : null,
                    CreatedBy = owner, CreatedAt = now
                };
                db.IntelEntities.Add(existing);
            }
            else if (input.Attributes is { Count: > 0 })
            {
                var merged = Attributes(existing.AttributesJson).ToDictionary(p => p.Key, p => p.Value);
                foreach (var (k, v) in input.Attributes) merged[k] = v;
                existing.AttributesJson = JsonSerializer.Serialize(merged);
                existing.SourceKey ??= input.SourceKey;
                existing.UpdatedAt = now;
                existing.UpdatedBy = owner;
            }
            foreach (var e in group) ids[e.LocalKey] = existing.Id;
        }

        var added = new List<IntelFact>();
        foreach (var fact in facts)
        {
            if (!ids.TryGetValue(fact.Subject, out var subject)) continue;
            Guid? target = fact.Object is null ? null : ids.TryGetValue(fact.Object, out var o) ? o : null;
            if (fact.Object is not null && target is null) continue;
            var row = new IntelFact
            {
                SubjectId = subject, Relation = Clip(fact.Relation, 80), ObjectId = target,
                Value = fact.Value is null ? null : Clip(fact.Value, 1000), ReadId = readRow.Id,
                Confidence = Math.Clamp(fact.Confidence, 0, 1), ValidFrom = fact.ValidFrom, ValidTo = fact.ValidTo,
                LearnedAt = now, CreatedBy = owner, CreatedAt = now
            };
            db.IntelFacts.Add(row);
            added.Add(row);
        }
        await db.SaveChangesAsync(cancellationToken);

        // The proof log (G7): the read's payload is exactly what was hashed for ContentSha256.
        if (ledger is not null)
            await ledger.AppendAsync(owner, IntelLedgerKinds.Read,
                $"Read {readRow.Source}: {ids.Values.Distinct().Count()} entities, {added.Count} facts", read.Content, readRow.Id.ToString(), cancellationToken);

        // Tripwires (G4): a failing check never loses what was just recorded.
        if (tripwires is not null && added.Count > 0)
        {
            try { await tripwires.CheckAsync(owner, added.Select(f => f.Id).ToList(), cancellationToken: cancellationToken); }
            catch (Exception ex) when (ex is not OperationCanceledException)
            {
                logger?.LogWarning(ex, "Intel graph: the tripwire check after a read from {Source} failed.", read.Source);
            }
        }
        return new IntelRecorded(readRow.Id, hash, ids);
    }

    public async Task<IntelNeighbourhood?> NeighbourhoodAsync(string owner, Guid entityId, DateTimeOffset? asOf = null, CancellationToken cancellationToken = default)
    {
        await using var db = await factory.CreateDbContextAsync(cancellationToken);
        var entity = await db.IntelEntities.AsNoTracking().FirstOrDefaultAsync(x => x.Id == entityId && x.CreatedBy == owner, cancellationToken);
        if (entity is null) return null;
        var moment = asOf ?? time.GetUtcNow();
        var facts = (await db.IntelFacts.AsNoTracking()
                .Where(f => f.CreatedBy == owner && (f.SubjectId == entityId || f.ObjectId == entityId))
                .ToListAsync(cancellationToken))
            .Where(f => f.LearnedAt <= moment)
            .ToList();
        var readIds = facts.Select(f => f.ReadId).Distinct().ToList();
        var reads = await db.IntelReads.AsNoTracking().Where(r => r.CreatedBy == owner && readIds.Contains(r.Id)).ToDictionaryAsync(r => r.Id, cancellationToken);
        var otherIds = facts.SelectMany(f => new[] { f.SubjectId, f.ObjectId ?? Guid.Empty }).Where(id => id != Guid.Empty && id != entityId).Distinct().ToList();
        var others = await db.IntelEntities.AsNoTracking().Where(x => x.CreatedBy == owner && otherIds.Contains(x.Id)).ToListAsync(cancellationToken);
        return new IntelNeighbourhood(
            View(entity),
            facts.Where(f => reads.ContainsKey(f.ReadId))
                .OrderByDescending(f => f.LearnedAt)
                .Select(f => FactView(f, reads[f.ReadId], moment))
                .ToList(),
            others.Select(View).OrderBy(e => e.Name, StringComparer.OrdinalIgnoreCase).ToList(),
            moment);
    }

    public async Task<IntelSubgraph> SubgraphAsync(string owner, IReadOnlyCollection<Guid> seeds, int hops = 2, DateTimeOffset? asOf = null, int maxNodes = 40,
        CancellationToken cancellationToken = default)
    {
        var moment = asOf ?? time.GetUtcNow();
        await using var db = await factory.CreateDbContextAsync(cancellationToken);
        var all = await db.IntelFacts.AsNoTracking()
            .Where(f => f.CreatedBy == owner)
            .Select(f => new { f.Id, f.SubjectId, f.Relation, f.ObjectId, f.ReadId, f.LearnedAt, f.ValidFrom, f.ValidTo })
            .ToListAsync(cancellationToken);
        DateTimeOffset? earliest = all.Count == 0 ? null : all.MinBy(f => f.LearnedAt.ToUnixTimeMilliseconds())!.LearnedAt;
        var known = all.Where(f => f.ObjectId != null && f.LearnedAt <= moment).ToList();
        var decisions = (await db.IntelMatchDecisions.AsNoTracking().Where(d => d.CreatedBy == owner && d.Same).ToListAsync(cancellationToken))
            .Where(d => (d.UpdatedAt ?? d.CreatedAt) <= moment)
            .ToList();

        var readIds = known.Select(f => f.ReadId).Distinct().ToList();
        var sources = await db.IntelReads.AsNoTracking().Where(r => r.CreatedBy == owner && readIds.Contains(r.Id))
            .ToDictionaryAsync(r => r.Id, r => r.Source, cancellationToken);
        var edges = known
            .Select(f => new IntelGraphEdge(f.Id, f.SubjectId, f.Relation, f.ObjectId!.Value,
                (f.ValidFrom is null || f.ValidFrom <= moment) && (f.ValidTo is null || f.ValidTo > moment),
                sources.GetValueOrDefault(f.ReadId, "unknown"), f.LearnedAt))
            .Concat(decisions.Select(d => new IntelGraphEdge(Guid.Empty, d.EntityA, IntelWatchService.SamePerson, d.EntityB, true, "your decision", d.UpdatedAt ?? d.CreatedAt)))
            .ToList();
        var adjacency = edges.SelectMany(e => new[] { (e.From, e.To), (e.To, e.From) })
            .GroupBy(p => p.Item1).ToDictionary(g => g.Key, g => g.Select(p => p.Item2).Distinct().ToList());

        var seedIds = seeds.Distinct().ToList();
        var owned = await db.IntelEntities.AsNoTracking().Where(e => e.CreatedBy == owner && seedIds.Contains(e.Id)).Select(e => e.Id).ToListAsync(cancellationToken);
        var depth = owned.Take(Math.Max(1, maxNodes)).ToDictionary(id => id, _ => 0);
        var frontier = depth.Keys.ToList();
        for (var hop = 1; hop <= Math.Clamp(hops, 0, IntelWatchInput.MaxHops) && frontier.Count > 0 && depth.Count < maxNodes; hop++)
        {
            var next = new List<Guid>();
            foreach (var node in frontier)
                foreach (var other in adjacency.GetValueOrDefault(node) ?? [])
                {
                    if (depth.ContainsKey(other) || depth.Count >= maxNodes) continue;
                    depth[other] = hop;
                    next.Add(other);
                }
            frontier = next;
        }

        var ids = depth.Keys.ToList();
        var entities = await db.IntelEntities.AsNoTracking().Where(e => e.CreatedBy == owner && ids.Contains(e.Id)).ToListAsync(cancellationToken);
        var included = entities.Select(e => e.Id).ToHashSet();
        return new IntelSubgraph(
            entities.Select(e => new IntelGraphNode(View(e), depth[e.Id])).OrderBy(n => n.Depth).ThenBy(n => n.Entity.Name, StringComparer.OrdinalIgnoreCase).ToList(),
            edges.Where(e => included.Contains(e.From) && included.Contains(e.To)).ToList(),
            moment,
            earliest);
    }

    public async Task<IReadOnlyList<IntelMapPin>> MapAsync(string owner, int limit = 500, CancellationToken cancellationToken = default)
    {
        await using var db = await factory.CreateDbContextAsync(cancellationToken);
        var rows = await db.IntelEntities.AsNoTracking()
            .Where(e => e.CreatedBy == owner && (e.Kind == IntelEntityKinds.Person || e.Kind == IntelEntityKinds.Organisation || e.Kind == IntelEntityKinds.Place))
            .OrderBy(e => e.Id)
            .Take(5000)
            .ToListAsync(cancellationToken);
        var placed = rows
            .Select(e =>
            {
                var where = e.Kind == IntelEntityKinds.Place ? e.Name : Attributes(e.AttributesJson).GetValueOrDefault("country");
                var country = WorldNewsPlaces.Instance.FindCountry(where);
                return (Entity: e, Country: country);
            })
            .Where(x => x.Country is not null)
            .ToList();
        // Several in one country fan out round its centre, so each pin can be picked.
        return placed
            .GroupBy(x => x.Country!.Code)
            .SelectMany(group => group.OrderBy(x => x.Entity.Name, StringComparer.OrdinalIgnoreCase).Select((x, i) =>
            {
                var c = x.Country!;
                if (i == 0) return new IntelMapPin(x.Entity.Id, x.Entity.Name, x.Entity.Kind, c.Name, c.Latitude, c.Longitude);
                var angle = i * 2.399963; // golden angle
                var radius = 0.6 * Math.Sqrt(i);
                return new IntelMapPin(x.Entity.Id, x.Entity.Name, x.Entity.Kind, c.Name,
                    Math.Round(c.Latitude + radius * Math.Sin(angle), 4), Math.Round(c.Longitude + radius * Math.Cos(angle), 4));
            }))
            .Take(Math.Clamp(limit, 1, 2000))
            .ToList();
    }

    public async Task<IReadOnlyList<IntelEntityView>> FindEntitiesAsync(string owner, string text, int limit = 20, CancellationToken cancellationToken = default)
    {
        var words = NameMatcher.Normalize(text);
        if (words.Length < 2) return [];
        await using var db = await factory.CreateDbContextAsync(cancellationToken);
        var rows = await db.IntelEntities.AsNoTracking()
            .Where(x => x.CreatedBy == owner && x.Key.Contains(words))
            .OrderBy(x => x.Id)
            .Take(200)
            .ToListAsync(cancellationToken);
        return rows
            .OrderBy(x => x.Key.StartsWith(words, StringComparison.Ordinal) ? 0 : 1)
            .ThenBy(x => x.Name, StringComparer.OrdinalIgnoreCase)
            .Take(Math.Clamp(limit, 1, 100))
            .Select(View)
            .ToList();
    }

    public async Task<IReadOnlyDictionary<(Guid, Guid), bool>> DecisionsAsync(string owner, IReadOnlyCollection<Guid> entityIds, CancellationToken cancellationToken = default)
    {
        if (entityIds.Count == 0) return new Dictionary<(Guid, Guid), bool>();
        await using var db = await factory.CreateDbContextAsync(cancellationToken);
        var rows = await db.IntelMatchDecisions.AsNoTracking()
            .Where(d => d.CreatedBy == owner && (entityIds.Contains(d.EntityA) || entityIds.Contains(d.EntityB)))
            .ToListAsync(cancellationToken);
        return rows.ToDictionary(d => (d.EntityA, d.EntityB), d => d.Same);
    }

    public async Task DecideAsync(string owner, Guid a, Guid b, bool same, IReadOnlyList<string> reasons, CancellationToken cancellationToken = default)
    {
        if (a == b) throw new ArgumentException("An entity can't be matched with itself.");
        var (first, second) = EntityResolver.Pair(a, b);
        await using var db = await factory.CreateDbContextAsync(cancellationToken);
        var owned = await db.IntelEntities.AsNoTracking().Where(x => x.CreatedBy == owner && (x.Id == first || x.Id == second))
            .ToDictionaryAsync(x => x.Id, x => x.Name, cancellationToken);
        if (owned.Count != 2) throw new InvalidOperationException("Both records must be in your own graph.");
        var row = await db.IntelMatchDecisions.FirstOrDefaultAsync(d => d.CreatedBy == owner && d.EntityA == first && d.EntityB == second, cancellationToken);
        var now = time.GetUtcNow();
        var why = Clip(string.Join("; ", reasons), 1000);
        if (row is null)
            db.IntelMatchDecisions.Add(new IntelMatchDecision { EntityA = first, EntityB = second, Same = same, Reasons = why, CreatedBy = owner, CreatedAt = now });
        else
        {
            row.Same = same;
            row.Reasons = why;
            row.UpdatedAt = now;
            row.UpdatedBy = owner;
        }
        await db.SaveChangesAsync(cancellationToken);
        if (ledger is not null)
            await ledger.AppendAsync(owner, IntelLedgerKinds.Decision,
                $"{(same ? "Same person" : "Different people")}: {owned[first]} and {owned[second]}", $"{first}|{second}|{same}|{why}",
                $"{first}|{second}", cancellationToken);
    }

    public static string Sha256(string content) => Convert.ToHexStringLower(SHA256.HashData(Encoding.UTF8.GetBytes(content)));

    public static string Key(string name, string? identityKey = null) =>
        Clip(identityKey is { Length: > 0 } ? NameMatcher.Normalize(name) + "|" + identityKey.Trim().ToLowerInvariant() : NameMatcher.Normalize(name), 300);

    private static IntelEntityView View(IntelEntity e) => new(e.Id, e.Kind, e.Name, e.SourceKey, Attributes(e.AttributesJson));

    private static IntelFactView FactView(IntelFact f, IntelRead r, DateTimeOffset moment) =>
        new(f.Id, f.SubjectId, f.Relation, f.ObjectId, f.Value, f.Confidence, f.ValidFrom, f.ValidTo, f.LearnedAt,
            (f.ValidFrom is null || f.ValidFrom <= moment) && (f.ValidTo is null || f.ValidTo > moment),
            r.Source, r.Url, r.ContentSha256, r.ReadAt);

    private static IReadOnlyDictionary<string, string> Attributes(string? json)
    {
        if (string.IsNullOrWhiteSpace(json)) return new Dictionary<string, string>();
        try { return JsonSerializer.Deserialize<Dictionary<string, string>>(json) ?? new Dictionary<string, string>(); }
        catch (JsonException) { return new Dictionary<string, string>(); }
    }

    private static string Clip(string value, int max) => value.Length <= max ? value : value[..max];
}
