using System.Globalization;
using System.Text;
using System.Text.RegularExpressions;
using GwsBusinessSuite.Domain.Entities;

namespace GwsBusinessSuite.Application.Intelligence;

// People search unit B: one profile per person from everything their owner's graph holds about
// them, how two entities connect, notes and corrections, a re-run that says what changed, a
// question answered from the evidence only, a due-diligence report, and FollowTheMoney in and out.
// Owner-only like the rest of the graph (no Admin bypass); sharing goes through a case.
public interface IPersonProfileService
{
    Task<PersonProfile?> ProfileAsync(string owner, Guid entityId, CancellationToken cancellationToken = default);

    // The shortest chain of facts from one entity to another (people judged the same count as one).
    Task<IntelPath?> PathAsync(string owner, Guid from, Guid to, CancellationToken cancellationToken = default);

    // A note on the entity; with a fact id it's a correction that disputes that fact.
    Task<IntelNoteView> AddNoteAsync(string owner, Guid entityId, string text, Guid? factId = null, CancellationToken cancellationToken = default);
    Task<bool> DeleteNoteAsync(string owner, Guid noteId, CancellationToken cancellationToken = default);

    // Runs the people search again for this name (the safeguards apply as for any search).
    Task<PeopleSearchResult> RerunAsync(string owner, Guid entityId, string purpose, CancellationToken cancellationToken = default);

    Task<ProfileAnswer> AskAsync(string owner, Guid entityId, string question, CancellationToken cancellationToken = default);

    // A self-contained HTML due-diligence report; the export is written to the ledger.
    Task<string> ReportAsync(string owner, Guid entityId, CancellationToken cancellationToken = default);

    // FollowTheMoney entities, one JSON object per line.
    Task<string> ExportFollowTheMoneyAsync(string owner, Guid entityId, CancellationToken cancellationToken = default);
    Task<FtmImportResult> ImportFollowTheMoneyAsync(string owner, string jsonLines, CancellationToken cancellationToken = default);
}

public sealed record PersonProfile(
    IntelEntityView Person,
    IReadOnlyList<IntelEntityView> SamePerson,
    IReadOnlyList<ProfileFact> Facts,
    IReadOnlyList<ProfileConflict> Conflicts,
    IReadOnlyList<ProfileEvent> Timeline,
    IReadOnlyList<ProfileCoverage> Coverage,
    IReadOnlyList<string> Gaps,
    IReadOnlyList<ProfilePivot> Pivots,
    IReadOnlyList<OwnershipChain> Chains,
    IReadOnlyList<IntelNoteView> Notes,
    IReadOnlyList<ProfileChange> Changes,
    IReadOnlyList<PeopleSearchLogView> Searches,
    DateTimeOffset At)
{
    public bool PoliticallyExposed => Facts.Any(f => f.Relation == "held_office" && !f.Disputed);
    public bool Sanctioned => Facts.Any(f => f.Relation == "listed_on" && f.Source == PeopleSourceNames.Sanctions && !f.Disputed);
    public bool Wanted => Facts.Any(f => f.Source == PeopleSourceNames.FbiWanted && !f.Disputed);
    public string? LastPurpose => Searches.Count == 0 ? null : Searches[0].Purpose;
}

public sealed record ProfileFact(int Number, Guid FactId, Guid SubjectId, string Relation, string Text, string? ObjectName, Guid? ObjectId,
    string? ObjectKind, DateTimeOffset? ValidFrom, DateTimeOffset? ValidTo, string Source, string? SourceUrl, string ContentSha256,
    DateTimeOffset ReadAt, string Grade, bool Disputed, string? Value = null);

public sealed record ProfileClaim(string Value, string Source);
public sealed record ProfileConflict(string Field, IReadOnlyList<ProfileClaim> Claims);
public sealed record ProfileEvent(DateTimeOffset At, string Text, string Source);
public sealed record ProfileCoverage(string Source, int Reads, int Facts, DateTimeOffset? LastRead, char Reliability);
public sealed record ProfilePivot(IntelEntityView Other, string Via, string Relation);
public sealed record OwnershipChain(IReadOnlyList<string> Names);
public sealed record ProfileChange(string Source, DateTimeOffset Previous, DateTimeOffset Latest, IReadOnlyList<string> Added, IReadOnlyList<string> Gone);
public sealed record IntelNoteView(Guid Id, Guid EntityId, Guid? FactId, string Text, DateTimeOffset At);
public sealed record IntelPath(IReadOnlyList<IntelEntityView> Entities, IReadOnlyList<PathStep> Steps);
public sealed record PathStep(Guid From, string Relation, Guid To, string Source);
public sealed record ProfileAnswer(string Text, IReadOnlyList<int> Cited, bool FromEvidence, string? Note);
public sealed record FtmImportResult(int Entities, int Links, int Skipped, IReadOnlyList<string> Notes);

