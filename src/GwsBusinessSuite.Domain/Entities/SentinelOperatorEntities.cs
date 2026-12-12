using GwsBusinessSuite.Domain.Common;

namespace GwsBusinessSuite.Domain.Entities;

// Something that happened in the app (12-12-26, SentinelGPT operator plan 1.1): a ticket opened, an
// invoice paid, a threat finding. Every notifier writes here once per DedupeKey, so a restart or a
// repeated notice never fires a rule twice. Audience is the one person it belongs to, or null for a
// business-wide event that only admins' rules may see. AtUnixMs orders and filters them (SQLite can't
// compare DateTimeOffset).
public sealed class SentinelEvent : AuditableEntity
{
    public required string Kind { get; set; }
    public required string DedupeKey { get; set; }
    public string? Audience { get; set; }
    public required string Title { get; set; }
    public string? Detail { get; set; }
    public string? Link { get; set; }
    public long AtUnixMs { get; set; }
}

// "When a customer replies to a ticket, draft my answer" (12-12-26): a person's rule that runs SentinelGPT
// read-only as them when a matching event arrives. Events that arrive close together go into one run;
// Cooldown keeps it from running more often than that. LastEventAtUnixMs is how far through the events
// it has got. The answer goes to the rule's private page (PageId), the bell and their phone.
public sealed class SentinelEventRule : AuditableEntity
{
    public required string OwnerUsername { get; set; }
    public required string EventKind { get; set; }
    // Words that must all appear in the event (its title and detail), or null for every one of the kind.
    public string? Words { get; set; }
    public required string Instruction { get; set; }
    public int CooldownMinutes { get; set; } = 15;
    public bool IsActive { get; set; } = true;
    public long LastEventAtUnixMs { get; set; }
    public DateTimeOffset? LastRunAt { get; set; }
    public Guid? LastRunId { get; set; }
    public string? LastOutcome { get; set; }
    public bool LastFailed { get; set; }
    public int RunCount { get; set; }
    public Guid? PageId { get; set; }
}
