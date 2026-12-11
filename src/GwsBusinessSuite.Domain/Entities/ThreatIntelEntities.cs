using GwsBusinessSuite.Domain.Common;

namespace GwsBusinessSuite.Domain.Entities;

public static class ThreatAssetKinds
{
    public const string Domain = "domain";
    public const string Ip = "ip";
}

// A domain or IP the business owns, checked on a schedule by ThreatMonitorBackgroundService.
// SnapshotJson holds the last observed state (certificate expiry, CT hostnames, open ports...)
// so the next check reports only what changed.
public sealed class ThreatWatchAsset : AuditableEntity
{
    public required string Value { get; set; }
    public required string Kind { get; set; }
    public string? Label { get; set; }
    public DateTimeOffset? LastCheckedAt { get; set; }
    public string? SnapshotJson { get; set; }
    public string? LastError { get; set; }
}

// One piece of software the business runs (e.g. "Ollama"), matched against CISA KEV and
// recently published NVD CVEs.
public sealed class ThreatStackItem : AuditableEntity
{
    public required string Name { get; set; }
    public string? Vendor { get; set; }
    public string? Product { get; set; }
    // Comma-separated NVD keyword searches; defaults to Name when empty.
    public string? Keywords { get; set; }
}

public static class ThreatFindingSources
{
    public const string Asset = "asset";
    public const string EmailSecurity = "email";
    public const string Stack = "stack";
    public const string Dependency = "dependency";
}

public static class ThreatFindingSeverities
{
    public const string Critical = "critical";
    public const string High = "high";
    public const string Medium = "medium";
    public const string Low = "low";
    public const string Info = "info";
}

// Something the monitor found. Key is unique so re-running a check never duplicates a finding;
// ResolvedAt is set when a later check no longer sees it.
public sealed class ThreatFinding : AuditableEntity
{
    public required string Key { get; set; }
    public required string Source { get; set; }
    public required string Subject { get; set; }
    public required string Severity { get; set; }
    public required string Title { get; set; }
    public string? Detail { get; set; }
    public string? ReferenceUrl { get; set; }
    public DateTimeOffset LastSeenAt { get; set; }
    public DateTimeOffset? ResolvedAt { get; set; }
    public DateTimeOffset? AcknowledgedAt { get; set; }
    public string? AcknowledgedBy { get; set; }
    public DateTimeOffset? DigestedAt { get; set; }
}

// A saved Threat Intelligence lookup, so an investigation can be reopened or exported later.
public sealed class ThreatInvestigation : AuditableEntity
{
    public required string Query { get; set; }
    public required string Kind { get; set; }
    public required string Summary { get; set; }
    public required string ResultJson { get; set; }
    public Guid? ExportedWikiPageId { get; set; }
}

// An investigation case (04-12-26, OSINT expansion phase 3): lookups, notes, hypotheses and
// evidence kept together. Private to the person who opened it (CreatedBy), like Sentinel pages.
public sealed class ThreatCase : AuditableEntity
{
    public required string Title { get; set; }
    public string? Description { get; set; }
    public string Status { get; set; } = ThreatCaseStatuses.Open;
    public Guid? ExportedWikiPageId { get; set; }
}

public static class ThreatCaseStatuses
{
    public const string Open = "open";
    public const string Closed = "closed";
}

// One thing in a case: an indicator (with the saved lookup it came from), a note, a hypothesis,
// an evidence file (hashed on upload) or an archived page snapshot.
public sealed class ThreatCaseEntry : AuditableEntity
{
    public Guid CaseId { get; set; }
    public required string Kind { get; set; }
    public required string Title { get; set; }
    public string? Body { get; set; }
    public string? IndicatorKind { get; set; }
    public Guid? InvestigationId { get; set; }
    // Hypotheses: open, supported or refuted.
    public string? Verdict { get; set; }
    // Evidence files: where the bytes are, their SHA-256 and size.
    public string? StoragePath { get; set; }
    public string? Sha256 { get; set; }
    public long? SizeBytes { get; set; }
    public string? Url { get; set; }
    // Admiralty grade (11-12-26, intelligence unit 15): source reliability A-F and information
    // credibility 1-6, set by the analyst.
    public string? Reliability { get; set; }
    public int? Credibility { get; set; }
}

