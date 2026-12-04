namespace GwsBusinessSuite.Application.ThreatIntel;

// What an IP address has been doing (04-12-26, OSINT expansion phase 2b): attack reports to the
// SANS Internet Storm Center (DShield), whether GreyNoise sees it mass-scanning the internet or
// knows it as a benign service, and the Tor relays it runs (Onionoo). All key-less; GreyNoise
// allows only about ten lookups a day without a key, so its answers are cached for a day and it
// is skipped for the rest of the day once the limit is reached.
public interface IIpActivityService
{
    Task<IpActivityResult> InvestigateAsync(string ipAddress, CancellationToken cancellationToken = default);
}

public sealed record IpActivityResult(
    string IpAddress,
    IscReport? Isc,
    GreyNoiseReport? GreyNoise,
    IReadOnlyList<TorRelay> TorRelays,
    IReadOnlyList<string> Errors);

// Reports is how many packets/reports DShield sensors logged, Targets how many distinct targets.
public sealed record IscReport(int? Reports, int? Targets, DateOnly? FirstSeen, DateOnly? LastSeen, IReadOnlyList<string> ThreatFeeds)
{
    public bool Seen => (Reports ?? 0) > 0 || ThreatFeeds.Count > 0;
}

// Noise: seen scanning the internet. Riot: a known benign service (a CDN, a search crawler).
public sealed record GreyNoiseReport(bool Noise, bool Riot, string? Classification, string? Name, DateOnly? LastSeen, string Link);

public sealed record TorRelay(string Nickname, string Fingerprint, IReadOnlyList<string> Flags, bool Running, DateTimeOffset? FirstSeen, DateTimeOffset? LastSeen, bool IsExit);
