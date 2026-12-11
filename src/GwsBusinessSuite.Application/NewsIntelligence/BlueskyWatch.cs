using System.Text.Json;
using System.Text.RegularExpressions;

namespace GwsBusinessSuite.Application.NewsIntelligence;

// Bluesky keyword watch (11-12-26, intelligence unit 19), beside Media Watch topics. A topic with
// "Also watch Bluesky" ticked has its keywords matched against every new public post on Bluesky's
// open Jetstream firehose (no account, no key). The firehose runs only while at least one active
// topic asks for it. public.api.bsky.app answers search with 403 to anyone signed out, so search
// isn't used.
public interface IBlueskyWatchService
{
    Task<IReadOnlyList<BlueskyPostView>> ListAsync(Guid? topicId = null, int limit = 100, CancellationToken ct = default);
    Task SetWatchAsync(Guid topicId, bool watch, CancellationToken ct = default);
    BlueskyWatchStatus Status { get; }
}

public sealed record BlueskyPostView(Guid Id, Guid TopicId, string TopicName, string TopicColor, string Text, string MatchedKeyword,
    string Did, string WebUrl, DateTimeOffset PostedAt);

// Connected = the firehose is open now. Seen = posts read since start; Matched = kept.
public sealed record BlueskyWatchStatus(bool Wanted, bool Connected, long Seen, long Matched, DateTimeOffset? LastPostAt, string? LastError)
{
    public static readonly BlueskyWatchStatus Idle = new(false, false, 0, 0, null, null);
}

// A post as Jetstream sends it, reduced to what's kept.
public sealed record JetstreamPost(string Did, string Rkey, string Text, IReadOnlyList<string> Langs, DateTimeOffset PostedAt, long TimeUs)
{
    public string Uri => $"at://{Did}/app.bsky.feed.post/{Rkey}";
}

public sealed record BlueskyTopicKeywords(Guid TopicId, IReadOnlyList<string> Keywords);

public static class BlueskyWatchRules
{
    public const string Endpoint = "wss://jetstream2.us-east.bsky.network/subscribe?wantedCollections=app.bsky.feed.post";
    public const int MaxPerTopic = 1000;
    // A keyword that suddenly matches everything (a common word) can't flood the store.
    public const int MaxPerTopicPerHour = 300;
    public static readonly TimeSpan Keep = TimeSpan.FromDays(7);
    public const int MaxTextLength = 3000;

    // Bluesky's own web address for a post; works with the DID, no handle needed.
    public static string WebUrl(string did, string rkey) => $"https://bsky.app/profile/{did}/post/{rkey}";

    public static string WebUrl(string atUri)
    {
        var parts = atUri.Replace("at://", string.Empty, StringComparison.Ordinal).Split('/');
        return parts.Length == 3 ? WebUrl(parts[0], parts[2]) : "https://bsky.app";
    }

    // The topic's keywords (comma-separated, as Media Watch stores them), trimmed, at least 3 letters.
    public static IReadOnlyList<string> Keywords(string keywords) =>
        keywords.Split([',', '\n'], StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries)
            .Select(k => k.Trim('"'))
            .Where(k => k.Length >= 3)
            .Distinct(StringComparer.OrdinalIgnoreCase)
            .ToList();

    // The first keyword the text holds as whole words (case ignored); a phrase must appear as written.
    public static string? Match(string text, IReadOnlyList<string> keywords)
    {
        if (string.IsNullOrWhiteSpace(text)) return null;
        foreach (var keyword in keywords)
        {
            var at = 0;
            while ((at = text.IndexOf(keyword, at, StringComparison.OrdinalIgnoreCase)) >= 0)
            {
                var end = at + keyword.Length;
                if ((at == 0 || !IsWordChar(text[at - 1])) && (end >= text.Length || !IsWordChar(text[end]))) return keyword;
                at = end;
            }
        }
        return null;
    }

    private static bool IsWordChar(char c) => char.IsLetterOrDigit(c) || c == '_';

    // One Jetstream message: a new post (commit, create, app.bsky.feed.post), else null.
    public static JetstreamPost? Parse(string json)
    {
        try
        {
            using var doc = JsonDocument.Parse(json);
            var root = doc.RootElement;
            if (!Is(root, "kind", "commit") || !root.TryGetProperty("commit", out var commit)) return null;
            if (!Is(commit, "operation", "create") || !Is(commit, "collection", "app.bsky.feed.post")) return null;
            if (!commit.TryGetProperty("record", out var record) || !record.TryGetProperty("text", out var textElement)) return null;
            var did = root.TryGetProperty("did", out var didElement) ? didElement.GetString() : null;
            var rkey = commit.TryGetProperty("rkey", out var rkeyElement) ? rkeyElement.GetString() : null;
            if (string.IsNullOrWhiteSpace(did) || string.IsNullOrWhiteSpace(rkey) || !Regex.IsMatch(rkey, "^[A-Za-z0-9._:~-]{1,64}$") || !did.StartsWith("did:", StringComparison.Ordinal))
                return null;
            var langs = record.TryGetProperty("langs", out var langsElement) && langsElement.ValueKind == JsonValueKind.Array
                ? langsElement.EnumerateArray().Select(l => l.GetString()).OfType<string>().Take(5).ToList()
                : [];
            var timeUs = root.TryGetProperty("time_us", out var t) && t.TryGetInt64(out var us) ? us : 0;
            var posted = record.TryGetProperty("createdAt", out var created) && DateTimeOffset.TryParse(created.GetString(), System.Globalization.CultureInfo.InvariantCulture, System.Globalization.DateTimeStyles.AssumeUniversal, out var at)
                ? at
                : DateTimeOffset.FromUnixTimeMilliseconds(timeUs / 1000);
            // A post can claim any createdAt; the firehose time is when it actually arrived.
            var arrived = timeUs > 0 ? DateTimeOffset.FromUnixTimeMilliseconds(timeUs / 1000) : posted;
            if (posted > arrived.AddMinutes(5) || posted < arrived.AddDays(-2)) posted = arrived;
            var text = textElement.GetString() ?? string.Empty;
            return new JetstreamPost(did, rkey, text.Length > MaxTextLength ? text[..MaxTextLength] : text, langs, posted, timeUs);
        }
        catch (JsonException) { return null; }
        catch (InvalidOperationException) { return null; }
    }

    private static bool Is(JsonElement element, string name, string value) =>
        element.TryGetProperty(name, out var property) && property.ValueKind == JsonValueKind.String && property.GetString() == value;

    // Every topic the post matches, with the keyword that matched.
    public static IEnumerable<(Guid TopicId, string Keyword)> Matches(JetstreamPost post, IEnumerable<BlueskyTopicKeywords> topics)
    {
        foreach (var topic in topics)
        {
            if (Match(post.Text, topic.Keywords) is { } keyword) yield return (topic.TopicId, keyword);
        }
    }
}
