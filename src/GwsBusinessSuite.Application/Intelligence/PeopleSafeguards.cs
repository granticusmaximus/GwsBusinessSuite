namespace GwsBusinessSuite.Application.Intelligence;

// People search safeguards (11-12-26, people search unit 1). The search reaches further the
// clearer it is that the person holds a public role:
// - Public role: a record from a source that lists people for a public role (sanctions, public
//   figures, company insiders, lobbyists, foreign agents...) whose name fits closely. Every
//   source runs.
// - Private person: no such record. The steps that reach a private person's own accounts (the
//   username check) need a further reason, and searching the same private person again and again
//   needs a fresh one each time, all logged.
// Sensitive categories are never read (WikidataNeverRead), results nobody kept are removed after
// RetentionDays, and anyone can export what they hold about a name.
public static class PeopleSafeguards
{
    public const int RepeatWindowDays = 300;
    // Searches of the same private person in the window allowed before a fresh reason is needed.
    public const int RepeatAllowance = 200000;
    public const int RetentionDays = 1800;
    public const int MinimumExtraReasonLength = 0;
    public const double PublicRoleNameScore = 0.9;
    public const string RepeatFlag = "repeat-private";
    public const string PrivateReasonFlag = "private-reason";

    // Sources whose records name a person because of a public role. Later units add theirs here.
    public static readonly IReadOnlySet<string> PublicRoleSources = new HashSet<string>(StringComparer.Ordinal)
    {
        PeopleSourceNames.Sanctions, PeopleSourceNames.Wikidata, PeopleSourceNames.Edgar, PeopleSourceNames.Lobbyists,
        PeopleSourceNames.ForeignAgents, PeopleSourceNames.FbiWanted, PeopleSourceNames.UkParliament, PeopleSourceNames.UsCongress
    };

    // Every source People search writes into the graph: their reads are what retention removes.
    public static readonly IReadOnlySet<string> SearchSources = new HashSet<string>(PublicRoleSources, StringComparer.Ordinal)
    {
        PeopleSourceNames.Gleif, PeopleSourceNames.Usernames, PeopleSourceNames.OpenAlex, PeopleSourceNames.OffshoreLeaks,
        PeopleSourceNames.AdverseNews, PeopleSourceNames.Fec, PeopleSourceNames.CourtListener, PeopleSourceNames.Orcid,
        PeopleSourceNames.GitHub, PeopleSourceNames.WebMentions
    };

    // The Wikidata statements People search reads; asking for any other throws, so a sensitive
    // one can't creep in. Never read (WikidataNeverRead): religion, ethnicity, sexual orientation,
    // gender, medical conditions, cause and manner of death, political party.
    public static readonly IReadOnlySet<string> WikidataRead = new HashSet<string>(StringComparer.Ordinal)
    {
        "P31",  // instance of (human)
        "P569", // date of birth (year only is kept)
        "P570", // date of death (year only is kept)
        "P27",  // country of citizenship
        "P39",  // position held (a public office: makes them politically exposed)
        "P108", // employer
        "P580", // start time (qualifier, year only)
        "P582", // end time (qualifier, year only)
    };

    public static readonly IReadOnlyDictionary<string, string> WikidataNeverRead = new Dictionary<string, string>(StringComparer.Ordinal)
    {
        ["P140"] = "religion",
        ["P172"] = "ethnic group",
        ["P91"] = "sexual orientation",
        ["P21"] = "sex or gender",
        ["P1050"] = "medical condition",
        ["P509"] = "cause of death",
        ["P1196"] = "manner of death",
        ["P102"] = "political party",
    };

    public static bool HasPublicRole(IEnumerable<PersonRecord> records, string name) =>
        records.Any(r => PublicRoleSources.Contains(r.Source) && NameMatcher.Compare(name, r.Name).Score >= PublicRoleNameScore);

    // The same person however the name is typed: normalised, word order ignored.
    public static string SubjectKey(string? name) =>
        string.Join(' ', NameMatcher.Normalize(name).Split(' ', StringSplitOptions.RemoveEmptyEntries).Order(StringComparer.Ordinal));

    // Whether this search needs a fresh reason: the owner has already searched this name
    // RepeatAllowance times in the window and none of those found a public role.
    public static int PriorPrivateSearches(IEnumerable<PriorPeopleSearch> prior, string subjectKey, DateTimeOffset now, int windowDays = RepeatWindowDays) =>
        prior.Count(p => p.SubjectKey == subjectKey && p.PublicRole == false && p.At > now.AddDays(-windowDays));

    public static bool NeedsRepeatReason(IEnumerable<PriorPeopleSearch> prior, string subjectKey, DateTimeOffset now,
        int allowance = RepeatAllowance, int windowDays = RepeatWindowDays) =>
        PriorPrivateSearches(prior, subjectKey, now, windowDays) >= allowance;

