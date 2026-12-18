using GwsBusinessSuite.Domain.Common;

namespace GwsBusinessSuite.Domain.Entities;

// The knowledge graph (10-12-26, intelligence plan G1): every source writes the people,
// organisations and things it names, and the facts that link them, into one graph. Each row is
// private to whoever's lookup wrote it (CreatedBy), like cases, with no Admin bypass.
public static class IntelEntityKinds
{
    public const string Person = "person";
    public const string Organisation = "organisation";
    public const string Place = "place";
    public const string Domain = "domain";
    public const string Ip = "ip";
    public const string Wallet = "wallet";
    public const string Vessel = "vessel";
    public const string Aircraft = "aircraft";
    public const string Cve = "cve";
    public const string Actor = "actor";
    public const string List = "list";

    public static readonly IReadOnlySet<string> All = new HashSet<string>(StringComparer.Ordinal)
    {
        Person, Organisation, Place, Domain, Ip, Wallet, Vessel, Aircraft, Cve, Actor, List
    };
}

// One person, organisation or thing. Key is the normalised name, so the same name from two
// reads of one kind is one entity for its owner; that two entities are the same person is never
// assumed from the name alone (see IntelMatchDecision).
public sealed class IntelEntity : AuditableEntity
{
    public required string Kind { get; set; }
    public required string Name { get; set; }
    public required string Key { get; set; }
    // The source's own identifier when it has one (an LEI, a CIK, a Wikidata Q-number), which
    // does settle identity within that source.
    public string? SourceKey { get; set; }
    public string? AttributesJson { get; set; }
}

// One read of a source: what was asked, when, and a SHA-256 of exactly what came back, so a fact
// can always be traced to the bytes it was taken from.
public sealed class IntelRead : AuditableEntity
{
    public required string Source { get; set; }
    public string? Url { get; set; }
    public required string ContentSha256 { get; set; }
    public DateTimeOffset ReadAt { get; set; }
}

// One fact: subject, relation, and either another entity or a value. Bitemporal: ValidFrom and
// ValidTo say when it was true in the world (when the source says), LearnedAt when this app
// learned it, so "what did we know on a date" has an exact answer.
public sealed class IntelFact : AuditableEntity
{
    public Guid SubjectId { get; set; }
    public required string Relation { get; set; }
    public Guid? ObjectId { get; set; }
    public string? Value { get; set; }
    public Guid ReadId { get; set; }
    public double Confidence { get; set; } = 1;
    public DateTimeOffset? ValidFrom { get; set; }
    public DateTimeOffset? ValidTo { get; set; }
    public DateTimeOffset LearnedAt { get; set; }
}

// A person's judgement that two entities are, or are not, the same (G2). EntityA is always the
// smaller id, so a pair has one row per owner.
public sealed class IntelMatchDecision : AuditableEntity
{
    public Guid EntityA { get; set; }
    public Guid EntityB { get; set; }
    public bool Same { get; set; }
    public string? Reasons { get; set; }
}

// A person's own note on an entity in their graph (people search unit B). With a FactId it's a
// correction: the analyst disputes that fact, and the profile, report and SentinelGPT say so.
public sealed class IntelNote : AuditableEntity
{
    public Guid EntityId { get; set; }
    public Guid? FactId { get; set; }
    public string Text { get; set; } = string.Empty;
}

// Every people search, with the purpose typed for it (P). The searcher sees their own log.
public sealed class IntelSearchLog : AuditableEntity
{
    public required string Kind { get; set; }
    public required string Query { get; set; }
    public required string Purpose { get; set; }
    public int ResultCount { get; set; }
    // People search safeguards (11-12-26): the name as matched (word order ignored), whether a
    // public role was found, and a flag when a further reason was needed ("repeat-private",
    // "private-reason").
    public string? SubjectKey { get; set; }
    public bool? PublicRole { get; set; }
    public string? Flag { get; set; }
    // The further reasons given (a repeat search, a username check on a private person).
    public string? ExtraReasons { get; set; }
}

// A standing question (G3, 11-12-26): "Is anyone preparing to target gwsapp.net?". Its indicators
// are IntelWatch rows; what they catch is its evidence. Likelihood is the owner's
// current answer, 0-1, said in ICD 203 words; the night shift's view is in the morning brief.
public static class IntelRequirementStatus
{
    public const string Open = "open";
    public const string Answered = "answered";
    public const string Closed = "closed";

    public static readonly IReadOnlySet<string> All = new HashSet<string>(StringComparer.Ordinal) { Open, Answered, Closed };
}

public sealed class IntelRequirement : AuditableEntity
{
    public required string Question { get; set; }
    public string Status { get; set; } = IntelRequirementStatus.Open;
    public double? Likelihood { get; set; }
    public string? Assessment { get; set; }
    public DateTimeOffset? AssessedAt { get; set; }
}

// A tripwire (G4, 11-12-26): an entity in the owner's graph (and what's within Hops links of it),
// or words to look for in new facts. RequirementId set = an indicator of that question.
public static class IntelWatchKinds
{
    public const string Entity = "entity";
    public const string Text = "text";
}