// The raw rows a profile is built from: the service reads them, this turns them into a profile.
public sealed record ProfileFactInput(Guid FactId, Guid SubjectId, string Relation, string? Value, Guid? ObjectId, string? ObjectName,
    string? ObjectKind, double Confidence, DateTimeOffset? ValidFrom, DateTimeOffset? ValidTo, DateTimeOffset LearnedAt,
    Guid ReadId, string Source, string? SourceUrl, string ContentSha256, DateTimeOffset ReadAt);

public sealed record ProfileIdentity(IntelEntityView Entity, string? Source);

public sealed record GraphLink(Guid A, string Relation, Guid B, string Source);

public static class PersonProfiles
{
    public const string SamePersonRelation = "same_person";
    public const int MaxPathHops = 6;
    public const int MaxQuestionLength = 500;

    // Facts the same claim from different sources count as one, graded by how many say it.
    public static IReadOnlyList<ProfileFact> Facts(IReadOnlyList<ProfileFactInput> rows, IReadOnlySet<Guid> people, IReadOnlySet<Guid> disputed)
    {
        // A fact read again on a later run is one fact: the newest read of each claim per source is kept.
        var latest = rows
            .GroupBy(r => (r.Source, r.Relation, Claim: ClaimKey(r), Subject: people.Contains(r.SubjectId)))
            .Select(g => g.OrderByDescending(r => r.ReadAt).ThenByDescending(r => r.LearnedAt).First())
            .ToList();
        var sourcesPerClaim = latest
            .GroupBy(r => (r.Relation, Claim: ClaimKey(r)))
            .ToDictionary(g => g.Key, g => g.Select(r => r.Source).Distinct(StringComparer.Ordinal).Count());
        var number = 0;
        return latest
            .OrderBy(r => Rank(r.Relation))
            .ThenByDescending(r => r.ValidFrom ?? r.ReadAt)
            .ThenBy(r => r.Source, StringComparer.Ordinal)
            .Select(r => new ProfileFact(++number, r.FactId, r.SubjectId, r.Relation, Describe(r, people), r.ObjectName, r.ObjectId, r.ObjectKind,
                r.ValidFrom, r.ValidTo, r.Source, r.SourceUrl, r.ContentSha256, r.ReadAt,
                SourceGrades.Grade(r.Source, r.Confidence, sourcesPerClaim[(r.Relation, ClaimKey(r))]),
                disputed.Contains(r.FactId) || rows.Any(x => disputed.Contains(x.FactId) && x.Relation == r.Relation && x.Source == r.Source && ClaimKey(x) == ClaimKey(r)),
                r.Value))
            .ToList();
    }

    private static string ClaimKey(ProfileFactInput r) =>
        NameMatcher.Normalize(r.ObjectName ?? r.Value ?? string.Empty) + "|" + (r.ValidFrom?.Year.ToString(CultureInfo.InvariantCulture) ?? "");

    private static int Rank(string relation) => relation switch
    {
        "listed_on" => 0,
        "role" => 1,
        "held_office" => 2,
        "employed_by" => 3,
        "connected_to" => 4,
        "described_as" => 5,
        "has_account" => 7,
        _ => 6,
    };