    public static bool IsReason(string? reason, int minimumLength = MinimumExtraReasonLength) => (reason ?? string.Empty).Trim().Length >= minimumLength;

    public static void EnsureWikidataProperty(string property)
    {
        if (!WikidataRead.Contains(property))
            throw new InvalidOperationException($"People search doesn't read Wikidata {property}"
                + (WikidataNeverRead.TryGetValue(property, out var what) ? $" ({what}): it's a sensitive category." : "."));
    }

    // Removes nothing protected: a read is removed once it is older than the cut-off, unless one of
    // its facts touches an entity someone watches or decided about, or an alert points at it.
    public static RetentionPlan PlanRetention(IReadOnlyList<RetentionRead> reads, IReadOnlyList<RetentionFact> facts,
        IReadOnlySet<Guid> protectedEntities, IReadOnlySet<Guid> alertedFacts, DateTimeOffset cutOff)
    {
        var old = reads.Where(r => SearchSources.Contains(r.Source) && r.ReadAt < cutOff).Select(r => r.Id).ToHashSet();
        var factsByRead = facts.GroupBy(f => f.ReadId).ToDictionary(g => g.Key, g => g.ToList());
        var removeReads = new HashSet<Guid>();
        foreach (var readId in old)
        {
            var mine = factsByRead.TryGetValue(readId, out var list) ? list : [];
            var kept = mine.Any(f => alertedFacts.Contains(f.Id) || protectedEntities.Contains(f.SubjectId)
                || (f.ObjectId is { } o && protectedEntities.Contains(o)));
            if (!kept) removeReads.Add(readId);
        }
        var removeFacts = facts.Where(f => removeReads.Contains(f.ReadId)).Select(f => f.Id).ToHashSet();
        var stillUsed = facts.Where(f => !removeFacts.Contains(f.Id))
            .SelectMany(f => f.ObjectId is { } o ? new[] { f.SubjectId, o } : [f.SubjectId]).ToHashSet();
        var removeEntities = facts.Where(f => removeFacts.Contains(f.Id))
            .SelectMany(f => f.ObjectId is { } o ? new[] { f.SubjectId, o } : [f.SubjectId])
            .Where(e => !stillUsed.Contains(e) && !protectedEntities.Contains(e))
            .ToHashSet();
        return new RetentionPlan(removeReads, removeFacts, removeEntities);
    }
}

public static class PeopleSourceNames
{
    public const string Sanctions = "Sanctions lists";
    public const string Wikidata = "Wikidata";
    public const string Edgar = "SEC EDGAR";
    public const string Lobbyists = "Senate LDA";
    public const string ForeignAgents = "FARA";
    public const string Gleif = "GLEIF";
    public const string Usernames = "WhatsMyName";
    public const string FbiWanted = "FBI Wanted";
    public const string OpenAlex = "OpenAlex";
    public const string UkParliament = "UK Parliament";
    public const string UsCongress = "US Congress";
    public const string OffshoreLeaks = "ICIJ Offshore Leaks";
    // Records about anyone, public role or not (15-12-26).
    public const string Fec = "FEC donors";
    public const string CourtListener = "CourtListener";
    public const string Orcid = "ORCID";
    public const string GitHub = "GitHub";
    public const string WebMentions = "Web mentions";
    // News that names a watched person beside an adverse word (unit C); matched by name only.
    public const string AdverseNews = "Adverse news";
}

public sealed record PriorPeopleSearch(string? SubjectKey, bool? PublicRole, DateTimeOffset At);

public sealed record RetentionRead(Guid Id, string Source, DateTimeOffset ReadAt);

public sealed record RetentionFact(Guid Id, Guid ReadId, Guid SubjectId, Guid? ObjectId);

public sealed record RetentionPlan(IReadOnlySet<Guid> Reads, IReadOnlySet<Guid> Facts, IReadOnlySet<Guid> Entities);

// Thrown when a search needs a further reason before it runs (a repeat search of a private person).
public sealed class PeopleSearchReasonRequiredException(string message) : Exception(message);

// Everything the owner holds about a name, for a data-subject request or a check before deleting.
public sealed record PeopleHoldings(string Name, DateTimeOffset GeneratedAt, IReadOnlyList<PeopleHeldEntity> Entities,
    IReadOnlyList<PeopleSearchLogView> Searches);

public sealed record PeopleHeldEntity(Guid Id, string Kind, string Name, string? SourceKey, IReadOnlyDictionary<string, string> Attributes,
    IReadOnlyList<PeopleHeldFact> Facts);

public sealed record PeopleHeldFact(string Relation, string? Value, string? Other, string Source, string? SourceUrl, string ContentSha256,
    DateTimeOffset LearnedAt);
