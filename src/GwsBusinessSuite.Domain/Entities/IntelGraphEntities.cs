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

// Every people search, with the purpose typed for it (P). The searcher sees their own log.
public sealed class IntelSearchLog : AuditableEntity
{
    public required string Kind { get; set; }
    public required string Query { get; set; }
    public required string Purpose { get; set; }
    public int ResultCount { get; set; }
}
