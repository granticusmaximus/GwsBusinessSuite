using System.Text.Json;
using GwsBusinessSuite.Application.Abstractions;
using GwsBusinessSuite.Application.ContentStudio;
using GwsBusinessSuite.Application.Intelligence;
using GwsBusinessSuite.Domain.Entities;
using GwsBusinessSuite.Infrastructure.Data;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;

namespace GwsBusinessSuite.Infrastructure.Services.Intelligence;

// People search unit B (see IPersonProfileService). Reads only the owner's own graph; the pure
// work is PersonProfiles, DueDiligenceReport and FollowTheMoney in Application. SentinelGPT is asked
// as the person's own request (Mac first, then the droplet), never as shared work.
public sealed class PersonProfileService(
    IDbContextFactory<ApplicationDbContext> factory,
    IIntelGraphService graph,
    IPeopleSearchService people,
    IServiceScopeFactory scopes,
    IOptions<ContentStudioOptions> studio,
    TimeProvider time,
    ILogger<PersonProfileService> logger,
    IIntelLedger? ledger = null) : IPersonProfileService
{
    public const int MaxPivots = 30;
    public const int MaxChainLength = 8;
    private static readonly TimeSpan AskTimeout = TimeSpan.FromMinutes(3);

    public async Task<PersonProfile?> ProfileAsync(string owner, Guid entityId, CancellationToken cancellationToken = default)
    {
        await using var db = await factory.CreateDbContextAsync(cancellationToken);
        var entity = await db.IntelEntities.AsNoTracking().FirstOrDefaultAsync(e => e.Id == entityId && e.CreatedBy == owner, cancellationToken);
        if (entity is null) return null;

        var decisions = await db.IntelMatchDecisions.AsNoTracking()
            .Where(d => d.CreatedBy == owner && d.Same).Select(d => new { d.EntityA, d.EntityB }).ToListAsync(cancellationToken);
        var same = SamePerson(entityId, decisions.Select(d => (d.EntityA, d.EntityB)).ToList());
        var identities = await db.IntelEntities.AsNoTracking().Where(e => e.CreatedBy == owner && same.Contains(e.Id)).ToListAsync(cancellationToken);

        var facts = await db.IntelFacts.AsNoTracking()
            .Where(f => f.CreatedBy == owner && (same.Contains(f.SubjectId) || (f.ObjectId != null && same.Contains(f.ObjectId.Value))))
            .ToListAsync(cancellationToken);
        var readIds = facts.Select(f => f.ReadId).Distinct().ToList();
        var reads = await db.IntelReads.AsNoTracking().Where(r => r.CreatedBy == owner && readIds.Contains(r.Id)).ToDictionaryAsync(r => r.Id, cancellationToken);
        var objectIds = facts.Select(f => f.ObjectId).OfType<Guid>().Concat(facts.Select(f => f.SubjectId)).Distinct().ToList();
        var others = await db.IntelEntities.AsNoTracking().Where(e => e.CreatedBy == owner && objectIds.Contains(e.Id)).ToDictionaryAsync(e => e.Id, cancellationToken);

        var rows = facts.Where(f => reads.ContainsKey(f.ReadId)).Select(f =>
        {
            var read = reads[f.ReadId];
            var target = f.ObjectId is { } o && others.TryGetValue(o, out var obj) ? obj : null;
            return new ProfileFactInput(f.Id, f.SubjectId, f.Relation, f.Value, f.ObjectId, target?.Name, target?.Kind, f.Confidence,
                f.ValidFrom, f.ValidTo, f.LearnedAt, f.ReadId, read.Source, read.Url, read.ContentSha256, read.ReadAt);
        }).ToList();

        var notes = (await db.IntelNotes.AsNoTracking().Where(n => n.CreatedBy == owner && same.Contains(n.EntityId)).ToListAsync(cancellationToken))
            .OrderByDescending(n => n.CreatedAt).Select(NoteView).ToList();
        var disputed = notes.Select(n => n.FactId).OfType<Guid>().ToHashSet();

        var identityViews = identities.Select(i => new ProfileIdentity(View(i),
            rows.Where(r => r.SubjectId == i.Id).OrderBy(r => r.ReadAt).Select(r => r.Source).FirstOrDefault())).ToList();
        var profileFacts = PersonProfiles.Facts(rows, same, disputed);
        var conflicts = PersonProfiles.Conflicts(identityViews);
        var coverage = PersonProfiles.Coverage(rows);
        var now = time.GetUtcNow();

        // Pivots: other people tied to the same organisations (not lists: everyone on a sanctions
        // list isn't connected by it).
        var organisations = rows.Where(r => r.ObjectKind == IntelEntityKinds.Organisation && r.ObjectId is not null)
            .Select(r => r.ObjectId!.Value).Distinct().ToList();
        var pivotFacts = await db.IntelFacts.AsNoTracking()
            .Where(f => f.CreatedBy == owner && f.ObjectId != null && organisations.Contains(f.ObjectId.Value) && !same.Contains(f.SubjectId))
            .Select(f => new { f.SubjectId, f.Relation, Org = f.ObjectId!.Value }).ToListAsync(cancellationToken);
        var pivotIds = pivotFacts.Select(f => f.SubjectId).Distinct().ToList();
        var pivotEntities = await db.IntelEntities.AsNoTracking()
            .Where(e => e.CreatedBy == owner && pivotIds.Contains(e.Id) && e.Kind == IntelEntityKinds.Person).ToDictionaryAsync(e => e.Id, cancellationToken);
        var pivots = pivotFacts.Where(f => pivotEntities.ContainsKey(f.SubjectId))
            .DistinctBy(f => (f.SubjectId, f.Org))
            .Select(f => new ProfilePivot(View(pivotEntities[f.SubjectId]), others.TryGetValue(f.Org, out var org) ? org.Name : "an organisation", f.Relation))
            .OrderBy(p => p.Via, StringComparer.OrdinalIgnoreCase).ThenBy(p => p.Other.Name, StringComparer.OrdinalIgnoreCase)
            .Take(MaxPivots).ToList();

        // Ownership above each organisation the person is tied to (GLEIF parents).
        var ownership = await db.IntelFacts.AsNoTracking().Where(f => f.CreatedBy == owner && f.Relation == "owned_by" && f.ObjectId != null)
            .Select(f => new { f.SubjectId, Parent = f.ObjectId!.Value }).ToListAsync(cancellationToken);
        var parents = ownership.GroupBy(o => o.SubjectId).ToDictionary(g => g.Key, g => g.First().Parent);
        var chainIds = organisations.Select(org => Chain(org, parents)).Where(c => c.Count > 1).ToList();
        var chainEntityIds = chainIds.SelectMany(c => c).Distinct().ToList();
        var chainNames = await db.IntelEntities.AsNoTracking().Where(e => e.CreatedBy == owner && chainEntityIds.Contains(e.Id))
            .ToDictionaryAsync(e => e.Id, e => e.Name, cancellationToken);
        var chains = chainIds.Select(c => new OwnershipChain(c.Select(id => chainNames.TryGetValue(id, out var n) ? n : "?").ToList())).ToList();

        var keys = identities.Select(i => PeopleSafeguards.SubjectKey(i.Name)).ToHashSet(StringComparer.Ordinal);
        var searches = (await db.IntelSearchLogs.AsNoTracking().Where(x => x.CreatedBy == owner && x.Kind == "people").ToListAsync(cancellationToken))
            .Where(x => x.SubjectKey is { } k && keys.Contains(k))
            .OrderByDescending(x => x.CreatedAt).Take(20)
            .Select(x => new PeopleSearchLogView(x.Id, x.Query, x.Purpose, x.ResultCount, x.CreatedAt, x.PublicRole, x.Flag)).ToList();

        return new PersonProfile(View(entity), identities.Select(View).ToList(), profileFacts, conflicts,
            PersonProfiles.Timeline(profileFacts, identityViews, now), coverage, PersonProfiles.Gaps(profileFacts, identityViews, conflicts, coverage),
            pivots, chains, notes, PersonProfiles.Changes(rows, same), searches, now);
    }

    internal static HashSet<Guid> SamePerson(Guid start, IReadOnlyList<(Guid A, Guid B)> decisions)
    {
        var set = new HashSet<Guid> { start };
        var queue = new Queue<Guid>([start]);
        while (queue.Count > 0)
        {
            var at = queue.Dequeue();
            foreach (var (a, b) in decisions)
            {
                var other = a == at ? b : b == at ? a : Guid.Empty;
                if (other != Guid.Empty && set.Add(other)) queue.Enqueue(other);
            }
        }
        return set;
    }

    internal static List<Guid> Chain(Guid start, IReadOnlyDictionary<Guid, Guid> parents)
    {
        var chain = new List<Guid> { start };
        var at = start;
        while (chain.Count < MaxChainLength && parents.TryGetValue(at, out var parent) && !chain.Contains(parent))
        {
            chain.Add(parent);
            at = parent;
        }
        return chain;
    }

    public async Task<IntelPath?> PathAsync(string owner, Guid from, Guid to, CancellationToken cancellationToken = default)
    {
        await using var db = await factory.CreateDbContextAsync(cancellationToken);
        var ends = await db.IntelEntities.AsNoTracking().CountAsync(e => e.CreatedBy == owner && (e.Id == from || e.Id == to), cancellationToken);
        if (ends < (from == to ? 1 : 2)) return null;
        var facts = await db.IntelFacts.AsNoTracking().Where(f => f.CreatedBy == owner && f.ObjectId != null)
            .Select(f => new { f.SubjectId, f.Relation, Object = f.ObjectId!.Value, f.ReadId }).ToListAsync(cancellationToken);
        var sources = await db.IntelReads.AsNoTracking().Where(r => r.CreatedBy == owner).Select(r => new { r.Id, r.Source }).ToDictionaryAsync(r => r.Id, r => r.Source, cancellationToken);
        var decisions = await db.IntelMatchDecisions.AsNoTracking().Where(d => d.CreatedBy == owner && d.Same).Select(d => new { d.EntityA, d.EntityB }).ToListAsync(cancellationToken);
        var lists = (await db.IntelEntities.AsNoTracking().Where(e => e.CreatedBy == owner && e.Kind == IntelEntityKinds.List).Select(e => e.Id).ToListAsync(cancellationToken)).ToHashSet();
        var links = facts.Select(f => new GraphLink(f.SubjectId, f.Relation, f.Object, sources.TryGetValue(f.ReadId, out var s) ? s : ""))
            .Concat(decisions.Select(d => new GraphLink(d.EntityA, PersonProfiles.SamePersonRelation, d.EntityB, "Your decision")))
            .ToList();
        var path = PersonProfiles.ShortestPath(links, from, to, lists);
        if (path is null) return null;
        var ids = path.SelectMany(p => new[] { p.A, p.B }).Append(from).Distinct().ToList();
        var entities = await db.IntelEntities.AsNoTracking().Where(e => e.CreatedBy == owner && ids.Contains(e.Id)).ToDictionaryAsync(e => e.Id, cancellationToken);
        return new IntelPath(ids.Where(entities.ContainsKey).Select(id => View(entities[id])).ToList(),
            path.Select(p => new PathStep(p.A, p.Relation, p.B, p.Source)).ToList());
    }

    public async Task<IntelNoteView> AddNoteAsync(string owner, Guid entityId, string text, Guid? factId = null, CancellationToken cancellationToken = default)
    {
        text = (text ?? string.Empty).Trim();
        if (text.Length == 0) throw new ArgumentException("Write the note first.");
        if (text.Length > 2000) throw new ArgumentException("A note is at most 2,000 characters.");
        await using var db = await factory.CreateDbContextAsync(cancellationToken);
        if (!await db.IntelEntities.AnyAsync(e => e.Id == entityId && e.CreatedBy == owner, cancellationToken))
            throw new InvalidOperationException("That record isn't in your graph.");
        if (factId is { } fact && !await db.IntelFacts.AnyAsync(f => f.Id == fact && f.CreatedBy == owner, cancellationToken))
            throw new InvalidOperationException("That fact isn't in your graph.");
        var note = new IntelNote { EntityId = entityId, FactId = factId, Text = text, CreatedBy = owner, CreatedAt = time.GetUtcNow() };
        db.IntelNotes.Add(note);
        await db.SaveChangesAsync(cancellationToken);
        if (ledger is not null && factId is not null)
            await ledger.AppendAsync(owner, IntelLedgerKinds.Assessment, "Correction to a fact", JsonSerializer.Serialize(new { entityId, factId, text }), note.Id.ToString(), cancellationToken);
        return NoteView(note);
    }

    public async Task<bool> DeleteNoteAsync(string owner, Guid noteId, CancellationToken cancellationToken = default)
    {
        await using var db = await factory.CreateDbContextAsync(cancellationToken);
        var note = await db.IntelNotes.FirstOrDefaultAsync(n => n.Id == noteId && n.CreatedBy == owner, cancellationToken);
        if (note is null) return false;
        db.IntelNotes.Remove(note);
        await db.SaveChangesAsync(cancellationToken);
        return true;
    }

    public async Task<PeopleSearchResult> RerunAsync(string owner, Guid entityId, string purpose, CancellationToken cancellationToken = default)
    {
        await using var db = await factory.CreateDbContextAsync(cancellationToken);
        var entity = await db.IntelEntities.AsNoTracking().FirstOrDefaultAsync(e => e.Id == entityId && e.CreatedBy == owner, cancellationToken)
            ?? throw new InvalidOperationException("That record isn't in your graph.");
        return await people.SearchAsync(new PeopleSearchRequest(entity.Name, purpose), owner, cancellationToken);
    }

    public async Task<ProfileAnswer> AskAsync(string owner, Guid entityId, string question, CancellationToken cancellationToken = default)
    {
        question = (question ?? string.Empty).Trim();
        if (question.Length < 3) throw new ArgumentException("Type a question.");
        if (question.Length > PersonProfiles.MaxQuestionLength) throw new ArgumentException($"Keep the question under {PersonProfiles.MaxQuestionLength} characters.");
        var profile = await ProfileAsync(owner, entityId, cancellationToken) ?? throw new InvalidOperationException("That record isn't in your graph.");
        if (profile.Facts.Count == 0) return new ProfileAnswer("There's no evidence on this record to answer from.", [], false, null);
        var (system, user) = PersonProfiles.AskPrompt(profile, question);
        try
        {
            using var timeout = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
            timeout.CancelAfter(AskTimeout);
            await using var scope = scopes.CreateAsyncScope();
            var ollama = scope.ServiceProvider.GetRequiredService<IOllamaService>();
            var answer = await ollama.GenerateAsync(studio.Value.Model, system, user, timeout.Token);
            var parsed = PersonProfiles.ParseAnswer(answer, profile.Facts.Count + profile.Notes.Count(n => n.FactId is null));
            if (ledger is not null)
                await ledger.AppendAsync(owner, IntelLedgerKinds.Question, $"Asked about {Clip(profile.Person.Name, 60)}",
                    JsonSerializer.Serialize(new { entityId, question, parsed.Text, parsed.Cited }), entityId.ToString(), cancellationToken);
            return parsed;
        }
        catch (ServerAiUnavailableException)
        {
            return new ProfileAnswer(string.Empty, [], false, "No AI model is reachable right now. Try again shortly.");
        }
        catch (Exception ex) when (ex is HttpRequestException or TaskCanceledException && !cancellationToken.IsCancellationRequested)
        {
            logger.LogInformation(ex, "Profile question: the model didn't answer");
            return new ProfileAnswer(string.Empty, [], false, "The model didn't answer in time. Try again shortly.");
        }
    }

    public async Task<string> ReportAsync(string owner, Guid entityId, CancellationToken cancellationToken = default)
    {
        var profile = await ProfileAsync(owner, entityId, cancellationToken) ?? throw new InvalidOperationException("That record isn't in your graph.");
        var html = DueDiligenceReport.Html(profile, owner, time.GetUtcNow());
        if (ledger is not null)
            await ledger.AppendAsync(owner, IntelLedgerKinds.Export, $"Due-diligence report: {Clip(profile.Person.Name, 60)}", html, entityId.ToString(), cancellationToken);
        return html;
    }

    public async Task<string> ExportFollowTheMoneyAsync(string owner, Guid entityId, CancellationToken cancellationToken = default)
    {
        var profile = await ProfileAsync(owner, entityId, cancellationToken) ?? throw new InvalidOperationException("That record isn't in your graph.");
        var lines = FollowTheMoney.Export(profile);
        if (ledger is not null)
            await ledger.AppendAsync(owner, IntelLedgerKinds.Export, $"FollowTheMoney export: {Clip(profile.Person.Name, 60)}", lines, entityId.ToString(), cancellationToken);
        return lines;
    }

    public async Task<FtmImportResult> ImportFollowTheMoneyAsync(string owner, string jsonLines, CancellationToken cancellationToken = default)
    {
        if (string.IsNullOrWhiteSpace(jsonLines)) throw new ArgumentException("The file is empty.");
        var now = time.GetUtcNow();
        var batch = FollowTheMoney.Parse(jsonLines, now.Year);
        if (batch.Entities.Count == 0) return new FtmImportResult(0, 0, batch.Skipped, [.. batch.Notes, "Nothing in the file could be imported."]);
        await graph.RecordAsync(owner, new IntelReadInput(FollowTheMoney.ImportSource, null, jsonLines, now), batch.Entities, batch.Facts, cancellationToken);
        return new FtmImportResult(batch.Entities.Count, batch.Facts.Count, batch.Skipped, batch.Notes);
    }

    private static IntelEntityView View(IntelEntity e) => new(e.Id, e.Kind, e.Name, e.SourceKey, Attributes(e.AttributesJson));

    private static IntelNoteView NoteView(IntelNote n) => new(n.Id, n.EntityId, n.FactId, n.Text, n.CreatedAt);

    private static IReadOnlyDictionary<string, string> Attributes(string? json)
    {
        if (string.IsNullOrWhiteSpace(json)) return new Dictionary<string, string>();
        try { return JsonSerializer.Deserialize<Dictionary<string, string>>(json) ?? []; }
        catch (JsonException) { return new Dictionary<string, string>(); }
    }

    private static string Clip(string value, int max) => value.Length <= max ? value : value[..max];
}