public sealed class IntelWatch : AuditableEntity
{
    public Guid? RequirementId { get; set; }
    public required string Kind { get; set; }
    public Guid? EntityId { get; set; }
    public string? Text { get; set; }
    // Only facts with this relation, when set (for example "sanctioned by").
    public string? Relation { get; set; }
    public int Hops { get; set; } = 1;
    public required string Label { get; set; }
    // An ongoing watch on a person (unit C, 11-12-26): set = their sources and news are searched
    // again every PersonWatch.RecheckDays under this purpose.
    public string? RecheckPurpose { get; set; }
    public DateTimeOffset? LastRecheckAt { get; set; }
}

// List screening (unit C, 11-12-26): one uploaded list, and a row per name with its possible
// matches (JSON) and the owner's decision. Only the name, birth year and country are kept.
public sealed class IntelScreeningBatch : AuditableEntity
{
    public required string FileName { get; set; }
    public required string Purpose { get; set; }
    public int RowCount { get; set; }
    public string? Notes { get; set; }
}

public sealed class IntelScreeningRow : AuditableEntity
{
    public Guid BatchId { get; set; }
    public int Row { get; set; }
    public required string Name { get; set; }
    public int? BirthYear { get; set; }
    public string? Country { get; set; }
    public required string Status { get; set; }
    public string? HitsJson { get; set; }
    public string? Note { get; set; }
    public string? ReviewedBy { get; set; }
    public DateTimeOffset? ReviewedAt { get; set; }
}

// What a tripwire caught: the new fact and the path that ties it to what's watched, so the alert
// explains itself ("OFAC SDN list -> listed -> Acme Ltd -> officer of -> John Doe").
public sealed class IntelAlert : AuditableEntity
{
    public Guid WatchId { get; set; }
    public Guid? RequirementId { get; set; }
    public Guid FactId { get; set; }
    public required string Title { get; set; }
    public required string Explanation { get; set; }
    public string? PathJson { get; set; }
    public bool IsRead { get; set; }
}

// The morning intelligence summary (G5, 11-12-26), one per owner per day: BLUF first, then each
// standing question with estimative wording and graded sources. Status "written" = by SentinelGPT,
// "plain" = assembled without a model when none could answer.
public sealed class IntelBrief : AuditableEntity
{
    public required string Day { get; set; }
    public required string Bluf { get; set; }
    public required string Body { get; set; }
    public string Status { get; set; } = "written";
    public int AlertCount { get; set; }
    public DateTimeOffset CoversFrom { get; set; }
}

// The proof log (G7, 11-12-26): every search, read, decision, assessment, alert, brief, forecast and
// case evidence file, one chain per owner. Each entry's Hash covers its own fields and the entry
// before's Hash, so changing, removing or reordering any entry breaks every hash after it. Only a
// SHA-256 of the payload is kept: the content itself stays where it lives (the read, the case file).
public sealed class IntelLedgerEntry : AuditableEntity
{
    public long Seq { get; set; }
    public required string Kind { get; set; }
    public required string Summary { get; set; }
    public string? SubjectRef { get; set; }
    public required string PayloadSha256 { get; set; }
    public required string PreviousHash { get; set; }
    public required string Hash { get; set; }
    // Milliseconds since 1970 (UTC), so the hashed moment survives the database exactly.
    public long AtUnixMs { get; set; }
}

// A dated probability that a standing question resolves yes by ResolveBy (G6, 11-12-26), by the
// owner ("you") or SentinelGPT. Resolved later and scored (Brier), to show whose judgement to trust.
public static class IntelForecasters
{
    public const string Owner = "you";
    public const string Model = "SentinelGPT";
}

public sealed class IntelForecast : AuditableEntity
{
    public Guid RequirementId { get; set; }
    public double Probability { get; set; }
    public required string Forecaster { get; set; }
    // yyyy-MM-dd, the day the question should be settled by.
    public required string ResolveBy { get; set; }
    public string? Rationale { get; set; }
    public bool? Outcome { get; set; }
    public DateTimeOffset? ResolvedAt { get; set; }
}

// Privacy opt-out tracking per subject and data broker (18-12-26, People Intelligence Upgrade).
// Owner-private via CreatedBy, never shared without explicit consent.
public static class IntelBrokerOptOutStatus
{
    public const string NotChecked = "not_checked";
    public const string Exposed = "exposed";
    public const string Requested = "requested";
    public const string Removed = "removed";

    public static readonly IReadOnlySet<string> All = new HashSet<string>(StringComparer.Ordinal)
    {
        NotChecked, Exposed, Requested, Removed
    };
}

public sealed class IntelBrokerOptOut : AuditableEntity
{
    public required string SubjectKey { get; set; }
    public required string SubjectName { get; set; }
    public required string Domain { get; set; }
    public required string SiteName { get; set; }
    public string Status { get; set; } = IntelBrokerOptOutStatus.NotChecked;
    public string? IndexedUrl { get; set; }
    public string? RemovalUrl { get; set; }
    public DateTimeOffset? RequestedAt { get; set; }
    public DateTimeOffset? VerifiedRemovedAt { get; set; }
    public string? Notes { get; set; }
}