public static class ThreatCaseEntryKinds
{
    public const string Indicator = "indicator";
    public const string Note = "note";
    public const string Hypothesis = "hypothesis";
    public const string Evidence = "evidence";
    public const string Snapshot = "snapshot";
}

// Links an entry to a hypothesis as evidence for (Supports) or against it.
public sealed class ThreatCaseLink : AuditableEntity
{
    public Guid CaseId { get; set; }
    public Guid HypothesisId { get; set; }
    public Guid EntryId { get; set; }
    public bool Supports { get; set; }
}

public sealed class ThreatCaseVerdictRevision
{
    public Guid Id { get; set; } = Guid.NewGuid();
    public Guid HypothesisId { get; set; }
    public required string PreviousVerdict { get; set; }
    public required string Verdict { get; set; }
    public string? Rationale { get; set; }
    public required string ChangedBy { get; set; }
    public DateTimeOffset ChangedAt { get; set; }
}

// An email address or username someone registered as their own or a staff member's, for the
// self-checks under My exposure (04-12-26, phase 4). Private to whoever added it.
public sealed class ThreatWatchIdentity : AuditableEntity
{
    public required string Value { get; set; }
    public required string Kind { get; set; }
    public string? Label { get; set; }
    public DateTimeOffset? LastCheckedAt { get; set; }
    public int? LastScore { get; set; }
    // Identity watch (05-12-26): checks run only once the owner proved the identity is theirs.
    public DateTimeOffset? VerifiedAt { get; set; }
    // How: "mailbox" (a mailbox they connected in Mail), "email-code", or "profile:<url>".
    public string? VerifiedHow { get; set; }
    // SHA-256 of the pending one-time code (an emailed code, or the code to put in a profile).
    public string? VerificationCodeHash { get; set; }
    // The code to put in a profile is shown again until it's used, so it's kept in plain text;
    // an emailed code is never kept in plain text.
    public string? ProfileCode { get; set; }
    public DateTimeOffset? VerificationExpiresAt { get; set; }
    public int VerificationAttempts { get; set; }
}

// Something the identity watch found for a verified identity (05-12-26): a breach, an account,
// a public profile, a web page or a paste. Private to the identity's owner. ReadAt null means it
// shows in the bell.
public sealed class ThreatWatchIdentityHit : AuditableEntity
{
    public Guid IdentityId { get; set; }
    public required string Username { get; set; }
    // Unique per identity: "<source>:<what>", e.g. "breach:Adobe", "account:Reddit", "web:<url>".
    public required string Key { get; set; }
    public required string Source { get; set; }
    public required string Title { get; set; }
    public string? Url { get; set; }
    public string? Detail { get; set; }
    public DateTimeOffset FirstSeenAt { get; set; }
    public DateTimeOffset LastSeenAt { get; set; }
    public DateTimeOffset? ReadAt { get; set; }
}

// Single row: monitor schedule state and the daily digest settings.
public sealed class ThreatMonitorSettings : AuditableEntity
{
    public bool DigestEnabled { get; set; }
    public string? DigestRecipient { get; set; }
    public int DigestHourLocal { get; set; } = 7;
    public DateTimeOffset? LastDigestSentAt { get; set; }
    public DateTimeOffset? LastAssetCheckAt { get; set; }
    public DateTimeOffset? LastStackCheckAt { get; set; }
    public DateTimeOffset? LastDependencyCheckAt { get; set; }
}

// Per-admin "new since your last visit" marker for the KEV list.
public sealed class ThreatIntelUserState : AuditableEntity
{
    public required string Username { get; set; }
    public DateTimeOffset? LastKevVisitAt { get; set; }
}
