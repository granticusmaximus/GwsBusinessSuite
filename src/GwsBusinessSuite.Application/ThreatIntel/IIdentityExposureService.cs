namespace GwsBusinessSuite.Application.ThreatIntel;

// Self-checks under My exposure. Since 05-12-26 (identity watch) an identity is checked only once
// its owner verified it, and the watch re-checks it daily and alerts on anything new.
// Originally (04-12-26, OSINT expansion phase 4). Checks run only for the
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
    // Null when the identity isn't theirs or isn't verified yet.
    Task<IdentityExposureReport?> CheckIdentityAsync(Guid id, string username, CancellationToken cancellationToken = default);

    // Identity watch (05-12-26). Proving an identity is yours: an email is verified at once when it's
    // a mailbox you connected in Mail, otherwise by a code emailed to it; a username by a code you put
    // in the public profile of an account with that name.
    Task<IdentityVerificationStep> StartVerificationAsync(Guid id, string username, CancellationToken cancellationToken = default);
    // An emailed or texted code (email addresses and phone numbers).
    Task<IdentityVerificationStep> ConfirmEmailCodeAsync(Guid id, string code, string username, CancellationToken cancellationToken = default);
    // A phone number (06-12-26): a code texted through the carrier's email-to-text gateway, sent by the
    // server's mail route. Only Verizon's gateway still runs, and Verizon ends it by 31-03-27.
    Task<IdentityVerificationStep> StartPhoneVerificationAsync(Guid id, string carrier, string username, CancellationToken cancellationToken = default);
    Task<IdentityVerificationStep> ConfirmProfileAsync(Guid id, string profileUrl, string username, CancellationToken cancellationToken = default);

    // What the watch has found, newest first (identityId null: all of yours).
    Task<IReadOnlyList<IdentityHitView>> ListHitsAsync(string username, Guid? identityId = null, CancellationToken cancellationToken = default);
    // Unread hits, for the bell.
    Task<IReadOnlyList<IdentityHitView>> ListUnreadHitsAsync(string username, CancellationToken cancellationToken = default);
    Task MarkHitReadAsync(string username, Guid hitId, CancellationToken cancellationToken = default);
    Task MarkAllHitsReadAsync(string username, CancellationToken cancellationToken = default);

    // The background watch: re-checks verified identities not checked for a day (a few per call).
    // Returns how many were checked.
    Task<int> RunWatchAsync(CancellationToken cancellationToken = default);

    Task<LookalikeReport> FindLookalikesAsync(string domain, CancellationToken cancellationToken = default);
    Task<IReadOnlyList<MailBlocklistResult>> CheckMailBlocklistsAsync(string domain, CancellationToken cancellationToken = default);
}

public static class WatchedIdentityKinds
{
    public const string Email = "email";
    public const string Username = "username";
    public const string Phone = "phone";
}

// Carriers whose email-to-text gateway still delivers (06-12-26): AT&T's closed 17-06-25 and T-Mobile's
// in December 2024; Verizon's closes by 31-03-27 and may refuse some senders before then.
public static class PhoneCarriers
{
    public static readonly IReadOnlyDictionary<string, (string Name, string Gateway)> Gateways = new Dictionary<string, (string, string)>(StringComparer.OrdinalIgnoreCase)
    {
        ["verizon"] = ("Verizon", "vtext.com"),
    };
}

// Phone numbers as stored: "+1" and 10 digits for the US, else "+" and 8-15 digits.
public static class PhoneNumbers
{
    public static string? Normalize(string value)
    {
        var trimmed = (value ?? string.Empty).Trim();
        if (trimmed.Length == 0 || trimmed.Any(c => char.IsLetter(c) || c == '@')) return null;
        if (trimmed.Any(c => !(char.IsDigit(c) || c is '+' or ' ' or '-' or '.' or '(' or ')'))) return null;
        var digits = new string(trimmed.Where(char.IsDigit).ToArray());
        if (digits.Length == 10 && !trimmed.StartsWith('+')) return "+1" + digits;
        if (digits.Length == 11 && digits[0] == '1') return "+" + digits;
        return trimmed.StartsWith('+') && digits.Length is >= 8 and <= 15 ? "+" + digits : null;
    }

    // The ways a US number is written ("478-733-5239", "(478) 733-5239", "478.733.5239", "4787335239").
    public static IReadOnlyList<string> WrittenForms(string normalized)
    {
        var digits = normalized.TrimStart('+');
        if (digits.Length == 11 && digits[0] == '1')
        {
            var d = digits[1..];
            return [$"{d[..3]}-{d[3..6]}-{d[6..]}", $"({d[..3]}) {d[3..6]}-{d[6..]}", $"{d[..3]}.{d[3..6]}.{d[6..]}", d];
        }
        return [normalized];
    }
}

public sealed record WatchedIdentityView(Guid Id, string Value, string Kind, string? Label, DateTimeOffset? LastCheckedAt, int? LastScore,
    DateTimeOffset? VerifiedAt = null, string? VerifiedHow = null, string? PendingProfileCode = null, bool EmailCodePending = false)
{
    public bool IsVerified => VerifiedAt is not null;
}

// Where verification stands after a step. Message says what happened or what to do next.
public sealed record IdentityVerificationStep(bool Verified, string Message, string? ProfileCode = null, bool EmailCodeSent = false);

public static class IdentityHitSources
{
    public const string Breach = "breach";
    public const string Account = "account";
    public const string Profile = "profile";
    public const string Web = "web";
    public const string Paste = "paste";
    public const string Other = "other";

    public static string Label(string source) => source switch
    {
        Breach => "Breach",
        Account => "Account",
        Profile => "Public profile",
        Web => "Web mention",
        Paste => "Paste",
        _ => "Other",
    };
}

public sealed record IdentityHitView(Guid Id, Guid IdentityId, string IdentityValue, string Source, string Title, string? Url, string? Detail,
    DateTimeOffset FirstSeenAt, DateTimeOffset LastSeenAt, bool IsRead);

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
    IReadOnlyList<FootprintHit>? Footprint = null,
    // Web pages that show the identity (SearXNG, 05-12-26).
    IReadOnlyList<FootprintHit>? WebMentions = null);

public sealed record FootprintHit(string Source, string Title, string Url, string? Detail);

public sealed record UsernameHit(string Site, string Url, string? Category);

// Which sites have an account under a username (WhatsMyName), for the people search (10-12-26):
// Admin only, a purpose logged for each search (IPeopleSearchService). My exposure keeps using
// it only for identities their owner verified.
public interface IUsernamePresenceService
{
    Task<UsernamePresence> ScanUsernameAsync(string username, CancellationToken cancellationToken = default);
}

public sealed record UsernamePresence(IReadOnlyList<UsernameHit> Hits, int Checked, int Unknown,
    IReadOnlyDictionary<string, int>? CatalogCounts = null);

public sealed record LookalikeReport(string Domain, int Checked, IReadOnlyList<LookalikeDomain> Registered, IReadOnlyList<string> Errors);

public sealed record LookalikeDomain(string Domain, string Technique, IReadOnlyList<string> Addresses, bool HasMail, IReadOnlyList<string> PhishingFeeds);

public sealed record MailBlocklistResult(string MailServer, string Address, string List, bool? Listed);