    public static string Describe(ProfileFactInput r, IReadOnlySet<Guid> people)
    {
        var other = r.ObjectName ?? "";
        var years = Years(r.ValidFrom, r.ValidTo);
        var text = r.Relation switch
        {
            "role" => r.Value ?? "Role",
            "described_as" => r.Value ?? "",
            "listed_on" => $"Listed on {other}" + (r.Value is { Length: > 0 } v ? $" ({v})" : ""),
            "connected_to" => $"Connected to {other}" + (r.Value is { Length: > 0 } c ? $" as {c}" : ""),
            "held_office" => $"Office: {other}",
            "employed_by" => $"Worked for {other}",
            "has_account" => $"Account: {r.Value}",
            "owned_by" => $"Owned by {other}",
            "registered_as" => r.Value ?? "Registered",
            "contact_phone" => $"Phone: {PeopleSafeguards.MaskPhone(r.Value)}",
            "also_known_as" => $"Alias: {r.Value}",
            "locality" => $"Locality: {r.Value}",
            "associated_person" => $"Associate: {r.Value}",
            "broker_listing" => $"Broker sighting: {r.Value}",
            _ => $"{r.Relation.Replace('_', ' ')} {(r.ObjectName ?? r.Value ?? "")}".Trim(),
        };
        // A fact where the person is the object reads from the other side.
        if (!people.Contains(r.SubjectId) && r.ObjectId is { } o && people.Contains(o)) text = $"{r.Relation.Replace('_', ' ')} (from another record)";
        return years.Length > 0 && r.Relation is "held_office" or "employed_by" ? $"{text} ({years})" : text;
    }

    public static string Years(DateTimeOffset? from, DateTimeOffset? to) => (from?.Year, to?.Year) switch
    {
        (null, null) => "",
        ({ } f, null) => $"from {f}",
        (null, { } t) => $"until {t}",
        ({ } f, { } t) when f == t => $"{f}",
        ({ } f, { } t) => $"{f}-{t}",
    };

    // Birth year, death year and country: where the records judged the same person disagree.
    public static IReadOnlyList<ProfileConflict> Conflicts(IReadOnlyList<ProfileIdentity> identities)
    {
        var conflicts = new List<ProfileConflict>();
        foreach (var (field, label) in new[] { ("born", "Birth year"), ("died", "Death year"), ("country", "Country") })
        {
            var claims = identities
                .Where(i => i.Entity.Attributes.TryGetValue(field, out var v) && !string.IsNullOrWhiteSpace(v))
                .Select(i => new ProfileClaim(i.Entity.Attributes[field].Trim(), i.Source ?? "Unknown source"))
                .DistinctBy(c => (c.Value.ToLowerInvariant(), c.Source))
                .ToList();
            if (claims.Select(c => c.Value.ToLowerInvariant()).Distinct().Count() > 1) conflicts.Add(new ProfileConflict(label, claims));
        }
        return conflicts;
    }

    public static IReadOnlyList<ProfileEvent> Timeline(IReadOnlyList<ProfileFact> facts, IReadOnlyList<ProfileIdentity> identities, DateTimeOffset now)
    {
        var events = new List<ProfileEvent>();
        foreach (var identity in identities)
        {
            if (Year(identity.Entity, "born") is { } born) events.Add(new ProfileEvent(new DateTimeOffset(born, 1, 1, 0, 0, 0, TimeSpan.Zero), "Born", identity.Source ?? ""));
            if (Year(identity.Entity, "died") is { } died) events.Add(new ProfileEvent(new DateTimeOffset(died, 1, 1, 0, 0, 0, TimeSpan.Zero), "Died", identity.Source ?? ""));
        }
        foreach (var fact in facts.Where(f => !f.Disputed))
        {
            if (fact.ValidFrom is { } from) events.Add(new ProfileEvent(from, Strip(fact.Text), fact.Source));
            if (fact.ValidTo is { } to && to <= now) events.Add(new ProfileEvent(to, "Ended: " + Strip(fact.Text), fact.Source));
        }
        return events.DistinctBy(e => (e.At.Year, e.Text)).OrderBy(e => e.At).ToList();

        static string Strip(string text) => Regex.Replace(text, @" \((from |until )?\d{4}(-\d{4})?\)$", "");
    }

    private static int? Year(IntelEntityView entity, string field) =>
        entity.Attributes.TryGetValue(field, out var v) && int.TryParse(v, NumberStyles.None, CultureInfo.InvariantCulture, out var y) && y is > 0 and < 10000 ? y : null;

