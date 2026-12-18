namespace GwsBusinessSuite.Application.Intelligence;

// The knowledge graph (10-12-26, intelligence plan G1). Sources record what they read; every
// method takes the owner and sees only that owner's graph (no Admin bypass, like cases).
public interface IIntelGraphService
{
    // Stores one read (its SHA-256 over the exact content) and the entities and facts taken from
    // it. Entities are found or created by kind and normalised name; returns their ids by the
    // caller's local keys.
    Task<IntelRecorded> RecordAsync(string owner, IntelReadInput read, IReadOnlyList<IntelEntityInput> entities,
        IReadOnlyList<IntelFactInput> facts, CancellationToken cancellationToken = default);

    // An entity and the facts that touch it, as known at a moment (null = now): facts learned
    // later are left out, and facts no longer valid then are marked.
    Task<IntelNeighbourhood?> NeighbourhoodAsync(string owner, Guid entityId, DateTimeOffset? asOf = null, CancellationToken cancellationToken = default);

    // The graph around some entities, as known at a moment: up to Hops links out, at most MaxNodes
    // entities (nearest first), for the Watch Floor's picture.
    Task<IntelSubgraph> SubgraphAsync(string owner, IReadOnlyCollection<Guid> seeds, int hops = 2, DateTimeOffset? asOf = null, int maxNodes = 40,
        CancellationToken cancellationToken = default);

    // Entities with a known country (people and organisations) or that are places, at the country's
    // centre, for the Atlas.
    Task<IReadOnlyList<IntelMapPin>> MapAsync(string owner, int limit = 500, CancellationToken cancellationToken = default);

    // Entities in the owner's graph whose name contains the words typed, to pick one to watch.
    Task<IReadOnlyList<IntelEntityView>> FindEntitiesAsync(string owner, string text, int limit = 20, CancellationToken cancellationToken = default);

    Task<IReadOnlyDictionary<(Guid, Guid), bool>> DecisionsAsync(string owner, IReadOnlyCollection<Guid> entityIds, CancellationToken cancellationToken = default);
    Task DecideAsync(string owner, Guid a, Guid b, bool same, IReadOnlyList<string> reasons, CancellationToken cancellationToken = default);
}

public sealed record IntelReadInput(string Source, string? Url, string Content, DateTimeOffset ReadAt);

// LocalKey ties facts to entities within one RecordAsync call. IdentityKey keeps records apart
// that share a name: people always pass their source and its id ("wikidata:Q312"), so two John
// Smiths from two sources are two entities until a person decides they're one (G2).
public sealed record IntelEntityInput(string LocalKey, string Kind, string Name, string? SourceKey = null,
    IReadOnlyDictionary<string, string>? Attributes = null, string? IdentityKey = null);

public sealed record IntelFactInput(string Subject, string Relation, string? Object = null, string? Value = null,
    double Confidence = 1, DateTimeOffset? ValidFrom = null, DateTimeOffset? ValidTo = null);

public sealed record IntelRecorded(Guid ReadId, string ContentSha256, IReadOnlyDictionary<string, Guid> Entities);

public sealed record IntelEntityView(Guid Id, string Kind, string Name, string? SourceKey, IReadOnlyDictionary<string, string> Attributes);

public sealed record IntelFactView(Guid Id, Guid SubjectId, string Relation, Guid? ObjectId, string? Value, double Confidence,
    DateTimeOffset? ValidFrom, DateTimeOffset? ValidTo, DateTimeOffset LearnedAt, bool ValidAtMoment,
    string Source, string? SourceUrl, string ContentSha256, DateTimeOffset ReadAt);

public sealed record IntelNeighbourhood(IntelEntityView Entity, IReadOnlyList<IntelFactView> Facts, IReadOnlyList<IntelEntityView> Neighbours, DateTimeOffset AsOf);

