namespace GwsBusinessSuite.Application.ThreatIntel;

// Self-checks under My exposure (04-12-26, OSINT expansion phase 4). Checks run only for the
// identities someone registers as their own or a staff member's (email addresses and
// usernames), never as an open search for other people. Sources, all key-less: XposedOrNot
// (breaches an address appears in), keys.openpgp.org (published PGP keys), Gravatar (a public
// profile), WhatsMyName (which sites have an account under a username), plus lookalike domains of
// a watched domain and DNS blocklists for its mail servers. Passwords are checked in the browser
// against Pwned Passwords by k-anonymity and never reach this service.
public interface IIdentityExposureService
{
    Task<IReadOnlyList<WatchedIdentityView>> ListIdentitiesAsync(string username, CancellationToken cancellationToken = default);
    Task<WatchedIdentityView?> AddIdentityAsync(string value, string? label, string username, CancellationToken cancellationToken = default);
    Task<bool> RemoveIdentityAsync(Guid id, string username, CancellationToken cancellationToken = default);
    Task<IdentityExposureReport?> CheckIdentityAsync(Guid id, string username, CancellationToken cancellationToken = default);

    Task<LookalikeReport> FindLookalikesAsync(string domain, CancellationToken cancellationToken = default);
    Task<IReadOnlyList<MailBlocklistResult>> CheckMailBlocklistsAsync(string domain, CancellationToken cancellationToken = default);
}

public static class WatchedIdentityKinds
{
    public const string Email = "email";
    public const string Username = "username";
}

public sealed record WatchedIdentityView(Guid Id, string Value, string Kind, string? Label, DateTimeOffset? LastCheckedAt, int? LastScore);

public sealed record IdentityExposureReport(
    WatchedIdentityView Identity,
    int Score,
    IReadOnlyList<string> Breaches,
    bool? PgpKeyPublished,
    string? GravatarProfileUrl,
    IReadOnlyList<UsernameHit> Accounts,
    int SitesChecked,
    int SitesUnknown,
    IReadOnlyList<string> Errors,
    // GitHub and ORCID (04-12-26): public profiles and commits that show this identity.
    IReadOnlyList<FootprintHit>? Footprint = null);

public sealed record FootprintHit(string Source, string Title, string Url, string? Detail);

public sealed record UsernameHit(string Site, string Url, string? Category);

public sealed record LookalikeReport(string Domain, int Checked, IReadOnlyList<LookalikeDomain> Registered, IReadOnlyList<string> Errors);

public sealed record LookalikeDomain(string Domain, string Technique, IReadOnlyList<string> Addresses, bool HasMail, IReadOnlyList<string> PhishingFeeds);

public sealed record MailBlocklistResult(string MailServer, string Address, string List, bool? Listed);
