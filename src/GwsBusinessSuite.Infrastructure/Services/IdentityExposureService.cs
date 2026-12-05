using System.Collections.Concurrent;
using System.Net;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using GwsBusinessSuite.Application.Abstractions;
using GwsBusinessSuite.Application.ThreatIntel;
using GwsBusinessSuite.Domain.Entities;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Caching.Memory;
using Microsoft.Extensions.Logging;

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
    ILogger<IdentityExposureService> logger) : IIdentityExposureService
{
    private const string WhatsMyName = "https://raw.githubusercontent.com/WebBreacher/WhatsMyName/main/wmn-data.json";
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
        var kind = ThreatIndicatorClassifier.Classify(trimmed).Kind == IndicatorKind.Email ? WatchedIdentityKinds.Email
            : System.Text.RegularExpressions.Regex.IsMatch(trimmed, "^[A-Za-z0-9._-]{2,40}$") ? WatchedIdentityKinds.Username
            : null;
        if (kind is null) return null;
        var normalized = kind == WatchedIdentityKinds.Email ? trimmed.ToLowerInvariant() : trimmed;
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
        dbContext.ThreatWatchIdentities.Remove(entity);
        await dbContext.SaveChangesAsync(cancellationToken);
        return true;
    }

    public async Task<IdentityExposureReport?> CheckIdentityAsync(Guid id, string username, CancellationToken cancellationToken = default)
    {
        var entity = await dbContext.ThreatWatchIdentities.FirstOrDefaultAsync(i => i.Id == id && i.CreatedBy == username, cancellationToken);
        if (entity is null) return null;
        var errors = new ConcurrentBag<string>();
        IReadOnlyList<string> breaches = [];
        bool? pgp = null;
        string? gravatar = null;
        IReadOnlyList<UsernameHit> accounts = [];
        IReadOnlyList<FootprintHit> footprint = [];
        int checkedSites = 0, unknownSites = 0;

        if (entity.Kind == WatchedIdentityKinds.Email)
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

        var score = ExposureScore.Compute(breaches.Count, accounts.Count, pgp == true, gravatar is not null);
        entity.LastCheckedAt = timeProvider.GetUtcNow();
        entity.LastScore = score;
        await dbContext.SaveChangesAsync(cancellationToken);
        return new IdentityExposureReport(ToView(entity), score, breaches, pgp, gravatar, accounts, checkedSites, unknownSites, errors.Distinct().ToList(), footprint);
    }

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

    internal sealed record WmnSite(string Name, string CheckUrl, string? PrettyUrl, int ExistsCode, string ExistsText, int? MissingCode, string? MissingText, string? Category);

    internal sealed record UsernameScan(IReadOnlyList<UsernameHit> Hits, int Checked, int Unknown);

    private async Task<UsernameScan> CheckUsernameAsync(string account, CancellationToken cancellationToken)
    {
        var sites = await GetSitesAsync(cancellationToken);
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
        return new UsernameScan(hits.OrderBy(h => h.Site).ToList(), sites.Count, unknown);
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
        if (status == site.ExistsCode && body.Contains(site.ExistsText, StringComparison.Ordinal)) return true;
        if (site.MissingCode is { } missingCode && status == missingCode && (site.MissingText is null || body.Contains(site.MissingText, StringComparison.Ordinal))) return false;
        return null;
    }

    private async Task<IReadOnlyList<WmnSite>> GetSitesAsync(CancellationToken cancellationToken)
    {
        const string key = "whatsmyname-sites";
        if (cache.TryGetValue(key, out IReadOnlyList<WmnSite>? cached) && cached is not null) return cached;
        var sites = ParseWhatsMyName(await httpClient.GetStringAsync(WhatsMyName, cancellationToken));
        cache.Set(key, sites, TimeSpan.FromHours(24));
        return sites;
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
            list.Add(new WmnSite(name, check, S("uri_pretty"), existsCode, existsText, I("m_code"), S("m_string"), S("cat")));
        }
        return list;
    }

    private static WatchedIdentityView ToView(ThreatWatchIdentity i) => new(i.Id, i.Value, i.Kind, i.Label, i.LastCheckedAt, i.LastScore);
}
