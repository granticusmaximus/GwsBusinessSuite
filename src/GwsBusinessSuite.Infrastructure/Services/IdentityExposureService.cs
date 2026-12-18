using System.Collections.Concurrent;
using System.Net;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Text.RegularExpressions;
using GwsBusinessSuite.Application.Abstractions;
using GwsBusinessSuite.Application.ThreatIntel;
using GwsBusinessSuite.Domain.Entities;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Caching.Memory;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;
using GwsBusinessSuite.Application.Mail;
using MimeKit;

namespace GwsBusinessSuite.Infrastructure.Services;

// Phase 4 of the OSINT expansion (04-12-26). Sources, each confirmed live that day:
//   XposedOrNot api.xposedornot.com/v1/check-email/<email>: {"breaches": [[names]]}, 404 when none.
//   keys.openpgp.org/vks/v1/by-email/<email>: 200 with a key, 404 without.
//   Gravatar <md5>.json: 200 with a public profile, 404 without.
//   GitHub (04-12-26, key-less, 10 searches a minute): search/users?q=<email> in:email for accounts
//     that show the address, search/commits?q=author-email:<email> for public commits carrying it,
//     users/<name> for a username's public profile.
//   ORCID pub.orcid.org/v3.0/expanded-search/?q=email:<email>: researcher profiles listing it.
//   WhatsMyName wmn-data.json (CC BY-SA 4.0, credited on the page): per site a check URL with
//     {account}, and the status code and text that mean "account exists" (e_code/e_string) or
//     "doesn't" (m_code/m_string). Checked ten at a time within a time budget; sites that refuse
//     are paused by RefusedHostPauseHandler and count as unknown, never as clear.
//   Hudson Rock was planned too, but its free endpoint refuses automated requests (403), so it isn't used.
public sealed class IdentityExposureService(
    IAppDbContext dbContext,
    HttpClient httpClient,
    IDnsRecordLookup dns,
    IBlocklistService blocklists,
    IMemoryCache cache,
    TimeProvider timeProvider,
    ILogger<IdentityExposureService> logger,
    IHttpClientFactory? clients = null,
    IMailTransport? mailTransport = null,
    IOptions<GrowthReportEmailOptions>? smtpOptions = null,
    IMailService? mailboxes = null,
    IOllamaWebSearchService? webSearch = null,
    IdentityWatchNotifier? notifier = null) : IIdentityExposureService, IUsernamePresenceService
{
    private const string WhatsMyName = "https://raw.githubusercontent.com/WebBreacher/WhatsMyName/main/wmn-data.json";
    // Maigret's site list (MIT), merged in for the sites WhatsMyName doesn't cover (people search, unit A).
    internal const string MaigretSites = "https://raw.githubusercontent.com/soxoj/maigret/main/maigret/resources/data.json";
    internal const int MaigretExtraSites = 250;
    // Sherlock's site list (MIT, ~400+ sites), merged as a 3rd host-deduplicated catalog layer (18-12-26).
    internal const string SherlockSites = "https://raw.githubusercontent.com/sherlock-project/sherlock/master/sherlock_project/resources/data.json";
    internal const int SherlockExtraSites = 250;
    private static readonly TimeSpan UsernameBudget = TimeSpan.FromSeconds(75);
    private const int UsernameConcurrency = 10;
    private const int LookalikeConcurrency = 12;

    // Mail blocklists queried by DNS (127.0.0.x means listed; 127.255.255.x means the list refused
    // the resolver, so the answer is unknown).
    private static readonly (string Name, string Zone)[] MailBlocklists =
        [("Spamhaus ZEN", "zen.spamhaus.org"), ("SpamCop", "bl.spamcop.net"), ("Barracuda", "b.barracudacentral.org")];

    public async Task<IReadOnlyList<WatchedIdentityView>> ListIdentitiesAsync(string username, CancellationToken cancellationToken = default) =>
        (await dbContext.ThreatWatchIdentities.AsNoTracking().Where(i => i.CreatedBy == username).ToListAsync(cancellationToken))
            .OrderBy(i => i.Kind).ThenBy(i => i.Value).Select(ToView).ToList();

    public async Task<WatchedIdentityView?> AddIdentityAsync(string value, string? label, string username, CancellationToken cancellationToken = default)
    {
        var trimmed = value.Trim();
        var phone = PhoneNumbers.Normalize(trimmed);
        var kind = ThreatIndicatorClassifier.Classify(trimmed).Kind == IndicatorKind.Email ? WatchedIdentityKinds.Email
            : phone is not null ? WatchedIdentityKinds.Phone
            : System.Text.RegularExpressions.Regex.IsMatch(trimmed, "^[A-Za-z0-9._-]{2,40}$") ? WatchedIdentityKinds.Username
            : null;
        if (kind is null) return null;
        var normalized = kind switch { WatchedIdentityKinds.Email => trimmed.ToLowerInvariant(), WatchedIdentityKinds.Phone => phone!, _ => trimmed };
        var existing = await dbContext.ThreatWatchIdentities.AsNoTracking().FirstOrDefaultAsync(i => i.CreatedBy == username && i.Value == normalized, cancellationToken);
        if (existing is not null) return ToView(existing);
        var entity = new ThreatWatchIdentity { Value = normalized, Kind = kind, Label = string.IsNullOrWhiteSpace(label) ? null : label.Trim(), CreatedBy = username };
        dbContext.ThreatWatchIdentities.Add(entity);
        await dbContext.SaveChangesAsync(cancellationToken);
        return ToView(entity);
    }

    public async Task<bool> RemoveIdentityAsync(Guid id, string username, CancellationToken cancellationToken = default)
    {
        var entity = await dbContext.ThreatWatchIdentities.FirstOrDefaultAsync(i => i.Id == id && i.CreatedBy == username, cancellationToken);
        if (entity is null) return false;
        dbContext.ThreatWatchIdentityHits.RemoveRange(await dbContext.ThreatWatchIdentityHits.Where(h => h.IdentityId == id).ToListAsync(cancellationToken));
        dbContext.ThreatWatchIdentities.Remove(entity);
        await dbContext.SaveChangesAsync(cancellationToken);
        return true;
    }

    public async Task<IdentityExposureReport?> CheckIdentityAsync(Guid id, string username, CancellationToken cancellationToken = default)
    {
        var entity = await dbContext.ThreatWatchIdentities.FirstOrDefaultAsync(i => i.Id == id && i.CreatedBy == username, cancellationToken);
        if (entity is null || entity.VerifiedAt is null) return null;
        return await CheckCoreAsync(entity, interactive: true, cancellationToken);
    }

    private async Task<IdentityExposureReport> CheckCoreAsync(ThreatWatchIdentity entity, bool interactive, CancellationToken cancellationToken)
    {
        var firstCheck = entity.LastCheckedAt is null;
        var errors = new ConcurrentBag<string>();
        var webTask = Safe(() => entity.Kind == WatchedIdentityKinds.Phone
            ? PhoneMentionsAsync(entity.Value, cancellationToken)
            : WebMentionsAsync(entity.Value, cancellationToken), "Web search", errors);
        IReadOnlyList<string> breaches = [];
        bool? pgp = null;
        string? gravatar = null;
        IReadOnlyList<UsernameHit> accounts = [];
        IReadOnlyList<FootprintHit> footprint = [];
        int checkedSites = 0, unknownSites = 0;

        if (entity.Kind == WatchedIdentityKinds.Phone)
        {
            // Phone numbers (06-12-26): web pages that show the number in any usual written form. Breach
            // services don't look up numbers; the paste watch matches them too.
        }
        else if (entity.Kind == WatchedIdentityKinds.Email)
        {
            var breachTask = Safe(() => GetBreachesAsync(entity.Value, cancellationToken), "XposedOrNot", errors);
            var pgpTask = Safe(() => HasPgpKeyAsync(entity.Value, cancellationToken), "keys.openpgp.org", errors);
            var gravatarTask = Safe(() => GetGravatarAsync(entity.Value, cancellationToken), "Gravatar", errors);
            // The part before @ is often a username used elsewhere too.
            var local = entity.Value.Split('@')[0];
            var usernameTask = System.Text.RegularExpressions.Regex.IsMatch(local, "^[A-Za-z0-9._-]{3,40}$")
                ? Safe(() => CheckUsernameAsync(local, cancellationToken), "WhatsMyName", errors)
                : Task.FromResult<UsernameScan?>(null);
            var githubTask = Safe(() => GitHubByEmailAsync(entity.Value, cancellationToken), "GitHub", errors);
            var orcidTask = Safe(() => OrcidByEmailAsync(entity.Value, cancellationToken), "ORCID", errors);
            await Task.WhenAll(breachTask, pgpTask, gravatarTask, usernameTask, githubTask, orcidTask);
            footprint = [.. await githubTask ?? [], .. await orcidTask ?? []];
            breaches = await breachTask ?? [];
            pgp = await pgpTask;
            gravatar = await gravatarTask;
            if (await usernameTask is { } scan) (accounts, checkedSites, unknownSites) = (scan.Hits, scan.Checked, scan.Unknown);
        }
        else
        {
            var scanTask = Safe(() => CheckUsernameAsync(entity.Value, cancellationToken), "WhatsMyName", errors);
            var githubTask = Safe(() => GitHubProfileAsync(entity.Value, cancellationToken), "GitHub", errors);
            var gitLabTask = Safe(() => GitLabProfileAsync(entity.Value, cancellationToken), "GitLab", errors);
            await Task.WhenAll(scanTask, githubTask, gitLabTask);
            if (await scanTask is { } scan) (accounts, checkedSites, unknownSites) = (scan.Hits, scan.Checked, scan.Unknown);
            footprint = [.. await githubTask ?? [], .. await gitLabTask ?? []];
        }

        var web = await webTask ?? [];
        var score = ExposureScore.Compute(breaches.Count, accounts.Count, pgp == true, gravatar is not null);
        var now = timeProvider.GetUtcNow();
        entity.LastCheckedAt = now;
        entity.LastScore = score;
        var report = new IdentityExposureReport(ToView(entity), score, breaches, pgp, gravatar, accounts, checkedSites, unknownSites, errors.Distinct().ToList(), footprint, web);
        // Found by a check you ran, or the first time: you see it on screen, so it's already read.
        // Found later by the background watch: unread, so the bell shows it.
        var fresh = await RecordHitsAsync(entity, HitsFrom(report), markRead: interactive || firstCheck, now, cancellationToken);
        await dbContext.SaveChangesAsync(cancellationToken);
        // New finds from the background watch go to the owner's devices too (Web Push), a few at most.
        if (notifier is not null && entity.CreatedBy is { } owner)
            foreach (var hit in fresh.Where(h => h.ReadAt is null).Take(MaxPushedPerCheck))
                notifier.Raise(owner, ToHitView(hit, entity.Value));
        return report;
    }

    // ---- Identity watch (05-12-26) ----

    private static readonly TimeSpan CodeLifetime = TimeSpan.FromMinutes(30);
    private static readonly TimeSpan ResendAfter = TimeSpan.FromSeconds(60);
    internal const int MaxCodeAttempts = 5;
    public static readonly TimeSpan WatchInterval = TimeSpan.FromHours(24);
    internal const int WatchPerRun = 2;

    public async Task<IdentityVerificationStep> StartVerificationAsync(Guid id, string username, CancellationToken cancellationToken = default)
    {
        var entity = await dbContext.ThreatWatchIdentities.FirstOrDefaultAsync(i => i.Id == id && i.CreatedBy == username, cancellationToken);
        if (entity is null) return new(false, "That identity isn't in your list.");
        if (entity.VerifiedAt is not null) return new(true, "Already verified.");
        var now = timeProvider.GetUtcNow();

        if (entity.Kind == WatchedIdentityKinds.Email)
        {
            if (mailboxes is not null && await OwnsMailboxAsync(username, entity.Value, cancellationToken))
            {
                MarkVerified(entity, "mailbox", now);
                await dbContext.SaveChangesAsync(cancellationToken);
                return new(true, "Verified: it's a mailbox you connected in Mail.");
            }
            if (entity.ProfileCode is null && entity.VerificationCodeHash is not null && entity.VerificationExpiresAt is { } expires
                && expires - CodeLifetime + ResendAfter > now)
                return new(false, "A code was just sent. Wait a minute before asking for another.", EmailCodeSent: true);
            if (mailTransport is null || smtpOptions is null || !mailTransport.Describe(smtpOptions.Value).CanSend
                || !MailboxAddress.TryParse(smtpOptions.Value.FromAddress, out var from))
                return new(false, "This server can't send email yet, so the code can't be sent. Connect this address in Mail to verify it instead.");

            var code = RandomNumberGenerator.GetInt32(0, 1_000_000).ToString("D6", System.Globalization.CultureInfo.InvariantCulture);
            var message = new MimeMessage();
            message.From.Add(from);
            message.To.Add(MailboxAddress.Parse(entity.Value));
            message.Subject = $"GWS identity watch code: {code}";
            message.Body = new TextPart("plain")
            {
                Text = $"Your code is {code}. Enter it under Threat Intelligence > My exposure to confirm this address is yours. It works for 30 minutes.\n\nIf you didn't ask for this, ignore this email: nothing is checked until the code is entered.",
            };
            await mailTransport.SendAsync(message, smtpOptions.Value, "identity-verify", cancellationToken);
            entity.VerificationCodeHash = HashVerificationCode(entity.Id, code);
            entity.ProfileCode = null;
            entity.VerificationExpiresAt = now + CodeLifetime;
            entity.VerificationAttempts = 0;
            await dbContext.SaveChangesAsync(cancellationToken);
            return new(false, $"A 6-digit code was sent to {entity.Value}.", EmailCodeSent: true);
        }

        if (entity.Kind == WatchedIdentityKinds.Phone)
            return new(false, "Choose your carrier to get a code by text.");

        // A username: a code to put in the public profile of an account with that name.
        if (entity.ProfileCode is null || entity.VerificationExpiresAt is not { } until || until <= now)
        {
            entity.ProfileCode = NewProfileCode();
            entity.VerificationCodeHash = HashVerificationCode(entity.Id, entity.ProfileCode);
            entity.VerificationExpiresAt = now + TimeSpan.FromDays(1);
            entity.VerificationAttempts = 0;
            await dbContext.SaveChangesAsync(cancellationToken);
        }
        return new(false, $"Put {entity.ProfileCode} in the bio or about text of one of your public profiles named {entity.Value}, then give its address. You can remove it afterwards.",
            ProfileCode: entity.ProfileCode);
    }

    public async Task<IdentityVerificationStep> StartPhoneVerificationAsync(Guid id, string carrier, string username, CancellationToken cancellationToken = default)
    {
        var entity = await dbContext.ThreatWatchIdentities.FirstOrDefaultAsync(i => i.Id == id && i.CreatedBy == username, cancellationToken);
        if (entity is null || entity.Kind != WatchedIdentityKinds.Phone) return new(false, "That number isn't in your list.");
        if (entity.VerifiedAt is not null) return new(true, "Already verified.");
        if (!PhoneCarriers.Gateways.TryGetValue(carrier ?? string.Empty, out var gateway))
            return new(false, "Texting a code works only through Verizon now: AT&T and T-Mobile closed their email-to-text gateways.");
        var digits = entity.Value.TrimStart('+');
        if (digits.Length != 11 || digits[0] != '1') return new(false, "Codes by text work only for US numbers.");
        var now = timeProvider.GetUtcNow();
        if (entity.VerificationCodeHash is not null && entity.ProfileCode is null && entity.VerificationExpiresAt is { } expires
            && expires - CodeLifetime + ResendAfter > now)
            return new(false, "A code was just sent. Wait a minute before asking for another.", EmailCodeSent: true);
        if (mailTransport is null || smtpOptions is null || !mailTransport.Describe(smtpOptions.Value).CanSend
            || !MailboxAddress.TryParse(smtpOptions.Value.FromAddress, out var from))
            return new(false, "This server can't send email yet, so it can't text a code. Connect a Google account under Automation > Credentials first.");

        var code = RandomNumberGenerator.GetInt32(0, 1_000_000).ToString("D6", System.Globalization.CultureInfo.InvariantCulture);
        var message = new MimeMessage();
        message.From.Add(from);
        message.To.Add(MailboxAddress.Parse($"{digits[1..]}@{gateway.Gateway}"));
        message.Subject = "GWS code";
        message.Body = new TextPart("plain") { Text = $"GWS identity watch code: {code}. Valid 30 minutes." };
        try
        {
            await mailTransport.SendAsync(message, smtpOptions.Value, "identity-verify", cancellationToken);
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            logger.LogInformation(ex, "Texting an identity code through the {Carrier} gateway failed", gateway.Name);
            return new(false, $"{gateway.Name}'s email-to-text gateway didn't take the message (it's being shut down). A paid SMS provider is the reliable way.");
        }
        entity.VerificationCodeHash = HashVerificationCode(entity.Id, code);
        entity.ProfileCode = null;
        entity.VerificationExpiresAt = now + CodeLifetime;
        entity.VerificationAttempts = 0;
        await dbContext.SaveChangesAsync(cancellationToken);
        return new(false, $"A 6-digit code was texted to your phone through {gateway.Name}. If it doesn't arrive in a few minutes, {gateway.Name}'s gateway may already refuse it.", EmailCodeSent: true);
    }

    public async Task<IdentityVerificationStep> ConfirmEmailCodeAsync(Guid id, string code, string username, CancellationToken cancellationToken = default)
    {
        var entity = await dbContext.ThreatWatchIdentities.FirstOrDefaultAsync(i => i.Id == id && i.CreatedBy == username, cancellationToken);
        if (entity is null || entity.Kind is not (WatchedIdentityKinds.Email or WatchedIdentityKinds.Phone)) return new(false, "That isn't in your list.");
        if (entity.VerifiedAt is not null) return new(true, "Already verified.");
        var now = timeProvider.GetUtcNow();
        if (entity.VerificationCodeHash is null || entity.ProfileCode is not null || entity.VerificationExpiresAt is not { } expires || expires <= now)
            return new(false, "The code has expired. Send a new one.");
        if (entity.VerificationAttempts >= MaxCodeAttempts) return new(false, "Too many wrong codes. Send a new one.");
        var trimmed = (code ?? string.Empty).Trim();
        if (!CryptographicOperations.FixedTimeEquals(Encoding.ASCII.GetBytes(HashVerificationCode(entity.Id, trimmed)), Encoding.ASCII.GetBytes(entity.VerificationCodeHash)))
        {
            entity.VerificationAttempts++;
            await dbContext.SaveChangesAsync(cancellationToken);
            return new(false, "That code isn't right.", EmailCodeSent: true);
        }
        MarkVerified(entity, "email-code", now);
        await dbContext.SaveChangesAsync(cancellationToken);
        return new(true, "Verified.");
    }

    public async Task<IdentityVerificationStep> ConfirmProfileAsync(Guid id, string profileUrl, string username, CancellationToken cancellationToken = default)
    {
        var entity = await dbContext.ThreatWatchIdentities.FirstOrDefaultAsync(i => i.Id == id && i.CreatedBy == username, cancellationToken);
        if (entity is null || entity.Kind != WatchedIdentityKinds.Username) return new(false, "That username isn't in your list.");
        if (entity.VerifiedAt is not null) return new(true, "Already verified.");
        var now = timeProvider.GetUtcNow();
        if (entity.ProfileCode is not { } code || entity.VerificationExpiresAt is not { } expires || expires <= now)
            return new(false, "Start again to get a fresh code.");
        if (entity.VerificationAttempts >= 20) return new(false, "Too many tries today. Start again tomorrow.");
        entity.VerificationAttempts++;
        await dbContext.SaveChangesAsync(cancellationToken);

        // Only a known site's own profile page for this exact name counts, so a page someone made
        // elsewhere at a URL containing the name can't prove anything.
        IReadOnlyList<string> patterns = [.. KnownProfilePatterns, .. (await GetSitesAsync(cancellationToken)).SelectMany(site => new[] { site.PrettyUrl, site.CheckUrl }).OfType<string>()];
        if (!Uri.TryCreate((profileUrl ?? string.Empty).Trim(), UriKind.Absolute, out var url) || MatchProfileUrl(url, entity.Value, patterns) is null)
            return new(false, $"That isn't a recognised profile page for {entity.Value}. Use the address of your profile on a site like GitHub, GitLab, Reddit or Mastodon.", ProfileCode: code);

        string body;
        try { body = await FetchProfileAsync(url, cancellationToken); }
        catch (HttpRequestException ex) when (ex.StatusCode == HttpStatusCode.NotFound)
        {
            return new(false, $"There's no profile at {url.AbsoluteUri}. Check the address, or use another site where you're {entity.Value}.", ProfileCode: code);
        }
        catch (Exception ex) when (ex is HttpRequestException or TaskCanceledException or InvalidOperationException)
        {
            logger.LogInformation(ex, "Couldn't read a profile page for identity verification");
            return new(false, "That page couldn't be read just now. Try again, or use another profile.", ProfileCode: code);
        }
        if (body.IndexOf(code, StringComparison.OrdinalIgnoreCase) < 0)
            return new(false, $"{code} isn't on that page yet. Some sites take a minute to update.", ProfileCode: code);

        MarkVerified(entity, "profile:" + url.AbsoluteUri, now);
        await dbContext.SaveChangesAsync(cancellationToken);
        return new(true, "Verified. You can take the code off your profile now.");
    }

    // GitHub and GitLab are checked by this service directly, so they count even if a catalog lacks them.
    private static readonly string[] KnownProfilePatterns = ["https://github.com/{account}", "https://gitlab.com/{account}"];

    // The profile URL in canonical form when it's one of the patterns filled with the name, else null.
    internal static Uri? MatchProfileUrl(Uri url, string account, IEnumerable<string> patterns)
    {
        if (url.Scheme != Uri.UriSchemeHttps || url.UserInfo.Length != 0 || !url.IsDefaultPort || url.Fragment.Length != 0) return null;
        static string Host(Uri u) => u.Host.StartsWith("www.", StringComparison.OrdinalIgnoreCase) ? u.Host[4..] : u.Host;
        static string Path(Uri u) => u.AbsolutePath.TrimEnd('/');
        foreach (var pattern in patterns)
        {
            if (!pattern.Contains("{account}", StringComparison.Ordinal)) continue;
            if (!Uri.TryCreate(pattern.Replace("{account}", Uri.EscapeDataString(account), StringComparison.Ordinal), UriKind.Absolute, out var expected)) continue;
            if (expected.Query.Length != 0 && expected.Query != url.Query) continue;
            if (string.Equals(Host(expected), Host(url), StringComparison.OrdinalIgnoreCase)
                && string.Equals(Path(expected), Path(url), StringComparison.OrdinalIgnoreCase))
                return url;
        }
        return null;
    }

    private async Task<string> FetchProfileAsync(Uri url, CancellationToken cancellationToken)
    {
        // The web-fetch client refuses private addresses on every connection, redirects included.
        var client = clients?.CreateClient(OllamaWebSearchService.FetchClientName) ?? httpClient;
        using var request = new HttpRequestMessage(HttpMethod.Get, url);
        using var response = await client.SendAsync(request, HttpCompletionOption.ResponseHeadersRead, cancellationToken);
        response.EnsureSuccessStatusCode();
        await using var stream = await response.Content.ReadAsStreamAsync(cancellationToken);
        var buffer = new byte[2_000_000];
        var read = 0;
        int n;
        while (read < buffer.Length && (n = await stream.ReadAsync(buffer.AsMemory(read), cancellationToken)) > 0) read += n;
        return Encoding.UTF8.GetString(buffer, 0, read);
    }

    private async Task<bool> OwnsMailboxAsync(string username, string address, CancellationToken cancellationToken)
    {
        try
        {
            return (await mailboxes!.ListAccountsAsync(username, cancellationToken))
                .Any(a => string.Equals(a.Address.Trim(), address, StringComparison.OrdinalIgnoreCase));
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            logger.LogInformation(ex, "Couldn't list mailboxes for identity verification");
            return false;
        }
    }

    private static void MarkVerified(ThreatWatchIdentity entity, string how, DateTimeOffset now)
    {
        entity.VerifiedAt = now;
        entity.VerifiedHow = how.Length > 500 ? how[..500] : how;
        entity.VerificationCodeHash = null;
        entity.ProfileCode = null;
        entity.VerificationExpiresAt = null;
        entity.VerificationAttempts = 0;
    }

    internal static string HashVerificationCode(Guid identityId, string code) =>
        Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(identityId.ToString("N") + ":" + code)));

    private static string NewProfileCode()
    {
        const string alphabet = "abcdefghjkmnpqrstuvwxyz23456789";
        return "gws-" + string.Create(10, 0, (span, _) => { for (var i = 0; i < span.Length; i++) span[i] = alphabet[RandomNumberGenerator.GetInt32(alphabet.Length)]; });
    }

    // A phone number in any of its usual written forms.
    private async Task<IReadOnlyList<FootprintHit>> PhoneMentionsAsync(string phone, CancellationToken cancellationToken)
    {
        if (webSearch is not { IsConfigured: true }) return [];
        var forms = PhoneNumbers.WrittenForms(phone);
        var results = await webSearch.SearchAsync(string.Join(" OR ", forms.Take(3).Select(f => $"\"{f}\"")), 20, cancellationToken);
        return forms.SelectMany(form => FilterWebMentions(results, form)).DistinctBy(hit => hit.Url).Take(15).ToList();
    }

    // Pages that show the identity verbatim (SearXNG, key-less).
    private async Task<IReadOnlyList<FootprintHit>> WebMentionsAsync(string value, CancellationToken cancellationToken)
    {
        if (webSearch is not { IsConfigured: true }) return [];
        var results = await webSearch.SearchAsync($"\"{value}\"", 15, cancellationToken);
        return FilterWebMentions(results, value);
    }

    internal static IReadOnlyList<FootprintHit> FilterWebMentions(IEnumerable<OllamaWebSearchResult> results, string value) =>
        results
            .Where(r => Uri.TryCreate(r.Url, UriKind.Absolute, out var u) && (u.Scheme == Uri.UriSchemeHttps || u.Scheme == Uri.UriSchemeHttp))
            .Where(r => (r.Title + " " + r.Content + " " + r.Url).Contains(value, StringComparison.OrdinalIgnoreCase))
            .DistinctBy(r => r.Url)
            .Take(15)
            .Select(r => new FootprintHit("Web", string.IsNullOrWhiteSpace(r.Title) ? r.Url : r.Title.Trim(), r.Url,
                r.Content is { Length: > 0 } c ? (c.Length > 180 ? c[..180].TrimEnd() + "…" : c.Trim()) : null))
            .ToList();

    internal sealed record HitCandidate(string Key, string Source, string Title, string? Url, string? Detail);

    internal static IReadOnlyList<HitCandidate> HitsFrom(IdentityExposureReport report)
    {
        var hits = new List<HitCandidate>();
        foreach (var breach in report.Breaches)
            hits.Add(new($"breach:{breach}", IdentityHitSources.Breach, $"In the {breach} breach", "https://xposedornot.com/", null));
        foreach (var account in report.Accounts)
            hits.Add(new($"account:{account.Site}", IdentityHitSources.Account, $"{account.Site} account", account.Url, account.Category));
        foreach (var hit in report.Footprint ?? [])
            hits.Add(new($"profile:{hit.Url}", IdentityHitSources.Profile, $"{hit.Source}: {hit.Title}", hit.Url, hit.Detail));
        if (report.GravatarProfileUrl is { } gravatar)
            hits.Add(new("profile:gravatar", IdentityHitSources.Profile, "Public Gravatar profile", gravatar, null));
        if (report.PgpKeyPublished == true)
            hits.Add(new("other:pgp", IdentityHitSources.Other, "Public PGP key published", "https://keys.openpgp.org/", null));
        foreach (var hit in report.WebMentions ?? [])
            hits.Add(new($"web:{hit.Url}", IdentityHitSources.Web, hit.Title, hit.Url, hit.Detail));
        return hits;
    }

    internal const int MaxPushedPerCheck = 3;

    // Returns the finds that are new this time.
    internal async Task<IReadOnlyList<ThreatWatchIdentityHit>> RecordHitsAsync(ThreatWatchIdentity identity, IEnumerable<HitCandidate> candidates, bool markRead, DateTimeOffset now, CancellationToken cancellationToken)
    {
        var fresh = new List<ThreatWatchIdentityHit>();
        var existing = (await dbContext.ThreatWatchIdentityHits.Where(h => h.IdentityId == identity.Id).ToListAsync(cancellationToken))
            .ToDictionary(h => h.Key, StringComparer.Ordinal);
        foreach (var candidate in candidates.DistinctBy(c => Clip(c.Key, 600)))
        {
            var key = Clip(candidate.Key, 600);
            if (existing.TryGetValue(key, out var hit))
            {
                hit.LastSeenAt = now;
                continue;
            }
            var added = new ThreatWatchIdentityHit
            {
                IdentityId = identity.Id, Username = identity.CreatedBy ?? string.Empty, Key = key, Source = candidate.Source,
                Title = Clip(candidate.Title, 300), Url = candidate.Url is null ? null : Clip(candidate.Url, 1000),
                Detail = candidate.Detail is null ? null : Clip(candidate.Detail, 500),
                FirstSeenAt = now, LastSeenAt = now, ReadAt = markRead ? now : null, CreatedBy = "identity-watch",
            };
            dbContext.ThreatWatchIdentityHits.Add(added);
            existing[key] = added;
            fresh.Add(added);
        }
        return fresh;
    }

    private static string Clip(string value, int max) => value.Length > max ? value[..max] : value;

    public async Task<IReadOnlyList<IdentityHitView>> ListHitsAsync(string username, Guid? identityId = null, CancellationToken cancellationToken = default)
    {
        var identities = (await dbContext.ThreatWatchIdentities.AsNoTracking().Where(i => i.CreatedBy == username).ToListAsync(cancellationToken))
            .ToDictionary(i => i.Id, i => i.Value);
        var hits = await dbContext.ThreatWatchIdentityHits.AsNoTracking()
            .Where(h => h.Username == username && (identityId == null || h.IdentityId == identityId)).ToListAsync(cancellationToken);
        return hits.Where(h => identities.ContainsKey(h.IdentityId))
            .OrderByDescending(h => h.FirstSeenAt).ThenBy(h => h.Title)
            .Select(h => ToHitView(h, identities[h.IdentityId])).ToList();
    }

    public async Task<IReadOnlyList<IdentityHitView>> ListUnreadHitsAsync(string username, CancellationToken cancellationToken = default) =>
        (await ListHitsAsync(username, null, cancellationToken)).Where(h => !h.IsRead).Take(50).ToList();

    public async Task MarkHitReadAsync(string username, Guid hitId, CancellationToken cancellationToken = default)
    {
        var hit = await dbContext.ThreatWatchIdentityHits.FirstOrDefaultAsync(h => h.Id == hitId && h.Username == username, cancellationToken);
        if (hit is null || hit.ReadAt is not null) return;
        hit.ReadAt = timeProvider.GetUtcNow();
        await dbContext.SaveChangesAsync(cancellationToken);
    }

    public async Task MarkAllHitsReadAsync(string username, CancellationToken cancellationToken = default)
    {
        var now = timeProvider.GetUtcNow();
        foreach (var hit in await dbContext.ThreatWatchIdentityHits.Where(h => h.Username == username && h.ReadAt == null).ToListAsync(cancellationToken))
            hit.ReadAt = now;
        await dbContext.SaveChangesAsync(cancellationToken);
    }

    public async Task<int> RunWatchAsync(CancellationToken cancellationToken = default)
    {
        var now = timeProvider.GetUtcNow();
        // Materialized first: SQLite can't compare DateTimeOffset.
        var due = (await dbContext.ThreatWatchIdentities.Where(i => i.VerifiedAt != null).ToListAsync(cancellationToken))
            .Where(i => i.LastCheckedAt is null || now - i.LastCheckedAt.Value >= WatchInterval)
            .OrderBy(i => i.LastCheckedAt ?? DateTimeOffset.MinValue)
            .Take(WatchPerRun)
            .ToList();
        foreach (var identity in due)
        {
            try { await CheckCoreAsync(identity, interactive: false, cancellationToken); }
            catch (Exception ex) when (ex is not OperationCanceledException)
            {
                logger.LogWarning(ex, "Identity watch check failed for one identity");
            }
        }
        return due.Count;
    }

    private static IdentityHitView ToHitView(ThreatWatchIdentityHit h, string identityValue) =>
        new(h.Id, h.IdentityId, identityValue, h.Source, h.Title, h.Url, h.Detail, h.FirstSeenAt, h.LastSeenAt, h.ReadAt is not null);

    private async Task<IReadOnlyList<FootprintHit>> GitHubByEmailAsync(string email, CancellationToken cancellationToken)
    {
        var hits = new List<FootprintHit>();
        var users = await GitHubJsonAsync($"https://api.github.com/search/users?q={Uri.EscapeDataString(email + " in:email")}&per_page=5", cancellationToken);
        if (users is not null) hits.AddRange(ParseGitHubUsers(users));
        var commits = await GitHubJsonAsync($"https://api.github.com/search/commits?q={Uri.EscapeDataString("author-email:" + email)}&per_page=1", cancellationToken);
        if (commits is not null && ParseCommitCount(commits) is { } count and > 0)
            hits.Add(new FootprintHit("GitHub", $"In {count:N0} public commit{(count == 1 ? "" : "s")}", $"https://github.com/search?q={Uri.EscapeDataString("author-email:" + email)}&type=commits",
                "Anyone can read the address in these commits' history"));
        return hits;
    }

    private async Task<IReadOnlyList<FootprintHit>> GitHubProfileAsync(string username, CancellationToken cancellationToken)
    {
        if (!System.Text.RegularExpressions.Regex.IsMatch(username, "^[A-Za-z0-9-]{1,39}$")) return [];
        var json = await GitHubJsonAsync($"https://api.github.com/users/{username}", cancellationToken);
        return json is null ? [] : ParseGitHubProfile(json);
    }

    private async Task<IReadOnlyList<FootprintHit>> GitLabProfileAsync(string username, CancellationToken cancellationToken)
    {
        var json = await httpClient.GetStringAsync(
            $"https://gitlab.com/api/v4/users?username={Uri.EscapeDataString(username)}", cancellationToken);
        return ParseGitLabProfile(json, username);
    }

    internal static IReadOnlyList<FootprintHit> ParseGitLabProfile(string json, string username)
    {
        using var doc = JsonDocument.Parse(json);
        foreach (var user in doc.RootElement.EnumerateArray())
        {
            if (user.TryGetProperty("username", out var name)
                && name.ValueKind == JsonValueKind.String
                && string.Equals(name.GetString(), username, StringComparison.OrdinalIgnoreCase))
                return [new("GitLab", "Public username match", $"https://gitlab.com/{Uri.EscapeDataString(username)}", null)];
        }
        return [];
    }

    private async Task<string?> GitHubJsonAsync(string url, CancellationToken cancellationToken)
    {
        using var request = new HttpRequestMessage(HttpMethod.Get, url);
        request.Headers.Accept.ParseAdd("application/vnd.github+json");
        using var response = await httpClient.SendAsync(request, cancellationToken);
        if (response.StatusCode == System.Net.HttpStatusCode.NotFound) return null;
        response.EnsureSuccessStatusCode();
        return await response.Content.ReadAsStringAsync(cancellationToken);
    }

    private async Task<IReadOnlyList<FootprintHit>> OrcidByEmailAsync(string email, CancellationToken cancellationToken)
    {
        using var request = new HttpRequestMessage(HttpMethod.Get, $"https://pub.orcid.org/v3.0/expanded-search/?q={Uri.EscapeDataString("email:" + email)}&rows=5");
        request.Headers.Accept.ParseAdd("application/json");
        using var response = await httpClient.SendAsync(request, cancellationToken);
        response.EnsureSuccessStatusCode();
        return ParseOrcid(await response.Content.ReadAsStringAsync(cancellationToken));
    }

    internal static IReadOnlyList<FootprintHit> ParseGitHubUsers(string json)
    {
        using var doc = System.Text.Json.JsonDocument.Parse(json);
        if (!doc.RootElement.TryGetProperty("items", out var items) || items.ValueKind != System.Text.Json.JsonValueKind.Array) return [];
        return items.EnumerateArray()
            .Where(u => u.TryGetProperty("login", out _) && u.TryGetProperty("html_url", out _))
            .Select(u => new FootprintHit("GitHub", $"Account {u.GetProperty("login").GetString()} shows this address", u.GetProperty("html_url").GetString()!, "Public profile email"))
            .ToList();
    }

    internal static int? ParseCommitCount(string json)
    {
        using var doc = System.Text.Json.JsonDocument.Parse(json);
        return doc.RootElement.TryGetProperty("total_count", out var count) && count.TryGetInt32(out var n) ? n : null;
    }

    internal static IReadOnlyList<FootprintHit> ParseGitHubProfile(string json)
    {
        using var doc = System.Text.Json.JsonDocument.Parse(json);
        var root = doc.RootElement;
        string? Text(string name) => root.TryGetProperty(name, out var v) && v.ValueKind == System.Text.Json.JsonValueKind.String && !string.IsNullOrWhiteSpace(v.GetString()) ? v.GetString() : null;
        if (Text("html_url") is not { } url) return [];
        var details = new List<string>();
        if (Text("name") is { } name) details.Add(name);
        if (Text("company") is { } company) details.Add(company);
        if (Text("location") is { } location) details.Add(location);
        if (Text("email") is { } mail) details.Add($"shows {mail}");
        if (Text("blog") is { } blog) details.Add(blog);
        if (root.TryGetProperty("public_repos", out var repos) && repos.TryGetInt32(out var r)) details.Add($"{r} public repositories");
        return [new FootprintHit("GitHub", $"Public profile {Text("login")}", url, details.Count > 0 ? string.Join(" · ", details) : null)];
    }

    internal static IReadOnlyList<FootprintHit> ParseOrcid(string json)
    {
        using var doc = System.Text.Json.JsonDocument.Parse(json);
        if (!doc.RootElement.TryGetProperty("expanded-result", out var results) || results.ValueKind != System.Text.Json.JsonValueKind.Array) return [];
        var hits = new List<FootprintHit>();
        foreach (var r in results.EnumerateArray())
        {
            string? Text(string name) => r.TryGetProperty(name, out var v) && v.ValueKind == System.Text.Json.JsonValueKind.String ? v.GetString() : null;
            if (Text("orcid-id") is not { } id) continue;
            var who = string.Join(' ', new[] { Text("given-names"), Text("family-names") }.Where(p => !string.IsNullOrWhiteSpace(p)));
            var institution = r.TryGetProperty("institution-name", out var inst) && inst.ValueKind == System.Text.Json.JsonValueKind.Array
                ? string.Join(", ", inst.EnumerateArray().Select(i => i.GetString()).OfType<string>().Take(2)) : null;
            hits.Add(new FootprintHit("ORCID", $"Researcher profile{(who.Length > 0 ? $" of {who}" : "")} lists this address", $"https://orcid.org/{id}",
                string.IsNullOrWhiteSpace(institution) ? null : institution));
        }
        return hits;
    }

    public async Task<LookalikeReport> FindLookalikesAsync(string domain, CancellationToken cancellationToken = default)
    {
        var candidates = LookalikeDomains.Generate(domain);
        var registered = new ConcurrentBag<LookalikeDomain>();
        var errors = new ConcurrentBag<string>();
        await Parallel.ForEachAsync(candidates, new ParallelOptions { MaxDegreeOfParallelism = LookalikeConcurrency, CancellationToken = cancellationToken }, async (candidate, ct) =>
        {
            try
            {
                var addresses = await dns.QueryAsync(candidate.Domain, "A", ct);
                var mail = await dns.QueryAsync(candidate.Domain, "MX", ct);
                if (addresses.Count == 0 && mail.Count == 0) return;
                var feeds = await blocklists.FindAsync(ThreatIndicatorClassifier.Classify(candidate.Domain), ct);
                registered.Add(new LookalikeDomain(candidate.Domain, candidate.Technique, addresses, mail.Count > 0, feeds.Select(f => f.Feed).Distinct().ToList()));
            }
            catch (HttpRequestException)
            {
                errors.Add("Some names couldn't be resolved just now.");
            }
        });
        return new LookalikeReport(domain, candidates.Count,
            registered.OrderByDescending(r => r.PhishingFeeds.Count).ThenByDescending(r => r.HasMail).ThenBy(r => r.Domain).ToList(), errors.Distinct().ToList());
    }

    public async Task<IReadOnlyList<MailBlocklistResult>> CheckMailBlocklistsAsync(string domain, CancellationToken cancellationToken = default)
    {
        var results = new List<MailBlocklistResult>();
        var mx = await dns.QueryAsync(domain.Trim(), "MX", cancellationToken);
        foreach (var server in mx.Select(m => m.Split(' ', StringSplitOptions.RemoveEmptyEntries).Last().TrimEnd('.')).Distinct().Take(4))
        {
            var addresses = await dns.QueryAsync(server, "A", cancellationToken);
            foreach (var address in addresses.Where(a => IPAddress.TryParse(a, out var ip) && ip.AddressFamily == System.Net.Sockets.AddressFamily.InterNetwork).Take(2))
            {
                var reversed = string.Join('.', address.Split('.').Reverse());
                foreach (var (name, zone) in MailBlocklists)
                    results.Add(new MailBlocklistResult(server, address, name, await QueryBlocklistAsync($"{reversed}.{zone}", cancellationToken)));
            }
        }
        return results;
    }

    // Uses the server's own resolver: the lists refuse queries from big public resolvers.
    private async Task<bool?> QueryBlocklistAsync(string name, CancellationToken cancellationToken)
    {
        try
        {
            var answers = await Dns.GetHostAddressesAsync(name, cancellationToken);
            if (answers.Length == 0) return false;
            return InterpretBlocklistAnswer(answers.Select(a => a.ToString()));
        }
        catch (System.Net.Sockets.SocketException)
        {
            return false; // NXDOMAIN: not listed
        }
    }

    internal static bool? InterpretBlocklistAnswer(IEnumerable<string> answers)
    {
        var list = answers.ToList();
        if (list.Count == 0) return false;
        if (list.All(a => a.StartsWith("127.255.255.", StringComparison.Ordinal))) return null;
        return list.Any(a => a.StartsWith("127.", StringComparison.Ordinal) && !a.StartsWith("127.255.255.", StringComparison.Ordinal));
    }

    private async Task<T?> Safe<T>(Func<Task<T>> load, string source, ConcurrentBag<string> errors)
    {
        try { return await load(); }
        catch (Exception ex) when (ex is HttpRequestException or TaskCanceledException or JsonException)
        {
            logger.LogInformation(ex, "{Source} self-check failed", source);
            errors.Add($"{source} didn't answer.");
            return default;
        }
    }

    private async Task<IReadOnlyList<string>> GetBreachesAsync(string email, CancellationToken cancellationToken)
    {
        using var response = await httpClient.GetAsync($"https://api.xposedornot.com/v1/check-email/{Uri.EscapeDataString(email)}", cancellationToken);
        if (response.StatusCode == HttpStatusCode.NotFound) return [];
        response.EnsureSuccessStatusCode();
        return ParseXposedOrNot(await response.Content.ReadAsStringAsync(cancellationToken));
    }

    internal static IReadOnlyList<string> ParseXposedOrNot(string json)
    {
        using var doc = JsonDocument.Parse(json);
        if (!doc.RootElement.TryGetProperty("breaches", out var breaches) || breaches.ValueKind != JsonValueKind.Array) return [];
        return breaches.EnumerateArray()
            .SelectMany(item => item.ValueKind == JsonValueKind.Array ? item.EnumerateArray() : Enumerable.Repeat(item, 1))
            .Select(b => b.GetString()).OfType<string>().Distinct().OrderBy(b => b).ToList();
    }

    private async Task<bool> HasPgpKeyAsync(string email, CancellationToken cancellationToken)
    {
        using var response = await httpClient.GetAsync($"https://keys.openpgp.org/vks/v1/by-email/{Uri.EscapeDataString(email)}", cancellationToken);
        if (response.StatusCode == HttpStatusCode.NotFound) return false;
        response.EnsureSuccessStatusCode();
        return true;
    }

    private async Task<string?> GetGravatarAsync(string email, CancellationToken cancellationToken)
    {
#pragma warning disable CA5351 // MD5 is what Gravatar's URL scheme uses; it isn't protecting anything here.
        var hash = Convert.ToHexString(MD5.HashData(Encoding.UTF8.GetBytes(email.Trim().ToLowerInvariant()))).ToLowerInvariant();
#pragma warning restore CA5351
        using var response = await httpClient.GetAsync($"https://en.gravatar.com/{hash}.json", cancellationToken);
        if (response.StatusCode == HttpStatusCode.NotFound) return null;
        response.EnsureSuccessStatusCode();
        return $"https://gravatar.com/{hash}";
    }

    internal sealed record WmnSite(string Name, string CheckUrl, string? PrettyUrl, int ExistsCode, string ExistsText, int? MissingCode, string? MissingText, string? Category,
        string? Pattern = null, IReadOnlyList<string>? MissingTexts = null, string? Catalog = null);

    internal sealed record UsernameScan(IReadOnlyList<UsernameHit> Hits, int Checked, int Unknown, IReadOnlyDictionary<string, int>? CatalogCounts = null);

    // The people search's entry (Admin only, purpose logged there): a username of 2-40 letters,
    // digits, dots, dashes or underscores, never a URL or a path.
    public async Task<UsernamePresence> ScanUsernameAsync(string username, CancellationToken cancellationToken = default)
    {
        var account = (username ?? string.Empty).Trim().TrimStart('@');
        if (account.Length is < 2 or > 40 || !account.All(c => char.IsAsciiLetterOrDigit(c) || c is '.' or '-' or '_'))
            throw new ArgumentException("A username is 2 to 40 letters, digits, dots, dashes or underscores.", nameof(username));
        var scan = await CheckUsernameAsync(account, cancellationToken);
        return new UsernamePresence(scan.Hits, scan.Checked, scan.Unknown, scan.CatalogCounts);
    }

    private async Task<UsernameScan> CheckUsernameAsync(string account, CancellationToken cancellationToken)
    {
        // A site with its own username rule (Maigret's regexCheck) is only asked about names it allows.
        var sites = (await GetSitesAsync(cancellationToken)).Where(s => Allows(s, account)).ToList();
        var hits = new ConcurrentBag<UsernameHit>();
        int checkedCount = 0, unknown = 0;
        using var budget = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        budget.CancelAfter(UsernameBudget);
        try
        {
            await Parallel.ForEachAsync(sites, new ParallelOptions { MaxDegreeOfParallelism = UsernameConcurrency, CancellationToken = budget.Token }, async (site, ct) =>
            {
                var verdict = await CheckSiteAsync(site, account, ct);
                Interlocked.Increment(ref checkedCount);
                if (verdict == true) hits.Add(new UsernameHit(site.Name, (site.PrettyUrl ?? site.CheckUrl).Replace("{account}", Uri.EscapeDataString(account), StringComparison.Ordinal), site.Category));
                else if (verdict is null) Interlocked.Increment(ref unknown);
            });
        }
        catch (OperationCanceledException) when (!cancellationToken.IsCancellationRequested)
        {
            // Out of time: the sites not reached count as unknown.
        }
        unknown += sites.Count - checkedCount;
        var catalogCounts = sites
            .GroupBy(s => s.Catalog ?? "WhatsMyName", StringComparer.Ordinal)
            .ToDictionary(g => g.Key, g => g.Count(), StringComparer.Ordinal);
        return new UsernameScan(hits.OrderBy(h => h.Site).ToList(), sites.Count, unknown, catalogCounts);
    }

    // true = account exists, false = doesn't, null = couldn't tell.
    private async Task<bool?> CheckSiteAsync(WmnSite site, string account, CancellationToken cancellationToken)
    {
        try
        {
            using var timeout = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
            timeout.CancelAfter(TimeSpan.FromSeconds(8));
            using var response = await httpClient.GetAsync(site.CheckUrl.Replace("{account}", Uri.EscapeDataString(account), StringComparison.Ordinal), timeout.Token);
            var body = await response.Content.ReadAsStringAsync(timeout.Token);
            return Judge(site, (int)response.StatusCode, body);
        }
        catch (Exception ex) when (ex is HttpRequestException or TaskCanceledException or InvalidOperationException)
        {
            return null;
        }
    }

    internal static bool? Judge(WmnSite site, int status, string body)
    {
        if (site.MissingTexts is { Count: > 0 } missingTexts)
        {
            if (site.MissingCode is { } miss && status == miss) return false;
            if (status == site.ExistsCode)
            {
                if (missingTexts.Any(m => body.Contains(m, StringComparison.OrdinalIgnoreCase))) return false;
                if (body.Contains(site.ExistsText, StringComparison.Ordinal)) return true;
            }
            return null;
        }
        if (status == site.ExistsCode && body.Contains(site.ExistsText, StringComparison.Ordinal)) return true;
        if (site.MissingCode is { } missingCode && status == missingCode && (site.MissingText is null || body.Contains(site.MissingText, StringComparison.Ordinal))) return false;
        return null;
    }

    private async Task<IReadOnlyList<WmnSite>> GetSitesAsync(CancellationToken cancellationToken)
    {
        const string key = "whatsmyname-sites";
        if (cache.TryGetValue(key, out IReadOnlyList<WmnSite>? cached) && cached is not null) return cached;
        var sites = ParseWhatsMyName(await httpClient.GetStringAsync(WhatsMyName, cancellationToken));
        try
        {
            sites = MergeSites(sites, ParseMaigret(await httpClient.GetStringAsync(MaigretSites, cancellationToken)), MaigretExtraSites);
        }
        catch (Exception ex) when (ex is HttpRequestException or JsonException or TaskCanceledException && !cancellationToken.IsCancellationRequested)
        {
            logger.LogInformation(ex, "Maigret's site list couldn't be read; continuing without Maigret");
        }
        try
        {
            sites = MergeSites(sites, ParseSherlock(await httpClient.GetStringAsync(SherlockSites, cancellationToken)), SherlockExtraSites);
        }
        catch (Exception ex) when (ex is HttpRequestException or JsonException or TaskCanceledException && !cancellationToken.IsCancellationRequested)
        {
            logger.LogInformation(ex, "Sherlock's site list couldn't be read; continuing without Sherlock");
        }
        cache.Set(key, sites, TimeSpan.FromHours(24));
        return sites;
    }

    internal static bool Allows(WmnSite site, string account)
    {
        if (site.Pattern is null) return true;
        try { return Regex.IsMatch(account, site.Pattern, RegexOptions.None, TimeSpan.FromMilliseconds(50)); }
        catch (Exception ex) when (ex is ArgumentException or RegexMatchTimeoutException) { return false; }
    }

    // Maigret sites checked by status code or by a text the page shows when the account exists.
    // Left out: disabled sites, engine templates, sites behind bot protection ("protection") and
    // any that only answer a spoofed browser header ("headers"): refusals are respected, never
    // worked around (AGENTS.md). Most-visited first, so the cap keeps the useful ones.
    internal static IReadOnlyList<WmnSite> ParseMaigret(string json)
    {
        using var doc = JsonDocument.Parse(json);
        if (!doc.RootElement.TryGetProperty("sites", out var sites) || sites.ValueKind != JsonValueKind.Object) return [];
        var list = new List<(int Rank, WmnSite Site)>();
        foreach (var entry in sites.EnumerateObject())
        {
            var site = entry.Value;
            if (site.ValueKind != JsonValueKind.Object) continue;
            string? S(string n) => site.TryGetProperty(n, out var v) && v.ValueKind == JsonValueKind.String && !string.IsNullOrEmpty(v.GetString()) ? v.GetString() : null;
            bool Has(string n) => site.TryGetProperty(n, out var v) && v.ValueKind is not (JsonValueKind.Null or JsonValueKind.False);
            if (Has("disabled") || Has("engine") || Has("headers") || Has("protection") || Has("requestMethod") || Has("requestPayload")) continue;
            if (S("url") is not { } url || !url.Contains("{username}", StringComparison.Ordinal)) continue;
            var check = (S("urlProbe") ?? url).Replace("{username}", "{account}", StringComparison.Ordinal);
            var pretty = url.Replace("{username}", "{account}", StringComparison.Ordinal);
            if (!check.StartsWith("https://", StringComparison.OrdinalIgnoreCase) || !pretty.StartsWith("https://", StringComparison.OrdinalIgnoreCase)) continue;
            if (check.Contains("{urlMain}", StringComparison.Ordinal) || check.Contains("{urlSubpath}", StringComparison.Ordinal)) continue;
            var category = site.TryGetProperty("tags", out var tags) && tags.ValueKind == JsonValueKind.Array && tags.GetArrayLength() > 0 ? tags[0].GetString() : null;
            WmnSite? parsed = S("checkType") switch
            {
                "status_code" => new WmnSite(entry.Name, check, pretty, 200, string.Empty, 404, null, category, S("regexCheck"), Catalog: "Maigret"),
                "message" when site.TryGetProperty("presenseStrs", out var present) && present.ValueKind == JsonValueKind.Array
                    && present.EnumerateArray().Select(p => p.GetString()).FirstOrDefault(p => !string.IsNullOrEmpty(p)) is { } text
                    => new WmnSite(entry.Name, check, pretty, 200, text, null, null, category, S("regexCheck"), Catalog: "Maigret"),
                _ => null,
            };
            if (parsed is null) continue;
            var rank = site.TryGetProperty("alexaRank", out var r) && r.ValueKind == JsonValueKind.Number && r.TryGetInt32(out var n) && n > 0 ? n : int.MaxValue;
            list.Add((rank, parsed));
        }
        return list.OrderBy(x => x.Rank).ThenBy(x => x.Site.Name, StringComparer.Ordinal).Select(x => x.Site).ToList();
    }

    // Sherlock's MIT site catalog (sherlock-project/sherlock): supports status_code and message
    // checks with string or array errorMsg. Skips NSFW sites, custom-header sites, and non-GET
    // probes to respect RefusedHostPause and avoid spoofing.
    internal static IReadOnlyList<WmnSite> ParseSherlock(string json)
    {
        using var doc = JsonDocument.Parse(json);
        if (doc.RootElement.ValueKind != JsonValueKind.Object) return [];
        var list = new List<WmnSite>();
        foreach (var entry in doc.RootElement.EnumerateObject())
        {
            if (entry.Name.StartsWith('$') || entry.Value.ValueKind != JsonValueKind.Object) continue;
            var site = entry.Value;
            string? S(string n) => site.TryGetProperty(n, out var v) && v.ValueKind == JsonValueKind.String && !string.IsNullOrEmpty(v.GetString()) ? v.GetString() : null;
            bool IsTrue(string n) => site.TryGetProperty(n, out var v) && v.ValueKind == JsonValueKind.True;
            bool Has(string n) => site.TryGetProperty(n, out var v) && v.ValueKind is not (JsonValueKind.Null or JsonValueKind.False);
            if (IsTrue("isNSFW") || Has("headers") || Has("request_payload")) continue;
            if (S("request_method") is { } method && !string.Equals(method, "GET", StringComparison.OrdinalIgnoreCase)) continue;
            if (S("url") is not { } url || !url.Contains("{}", StringComparison.Ordinal)) continue;
            var probe = S("urlProbe") ?? url;
            if (!probe.Contains("{}", StringComparison.Ordinal)) continue;
            var check = probe.Replace("{}", "{account}", StringComparison.Ordinal);
            var pretty = url.Replace("{}", "{account}", StringComparison.Ordinal);
            if (!check.StartsWith("https://", StringComparison.OrdinalIgnoreCase) || !pretty.StartsWith("https://", StringComparison.OrdinalIgnoreCase)) continue;
            var errorType = S("errorType");
            if (string.Equals(errorType, "status_code", StringComparison.OrdinalIgnoreCase))
            {
                list.Add(new WmnSite(entry.Name, check, pretty, 200, string.Empty, 404, null, "sherlock", S("regexCheck"), Catalog: "Sherlock"));
            }
            else if (string.Equals(errorType, "message", StringComparison.OrdinalIgnoreCase) && site.TryGetProperty("errorMsg", out var errProp))
            {
                var msgs = errProp.ValueKind switch
                {
                    JsonValueKind.String when !string.IsNullOrWhiteSpace(errProp.GetString()) => new List<string> { errProp.GetString()! },
                    JsonValueKind.Array => errProp.EnumerateArray().Select(e => e.GetString()).Where(s => !string.IsNullOrWhiteSpace(s)).Select(s => s!).ToList(),
                    _ => []
                };
                if (msgs.Count > 0)
                    list.Add(new WmnSite(entry.Name, check, pretty, 200, string.Empty, 404, null, "sherlock", S("regexCheck"), msgs, "Sherlock"));
            }
        }
        return list.OrderBy(s => s.Name, StringComparer.Ordinal).ToList();
    }

    // Earlier catalog checks win; each additional catalog adds up to cap sites on hosts not yet covered.
    internal static IReadOnlyList<WmnSite> MergeSites(IReadOnlyList<WmnSite> existing, IReadOnlyList<WmnSite> additions, int cap = MaigretExtraSites)
    {
        static string? Host(WmnSite s)
        {
            var url = (s.PrettyUrl ?? s.CheckUrl).Replace("{account}", "x", StringComparison.Ordinal);
            return Uri.TryCreate(url, UriKind.Absolute, out var u) ? u.Host.ToLowerInvariant().Replace("www.", string.Empty, StringComparison.Ordinal) : null;
        }
        var hosts = existing.Select(Host).OfType<string>().ToHashSet(StringComparer.Ordinal);
        var names = existing.Select(s => s.Name).ToHashSet(StringComparer.OrdinalIgnoreCase);
        var extra = additions.Where(s => Host(s) is { } h && hosts.Add(h) && names.Add(s.Name)).Take(cap);
        return existing.Concat(extra).ToList();
    }

    internal static IReadOnlyList<WmnSite> ParseWhatsMyName(string json)
    {
        using var doc = JsonDocument.Parse(json);
        if (!doc.RootElement.TryGetProperty("sites", out var sites) || sites.ValueKind != JsonValueKind.Array) return [];
        var list = new List<WmnSite>();
        foreach (var site in sites.EnumerateArray())
        {
            string? S(string n) => site.TryGetProperty(n, out var v) && v.ValueKind == JsonValueKind.String && !string.IsNullOrEmpty(v.GetString()) ? v.GetString() : null;
            int? I(string n) => site.TryGetProperty(n, out var v) && v.ValueKind == JsonValueKind.Number && v.TryGetInt32(out var i) ? i : null;
            // Sites needing a POST body or marked invalid are skipped.
            if (site.TryGetProperty("valid", out var valid) && valid.ValueKind == JsonValueKind.False) continue;
            if (site.TryGetProperty("post_body", out var post) && post.ValueKind == JsonValueKind.String && post.GetString()!.Length > 0) continue;
            if (S("name") is not { } name || S("uri_check") is not { } check || I("e_code") is not { } existsCode || S("e_string") is not { } existsText) continue;
            if (!check.StartsWith("https://", StringComparison.OrdinalIgnoreCase)) continue;
            list.Add(new WmnSite(name, check, S("uri_pretty"), existsCode, existsText, I("m_code"), S("m_string"), S("cat"), Catalog: "WhatsMyName"));
        }
        return list;
    }

    private WatchedIdentityView ToView(ThreatWatchIdentity i)
    {
        var pending = i.VerifiedAt is null && i.VerificationExpiresAt is { } expires && expires > timeProvider.GetUtcNow();
        return new(i.Id, i.Value, i.Kind, i.Label, i.LastCheckedAt, i.LastScore, i.VerifiedAt, i.VerifiedHow,
            pending ? i.ProfileCode : null, pending && i.ProfileCode is null && i.VerificationCodeHash is not null);
    }
}
