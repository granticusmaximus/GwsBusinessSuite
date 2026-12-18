using System.Globalization;
using System.Text.Json;
using System.Text.RegularExpressions;
using GwsBusinessSuite.Application.Intelligence;
using GwsBusinessSuite.Application.ThreatIntel;
using GwsBusinessSuite.Domain.Entities;
using GwsBusinessSuite.Infrastructure.Data;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Caching.Memory;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;

namespace GwsBusinessSuite.Infrastructure.Services.Intelligence;

// People search (10-12-26, intelligence plan P): public records about people in public roles.
// Since 15-12-26 it also covers people with no public role (PeopleSearchService.Records: FEC
// donors, CourtListener, ORCID, GitHub, web mentions). Public-role sources, all key-less
// government or open data: the OFAC, UK and EU sanctions lists
// (ISanctionsService), Wikidata (public figures; anyone born under 18 years ago is left out),
// SEC EDGAR insider filings (Forms 3, 4, 5; only once SecEdgar:ContactEmail is set, as the SEC
// asks), Senate LDA lobbyist registrations (lda.gov), FARA foreign-agent registrants, GLEIF for a
// named organisation, and WhatsMyName for a username. Street addresses, phone numbers and
// contacts that some of these carry are never kept or shown. Every search is logged with its
// purpose before it runs; every source answer is recorded in the searcher's graph with a
// SHA-256 of what came back.
public sealed partial class PeopleSearchService(
    HttpClient http,
    IIntelGraphService graph,
    ISanctionsService sanctions,
    IOrganisationIntelService organisations,
    IUsernamePresenceService usernames,
    IDbContextFactory<ApplicationDbContext> factory,
    IMemoryCache cache,
    IOptions<SecEdgarOptions> sec,
    TimeProvider time,
    ILogger<PeopleSearchService> logger,
    IIntelLedger? ledger = null,
    IOptions<PeopleRecordsOptions>? records = null,
    GwsBusinessSuite.Application.Abstractions.IOllamaWebSearchService? web = null,
    IFederalAwardsService? federalAwards = null) : IPeopleSearchService
{
    public const string WikidataApi = "https://www.wikidata.org/w/api.php";
    public const string EdgarSearch = "https://efts.sec.gov/LATEST/search-index";
    public const string LdaLobbyists = "https://lda.gov/api/v1/lobbyists/";
    public const string FaraActive = "https://efile.fara.gov/api/v1/Registrants/json/Active";
    private const double NameFloor = 0.75;

    // The safeguard limits (PeopleSafeguards); tests set stricter ones to prove the mechanism.
    internal int RepeatAllowance { get; init; } = PeopleSafeguards.RepeatAllowance;
    internal int MinimumReasonLength { get; init; } = PeopleSafeguards.MinimumExtraReasonLength;

    // One source's answer: the people (and organisations) it names, and the exact text it returned.
    internal sealed record Found(string Source, string? Url, string Content, IReadOnlyList<Hit> Hits, string? Note = null);

    internal sealed record Hit(string Name, string? Role, string? Organisation, string? Country, int? BirthYear, string Url,
        string? Detail, DateTimeOffset? Date, string? SourceKey, string Kind = IntelEntityKinds.Person, int? Died = null,
        IReadOnlyList<PersonPost>? Posts = null);

    public async Task<PeopleSearchResult> SearchAsync(PeopleSearchRequest request, string owner, CancellationToken cancellationToken = default)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(owner);
        var name = (request.Name ?? string.Empty).Trim();
        var purpose = (request.Purpose ?? string.Empty).Trim();
        var identifier = PersonIdentifier.Parse(name);
        if (identifier is null && (name.Length is < 3 or > 120 || NameMatcher.Normalize(name).Length < 3))
            throw new ArgumentException("Type a name of 3 to 120 characters, or an identifier such as Q42, an LEI, CIK 1214156, FARA 7810 or LDA 12345.");
        if (purpose.Length < PeopleSearchRequest.MinimumPurposeLength)
            throw new ArgumentException($"Say why you're searching (at least {PeopleSearchRequest.MinimumPurposeLength} characters). It's kept in your search log.");
        if (request.IncludeBrokerExposure && !PeopleSafeguards.IsPermissiblePurpose(request.PermissiblePurpose))
            throw new ArgumentException("Select a permissible purpose before enabling Broker Exposure Index detection.");
        if (request.IncludeBrokerExposure && PeopleSafeguards.IsLikelyMinor(request.BornTo ?? request.BornFrom, time.GetUtcNow()))
            throw new InvalidOperationException("Broker exposure detection is blocked for anyone under 18.");

        // Safeguard: the same private person searched again and again needs a fresh reason.
        var subjectKey = identifier?.Key ?? PeopleSafeguards.SubjectKey(name);
        var now = time.GetUtcNow();
        string? flag = null;
        string? extra = null;
        await using (var db = await factory.CreateDbContextAsync(cancellationToken))
        {
            var prior = (await db.IntelSearchLogs.AsNoTracking()
                    .Where(x => x.CreatedBy == owner && x.Kind == "people" && x.SubjectKey == subjectKey)
                    .Select(x => new { x.SubjectKey, x.PublicRole, x.CreatedAt })
                    .ToListAsync(cancellationToken))
                .Select(x => new PriorPeopleSearch(x.SubjectKey, x.PublicRole, x.CreatedAt))
                .ToList();
            if (PeopleSafeguards.NeedsRepeatReason(prior, subjectKey, now, RepeatAllowance))
            {
                if (!PeopleSafeguards.IsReason(request.RepeatReason, MinimumReasonLength))
                    throw new PeopleSearchReasonRequiredException(
                        $"You've searched this name {PeopleSafeguards.PriorPrivateSearches(prior, subjectKey, now)} times in the last "
                        + $"{PeopleSafeguards.RepeatWindowDays} days and found no public role. Say why you need to search again "
                        + (MinimumReasonLength > 0 ? $"(at least {MinimumReasonLength} characters)" : "") + "; it's kept in your search log.");
                flag = PeopleSafeguards.RepeatFlag;
                var repeatReason = (request.RepeatReason ?? string.Empty).Trim();
                extra = "Repeat search: " + (repeatReason.Length > 0 ? repeatReason : "(no reason given)");
            }
        }

        if (request.IncludeBrokerExposure)
        {
            flag ??= PeopleSafeguards.PhoneBrokerFlag;
            var optInLine = $"Broker Exposure Index opt-in ({PeoplePermissiblePurposes.LabelOf(request.PermissiblePurpose)})";
            extra = string.IsNullOrEmpty(extra) ? optInLine : extra + "\n" + optInLine;
        }
        var log = new IntelSearchLog
        {
            Kind = "people", Query = Clip(Describe(request), 500), Purpose = Clip(purpose, 500),
            SubjectKey = Clip(subjectKey, 200), Flag = flag, ExtraReasons = extra is null ? null : Clip(extra, 2000),
            CreatedBy = owner, CreatedAt = now
        };
        await using (var db = await factory.CreateDbContextAsync(cancellationToken))
        {
            db.IntelSearchLogs.Add(log);
            await db.SaveChangesAsync(cancellationToken);
        }
        if (ledger is not null)
            await ledger.AppendAsync(owner, IntelLedgerKinds.Search, $"People search: {log.Query}",
                JsonSerializer.Serialize(new { log.Query, log.Purpose, log.ExtraReasons }), log.Id.ToString(), cancellationToken);

        // The name as typed and up to NameVariants.MaxExtraVariants other forms of it (unit 2):
        // every source is asked under each, and a record found twice is kept once.
        var queries = identifier is null ? Queries(name, request.AlsoAs) : [];
        var tasks = new List<Task<Found>>();
        // An identifier (unit 3) fetches that one record from its own source.
        if (identifier is not null) tasks.Add(Safe(IdentifierSource(identifier), () => IdentifierAsync(identifier, cancellationToken)));
        foreach (var query in queries)
        {
            tasks.Add(Safe(PeopleSourceNames.Sanctions, () => SanctionsAsync(query, cancellationToken)));
            tasks.Add(Safe(PeopleSourceNames.Wikidata, () => WikidataAsync(query, cancellationToken)));
            tasks.Add(Safe(PeopleSourceNames.Edgar, () => EdgarAsync(query, cancellationToken)));
            tasks.Add(Safe(PeopleSourceNames.Lobbyists, () => LobbyistsAsync(query, cancellationToken)));
            tasks.Add(Safe(PeopleSourceNames.ForeignAgents, () => ForeignAgentsAsync(query, cancellationToken)));
            tasks.Add(Safe(PeopleSourceNames.FbiWanted, () => WantedAsync(query, cancellationToken)));
            tasks.Add(Safe(PeopleSourceNames.OpenAlex, () => OpenAlexAsync(query, cancellationToken)));
            tasks.Add(Safe(PeopleSourceNames.UkParliament, () => UkParliamentAsync(query, cancellationToken)));
            tasks.Add(Safe(PeopleSourceNames.UsCongress, () => UsCongressAsync(query, cancellationToken)));
            tasks.Add(Safe(PeopleSourceNames.OffshoreLeaks, () => OffshoreLeaksAsync(query, cancellationToken)));
            tasks.Add(Safe(PeopleSourceNames.Fec, () => FecAsync(query, cancellationToken)));
            tasks.Add(Safe(PeopleSourceNames.CourtListener, () => CourtListenerAsync(query, cancellationToken)));
            tasks.Add(Safe(PeopleSourceNames.Orcid, () => OrcidAsync(query, cancellationToken)));
            tasks.Add(Safe(PeopleSourceNames.GitHub, () => GitHubPeopleAsync(query, cancellationToken)));
            tasks.Add(Safe(PeopleSourceNames.WebMentions, () => WebMentionsAsync(query, cancellationToken)));
            tasks.Add(Safe(PeopleSourceNames.ProPublica990, () => ProPublica990Async(query, cancellationToken)));
            tasks.Add(Safe(PeopleSourceNames.Interpol, () => InterpolAsync(query, cancellationToken)));
            tasks.Add(Safe(PeopleSourceNames.SecFormD, () => SecFormDAsync(query, cancellationToken)));
            tasks.Add(Safe(PeopleSourceNames.FccUls, () => FccUlsAsync(query, cancellationToken)));
            tasks.Add(Safe(PeopleSourceNames.FinraBrokerCheck, () => FinraBrokerCheckAsync(query, cancellationToken)));
            if (!string.IsNullOrWhiteSpace(RecordsCfg?.GoogleFactCheckApiKey))
                tasks.Add(Safe(PeopleSourceNames.FactCheck, () => FactCheckAsync(query, cancellationToken)));
            if (!string.IsNullOrWhiteSpace(RecordsCfg?.UkCompaniesHouseApiKey))
                tasks.Add(Safe(PeopleSourceNames.UkCompaniesHouse, () => UkCompaniesHouseAsync(query, cancellationToken)));
        }
        if (!string.IsNullOrWhiteSpace(request.Organisation))
        {
            tasks.Add(Safe(PeopleSourceNames.Gleif, () => OrganisationAsync(request.Organisation.Trim(), cancellationToken)));
            if (federalAwards is not null)
                tasks.Add(Safe(PeopleSourceNames.UsaSpending, () => UsaSpendingOrgAsync(request.Organisation.Trim(), cancellationToken)));
        }
        var found = await Task.WhenAll(tasks);

        var records = new List<PersonRecord>();
        var counts = new Dictionary<string, (HashSet<Guid> People, string? Note)>(StringComparer.Ordinal);
        foreach (var answer in found)
        {
            var kept = identifier is not null ? answer.Hits.ToList() : answer.Hits.Where(h => queries.Any(q => Fits(h, q, request))).ToList();
            if (!counts.TryGetValue(answer.Source, out var count)) counts[answer.Source] = count = ([], answer.Note);
            else if (count.Note is null && answer.Note is not null) counts[answer.Source] = count = (count.People, answer.Note);
            if (kept.Count == 0) continue;
            var recorded = await RecordAsync(owner, answer, kept, cancellationToken);
            foreach (var record in recorded.Where(r => records.All(x => x.EntityId != r.EntityId || x.Source != r.Source)))
            {
                records.Add(record);
                if (kept.FirstOrDefault(h => h.Name == record.Name)?.Kind is null or IntelEntityKinds.Person) count.People.Add(record.EntityId);
            }
        }
        var sources = counts.Select(c => new PeopleSearchSource(c.Key, c.Value.People.Count, c.Value.Note)).ToList();

        // Safeguard: a username check reaches a person's own accounts, so it runs on its own only
        // for someone with a public role; for anyone else it waits for a further reason.
        var publicRole = identifier is not null
            ? records.Any(r => PeopleSafeguards.PublicRoleSources.Contains(r.Source))
            : queries.Any(q => PeopleSafeguards.HasPublicRole(records, q));
        IReadOnlyList<UsernameSiteHit> accounts = [];
        string? accountsNote = null;
        var accountsNeedReason = false;
        if (!string.IsNullOrWhiteSpace(request.Username))
        {
            if (publicRole)
            {
                (accounts, accountsNote) = await AccountsAsync(request.Username, cancellationToken);
                await RecordAccountsAsync(owner, records, accounts, cancellationToken);
            }
            else
            {
                accountsNeedReason = true;
                accountsNote = "No public role was found for this name, so it's treated as a private person: the username check needs a further reason.";
            }
        }

        var ordered = records
            .OrderByDescending(r => r.Source is "GLEIF" or PeopleSourceNames.UsaSpending || queries.Count == 0 ? 0 : queries.Max(q => NameMatcher.Compare(q, r.Name).Score))
            .ThenBy(r => r.Source, StringComparer.Ordinal)
            .ToList();
        var people = ordered.Where(r => r.Source is not ("GLEIF" or PeopleSourceNames.UsaSpending)).ToList();
        var resolverRecords = people
            .GroupBy(r => r.EntityId)
            .Select(g => new ResolverRecord(g.Key, IntelEntityKinds.Person, g.First().Name, g.First().Source, g.First().SourceKey,
                g.Select(r => r.BirthYear).FirstOrDefault(y => y is not null), g.Select(r => r.Country).FirstOrDefault(c => c is not null),
                g.Select(r => r.Organisation).OfType<string>().Distinct().ToList()))
            .ToList();
        var decided = await graph.DecisionsAsync(owner, resolverRecords.Select(r => r.EntityId).ToList(), cancellationToken);
        var candidates = EntityResolver.Candidates(resolverRecords, decided);

        // Passive broker-index sighting detection from SearXNG metadata already fetched (zero broker scraping).
        IReadOnlyList<BrokerSighting> brokerSightings = [];
        var anyMinor = people.Any(p => PeopleSafeguards.IsLikelyMinor(p.BirthYear, now));
        if (request.IncludeBrokerExposure && !anyMinor)
        {
            var rawWebResults = new List<GwsBusinessSuite.Application.Abstractions.OllamaWebSearchResult>();
            foreach (var webAnswer in found.Where(f => f.Source == PeopleSourceNames.WebMentions && !string.IsNullOrWhiteSpace(f.Content)))
            {
                try
                {
                    var deserialized = JsonSerializer.Deserialize<List<GwsBusinessSuite.Application.Abstractions.OllamaWebSearchResult>>(webAnswer.Content);
                    if (deserialized is not null) rawWebResults.AddRange(deserialized);
                }
                catch (JsonException) { }
            }
            if (rawWebResults.Count > 0)
                brokerSightings = ExtractBrokerSightings(rawWebResults, name);
        }

        var secondDegree = await CheckSecondDegreeExposureAsync(ordered, cancellationToken);
        var riskSummary = PersonRiskMatrix.Evaluate(ordered, secondDegree, brokerSightings);

        await using (var db = await factory.CreateDbContextAsync(cancellationToken))
        {
            var row = await db.IntelSearchLogs.FirstAsync(x => x.Id == log.Id, cancellationToken);
            row.ResultCount = people.Count;
            row.PublicRole = publicRole;
            await db.SaveChangesAsync(cancellationToken);
        }
        return new PeopleSearchResult(log.Id, ordered, candidates, sources, accounts, accountsNote, publicRole, accountsNeedReason,
            brokerSightings, secondDegree, riskSummary);
    }

    // The owner's own recent purposes, newest first, for one-click reuse (unit 2).
    public async Task<IReadOnlyList<string>> RecentPurposesAsync(string owner, int limit = 5, CancellationToken cancellationToken = default)
    {
        await using var db = await factory.CreateDbContextAsync(cancellationToken);
        var rows = await db.IntelSearchLogs.AsNoTracking().Where(x => x.CreatedBy == owner && x.Kind == "people")
            .Select(x => new { x.Purpose, x.CreatedAt }).ToListAsync(cancellationToken);
        return rows.OrderByDescending(x => x.CreatedAt.UtcTicks)
            .Select(x => x.Purpose.Trim())
            .Where(p => p.Length >= PeopleSearchRequest.MinimumPurposeLength)
            .Distinct(StringComparer.OrdinalIgnoreCase)
            .Take(Math.Clamp(limit, 1, 20))
            .ToList();
    }

    // The name typed first, then each chosen form not already covered, at most MaxExtraVariants.
    internal static IReadOnlyList<string> Queries(string name, IReadOnlyList<string>? alsoAs)
    {
        var queries = new List<string> { name };
        var keys = new HashSet<string>(StringComparer.Ordinal) { PeopleSafeguards.SubjectKey(name) };
        foreach (var form in alsoAs ?? [])
        {
            var text = (form ?? string.Empty).Trim();
            if (text.Length is < 3 or > 120 || queries.Count > NameVariants.MaxExtraVariants) continue;
            if (keys.Add(PeopleSafeguards.SubjectKey(text)) || NameVariants.ScriptLanguage(name) is not null) queries.Add(text);
        }
        return queries.Distinct(StringComparer.Ordinal).Take(NameVariants.MaxExtraVariants + 1).ToList();
    }

    public async Task<PeopleAccountsResult> CheckAccountsAsync(string owner, Guid searchId, string username, string reason, CancellationToken cancellationToken = default)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(owner);
        if (string.IsNullOrWhiteSpace(username)) throw new ArgumentException("Type the username to check.");
        reason = (reason ?? string.Empty).Trim();
        if (!PeopleSafeguards.IsReason(reason, MinimumReasonLength))
            throw new ArgumentException($"Say why you need this person's accounts (at least {MinimumReasonLength} characters). It's kept in your search log.");
        if (reason.Length == 0) reason = "(no reason given)";
        await using (var db = await factory.CreateDbContextAsync(cancellationToken))
        {
            var row = await db.IntelSearchLogs.FirstOrDefaultAsync(x => x.Id == searchId && x.CreatedBy == owner && x.Kind == "people", cancellationToken)
                ?? throw new InvalidOperationException("That search isn't one of yours.");
            var line = $"Username check ({username.Trim()}): {reason.Trim()}";
            row.ExtraReasons = Clip(string.IsNullOrEmpty(row.ExtraReasons) ? line : row.ExtraReasons + "\n" + line, 2000);
            row.Flag ??= PeopleSafeguards.PrivateReasonFlag;
            await db.SaveChangesAsync(cancellationToken);
        }
        if (ledger is not null)
            await ledger.AppendAsync(owner, IntelLedgerKinds.Search, $"Username check on a private person: {Clip(username.Trim(), 40)}",
                JsonSerializer.Serialize(new { searchId, username = username.Trim(), reason = reason.Trim() }), searchId.ToString(), cancellationToken);
        var (accounts, note) = await AccountsAsync(username, cancellationToken);
        return new PeopleAccountsResult(accounts, note);
    }

    public async Task<PeopleHoldings> HoldingsAsync(string owner, string name, CancellationToken cancellationToken = default)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(owner);
        var wanted = (name ?? string.Empty).Trim();
        if (NameMatcher.Normalize(wanted).Length < 3) throw new ArgumentException("Type a name of 3 or more characters.");
        var subjectKey = PeopleSafeguards.SubjectKey(wanted);
        await using var db = await factory.CreateDbContextAsync(cancellationToken);
        var people = (await db.IntelEntities.AsNoTracking().Where(x => x.CreatedBy == owner && x.Kind == IntelEntityKinds.Person).ToListAsync(cancellationToken))
            .Where(e => NameMatcher.Compare(wanted, e.Name).Score >= HoldingsNameScore)
            .OrderBy(e => e.Name, StringComparer.Ordinal)
            .ToList();
        var ids = people.Select(e => e.Id).ToList();
        var facts = await db.IntelFacts.AsNoTracking()
            .Where(f => f.CreatedBy == owner && (ids.Contains(f.SubjectId) || (f.ObjectId != null && ids.Contains(f.ObjectId.Value))))
            .ToListAsync(cancellationToken);
        var readIds = facts.Select(f => f.ReadId).Distinct().ToList();
        var reads = await db.IntelReads.AsNoTracking().Where(r => r.CreatedBy == owner && readIds.Contains(r.Id)).ToDictionaryAsync(r => r.Id, cancellationToken);
        var otherIds = facts.SelectMany(f => new[] { f.SubjectId, f.ObjectId ?? Guid.Empty }).Where(g => g != Guid.Empty && !ids.Contains(g)).Distinct().ToList();
        var others = await db.IntelEntities.AsNoTracking().Where(x => x.CreatedBy == owner && otherIds.Contains(x.Id)).ToDictionaryAsync(x => x.Id, x => x.Name, cancellationToken);
        var names = people.ToDictionary(e => e.Id, e => e.Name);
        string? NameOf(Guid id) => names.TryGetValue(id, out var n) ? n : others.TryGetValue(id, out var o) ? o : null;

        var held = people.Select(e => new PeopleHeldEntity(e.Id, e.Kind, e.Name, e.SourceKey, AttributesOf(e.AttributesJson),
                facts.Where(f => f.SubjectId == e.Id || f.ObjectId == e.Id)
                    .Where(f => reads.ContainsKey(f.ReadId))
                    .OrderBy(f => f.LearnedAt.UtcTicks)
                    .Select(f => new PeopleHeldFact(f.Relation, f.Value, NameOf(f.SubjectId == e.Id ? f.ObjectId ?? Guid.Empty : f.SubjectId),
                        reads[f.ReadId].Source, reads[f.ReadId].Url, reads[f.ReadId].ContentSha256, f.LearnedAt))
                    .ToList()))
            .ToList();
        var searches = (await db.IntelSearchLogs.AsNoTracking().Where(x => x.CreatedBy == owner && x.Kind == "people").ToListAsync(cancellationToken))
            .Where(x => x.SubjectKey == subjectKey || NameMatcher.Compare(wanted, x.Query.Split(" · ")[0]).Score >= HoldingsNameScore)
            .OrderByDescending(x => x.CreatedAt.UtcTicks)
            .Select(x => new PeopleSearchLogView(x.Id, x.Query, x.Purpose, x.ResultCount, x.CreatedAt, x.PublicRole, x.Flag))
            .ToList();
        var holdings = new PeopleHoldings(wanted, time.GetUtcNow(), held, searches);
        if (ledger is not null)
            await ledger.AppendAsync(owner, IntelLedgerKinds.Export, $"Exported what you hold about {Clip(wanted, 80)}",
                JsonSerializer.Serialize(new { wanted, entities = held.Count, searches = searches.Count }), null, cancellationToken);
        return holdings;
    }

    private const double HoldingsNameScore = 0.85;

    private static IReadOnlyDictionary<string, string> AttributesOf(string? json)
    {
        if (string.IsNullOrWhiteSpace(json)) return new Dictionary<string, string>();
        try { return JsonSerializer.Deserialize<Dictionary<string, string>>(json) ?? new Dictionary<string, string>(); }
        catch (JsonException) { return new Dictionary<string, string>(); }
    }

    private async Task RecordAccountsAsync(string owner, IReadOnlyList<PersonRecord> records, IReadOnlyList<UsernameSiteHit> accounts, CancellationToken ct)
    {
        var subject = records.FirstOrDefault(r => r.Source != PeopleSourceNames.Gleif);
        if (subject is null || accounts.Count == 0) return;
        await graph.RecordAsync(owner, new IntelReadInput(PeopleSourceNames.Usernames, null, JsonSerializer.Serialize(accounts), time.GetUtcNow()),
            [new IntelEntityInput("p", IntelEntityKinds.Person, subject.Name, subject.SourceKey, IdentityKey: Identity(subject.Source, subject.SourceKey, subject.Name))],
            accounts.Select(a => new IntelFactInput("p", "has_account", Value: a.Url, Confidence: 0.5)).ToList(), ct);
    }

    public async Task<IReadOnlyList<PeopleSearchLogView>> HistoryAsync(string owner, int limit = 50, CancellationToken cancellationToken = default)
    {
        await using var db = await factory.CreateDbContextAsync(cancellationToken);
        var rows = await db.IntelSearchLogs.AsNoTracking().Where(x => x.CreatedBy == owner && x.Kind == "people").ToListAsync(cancellationToken);
        return rows.OrderByDescending(x => x.CreatedAt).Take(Math.Clamp(limit, 1, 500))
            .Select(x => new PeopleSearchLogView(x.Id, x.Query, x.Purpose, x.ResultCount, x.CreatedAt, x.PublicRole, x.Flag)).ToList();
    }

    // The names a source returned are kept only when they could be the person asked about, and
    // fit what else was asked (born between, country). Organisations from GLEIF always stay.
    internal static bool Fits(Hit hit, string name, PeopleSearchRequest request)
    {
        if (hit.Kind != IntelEntityKinds.Person) return true;
        if (NameMatcher.Compare(name, hit.Name).Score < NameFloor) return false;
        if (hit.BirthYear is { } year && (year < (request.BornFrom ?? int.MinValue) || year > (request.BornTo ?? int.MaxValue))) return false;
        if (!string.IsNullOrWhiteSpace(request.Country) && hit.Country is { } country
            && !country.Contains(request.Country.Trim(), StringComparison.OrdinalIgnoreCase)) return false;
        return true;
    }

    private async Task<IReadOnlyList<PersonRecord>> RecordAsync(string owner, Found answer, IReadOnlyList<Hit> hits, CancellationToken ct)
    {
        var entities = new List<IntelEntityInput>();
        var facts = new List<IntelFactInput>();
        for (var i = 0; i < hits.Count; i++)
        {
            var hit = hits[i];
            var key = "h" + i.ToString(CultureInfo.InvariantCulture);
            var attributes = new Dictionary<string, string>();
            if (hit.BirthYear is { } year) attributes["born"] = year.ToString(CultureInfo.InvariantCulture);
            if (hit.Died is { } died) attributes["died"] = died.ToString(CultureInfo.InvariantCulture);
            if (hit.Country is { } country) attributes["country"] = country;
            entities.Add(new IntelEntityInput(key, hit.Kind, hit.Name, hit.SourceKey, attributes,
                hit.Kind == IntelEntityKinds.Person ? Identity(answer.Source, hit.SourceKey, hit.Name) : hit.SourceKey));
            if (hit.Role is { } role) facts.Add(new IntelFactInput(key, "role", Value: role, ValidFrom: hit.Date));
            if (hit.Detail is { } detail) facts.Add(new IntelFactInput(key, "described_as", Value: detail));
            if (hit.Organisation is { } organisation && hit.Kind == IntelEntityKinds.Person)
            {
                var orgKey = key + "o";
                entities.Add(new IntelEntityInput(orgKey, answer.Source == "Sanctions lists" ? IntelEntityKinds.List : IntelEntityKinds.Organisation, organisation));
                facts.Add(new IntelFactInput(key, answer.Source == "Sanctions lists" ? "listed_on" : "connected_to", orgKey, hit.Role, ValidFrom: hit.Date));
            }
            var p = 0;
            foreach (var post in hit.Posts ?? [])
            {
                var postKey = key + "p" + (p++).ToString(CultureInfo.InvariantCulture);
                entities.Add(new IntelEntityInput(postKey, IntelEntityKinds.Organisation, post.Title));
                facts.Add(new IntelFactInput(key, post.Kind == PersonPost.Office ? "held_office" : "employed_by", postKey, post.Years is { Length: > 0 } y ? y : null,
                    ValidFrom: StartOfYear(post.From), ValidTo: StartOfYear(post.To)));
            }
        }
        var recorded = await graph.RecordAsync(owner, new IntelReadInput(answer.Source, answer.Url, answer.Content, time.GetUtcNow()), entities, facts, ct);
        return hits.Select((hit, i) => new PersonRecord(recorded.Entities["h" + i.ToString(CultureInfo.InvariantCulture)], answer.Source, hit.Name,
                hit.Role, hit.Organisation, hit.Country, hit.BirthYear, hit.Url, hit.Detail, hit.Date, hit.SourceKey, recorded.ReadId, recorded.ContentSha256, hit.Died, hit.Posts))
            .ToList();
    }

    private static DateTimeOffset? StartOfYear(int? year) =>
        year is >= 1 and <= 9999 ? new DateTimeOffset(year.Value, 1, 1, 0, 0, 0, TimeSpan.Zero) : null;

    private static string Identity(string source, string? sourceKey, string name) =>
        source.ToLowerInvariant().Replace(' ', '-') + ":" + (sourceKey ?? NameMatcher.Normalize(name));

    // ---- Sources ----

    private static string IdentifierSource(PersonIdentifierMatch id) => id.Kind switch
    {
        PersonIdentifier.Wikidata => PeopleSourceNames.Wikidata,
        PersonIdentifier.Lei => PeopleSourceNames.Gleif,
        PersonIdentifier.Cik => PeopleSourceNames.Edgar,
        PersonIdentifier.Fara => PeopleSourceNames.ForeignAgents,
        _ => PeopleSourceNames.Lobbyists
    };

    // The one record an identifier names (unit 3).
    private async Task<Found> IdentifierAsync(PersonIdentifierMatch id, CancellationToken ct)
    {
        switch (id.Kind)
        {
            case PersonIdentifier.Wikidata:
            {
                var url = $"{WikidataApi}?action=wbgetentities&format=json&languages=en|mul&props=labels|descriptions|claims&ids={id.Value}";
                var body = await http.GetStringAsync(url, ct);
                var people = ParseWikidataPeople(body, time.GetUtcNow().Year);
                people = await LabelWikidataAsync(people, ct);
                return new Found(PeopleSourceNames.Wikidata, url, body, people,
                    people.Count == 0 ? $"{id.Value} isn't a person on Wikidata (or is someone under 18)." : null);
            }
            case PersonIdentifier.Lei:
            {
                var found = await OrganisationAsync(id.Value, ct);
                var exact = found.Hits.Where(h => h.SourceKey == "lei:" + id.Value).ToList();
                return found with { Hits = exact, Note = exact.Count == 0 ? $"GLEIF has no record for LEI {id.Value}." : found.Note };
            }
            case PersonIdentifier.Cik:
                return await EdgarFilerAsync(id.Value, ct);
            case PersonIdentifier.Fara:
            {
                var body = await FaraListAsync(ct);
                var hits = ParseForeignAgents(body, null).Where(h => h.SourceKey == "fara:" + id.Value).ToList();
                return new Found(PeopleSourceNames.ForeignAgents, FaraActive, body, hits,
                    hits.Count == 0 ? $"No active FARA registration {id.Value}." : null);
            }
            default:
            {
                var url = $"{LdaLobbyists}{id.Value}/";
                using var response = await http.GetAsync(url, ct);
                if (response.StatusCode == System.Net.HttpStatusCode.NotFound)
                    return new Found(PeopleSourceNames.Lobbyists, url, string.Empty, [], $"No Senate LDA lobbyist {id.Value}.");
                response.EnsureSuccessStatusCode();
                var body = await response.Content.ReadAsStringAsync(ct);
                return new Found(PeopleSourceNames.Lobbyists, url, body, ParseLobbyists("{\"results\":[" + body + "]}"));
            }
        }
    }

    public const string EdgarSubmissions = "https://data.sec.gov/submissions/CIK";
    public const string FbiWantedApi = "https://api.fbi.gov/wanted/v1/list";

    // The FBI's public wanted posters (unit 4). Posters about victims (missing people, kidnappings,
    // ViCAP) are left out; of a poster only the name, subjects, link and date are kept, never the
    // description, physical details, images or places.
    private async Task<Found> WantedAsync(string name, CancellationToken ct)
    {
        var url = $"{FbiWantedApi}?title={Uri.EscapeDataString(name)}&pageSize=20";
        var body = await http.GetStringAsync(url, ct);
        return new Found(PeopleSourceNames.FbiWanted, url, body, ParseWanted(body));
    }

    private static readonly HashSet<string> WantedPosters = new(StringComparer.OrdinalIgnoreCase)
    {
        "default", "ten", "terrorist", "law-enforcement-assistance", "ecap"
    };

    internal static List<Hit> ParseWanted(string json)
    {
        using var doc = JsonDocument.Parse(json);
        if (!doc.RootElement.TryGetProperty("items", out var items) || items.ValueKind != JsonValueKind.Array) return [];
        var hits = new List<Hit>();
        foreach (var item in items.EnumerateArray())
        {
            string? S(string p) => item.TryGetProperty(p, out var v) && v.ValueKind == JsonValueKind.String ? v.GetString() : null;
            var title = S("title")?.Trim();
            var url = S("url");
            if (string.IsNullOrEmpty(title) || url is null || !url.StartsWith("https://www.fbi.gov/", StringComparison.Ordinal)) continue;
            if (S("poster_classification") is { } poster && !WantedPosters.Contains(poster)) continue;
            if (string.Equals(S("person_classification"), "Victim", StringComparison.OrdinalIgnoreCase)) continue;
            var subjects = item.TryGetProperty("subjects", out var subj) && subj.ValueKind == JsonValueKind.Array
                ? string.Join(", ", subj.EnumerateArray().Select(x => x.GetString()).OfType<string>())
                : null;
            DateTimeOffset? published = DateTimeOffset.TryParse(S("publication"), CultureInfo.InvariantCulture, DateTimeStyles.AssumeUniversal, out var d) ? d : null;
            hits.Add(new Hit(TitleCase(title), "Wanted by the FBI" + (string.IsNullOrEmpty(subjects) ? "" : $" ({subjects})"), null, null, null,
                url, null, published, S("uid") is { } uid ? "fbi:" + uid : url));
        }
        return hits;
    }

    // An SEC filer by CIK: its name and the insider forms (3, 4, 5) it has filed. The SEC record's
    // addresses and phone number are never kept.
    private async Task<Found> EdgarFilerAsync(string cik, CancellationToken ct)
    {
        var contact = sec.Value.ContactEmail?.Trim();
        if (string.IsNullOrEmpty(contact) || !contact.Contains('@'))
            return new Found(PeopleSourceNames.Edgar, null, string.Empty, [], "The SEC asks automated requests to name a contact. Set SecEdgar__ContactEmail to look up a CIK.");
        var url = $"{EdgarSubmissions}{cik}.json";
        using var request = new HttpRequestMessage(HttpMethod.Get, url);
        request.Headers.UserAgent.Clear();
        request.Headers.TryAddWithoutValidation("User-Agent", $"GwsBusinessSuite ThreatIntel {contact}");
        using var response = await http.SendAsync(request, ct);
        if (response.StatusCode == System.Net.HttpStatusCode.NotFound)
            return new Found(PeopleSourceNames.Edgar, url, string.Empty, [], $"The SEC has no filer with CIK {cik}.");
        response.EnsureSuccessStatusCode();
        var body = await response.Content.ReadAsStringAsync(ct);
        return new Found(PeopleSourceNames.Edgar, url, body, ParseEdgarFiler(body, cik));
    }

    internal static List<Hit> ParseEdgarFiler(string json, string cik)
    {
        using var doc = JsonDocument.Parse(json);
        var root = doc.RootElement;
        var name = root.TryGetProperty("name", out var n) ? n.GetString() : null;
        if (string.IsNullOrWhiteSpace(name)) return [];
        int insider = 0;
        DateTimeOffset? latest = null;
        if (root.TryGetProperty("filings", out var filings) && filings.TryGetProperty("recent", out var recent)
            && recent.TryGetProperty("form", out var forms) && recent.TryGetProperty("filingDate", out var dates))
        {
            var formList = forms.EnumerateArray().Select(f => f.GetString() ?? string.Empty).ToList();
            var dateList = dates.EnumerateArray().Select(d => d.GetString() ?? string.Empty).ToList();
            for (var i = 0; i < formList.Count && i < dateList.Count; i++)
            {
                if (formList[i] is not ("3" or "4" or "5" or "3/A" or "4/A" or "5/A")) continue;
                insider++;
                if (DateTimeOffset.TryParse(dateList[i], CultureInfo.InvariantCulture, DateTimeStyles.AssumeUniversal, out var d) && (latest is null || d > latest)) latest = d;
            }
        }
        var trimmed = cik.TrimStart('0');
        return [new Hit(name.Trim(), insider > 0 ? "Company insider (SEC Forms 3, 4, 5)" : "SEC filer", null, null, null,
            $"https://www.sec.gov/cgi-bin/browse-edgar?action=getcompany&CIK={cik}&type=4",
            insider > 0 ? $"{insider} insider filing{(insider == 1 ? "" : "s")} in the SEC's recent list" : null, latest, "CIK " + cik)];
    }

    private async Task<Found> SanctionsAsync(string name, CancellationToken ct)
    {
        var matches = await sanctions.SearchAsync(name, ct);
        var people = matches.Where(m => m.Type is null || Regex.IsMatch(m.Type, "individual|person", RegexOptions.IgnoreCase))
            .Select(m => new Hit(m.Name, "Sanctioned" + (m.Programme is { Length: > 0 } p ? $" ({p})" : string.Empty), m.List, null, null, m.Url,
                m.ExactName ? "Exact name on the list" : "Similar name on the list; only the list's identifiers settle who is meant", null, m.Reference))
            .ToList();
        return new Found("Sanctions lists", null, JsonSerializer.Serialize(matches), people);
    }

    private async Task<Found> WikidataAsync(string name, CancellationToken ct)
    {
        // A name in another script is looked up among that language's labels and aliases (unit 2).
        var language = NameVariants.ScriptLanguage(name) ?? "en";
        var searchUrl = $"{WikidataApi}?action=wbsearchentities&format=json&language={language}&uselang=en&type=item&limit=10&search={Uri.EscapeDataString(name)}";
        var search = await http.GetStringAsync(searchUrl, ct);
        var ids = ParseWikidataSearch(search);
        if (ids.Count == 0) return new Found("Wikidata", searchUrl, search, []);
        var entitiesUrl = $"{WikidataApi}?action=wbgetentities&format=json&languages=en|mul&props=labels|descriptions|claims&ids={string.Join('|', ids)}";
        var entities = await http.GetStringAsync(entitiesUrl, ct);
        var people = ParseWikidataPeople(entities, time.GetUtcNow().Year);
        people = await LabelWikidataAsync(people, ct);
        return new Found("Wikidata", entitiesUrl, entities, people);
    }

    // Countries, offices and employers arrive as Q-ids: one labels request per 50 (the API's cap)
    // turns them into names. One with no label is dropped rather than shown as a bare id.
    private async Task<List<Hit>> LabelWikidataAsync(List<Hit> people, CancellationToken ct)
    {
        var ids = people.SelectMany(p => (p.Posts ?? []).Select(x => x.Title).Prepend(p.Country ?? string.Empty))
            .Where(id => id.Length > 0).Distinct(StringComparer.Ordinal).Take(150).ToList();
        if (ids.Count == 0) return people;
        var labels = new Dictionary<string, string>(StringComparer.Ordinal);
        foreach (var chunk in ids.Chunk(50))
            foreach (var (id, label) in ParseWikidataLabels(await http.GetStringAsync(
                $"{WikidataApi}?action=wbgetentities&format=json&languages=en|mul&props=labels&ids={string.Join('|', chunk)}", ct)))
                labels[id] = label;
        return ApplyWikidataLabels(people, labels);
    }

    internal static List<Hit> ApplyWikidataLabels(List<Hit> people, IReadOnlyDictionary<string, string> labels) =>
        people.Select(p => p with
        {
            Country = p.Country is { } c && labels.TryGetValue(c, out var country) ? country : null,
            Posts = p.Posts is null ? null : p.Posts.Where(x => labels.ContainsKey(x.Title)).Select(x => x with { Title = labels[x.Title] }).ToList(),
        }).ToList();

    internal static IReadOnlyList<string> ParseWikidataSearch(string json)
    {
        using var doc = JsonDocument.Parse(json);
        if (!doc.RootElement.TryGetProperty("search", out var search) || search.ValueKind != JsonValueKind.Array) return [];
        return search.EnumerateArray().Select(x => x.TryGetProperty("id", out var id) ? id.GetString() : null)
            .OfType<string>().Where(id => Regex.IsMatch(id, "^Q[0-9]+$")).ToList();
    }

    // Humans only (P31 = Q5). Born under 18 years ago: left out. Country is the Q-id of the
    // latest citizenship (P27) until its label is looked up.
    internal static List<Hit> ParseWikidataPeople(string json, int currentYear)
    {
        using var doc = JsonDocument.Parse(json);
        var hits = new List<Hit>();
        if (!doc.RootElement.TryGetProperty("entities", out var entities) || entities.ValueKind != JsonValueKind.Object) return hits;
        foreach (var entity in entities.EnumerateObject())
        {
            var e = entity.Value;
            if (!Claims(e, "P31").Any(v => v == "Q5")) continue;
            var label = Text(e, "labels");
            if (label is null) continue;
            var born = Year(e, "P569");
            if (born is { } year && year > currentYear - 18) continue;
            var posts = Posts(e, "P39", PersonPost.Office).Concat(Posts(e, "P108", PersonPost.Employer)).ToList();
            hits.Add(new Hit(label, posts.Any(x => x.Kind == PersonPost.Office) ? "Holds or held public office (Wikidata)" : "Public figure (Wikidata)",
                null, Claims(e, "P27").LastOrDefault(), born, $"https://www.wikidata.org/wiki/{entity.Name}", Text(e, "descriptions"), null, entity.Name,
                Died: Year(e, "P570"), Posts: posts.Count == 0 ? null : posts));
        }
        return hits;
    }

    internal static Dictionary<string, string> ParseWikidataLabels(string json)
    {
        using var doc = JsonDocument.Parse(json);
        var labels = new Dictionary<string, string>(StringComparer.Ordinal);
        if (!doc.RootElement.TryGetProperty("entities", out var entities)) return labels;
        foreach (var entity in entities.EnumerateObject())
            if (Text(entity.Value, "labels") is { } label) labels[entity.Name] = label;
        return labels;
    }

    // The year of a time statement (birth P569, death P570); the rest of the date isn't kept.
    private static int? Year(JsonElement entity, string property)
    {
        PeopleSafeguards.EnsureWikidataProperty(property);
        if (!entity.TryGetProperty("claims", out var claims) || !claims.TryGetProperty(property, out var list)) return null;
        foreach (var claim in list.EnumerateArray())
        {
            if (claim.TryGetProperty("mainsnak", out var snak) && snak.TryGetProperty("datavalue", out var dv)
                && dv.TryGetProperty("value", out var value) && value.ValueKind == JsonValueKind.Object && value.TryGetProperty("time", out var t)
                && Regex.Match(t.GetString() ?? string.Empty, @"^[+-](\d{4})") is { Success: true } m)
                return int.Parse(m.Groups[1].Value, CultureInfo.InvariantCulture);
        }
        return null;
    }

    // Offices (P39) or employers (P108), newest first, at most MaxPosts: each its Q-id (labelled
    // later) and the start and end years from its qualifiers, when Wikidata has them.
    internal const int MaxPosts = 12;

    private static IEnumerable<PersonPost> Posts(JsonElement entity, string property, string kind)
    {
        PeopleSafeguards.EnsureWikidataProperty(property);
        if (!entity.TryGetProperty("claims", out var claims) || !claims.TryGetProperty(property, out var list)) return [];
        var posts = new List<PersonPost>();
        foreach (var claim in list.EnumerateArray())
        {
            if (!claim.TryGetProperty("mainsnak", out var snak) || !snak.TryGetProperty("datavalue", out var dv)
                || !dv.TryGetProperty("value", out var value) || value.ValueKind != JsonValueKind.Object
                || !value.TryGetProperty("id", out var id) || id.GetString() is not { } qid || !Regex.IsMatch(qid, "^Q[0-9]+$")) continue;
            posts.Add(new PersonPost(qid, kind, QualifierYear(claim, "P580"), QualifierYear(claim, "P582")));
        }
        return posts.DistinctBy(p => (p.Title, p.From)).OrderByDescending(p => p.To is null).ThenByDescending(p => p.To ?? p.From ?? 0).Take(MaxPosts);
    }

    private static int? QualifierYear(JsonElement claim, string property)
    {
        PeopleSafeguards.EnsureWikidataProperty(property);
        if (!claim.TryGetProperty("qualifiers", out var q) || !q.TryGetProperty(property, out var list) || list.ValueKind != JsonValueKind.Array) return null;
        foreach (var snak in list.EnumerateArray())
            if (snak.TryGetProperty("datavalue", out var dv) && dv.TryGetProperty("value", out var value) && value.ValueKind == JsonValueKind.Object
                && value.TryGetProperty("time", out var t) && Regex.Match(t.GetString() ?? string.Empty, @"^\+(\d{4})") is { Success: true } m)
                return int.Parse(m.Groups[1].Value, CultureInfo.InvariantCulture);
        return null;
    }

    private static IEnumerable<string> Claims(JsonElement entity, string property)
    {
        PeopleSafeguards.EnsureWikidataProperty(property);
        if (!entity.TryGetProperty("claims", out var claims) || !claims.TryGetProperty(property, out var list)) yield break;
        foreach (var claim in list.EnumerateArray())
            if (claim.TryGetProperty("mainsnak", out var snak) && snak.TryGetProperty("datavalue", out var dv)
                && dv.TryGetProperty("value", out var value) && value.ValueKind == JsonValueKind.Object && value.TryGetProperty("id", out var id))
                yield return id.GetString() ?? string.Empty;
    }

    // English, else the language-neutral "mul" label Wikidata now keeps many names under (Q42 has
    // no "en" label at all, 11-12-26).
    private static string? Text(JsonElement entity, string property)
    {
        if (!entity.TryGetProperty(property, out var map) || map.ValueKind != JsonValueKind.Object) return null;
        foreach (var language in new[] { "en", "mul" })
            if (map.TryGetProperty(language, out var label) && label.TryGetProperty("value", out var v) && v.GetString() is { Length: > 0 } text)
                return text;
        return null;
    }

    private async Task<Found> EdgarAsync(string name, CancellationToken ct)
    {
        var contact = sec.Value.ContactEmail?.Trim();
        if (string.IsNullOrEmpty(contact) || !contact.Contains('@'))
            return new Found("SEC EDGAR", null, string.Empty, [], "The SEC asks automated requests to name a contact. Set SecEdgar__ContactEmail to search insider filings.");
        var url = $"{EdgarSearch}?q={Uri.EscapeDataString($"\"{name}\"")}&forms=3,4,5";
        using var request = new HttpRequestMessage(HttpMethod.Get, url);
        request.Headers.UserAgent.Clear();
        request.Headers.TryAddWithoutValidation("User-Agent", $"GwsBusinessSuite ThreatIntel {contact}");
        using var response = await http.SendAsync(request, ct);
        response.EnsureSuccessStatusCode();
        var body = await response.Content.ReadAsStringAsync(ct);
        return new Found("SEC EDGAR", url, body, ParseEdgarInsiders(body, name));
    }

    // Full-text hits on Forms 3, 4 and 5: each names the filer ("COOK TIMOTHY M (CIK 0001793397)")
    // and the company. One record per filer CIK whose name fits, with every company it filed on.
    internal static List<Hit> ParseEdgarInsiders(string json, string name)
    {
        using var doc = JsonDocument.Parse(json);
        var byCik = new Dictionary<string, (string Name, HashSet<string> Companies, DateTimeOffset? Latest)>(StringComparer.Ordinal);
        if (!doc.RootElement.TryGetProperty("hits", out var hits) || !hits.TryGetProperty("hits", out var list)) return [];
        foreach (var hit in list.EnumerateArray())
        {
            if (!hit.TryGetProperty("_source", out var source) || !source.TryGetProperty("display_names", out var names)) continue;
            DateTimeOffset? filed = source.TryGetProperty("file_date", out var fd) && DateTimeOffset.TryParse(fd.GetString(), CultureInfo.InvariantCulture,
                DateTimeStyles.AssumeUniversal, out var d) ? d : null;
            var parsed = names.EnumerateArray().Select(n => n.GetString() ?? string.Empty)
                .Select(n => Regex.Match(n, @"^(?<name>.+?)\s+(?:\((?<ticker>[A-Z.,\- ]+)\)\s+)?\(CIK (?<cik>\d+)\)$"))
                .Where(m => m.Success)
                .Select(m => (Name: m.Groups["name"].Value.Trim(), Cik: m.Groups["cik"].Value))
                .ToList();
            foreach (var person in parsed.Where(p => NameMatcher.Compare(name, p.Name).Score >= NameFloor))
            {
                if (!byCik.TryGetValue(person.Cik, out var entry)) entry = (person.Name, new HashSet<string>(StringComparer.OrdinalIgnoreCase), null);
                foreach (var company in parsed.Where(p => p.Cik != person.Cik)) entry.Companies.Add(company.Name);
                if (filed is { } f && (entry.Latest is null || f > entry.Latest)) entry.Latest = f;
                byCik[person.Cik] = entry;
            }
        }
        return byCik.Select(p => new Hit(p.Value.Name, "Company insider (SEC Forms 3, 4, 5)", p.Value.Companies.FirstOrDefault(), null, null,
                $"https://www.sec.gov/cgi-bin/browse-edgar?action=getcompany&CIK={p.Key}&type=4",
                p.Value.Companies.Count > 1 ? "Filed on " + string.Join(", ", p.Value.Companies.Take(5)) : null, p.Value.Latest, "CIK " + p.Key))
            .ToList();
    }

    private async Task<Found> LobbyistsAsync(string name, CancellationToken ct)
    {
        var url = $"{LdaLobbyists}?lobbyist_name={Uri.EscapeDataString(name)}&page_size=25";
        var body = await http.GetStringAsync(url, ct);
        return new Found("Senate LDA", url, body, ParseLobbyists(body));
    }

    // Lobbyists and the firm that registered them; the registrant's address and contact aren't kept.
    internal static List<Hit> ParseLobbyists(string json)
    {
        using var doc = JsonDocument.Parse(json);
        if (!doc.RootElement.TryGetProperty("results", out var results) || results.ValueKind != JsonValueKind.Array) return [];
        var hits = new List<Hit>();
        foreach (var r in results.EnumerateArray())
        {
            string? S(JsonElement e, string p) => e.TryGetProperty(p, out var v) && v.ValueKind == JsonValueKind.String ? v.GetString() : null;
            var full = string.Join(' ', new[] { S(r, "first_name"), S(r, "middle_name"), S(r, "last_name") }.Where(x => !string.IsNullOrWhiteSpace(x)));
            if (full.Length == 0 || !r.TryGetProperty("id", out var id)) continue;
            var registrant = r.TryGetProperty("registrant", out var reg) && reg.ValueKind == JsonValueKind.Object ? reg : default;
            var firm = registrant.ValueKind == JsonValueKind.Object ? S(registrant, "name") : null;
            var country = registrant.ValueKind == JsonValueKind.Object ? S(registrant, "country_display") : null;
            hits.Add(new Hit(TitleCase(full), "Registered lobbyist (Senate LDA)", firm is null ? null : TitleCase(firm), country, null,
                $"{LdaLobbyists}{id.GetRawText()}/", null, null, "lda:" + id.GetRawText()));
        }
        return hits;
    }

    private async Task<Found> ForeignAgentsAsync(string name, CancellationToken ct)
    {
        var body = await FaraListAsync(ct);
        return new Found("FARA", FaraActive, body, ParseForeignAgents(body, name));
    }

    private async Task<string> FaraListAsync(CancellationToken ct) =>
        await cache.GetOrCreateAsync("people:fara-active", async entry =>
        {
            entry.AbsoluteExpirationRelativeToNow = TimeSpan.FromHours(24);
            return await http.GetStringAsync(FaraActive, ct);
        }) ?? string.Empty;

    // Active FARA registrants whose name fits ("Friess, Katherine"). The registration number and
    // date are kept, the street address and ZIP aren't; the state is.
    internal static List<Hit> ParseForeignAgents(string json, string? name)
    {
        using var doc = JsonDocument.Parse(json);
        if (!doc.RootElement.TryGetProperty("REGISTRANTS_ACTIVE", out var root) || !root.TryGetProperty("ROW", out var rows)) return [];
        var list = rows.ValueKind == JsonValueKind.Array ? rows.EnumerateArray().ToList() : [rows];
        var hits = new List<Hit>();
        foreach (var row in list)
        {
            var registrant = row.TryGetProperty("Name", out var n) ? n.GetString() : null;
            if (registrant is null || (name is not null && NameMatcher.Compare(name, registrant).Score < NameFloor)) continue;
            var number = row.TryGetProperty("Registration_Number", out var num) ? num.GetRawText() : null;
            DateTimeOffset? registered = row.TryGetProperty("Registration_Date", out var rd) && DateTimeOffset.TryParseExact(rd.GetString(), "MM/dd/yyyy",
                CultureInfo.InvariantCulture, DateTimeStyles.AssumeUniversal, out var d) ? d : null;
            var state = row.TryGetProperty("State", out var st) ? st.GetString() : null;
            hits.Add(new Hit(registrant, "Registered foreign agent (FARA)", null, state is null ? null : "United States", null,
                $"https://efile.fara.gov/api/v1/RegDocs/json/{number}", number is null ? null : $"Registration {number}" + (state is null ? string.Empty : $", {state}"),
                registered, number is null ? null : "fara:" + number));
        }
        return hits;
    }

    private async Task<Found> OrganisationAsync(string organisation, CancellationToken ct)
    {
        var result = await organisations.SearchAsync(organisation, ct);
        var hits = result.Entities.Take(5).Select(e => new Hit(e.LegalName, "Legal entity (GLEIF)", e.ParentName, e.Country, null, e.Url,
            string.Join(", ", new[] { e.Status, e.Jurisdiction }.Where(x => !string.IsNullOrWhiteSpace(x))), null, "lei:" + e.Lei, IntelEntityKinds.Organisation)).ToList();
        return new Found("GLEIF", null, JsonSerializer.Serialize(result.Entities), hits, result.Errors.Count > 0 ? string.Join(" ", result.Errors) : null);
    }

    private async Task<(IReadOnlyList<UsernameSiteHit>, string?)> AccountsAsync(string username, CancellationToken ct)
    {
        try
        {
            var handle = ParseHandle(username);
            var scanTask = usernames.ScanUsernameAsync(handle.User, ct);
            var githubTask = SafeAccounts(() => GitHubProfileAsync(handle.User, ct), "GitHub");
            var fediverseTask = handle.Host is { } host ? SafeAccounts(() => FediverseAsync(handle.User, host, ct), "Fediverse") : Task.FromResult<IReadOnlyList<UsernameSiteHit>>([]);
            var scan = await scanTask;
            var profiles = (await githubTask).Concat(await fediverseTask).ToList();
            // A profile read in full replaces the bare "an account exists" hit for the same page.
            var seen = profiles.Select(p => p.Url.TrimEnd('/')).ToHashSet(StringComparer.OrdinalIgnoreCase);
            var hits = profiles.Concat(scan.Hits.Where(h => !seen.Contains(h.Url.TrimEnd('/'))).Select(h => new UsernameSiteHit(h.Site, h.Url, h.Category))).ToList();
            var catalogLabel = scan.CatalogCounts is { Count: > 0 } counts
                ? " (" + string.Join(" + ", counts.OrderBy(k => k.Key, StringComparer.Ordinal).Select(kv => $"{kv.Key}: {kv.Value}")) + ")"
                : string.Empty;
            return (hits,
                $"{scan.Checked} sites checked{catalogLabel}" + (scan.Unknown > 0 ? $", {scan.Unknown} couldn't tell" : string.Empty)
                + ". An account with this username may belong to someone else; a linked account is one the profile itself names.");
        }
        catch (ArgumentException ex) { return ([], ex.Message); }
        catch (Exception ex) when (ex is HttpRequestException or TaskCanceledException or JsonException && !ct.IsCancellationRequested)
        {
            logger.LogInformation(ex, "People search: the username check failed");
            return ([], "The username check didn't answer just now.");
        }
    }

    // One slow outside source must not hold the whole search: past this it counts as not answering
    // (its download carries on and is cached for the next search).
    internal TimeSpan SourceBudget { get; set; } = TimeSpan.FromSeconds(45);

    internal static Found TookTooLong(string source) =>
        new(source, null, string.Empty, [], $"{source} took too long to answer just now.");

    private async Task<Found> Safe(string source, Func<Task<Found>> run)
    {
        try { return await run().WaitAsync(SourceBudget); }
        catch (TimeoutException)
        {
            logger.LogInformation("People search: {Source} took longer than {Seconds} s", source, SourceBudget.TotalSeconds);
            return TookTooLong(source);
        }
        catch (Exception ex) when (ex is HttpRequestException or TaskCanceledException or JsonException or InvalidOperationException)
        {
            logger.LogInformation(ex, "People search: {Source} failed", source);
            return new Found(source, null, string.Empty, [], $"{source} didn't answer just now.");
        }
    }

    private static string Describe(PeopleSearchRequest r) =>
        string.Join(" · ", new[]
        {
            r.Name.Trim(),
            r.Organisation is { Length: > 0 } o ? "org: " + o.Trim() : null,
            r.Country is { Length: > 0 } c ? "country: " + c.Trim() : null,
            r.BornFrom is not null || r.BornTo is not null ? $"born: {r.BornFrom?.ToString(CultureInfo.InvariantCulture) ?? "…"}–{r.BornTo?.ToString(CultureInfo.InvariantCulture) ?? "…"}" : null,
            r.Username is { Length: > 0 } u ? "username: " + u.Trim() : null,
            r.AlsoAs is { Count: > 0 } also ? "also as: " + string.Join(", ", also.Select(a => a.Trim())) : null
        }.Where(x => x is not null));

    private static string TitleCase(string text) => CultureInfo.InvariantCulture.TextInfo.ToTitleCase(text.ToLowerInvariant());

    private static string Clip(string value, int max) => value.Length <= max ? value : value[..max];
}
