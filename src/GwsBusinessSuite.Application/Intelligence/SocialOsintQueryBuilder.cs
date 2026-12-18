using System.Globalization;

namespace GwsBusinessSuite.Application.Intelligence;

// Modern ethical replacement for archived/broken Twint (18-12-26):
//   1. Live free Bluesky public search API (actors + posts, unauthenticated open JSON)
//   2. Open SearXNG social-index sweep (x.com, bsky.app, reddit.com, mastodon, linkedin.com)
//   3. Twint-style X / Twitter Advanced Search Dork Builder (1-click launch in analyst's browser,
//      zero login/anti-bot scraping) + optional BYO X API v2 Bearer Token hook.
public interface ISocialOsintService
{
    Task<SocialOsintResult> SearchAsync(SocialOsintRequest request, string owner, CancellationToken cancellationToken = default);
}

public sealed record SocialOsintRequest(
    string Query,
    string Purpose,
    string? Handle = null,
    string? Location = null,
    DateOnly? Since = null,
    DateOnly? Until = null,
    bool OnlyLinks = false,
    bool OnlyMedia = false,
    bool ExcludeReplies = false,
    string? ExcludeWords = null);

public sealed record SocialOsintPost(
    string Platform,
    string AuthorHandle,
    string? AuthorName,
    string Text,
    string Url,
    DateTimeOffset? PostedAt,
    int? Likes = null,
    int? Reposts = null);

public sealed record SocialOsintProfile(
    string Platform,
    string Handle,
    string DisplayName,
    string? Bio,
    string Url,
    int? Followers = null,
    int? PostsCount = null);

public sealed record SocialDorkLaunch(string Platform, string Label, string QueryString, string LaunchUrl);

public sealed record SocialOsintResult(
    string BuiltXQuery,
    IReadOnlyList<SocialDorkLaunch> Launches,
    IReadOnlyList<SocialOsintProfile> BlueskyProfiles,
    IReadOnlyList<SocialOsintPost> BlueskyPosts,
    IReadOnlyList<SocialOsintPost> SocialWebMentions,
    IReadOnlyList<SocialOsintPost> XApiPosts,
    IReadOnlyList<string> Notes,
    DateTimeOffset SearchedAt);

public static class SocialOsintQueryBuilder
{
    // Builds a Twint-style X / Twitter advanced search string using X's native search operators.
    public static string BuildXQuery(SocialOsintRequest request)
    {
        var parts = new List<string>();
        var q = (request.Query ?? string.Empty).Trim();
        var handle = (request.Handle ?? string.Empty).Trim().TrimStart('@');

        if (!string.IsNullOrEmpty(q))
            parts.Add(q.Contains(' ') && !q.StartsWith('"') ? $"\"{q}\"" : q);
        if (!string.IsNullOrEmpty(handle))
            parts.Add($"from:{handle}");
        if (!string.IsNullOrWhiteSpace(request.Location))
            parts.Add($"near:\"{request.Location.Trim()}\" within:25mi");
        if (request.Since is { } since)
            parts.Add($"since:{since.ToString("yyyy-MM-dd", CultureInfo.InvariantCulture)}");
        if (request.Until is { } until)
            parts.Add($"until:{until.ToString("yyyy-MM-dd", CultureInfo.InvariantCulture)}");
        if (request.OnlyLinks)
            parts.Add("filter:links");
        if (request.OnlyMedia)
            parts.Add("filter:media");
        if (request.ExcludeReplies)
            parts.Add("-filter:replies");
        if (!string.IsNullOrWhiteSpace(request.ExcludeWords))
        {
            foreach (var word in request.ExcludeWords.Split([' ', ','], StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries))
            {
                var clean = word.TrimStart('-');
                if (clean.Length > 0) parts.Add("-" + clean);
            }
        }
        return string.Join(' ', parts);
    }

    public static IReadOnlyList<SocialDorkLaunch> BuildPlatformLaunches(SocialOsintRequest request)
    {
        var xQuery = BuildXQuery(request);
        var q = (request.Query ?? string.Empty).Trim();
        var handle = (request.Handle ?? string.Empty).Trim().TrimStart('@');
        var primary = !string.IsNullOrEmpty(q) ? q : handle;
        if (string.IsNullOrEmpty(primary)) return [];

        var launches = new List<SocialDorkLaunch>();
        if (!string.IsNullOrEmpty(xQuery))
        {
            launches.Add(new("X / Twitter", "X Live Search (Latest)", xQuery,
                $"https://x.com/search?q={Uri.EscapeDataString(xQuery)}&f=live"));
            launches.Add(new("X / Twitter", "X Top Posts", xQuery,
                $"https://x.com/search?q={Uri.EscapeDataString(xQuery)}&f=top"));
        }
        if (!string.IsNullOrEmpty(handle))
        {
            var mentions = $"@{handle}";
            launches.Add(new("X / Twitter", "X Mentions & Replies to Handle", mentions,
                $"https://x.com/search?q={Uri.EscapeDataString(mentions)}&f=live"));
        }
        launches.Add(new("Bluesky", "Bluesky Public Posts", primary,
            $"https://bsky.app/search?q={Uri.EscapeDataString(primary)}"));
        launches.Add(new("Reddit", "Reddit Public Discussions", primary,
            $"https://www.reddit.com/search/?q={Uri.EscapeDataString($"\"{primary}\"")}&sort=new"));
        launches.Add(new("Hacker News", "Algolia HN Discussions", primary,
            $"https://hn.algolia.com/?q={Uri.EscapeDataString(primary)}"));
        var linkedInDork = $"site:linkedin.com/in \"{primary}\"";
        launches.Add(new("LinkedIn", "Google Dork (LinkedIn Profiles)", linkedInDork,
            $"https://www.google.com/search?q={Uri.EscapeDataString(linkedInDork)}"));
        var xGoogleDork = $"site:x.com \"{primary}\"";
        launches.Add(new("X / Twitter", "Google Index of X Posts", xGoogleDork,
            $"https://www.google.com/search?q={Uri.EscapeDataString(xGoogleDork)}"));
        return launches;
    }
}