// People search (10-12-26, intelligence plan P): public records about people in public roles,
// Admin only, with a purpose typed for every search and kept in the searcher's own log.
// Deliberately not included: home addresses, phone numbers, face matching, live location,
// people-search broker sites, and anyone shown to be under 18.
public interface IPeopleSearchService
{
    Task<PeopleSearchResult> SearchAsync(PeopleSearchRequest request, string owner, CancellationToken cancellationToken = default);
    Task<IReadOnlyList<PeopleSearchLogView>> HistoryAsync(string owner, int limit = 50, CancellationToken cancellationToken = default);

    // The username check for a search that found no public role (11-12-26): it runs only with a
    // further reason, which is added to that search's log entry and the proof log.
    Task<PeopleAccountsResult> CheckAccountsAsync(string owner, Guid searchId, string username, string reason, CancellationToken cancellationToken = default);

    // Everything the owner holds about a name: graph records that fit it and the searches for it.
    Task<PeopleHoldings> HoldingsAsync(string owner, string name, CancellationToken cancellationToken = default);

    // The owner's recent search purposes, newest first, to reuse with one click.
    Task<IReadOnlyList<string>> RecentPurposesAsync(string owner, int limit = 5, CancellationToken cancellationToken = default);
}

public sealed record PeopleSearchRequest(string Name, string Purpose, string? Organisation = null, string? Country = null,
    int? BornFrom = null, int? BornTo = null, string? Username = null, string? RepeatReason = null,
    IReadOnlyList<string>? AlsoAs = null,
    bool IncludeBrokerExposure = false,
    string? PermissiblePurpose = null,
    string? Phone = null,
    string? Email = null,
    string? Location = null)
{
    public const int MinimumPurposeLength = 10;
}

public sealed record PersonRecord(Guid EntityId, string Source, string Name, string? Role, string? Organisation, string? Country,
    int? BirthYear, string Url, string? Detail, DateTimeOffset? Date, string? SourceKey, Guid ReadId, string ContentSha256,
    int? DiedYear = null, IReadOnlyList<PersonPost>? Posts = null)
{
    // Holds or held a public office (Wikidata P39): a politically exposed person.
    public bool PoliticallyExposed => Posts?.Any(p => p.Kind == PersonPost.Office) == true;
}

// An office held or an employer, with the years Wikidata gives (unit A).
public sealed record PersonPost(string Title, string Kind, int? From, int? To)
{
    public const string Office = "office";
    public const string Employer = "employer";

    public string Years => (From, To) switch
    {
        (null, null) => string.Empty,
        ({ } f, null) => $"from {f}",
        (null, { } t) => $"until {t}",
        ({ } f, { } t) when f == t => $"{f}",
        ({ } f, { } t) => $"{f}-{t}",
    };
}

public sealed record PeopleSearchSource(string Name, int Found, string? Note);

public sealed record PeopleSearchResult(Guid SearchId, IReadOnlyList<PersonRecord> Records, IReadOnlyList<MatchCandidate> Candidates,
    IReadOnlyList<PeopleSearchSource> Sources, IReadOnlyList<UsernameSiteHit> Accounts, string? AccountsNote,
    bool PublicRole = true, bool AccountsNeedReason = false,
    IReadOnlyList<BrokerSighting>? BrokerSightings = null,
    IReadOnlyList<SecondDegreeExposure>? SecondDegreeExposures = null,
    PersonRiskSummary? RiskSummary = null);

public sealed record PeopleAccountsResult(IReadOnlyList<UsernameSiteHit> Accounts, string? Note);

// Detail: what a profile says about itself (GitHub, the Fediverse), never a location or email.
public sealed record UsernameSiteHit(string Site, string Url, string? Category, string? Detail = null)
{
    // An account a profile itself links to, rather than one found under the same username.
    public const string LinkedCategory = "linked";
}

public sealed record PeopleSearchLogView(Guid Id, string Query, string Purpose, int ResultCount, DateTimeOffset At,
    bool? PublicRole = null, string? Flag = null);
