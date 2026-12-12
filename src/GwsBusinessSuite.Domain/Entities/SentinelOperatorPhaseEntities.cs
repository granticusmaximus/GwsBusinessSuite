using GwsBusinessSuite.Domain.Common;

namespace GwsBusinessSuite.Domain.Entities;

// A model installed, updated, rebuilt, adopted or removed on one of SentinelGPT's machines (12-12-26,
// operator plan 1.5). Shown on AI health and in admins' bells; Removable when Remove may delete it
// (Mac models the app installed or updated; never the droplet's fixed set).
public sealed class AiModelChange : AuditableEntity
{
    public required string Machine { get; set; }
    public required string Model { get; set; }
    public required string Change { get; set; }
    public string? Detail { get; set; }
    public long AtUnixMs { get; set; }
    public bool Removable { get; set; }
    public bool Removed { get; set; }
}

// One replay of the everyday request set against one model (operator plan 1.4). FailedJson lists the
// cases it got wrong, with what it called.
public sealed class SentinelReplayScore : AuditableEntity
{
    public required string Model { get; set; }
    public required string Machine { get; set; }
    public int Passed { get; set; }
    public int Total { get; set; }
    public string FailedJson { get; set; } = "[]";
    // "nightly", "on demand", or "playbook:<owner>" for a playbook trial.
    public string Trigger { get; set; } = "nightly";
    public long RunAtUnixMs { get; set; }
}

// One card in a person's morning decision deck (operator plan 2): something the night shift prepared
// (a reply draft, an invoice reminder, meeting prep) with its evidence. Approving runs Tool with
// ArgumentsJson as the person; Edit changes Draft first. SecondOpinion is the other machine's view on a
// high-stakes card (plan 3).
public sealed class SentinelDecision : AuditableEntity
{
    public required string OwnerUsername { get; set; }
    // The night it was prepared, yyyy-MM-dd.
    public required string Deck { get; set; }
    public required string Kind { get; set; }
    public required string Title { get; set; }
    public string Evidence { get; set; } = string.Empty;
    public string? Draft { get; set; }
    public string? Tool { get; set; }
    public string? ArgumentsJson { get; set; }
    public string? Link { get; set; }
    public required string DedupeKey { get; set; }
    public string Status { get; set; } = "pending";
    public long AtUnixMs { get; set; }
    public long? DecidedAtUnixMs { get; set; }
    public string? Outcome { get; set; }
    public bool HighStakes { get; set; }
    public string? SecondOpinion { get; set; }
    public bool? OpinionsAgree { get; set; }
    // The SentinelAgentAction it ran as, so an Undo can find it.
    public Guid? ActionId { get; set; }
    public Guid? MissionId { get; set; }
}

// How far SentinelGPT may go on its own with one kind of action, per person (operator plan 3).
// Level 0 propose, 1 act with Undo, 2 act quietly (in the daily summary). Approvals count since the
// last change of level; one revert drops a level.
public sealed class SentinelTrust : AuditableEntity
{
    public required string OwnerUsername { get; set; }
    public required string ActionKind { get; set; }
    public int Level { get; set; }
    public int Approvals { get; set; }
    public int Reverts { get; set; }
    public long ChangedAtUnixMs { get; set; }
    public string? LastReason { get; set; }
}

// A standing goal with a number (operator plan 4): "unpaid invoices under 30 days". Measure is one of
// SentinelMissions.Measures; met when the reading is at or below Target (AtMost) or at or above it.
public sealed class SentinelMission : AuditableEntity
{
    public required string OwnerUsername { get; set; }
    public required string Goal { get; set; }
    public required string Measure { get; set; }
    public double Target { get; set; }
    public bool AtMost { get; set; } = true;
    public bool IsActive { get; set; } = true;
    public double? LastValue { get; set; }
    public long? LastMeasuredAtUnixMs { get; set; }
    public long NextReviewAtUnixMs { get; set; }
    public string? Plan { get; set; }
    public Guid? PageId { get; set; }
}

public sealed class SentinelMissionReading : AuditableEntity
{
    public Guid MissionId { get; set; }
    public double Value { get; set; }
    public long AtUnixMs { get; set; }
    public string? Note { get; set; }
}

// Something SentinelGPT learned from a correction (operator plan 5): an Undo, a declined Confirm, a
// rejected or edited decision. Folded into the person's playbook by the nightly rewrite.
public sealed class SentinelLesson : AuditableEntity
{
    public required string OwnerUsername { get; set; }
    public required string Source { get; set; }
    public required string Lesson { get; set; }
    public string? Example { get; set; }
    public long AtUnixMs { get; set; }
    public bool Folded { get; set; }
}

// A person's playbook: short rules SentinelGPT follows for them, rewritten from lessons and adopted
// only when it scores at least as well on the replay set as the one before (operator plan 5).
public sealed class SentinelPlaybook : AuditableEntity
{
    public required string OwnerUsername { get; set; }
    public required string Text { get; set; }
    public int Version { get; set; }
    public bool IsCurrent { get; set; }
    public int? Passed { get; set; }
    public int? Total { get; set; }
    public long AtUnixMs { get; set; }
    public string? Note { get; set; }
}

// A bulk or risky job tried first on a copy of the database (operator plan 6): every row it would add,
// change or remove, before and after. Approving runs it for real.
public sealed class SentinelRehearsal : AuditableEntity
{
    public required string OwnerUsername { get; set; }
    public Guid ConversationId { get; set; }
    public required string Summary { get; set; }
    public string StepsJson { get; set; } = "[]";
    public string ChangesJson { get; set; } = "[]";
    public string Status { get; set; } = "ready";
    public string? Problem { get; set; }
    public long AtUnixMs { get; set; }
}