    // Every source people search reads, with what it holds on this person; ones with nothing too.
    public static IReadOnlyList<ProfileCoverage> Coverage(IReadOnlyList<ProfileFactInput> rows)
    {
        var bySource = rows.GroupBy(r => r.Source, StringComparer.Ordinal).ToDictionary(g => g.Key, g => g.ToList(), StringComparer.Ordinal);
        return PeopleSafeguards.SearchSources.Concat(bySource.Keys).Distinct(StringComparer.Ordinal)
            .Select(source => bySource.TryGetValue(source, out var list)
                ? new ProfileCoverage(source, list.Select(r => r.ReadId).Distinct().Count(), list.Select(r => r.FactId).Distinct().Count(),
                    list.Max(r => r.ReadAt), SourceGrades.Reliability(source))
                : new ProfileCoverage(source, 0, 0, null, SourceGrades.Reliability(source)))
            .OrderByDescending(c => c.Facts > 0).ThenBy(c => c.Reliability).ThenBy(c => c.Source, StringComparer.Ordinal)
            .ToList();
    }

    // What's missing or weak, as things to do next.
    public static IReadOnlyList<string> Gaps(IReadOnlyList<ProfileFact> facts, IReadOnlyList<ProfileIdentity> identities,
        IReadOnlyList<ProfileConflict> conflicts, IReadOnlyList<ProfileCoverage> coverage)
    {
        var gaps = new List<string>();
        if (!coverage.Any(c => c.Source == PeopleSourceNames.Wikidata && c.Facts > 0))
            gaps.Add("No Wikidata item is linked. If you know the person's Q-id, search by it.");
        if (!identities.Any(i => i.Entity.Attributes.ContainsKey("born")))
            gaps.Add("Birth year unknown: two people with this name can't be told apart by age.");
        foreach (var conflict in conflicts)
            gaps.Add($"Sources disagree on the {conflict.Field.ToLowerInvariant()}: {string.Join(", ", conflict.Claims.Select(c => $"{c.Value} ({c.Source})"))}.");
        var empty = coverage.Where(c => c.Facts == 0 && c.Source != PeopleSourceNames.Gleif).Select(c => c.Source).ToList();
        if (empty.Count > 0) gaps.Add("No record from: " + string.Join(", ", empty) + ".");
        var usable = facts.Where(f => !f.Disputed).ToList();
        if (usable.Count > 0 && usable.All(f => f.Grade[0] is 'C' or 'D' or 'E' or 'F'))
            gaps.Add("Everything here comes from sources graded C or lower: confirm it against an official record.");
        var unconfirmed = usable.Count(f => f.Grade[1] != '1');
        if (usable.Count > 0 && unconfirmed == usable.Count) gaps.Add("No fact is confirmed by a second independent source yet.");
        var disputed = facts.Count(f => f.Disputed);
        if (disputed > 0) gaps.Add($"{disputed} fact{(disputed == 1 ? " is" : "s are")} disputed by your corrections.");
        return gaps;
    }

    // Per source: what the newest read says that the one before didn't, and what it no longer says.
    public static IReadOnlyList<ProfileChange> Changes(IReadOnlyList<ProfileFactInput> rows, IReadOnlySet<Guid> people)
    {
        var changes = new List<ProfileChange>();
        foreach (var source in rows.GroupBy(r => r.Source, StringComparer.Ordinal))
        {
            var reads = source.GroupBy(r => r.ReadId).OrderByDescending(g => g.Max(r => r.ReadAt)).Take(2).ToList();
            if (reads.Count < 2) continue;
            var latest = reads[0].Select(r => Describe(r, people)).ToHashSet(StringComparer.Ordinal);
            var previous = reads[1].Select(r => Describe(r, people)).ToHashSet(StringComparer.Ordinal);
            var added = latest.Except(previous).Order(StringComparer.Ordinal).ToList();
            var gone = previous.Except(latest).Order(StringComparer.Ordinal).ToList();
            changes.Add(new ProfileChange(source.Key, reads[1].Max(r => r.ReadAt), reads[0].Max(r => r.ReadAt), added, gone));
        }
        return changes.OrderByDescending(c => c.Latest).ToList();
    }

