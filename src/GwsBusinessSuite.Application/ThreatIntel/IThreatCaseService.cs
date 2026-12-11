using GwsBusinessSuite.Application.Hazards;

namespace GwsBusinessSuite.Application.ThreatIntel;

// Investigation cases (04-12-26, OSINT expansion phase 3). Every call takes the person acting and
// only ever touches their own cases: a case is private to whoever opened it, like a Sentinel page,
// with no admin bypass. A case someone else owns reads as not found.
public interface IThreatCaseService
{
    Task<IReadOnlyList<ThreatCaseSummary>> ListAsync(string username, CancellationToken cancellationToken = default);
    Task<IReadOnlyList<HazardFeature>> ListCountryPinsAsync(
        string username, CancellationToken cancellationToken = default);
    Task<ThreatCaseSummary> CreateAsync(string title, string? description, string username, CancellationToken cancellationToken = default);
    Task<ThreatCaseDetail?> GetAsync(Guid caseId, string username, CancellationToken cancellationToken = default);
    Task<bool> SetStatusAsync(Guid caseId, string status, string username, CancellationToken cancellationToken = default);
    Task<bool> DeleteAsync(Guid caseId, string username, CancellationToken cancellationToken = default);

    // Adds a saved investigation (from Recent) to the case; adding the same one twice is a no-op.
    Task<ThreatCaseEntryView?> AddInvestigationAsync(Guid caseId, Guid investigationId, string username, CancellationToken cancellationToken = default);
    Task<ThreatCaseEntryView?> AddPublicProfileAsync(Guid caseId, Guid identityId, string source, string url, string username, CancellationToken cancellationToken = default);
    Task<ThreatCaseEntryView?> AddNoteAsync(Guid caseId, string title, string? body, string username, CancellationToken cancellationToken = default);
    Task<ThreatCaseEntryView?> AddHypothesisAsync(Guid caseId, string statement, string username, CancellationToken cancellationToken = default);
    Task<bool> SetHypothesisQuestionsAsync(Guid caseId, Guid hypothesisId, string? questions, string username, CancellationToken cancellationToken = default);
    Task<ThreatCaseEntryView?> AddEvidenceAsync(Guid caseId, string fileName, Stream content, string username, CancellationToken cancellationToken = default);
    // Asks the Wayback Machine to archive the page now and records the snapshot.
    Task<ThreatCaseEntryView?> ArchiveUrlAsync(Guid caseId, string url, string username, CancellationToken cancellationToken = default);
    Task<bool> SetVerdictAsync(Guid caseId, Guid hypothesisId, string verdict, string username, CancellationToken cancellationToken = default);
    Task<bool> RecordVerdictAsync(Guid caseId, Guid hypothesisId, string verdict, string? rationale, string username, CancellationToken cancellationToken = default);
    Task<bool> LinkAsync(Guid caseId, Guid hypothesisId, Guid entryId, bool supports, string username, CancellationToken cancellationToken = default);
    Task<bool> UnlinkAsync(Guid caseId, Guid hypothesisId, Guid entryId, string username, CancellationToken cancellationToken = default);
    Task<bool> DeleteEntryAsync(Guid caseId, Guid entryId, string username, CancellationToken cancellationToken = default);

    Task<EvidenceFile?> OpenEvidenceAsync(Guid caseId, Guid entryId, string username, CancellationToken cancellationToken = default);
    Task<Guid?> ExportToSentinelAsync(Guid caseId, bool maskIndicators, string username, CancellationToken cancellationToken = default);

    // Grades an entry on the Admiralty scale ("B2"); null or empty clears it. False for a bad grade.
    Task<bool> SetGradeAsync(Guid caseId, Guid entryId, string? grade, string username, CancellationToken cancellationToken = default);

    // Opens a new case from a STIX 2.1 bundle (ThreatCaseStix.Parse); null when it isn't one.
    Task<StixImportResult?> ImportStixAsync(string json, string username, CancellationToken cancellationToken = default);
}

public sealed record StixImportResult(ThreatCaseSummary Case, int Indicators, int Notes, int Skipped);

public static class ThreatCaseLimits
{
    public const long MaxEvidenceBytes = 25 * 1024 * 1024;
    public const int MaxVerdictRationaleLength = 2000;
    public const int MaxHypothesisQuestionsLength = 2000;
}

public static class ThreatCaseVerdicts
{
    public const string Open = "open";
    public const string Supported = "supported";
    public const string Refuted = "refuted";
    public static readonly string[] All = [Open, Supported, Refuted];
}

public sealed record ThreatCaseSummary(Guid Id, string Title, string? Description, string Status, int EntryCount, DateTimeOffset CreatedAt, DateTimeOffset? UpdatedAt, Guid? ExportedWikiPageId);

public sealed record ThreatCaseEntryView(
    Guid Id, string Kind, string Title, string? Body, string? IndicatorKind, Guid? InvestigationId,
    string? Verdict, string? Sha256, long? SizeBytes, string? Url, DateTimeOffset CreatedAt, string? Grade = null);

public sealed record ThreatCaseLinkView(Guid HypothesisId, Guid EntryId, bool Supports);

public sealed record ThreatCaseDetail(
    ThreatCaseSummary Case,
    IReadOnlyList<ThreatCaseEntryView> Entries,
    IReadOnlyList<ThreatCaseLinkView> Links,
    ThreatCaseGraph Graph,
    IReadOnlyList<ThreatCaseEvent> Timeline,
    IReadOnlyList<ThreatCaseCountry>? Countries = null)
{
    public IReadOnlyList<ThreatCaseVerdictChange> VerdictChanges { get; init; } = [];
}

public sealed record ThreatCaseVerdictChange(
    Guid HypothesisId, string PreviousVerdict, string Verdict, string? Rationale, string ChangedBy, DateTimeOffset ChangedAt);

public sealed record ThreatCaseCountry(string Code, string Name, double Latitude, double Longitude, int IndicatorCount);

public sealed record EvidenceFile(string FileName, string ContentType, Stream Content);
