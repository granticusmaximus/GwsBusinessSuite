namespace GwsBusinessSuite.Application.Intelligence;

// Owner-private broker opt-out tracker, verified manual lead intake, audited phone reveal, and
// one-click private contact purge (18-12-26).
public interface IPeopleOsintService
{
    Task<IReadOnlyList<BrokerOptOutView>> ListOptOutsAsync(string owner, string? subjectName = null, CancellationToken cancellationToken = default);

    Task<BrokerOptOutView> UpsertOptOutAsync(string owner, BrokerOptOutUpdate update, CancellationToken cancellationToken = default);

    // Records an analyst-verified contact or broker lead into the owner's graph with explicit
    // Admiralty provenance (E5 for brokers, B2 for official registries) and minor hard-block.
    Task<VerifiedLeadRecorded> RecordVerifiedLeadAsync(string owner, VerifiedLeadRequest request, CancellationToken cancellationToken = default);

    // Returns the unmasked contact fact value and appends an immutable ContactReveal entry to IIntelLedger.
    Task<RevealedContact?> RevealContactAsync(string owner, Guid factId, CancellationToken cancellationToken = default);

    // Deletes all unpinned private-contact / broker reads and opt-out rows for a subject.
    Task<PrivateContactPurgeResult> PurgePrivateContactsAsync(string owner, string subjectName, CancellationToken cancellationToken = default);
}

public sealed record BrokerOptOutView(
    Guid Id,
    string SubjectKey,
    string SubjectName,
    string Domain,
    string SiteName,
    string Status,
    string? IndexedUrl,
    string? RemovalUrl,
    DateTimeOffset? RequestedAt,
    DateTimeOffset? VerifiedRemovedAt,
    string? Notes,
    DateTimeOffset UpdatedAt);

public sealed record BrokerOptOutUpdate(
    string SubjectName,
    string Domain,
    string SiteName,
    string Status,
    string? IndexedUrl = null,
    string? RemovalUrl = null,
    string? Notes = null);

public static class VerifiedLeadKinds
{
    public const string Phone = "phone";
    public const string Alias = "alias";
    public const string City = "city";
    public const string Relative = "relative";
    public const string ProfileUrl = "profile_url";
    public const string BrokerListing = "broker_listing";

    public static readonly IReadOnlyList<(string Key, string Label)> All =
    [
        (Phone, "Phone number (masked by default)"),
        (Alias, "Known alias / alternate name"),
        (City, "City / state / locality"),
        (Relative, "Associated person / relative"),
        (ProfileUrl, "Verified profile / record URL"),
        (BrokerListing, "Data broker listing sighting"),
    ];
}

public sealed record VerifiedLeadRequest(
    string SubjectName,
    string Kind,
    string Value,
    string SourceToolId,
    string PermissiblePurpose,
    string? SourceUrl = null,
    string? Notes = null,
    int? KnownBirthYear = null);

public sealed record VerifiedLeadRecorded(
    Guid EntityId,
    Guid ReadId,
    string MaskedDisplay,
    string Grade,
    string SourceLabel);

public sealed record RevealedContact(Guid FactId, string Value, string Source, DateTimeOffset RevealedAt);

public sealed record PrivateContactPurgeResult(int ReadsRemoved, int FactsRemoved, int OptOutsRemoved);