    // Breadth-first over the owner's links, both ways. Lists (a sanctions list has thousands on it)
    // are never a step in between: two people on the same list aren't connected by it.
    public static IReadOnlyList<GraphLink>? ShortestPath(IReadOnlyList<GraphLink> links, Guid from, Guid to, IReadOnlySet<Guid> noPassThrough, int maxHops = MaxPathHops)
    {
        if (from == to) return [];
        var adjacency = new Dictionary<Guid, List<GraphLink>>();
        foreach (var link in links)
        {
            if (link.A == link.B) continue;
            (adjacency.TryGetValue(link.A, out var a) ? a : adjacency[link.A] = []).Add(link);
            (adjacency.TryGetValue(link.B, out var b) ? b : adjacency[link.B] = []).Add(link);
        }
        var previous = new Dictionary<Guid, (Guid Node, GraphLink Link)>();
        var depth = new Dictionary<Guid, int> { [from] = 0 };
        var queue = new Queue<Guid>();
        queue.Enqueue(from);
        while (queue.Count > 0)
        {
            var node = queue.Dequeue();
            if (depth[node] >= maxHops) continue;
            if (node != from && noPassThrough.Contains(node)) continue;
            if (!adjacency.TryGetValue(node, out var next)) continue;
            foreach (var link in next.OrderBy(l => l.Relation == SamePersonRelation ? 0 : 1).ThenBy(l => l.Relation, StringComparer.Ordinal))
            {
                var other = link.A == node ? link.B : link.A;
                if (depth.ContainsKey(other)) continue;
                depth[other] = depth[node] + 1;
                previous[other] = (node, link);
                if (other == to)
                {
                    var path = new List<GraphLink>();
                    for (var at = to; at != from; at = previous[at].Node)
                    {
                        var (prior, step) = previous[at];
                        path.Add(step.A == prior ? step : step with { A = prior, B = at });
                    }
                    path.Reverse();
                    return path;
                }
                queue.Enqueue(other);
            }
        }
        return null;
    }

    // SentinelGPT is given numbered evidence and asked to answer from it alone, citing [n].
    public static (string System, string User) AskPrompt(PersonProfile profile, string question)
    {
        var system = """
            You answer questions about a person using ONLY the numbered evidence given. Rules:
            - Every sentence that states a fact ends with the evidence number(s) it rests on, like [3] or [2][5].
            - If the evidence doesn't answer the question, say "The evidence here doesn't answer that." and stop.
            - Never add facts from your own knowledge, never guess, and never speculate about religion, ethnicity, health, sexuality or politics.
            - Evidence marked DISPUTED was corrected by the analyst: don't rely on it, and say so if it matters.
            - The grade is an Admiralty grade (A1 best, F6 worst); mention when an answer rests only on C or lower.
            - Plain English, no headings, at most 150 words.
            """;
        var sb = new StringBuilder();
        sb.Append("Person: ").AppendLine(profile.Person.Name);
        sb.AppendLine("Evidence:");
        foreach (var fact in profile.Facts)
            sb.Append('[').Append(fact.Number).Append("] ").Append(fact.Text)
                .Append(" (source: ").Append(fact.Source).Append(", grade ").Append(fact.Grade)
                .Append(fact.Disputed ? ", DISPUTED" : "").AppendLine(")");
        var n = profile.Facts.Count;
        foreach (var note in profile.Notes.Where(x => x.FactId is null))
            sb.Append('[').Append(++n).Append("] Analyst's note: ").AppendLine(note.Text);
        sb.AppendLine().Append("Question: ").AppendLine(question.Trim());
        return (system, sb.ToString());
    }

    public static ProfileAnswer ParseAnswer(string? answer, int evidenceCount)
    {
        var text = (answer ?? string.Empty).Trim();
        if (text.Length == 0) return new ProfileAnswer(string.Empty, [], false, "The model gave no answer.");
        var cited = Regex.Matches(text, @"\[(\d{1,4})\]").Select(m => int.Parse(m.Groups[1].Value, CultureInfo.InvariantCulture)).Distinct().Order().ToList();
        var invalid = cited.Where(c => c < 1 || c > evidenceCount).ToList();
        var valid = cited.Except(invalid).ToList();
        var declined = text.Contains("doesn't answer that", StringComparison.OrdinalIgnoreCase);
        string? note = invalid.Count > 0
            ? $"It cited evidence that doesn't exist ({string.Join(", ", invalid.Select(i => $"[{i}]"))}): treat those claims as unsupported."
            : valid.Count == 0 && !declined ? "It cited no evidence: treat this answer as unsupported." : null;
        return new ProfileAnswer(text, valid, valid.Count > 0 && invalid.Count == 0, note);
    }
}
