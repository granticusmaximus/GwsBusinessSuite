using GwsBusinessSuite.Domain.Common;

namespace GwsBusinessSuite.Domain.Entities;

// A promise, made by the person or to them (12-12-26, SentinelGPT operator plan 1.2): "I'll send the
// quote Friday". Found in their mail, chats and meeting notes, or added by hand. Private to its owner.
public sealed class SentinelCommitment : AuditableEntity
{
    public required string OwnerUsername { get; set; }
    public required string What { get; set; }
    // The other side: who it was promised to (mine) or who promised it (theirs).
    public string? Who { get; set; }
    // "mine" or "theirs".
    public required string Direction { get; set; }
    // When it's due, as Unix milliseconds (SQLite can't order DateTimeOffset); null when no date was given.
    public long? DueUnixMs { get; set; }
    // "open", "done" or "dropped".
    public string Status { get; set; } = "open";
    // "mail", "chat", "note" or "manual"; SourceRef is the message or page it came from.
    public string SourceKind { get; set; } = "manual";
    public string? SourceRef { get; set; }
    public string? SourceTitle { get; set; }
    public string? SourceLink { get; set; }
    // The words it was found in, so the person can see why.
    public string? Quote { get; set; }
    // Owner, direction, the other side and the wording, normalised: the same promise found twice is one.
    public required string Key { get; set; }
    public DateTimeOffset? ClosedAt { get; set; }
    // When the bell was told it's due soon, and that it's overdue: each once.
    public DateTimeOffset? DueNoticeAt { get; set; }
    public DateTimeOffset? OverdueNoticeAt { get; set; }
}

// A message or page already read for commitments, so each is read once.
public sealed class SentinelCommitmentScan : AuditableEntity
{
    public required string OwnerUsername { get; set; }
    public required string SourceRef { get; set; }
    public int Found { get; set; }
}
