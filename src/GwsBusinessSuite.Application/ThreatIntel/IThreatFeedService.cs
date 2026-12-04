namespace GwsBusinessSuite.Application.ThreatIntel;

// Three fresh feeds for Threat Intelligence (06-11-26): new CVEs (CIRCL), malicious packages
// (GitHub Advisory Database) and cyber-incident 8-K filings (SEC EDGAR, once a contact is set).
// The contract lives here since 04-12-26 so the Signals stream can merge these items with the
// other feeds; the Web layer used to inject the Infrastructure class directly.
public interface IThreatFeedService
{
    // Filings older than this many days aren't fetched.
    const int DisclosureDays = 45;

    Task<IReadOnlyList<NewCve>> NewCvesAsync(CancellationToken ct = default);
    Task<IReadOnlyList<MaliciousPackage>> MaliciousPackagesAsync(CancellationToken ct = default);
    Task<CyberDisclosures> CyberDisclosuresAsync(CancellationToken ct = default);
}

public sealed record NewCve(string Id, DateTimeOffset Published, string? Vendor, string? Product, string Summary, double? Score, string? Severity);

public sealed record MaliciousPackage(string Id, string Ecosystem, string Name, string Summary, DateTimeOffset? Published, string Url);

public sealed record CyberDisclosure(string Company, DateOnly Filed, string Url);

public sealed record CyberDisclosures(bool Configured, IReadOnlyList<CyberDisclosure> Filings, string? Note);
