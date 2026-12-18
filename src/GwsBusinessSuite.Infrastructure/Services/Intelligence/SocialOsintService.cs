using System.Globalization;
using System.Net.Http.Headers;
using System.Text.Json;
using System.Text.RegularExpressions;
using GwsBusinessSuite.Application.Abstractions;
using GwsBusinessSuite.Application.Intelligence;
using GwsBusinessSuite.Domain.Entities;
using GwsBusinessSuite.Infrastructure.Data;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;

namespace GwsBusinessSuite.Infrastructure.Services.Intelligence;

// Modern ethical replacement for archived Twint (18-12-26):
//   - Live free Bluesky public search (actors + posts via public.api.bsky.app)
//   - Open SearXNG social-index sweep across x.com, bsky.app, reddit.com, linkedin.com, mastodon
//   - Twint-style X/Twitter advanced query builder (1-click launch in analyst's browser)
//   - Optional BYO X API v2 Bearer Token adapter when configured.
public sealed class SocialOsintService(
    HttpClient http,
    IDbContextFactory<ApplicationDbContext> factory,
    IOptions<PeopleRecordsOptions> options,
    TimeProvider time,
    ILogger<SocialOsintService> logger,
    IOllamaWebSearchService? web = null,
    IIntelLedger? ledger = null) : ISocialOsintService
{
    public const string BlueskySearchActors = "https://public.api.bsky.app/xrpc/app.bsky.actor.searchActors";
    public const string BlueskySearchPosts = "https://public.api.bsky.app/xrpc/app.bsky.feed.searchPosts";
    public const string XRecentSearch = "https://api.x.com/2/tweets/search/recent";

    public async Task<SocialOsintResult> SearchAsync(SocialOsintRequest request, string owner, CancellationToken cancellationToken = default)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(owner);
        var q = (request.Query ?? string.Empty).Trim();
        var handle = (request.Handle ?? string.Empty).Trim().TrimStart('@');
        if (q.Length < 2 && handle.Length < 2)
            throw new ArgumentException("Enter a search term or social handle of at least 2 characters.");
        var purpose = (request.Purpose ?? string.Empty).Trim();
        if (purpose.Length < PeopleSearchRequest.MinimumPurposeLength)
            throw new ArgumentException($"Say why you're searching (at least {PeopleSearchRequest.MinimumPurposeLength} characters).");

        var now = time.GetUtcNow();
        var builtXQuery = SocialOsintQueryBuilder.BuildXQuery(request);
        var launches = SocialOsintQueryBuilder.BuildPlatformLaunches(request);
        var primary = !string.IsNullOrEmpty(q) ? q : handle;

        var log = new IntelSearchLog
        {
            Kind = "social",
            Query = $"Social OSINT: {primary}" + (handle.Length > 0 && handle != primary ? $" (@{handle})" : string.Empty),
            Purpose = purpose.Length <= 500 ? purpose : purpose[..500],
            SubjectKey = PeopleSafeguards.SubjectKey(primary),
            CreatedBy = owner,
            CreatedAt = now
        };
        await using (var db = await factory.CreateDbContextAsync(cancellationToken))
        {
            db.IntelSearchLogs.Add(log);
            await db.SaveChangesAsync(cancellationToken);
        }
        if (ledger is not null)
        {
            await ledger.AppendAsync(owner, IntelLedgerKinds.Search, $"Social OSINT search: {primary}",
                JsonSerializer.Serialize(new { primary, handle, builtXQuery, purpose }), log.Id.ToString(), cancellationToken);
        }

        var notes = new List<string>();
        var bskyProfilesTask = SearchBlueskyProfilesAsync(primary, cancellationToken);
        var bskyPostsTask = SearchBlueskyPostsAsync(request, primary, cancellationToken);
        var webSocialTask = SearchSocialWebAsync(primary, handle, cancellationToken);
        var xApiTask = SearchXApiAsync(builtXQuery, cancellationToken);

        await Task.WhenAll(bskyProfilesTask, bskyPostsTask, webSocialTask, xApiTask);

        var (bskyProfiles, pNote) = bskyProfilesTask.Result;
        var (bskyPosts, postNote) = bskyPostsTask.Result;
        var (webMentions, webNote) = webSocialTask.Result;
        var (xPosts, xNote) = xApiTask.Result;

        if (pNote is not null) notes.Add(pNote);
        if (postNote is not null) notes.Add(postNote);
        if (webNote is not null) notes.Add(webNote);
        if (xNote is not null) notes.Add(xNote);

        return new SocialOsintResult(builtXQuery, launches, bskyProfiles, bskyPosts, webMentions, xPosts, notes, now);
    }

    private async Task<(IReadOnlyList<SocialOsintProfile> Profiles, string? Note)> SearchBlueskyProfilesAsync(string query, CancellationToken ct)
    {
        try
        {
            var url = $"{BlueskySearchActors}?q={Uri.EscapeDataString(query)}&limit=10";
            using var res = await http.GetAsync(url, ct);
            if (!res.IsSuccessStatusCode) return ([], $"Bluesky actor search returned HTTP {(int)res.StatusCode}.");
            var body = await res.Content.ReadAsStringAsync(ct);
            return (ParseBlueskyActors(body), null);
        }
        catch (Exception ex) when (ex is HttpRequestException or TaskCanceledException or JsonException)
        {
            logger.LogInformation(ex, "Social OSINT: Bluesky actor search failed");
            return ([], "Bluesky public actor search didn't respond just now.");
        }
    }

    private async Task<(IReadOnlyList<SocialOsintPost> Posts, string? Note)> SearchBlueskyPostsAsync(SocialOsintRequest request, string query, CancellationToken ct)
    {
        try
        {
            var qs = new List<string> { $"q={Uri.EscapeDataString(query)}", "limit=15" };
            if (!string.IsNullOrWhiteSpace(request.Handle))
                qs.Add("author=" + Uri.EscapeDataString(request.Handle.Trim().TrimStart('@')));
            if (request.Since is { } since)
                qs.Add("since=" + Uri.EscapeDataString(since.ToString("yyyy-MM-dd", CultureInfo.InvariantCulture) + "T00:00:00Z"));
            if (request.Until is { } until)
                qs.Add("until=" + Uri.EscapeDataString(until.ToString("yyyy-MM-dd", CultureInfo.InvariantCulture) + "T23:59:59Z"));
            var url = $"{BlueskySearchPosts}?{string.Join('&', qs)}";
            using var res = await http.GetAsync(url, ct);
            if (!res.IsSuccessStatusCode) return ([], $"Bluesky post search returned HTTP {(int)res.StatusCode}.");
            var body = await res.Content.ReadAsStringAsync(ct);
            return (ParseBlueskyPosts(body), null);
        }
        catch (Exception ex) when (ex is HttpRequestException or TaskCanceledException or JsonException)
        {
            logger.LogInformation(ex, "Social OSINT: Bluesky post search failed");
            return ([], "Bluesky public post search didn't respond just now.");
        }
    }

    private async Task<(IReadOnlyList<SocialOsintPost> Mentions, string? Note)> SearchSocialWebAsync(string query, string handle, CancellationToken ct)
    {
        if (web is null || !web.IsConfigured)
            return ([], "SearXNG social web sweep isn't configured (OllamaWeb__SearxngUrl).");
        try
        {
            var term = !string.IsNullOrEmpty(handle) ? $"\"{query}\" OR \"@{handle}\"" : $"\"{query}\"";
            var dork = $"(site:x.com OR site:twitter.com OR site:bsky.app OR site:reddit.com OR site:linkedin.com/in OR site:mastodon.social) {term}";
            var results = await web.SearchAsync(dork, 15, ct);
            var posts = new List<SocialOsintPost>();
            foreach (var r in results)
            {
                if (!Uri.TryCreate(r.Url, UriKind.Absolute, out var uri) || uri.Scheme is not ("http" or "https")) continue;
                var host = uri.Host.ToLowerInvariant().Replace("www.", string.Empty, StringComparison.Ordinal);
                var platform = host switch
                {
                    "x.com" or "twitter.com" => "X / Twitter (Indexed)",
                    "bsky.app" => "Bluesky (Indexed)",
                    "reddit.com" or "old.reddit.com" => "Reddit",
                    "linkedin.com" => "LinkedIn (Indexed)",
                    _ when host.Contains("mastodon", StringComparison.Ordinal) => "Mastodon",
                    _ => host
                };
                var text = PeopleSearchService.RedactPhones(Regex.Replace(r.Content ?? r.Title ?? string.Empty, @"\s+", " ").Trim());
                if (text.Length > 280) text = text[..280] + "…";
                posts.Add(new SocialOsintPost(platform, host, r.Title, text, uri.ToString(), null));
            }
            return (posts, null);
        }
        catch (Exception ex) when (ex is HttpRequestException or TaskCanceledException or InvalidOperationException)
        {
            logger.LogInformation(ex, "Social OSINT: SearXNG social sweep failed");
            return ([], "SearXNG social sweep didn't respond just now.");
        }
    }

    private async Task<(IReadOnlyList<SocialOsintPost> Posts, string? Note)> SearchXApiAsync(string builtXQuery, CancellationToken ct)
    {
        var token = options.Value.XApiBearerToken?.Trim();
        if (string.IsNullOrEmpty(token))
            return ([], "Live X/Twitter API isn't configured (optional XApi__BearerToken). Use the pre-built X Advanced Search links below to inspect in your browser.");
        if (string.IsNullOrWhiteSpace(builtXQuery))
            return ([], null);
        try
        {
            var url = $"{XRecentSearch}?query={Uri.EscapeDataString(builtXQuery)}&max_results=15&tweet.fields=created_at,public_metrics,author_id&expansions=author_id&user.fields=username,name";
            using var req = new HttpRequestMessage(HttpMethod.Get, url);
            req.Headers.Authorization = new AuthenticationHeaderValue("Bearer", token);
            using var res = await http.SendAsync(req, ct);
            if (!res.IsSuccessStatusCode) return ([], $"X API v2 returned HTTP {(int)res.StatusCode}.");
            var body = await res.Content.ReadAsStringAsync(ct);
            return (ParseXApiTweets(body), null);
        }
        catch (Exception ex) when (ex is HttpRequestException or TaskCanceledException or JsonException)
        {
            logger.LogInformation(ex, "Social OSINT: X API v2 search failed");
            return ([], "X API v2 didn't respond just now.");
        }
    }

    internal static IReadOnlyList<SocialOsintProfile> ParseBlueskyActors(string json)
    {
        using var doc = JsonDocument.Parse(json);
        if (!doc.RootElement.TryGetProperty("actors", out var actors) || actors.ValueKind != JsonValueKind.Array) return [];
        var list = new List<SocialOsintProfile>();
        foreach (var a in actors.EnumerateArray())
        {
            var handle = Str(a, "handle");
            if (string.IsNullOrWhiteSpace(handle)) continue;
            var name = Str(a, "displayName") ?? handle;
            var bio = Str(a, "description") is { } d ? PeopleSearchService.RedactPhones(d.Trim()) : null;
            if (bio is { Length: > 220 }) bio = bio[..220] + "…";
            list.Add(new SocialOsintProfile("Bluesky", handle, name, bio, $"https://bsky.app/profile/{Uri.EscapeDataString(handle)}"));
        }
        return list;
    }

    internal static IReadOnlyList<SocialOsintPost> ParseBlueskyPosts(string json)
    {
        using var doc = JsonDocument.Parse(json);
        if (!doc.RootElement.TryGetProperty("posts", out var posts) || posts.ValueKind != JsonValueKind.Array) return [];
        var list = new List<SocialOsintPost>();
        foreach (var p in posts.EnumerateArray())
        {
            if (!p.TryGetProperty("author", out var author) || author.ValueKind != JsonValueKind.Object) continue;
            var handle = Str(author, "handle");
            if (string.IsNullOrWhiteSpace(handle)) continue;
            var displayName = Str(author, "displayName");
            var uri = Str(p, "uri") ?? string.Empty;
            var rkey = uri.Split('/').LastOrDefault() ?? string.Empty;
            var postUrl = rkey.Length > 0
                ? $"https://bsky.app/profile/{Uri.EscapeDataString(handle)}/post/{Uri.EscapeDataString(rkey)}"
                : $"https://bsky.app/profile/{Uri.EscapeDataString(handle)}";
            string text = string.Empty;
            DateTimeOffset? createdAt = null;
            if (p.TryGetProperty("record", out var rec) && rec.ValueKind == JsonValueKind.Object)
            {
                text = PeopleSearchService.RedactPhones((Str(rec, "text") ?? string.Empty).Trim());
                if (DateTimeOffset.TryParse(Str(rec, "createdAt"), CultureInfo.InvariantCulture, DateTimeStyles.AssumeUniversal, out var dt))
                    createdAt = dt;
            }
            if (text.Length == 0) continue;
            if (text.Length > 300) text = text[..300] + "…";
            var likes = Int(p, "likeCount");
            var reposts = Int(p, "repostCount");
            list.Add(new SocialOsintPost("Bluesky", "@" + handle, displayName, text, postUrl, createdAt, likes, reposts));
        }
        return list;
    }

    internal static IReadOnlyList<SocialOsintPost> ParseXApiTweets(string json)
    {
        using var doc = JsonDocument.Parse(json);
        if (!doc.RootElement.TryGetProperty("data", out var data) || data.ValueKind != JsonValueKind.Array) return [];
        var users = new Dictionary<string, (string Handle, string? Name)>(StringComparer.Ordinal);
        if (doc.RootElement.TryGetProperty("includes", out var inc) && inc.ValueKind == JsonValueKind.Object
            && inc.TryGetProperty("users", out var uList) && uList.ValueKind == JsonValueKind.Array)
        {
            foreach (var u in uList.EnumerateArray())
            {
                if (Str(u, "id") is { } id && Str(u, "username") is { } handle)
                    users[id] = (handle, Str(u, "name"));
            }
        }
        var list = new List<SocialOsintPost>();
        foreach (var t in data.EnumerateArray())
        {
            var id = Str(t, "id");
            var text = PeopleSearchService.RedactPhones((Str(t, "text") ?? string.Empty).Trim());
            if (string.IsNullOrEmpty(id) || string.IsNullOrEmpty(text)) continue;
            var authorId = Str(t, "author_id");
            var (handle, name) = authorId is not null && users.TryGetValue(authorId, out var u) ? u : ("i", null);
            DateTimeOffset? createdAt = DateTimeOffset.TryParse(Str(t, "created_at"), CultureInfo.InvariantCulture, DateTimeStyles.AssumeUniversal, out var dt) ? dt : null;
            int? likes = null, reposts = null;
            if (t.TryGetProperty("public_metrics", out var m) && m.ValueKind == JsonValueKind.Object)
            {
                likes = Int(m, "like_count");
                reposts = Int(m, "retweet_count");
            }
            var url = handle == "i" ? $"https://x.com/i/web/status/{id}" : $"https://x.com/{Uri.EscapeDataString(handle)}/status/{id}";
            list.Add(new SocialOsintPost("X / Twitter", handle == "i" ? "X user" : "@" + handle, name, text, url, createdAt, likes, reposts));
        }
        return list;
    }

    private static string? Str(JsonElement e, string name) =>
        e.TryGetProperty(name, out var v) && v.ValueKind == JsonValueKind.String ? v.GetString() : null;

    private static int? Int(JsonElement e, string name) =>
        e.TryGetProperty(name, out var v) && v.ValueKind == JsonValueKind.Number && v.TryGetInt32(out var i) ? i : null;
}
