using System.Globalization;
using System.Text.Json.Nodes;
using GwsBusinessSuite.Application.NewsIntelligence;
using GwsBusinessSuite.Application.SentinelAgent;
using GwsBusinessSuite.Domain.Entities;

namespace GwsBusinessSuite.Infrastructure.Services.SentinelAgent;

// Media Watch for the agent (29-11-26, /watch and /clip): your watched topics, starting a new one (with
// Undo), your saved articles, and clipping an article to Sentinel with its full text. Media Watch is an
// Admin page.
public sealed class MediaWatchAgentTools(INewsIntelligenceService topics, INewsWatchService watch) : ISentinelAgentToolset
{
    private static readonly string[] Roles = [AppRoles.Admin];
    private const string TopicColor = "#3b82f6";

    public SentinelAgentArea Area { get; } = new("watch", "Media Watch: watched topics, saved articles and clips",
        ["watch", "watched", "topic", "media watch", "saved article", "read later", "clip", "follow", "keep an eye on"]);

    public IEnumerable<ISentinelAgentTool> Tools =>
    [
        new SentinelAgentTool(
            "list_watched_topics",
            "Your Media Watch topics: each one's name, keywords, whether it's on, and how many unread articles it has.",
            SentinelAgentJson.Schema(),
            SentinelAgentRisk.Read, Roles,
            _ => "Reading your watched topics",
            ListTopicsAsync),
        new SentinelAgentTool(
            "add_watched_topic",
            "Start watching a topic in Media Watch: articles mentioning its keywords are gathered from the news. Undo removes it.",
            SentinelAgentJson.Schema(
                ("name", "string", "A short name, e.g. \"Robins AFB\"", true),
                ("keywords", "string", "The words articles should mention, separated by commas", true)),
            SentinelAgentRisk.Change, Roles,
            args => $"Watching \"{args.OptionalText("name")}\"",
            AddTopicAsync,
            UndoAddTopicAsync),
        new SentinelAgentTool(
            "list_saved_articles",
            "The articles you saved to read later: title, outlet, when saved, whether finished, and the Sentinel clip if there is one.",
            SentinelAgentJson.Schema(),
            SentinelAgentRisk.Read, Roles,
            _ => "Reading your saved articles",
            ListSavedAsync),
        new SentinelAgentTool(
            "clip_article",
            "Clip an article to Sentinel by its web address: the page keeps the article's full text, under \"Media Watch clips\".",
            SentinelAgentJson.Schema(
                ("url", "string", "The article's https address", true),
                ("title", "string", "Its headline, if you know it", false)),
            SentinelAgentRisk.Change, Roles,
            args => $"Clipping {Host(args.OptionalText("url"))} to Sentinel",
            ClipAsync)
    ];

    private async Task<SentinelAgentToolResult> ListTopicsAsync(JsonObject args, SentinelAgentToolContext context, CancellationToken ct)
    {
        var all = await topics.ListTopicsAsync(ct);
        return SentinelAgentToolResult.Of(new
        {
            topics = all.Select(t => new { id = t.Id, name = t.Name, keywords = t.Keywords, on = t.IsActive, unread = t.UnreadCount }),
            note = all.Count == 0 ? "No topics yet." : null
        });
    }

    private async Task<SentinelAgentToolResult> AddTopicAsync(JsonObject args, SentinelAgentToolContext context, CancellationToken ct)
    {
        var name = args.Text("name").Trim();
        var keywords = args.Text("keywords").Trim();
        if (name.Length == 0 || keywords.Length == 0) throw new SentinelAgentToolException("A topic needs a name and some keywords.");
        var existing = (await topics.ListTopicsAsync(ct)).FirstOrDefault(t => string.Equals(t.Name, name, StringComparison.OrdinalIgnoreCase));
        if (existing is not null)
            return SentinelAgentToolResult.Of(new { alreadyWatching = true, existing.Name, existing.Keywords, note = "You already watch a topic with this name." });
        var topic = await topics.CreateTopicAsync(name, keywords, TopicColor, "General", string.Empty, ct);
        return SentinelAgentToolResult.Of(
            new { watching = true, topic.Name, topic.Keywords, note = "Articles are gathered at the next refresh." },
            new SentinelAgentChange($"Started watching \"{topic.Name}\"", "watched-topic", topic.Id.ToString(), topic.Name,
                "/admin/world-news?view=watched&panel=topics", SentinelAgentJson.Serialize(new { id = topic.Id })));
    }

    private async Task UndoAddTopicAsync(string undoJson, SentinelAgentToolContext context, CancellationToken ct)
    {
        var id = JsonNode.Parse(undoJson)?["id"]?.GetValue<Guid>() ?? throw new SentinelAgentToolException("That topic can't be found.");
        await topics.DeleteTopicAsync(id, ct);
    }

    private async Task<SentinelAgentToolResult> ListSavedAsync(JsonObject args, SentinelAgentToolContext context, CancellationToken ct)
    {
        var saved = await watch.ListSavedAsync(context.User.Username, ct);
        return SentinelAgentToolResult.Of(new
        {
            saved = saved.Take(20).Select(s => new
            {
                title = s.Title,
                outlet = s.Source,
                savedOn = s.SavedAt.ToLocalTime().ToString("dd-MM-yy", CultureInfo.InvariantCulture),
                finished = s.FinishedAt is not null,
                clip = s.ClippedWikiPageId is { } page ? $"/admin/sentinel?page={page}" : null,
                url = s.Url
            }),
            note = saved.Count == 0 ? "Nothing saved yet." : null
        });
    }

    private async Task<SentinelAgentToolResult> ClipAsync(JsonObject args, SentinelAgentToolContext context, CancellationToken ct)
    {
        var url = args.Text("url").Trim();
        if (!Uri.TryCreate(url, UriKind.Absolute, out var address) || address.Scheme is not ("https" or "http"))
            throw new SentinelAgentToolException($"'{url}' isn't a web address.");
        var title = args.OptionalText("title") is { Length: > 0 } given ? given : address.Host;
        var item = new NewsItemDto(Guid.NewGuid(), null, "SentinelGPT", string.Empty, title, address.ToString(), address.Host, null,
            string.Empty, string.Empty, DateTimeOffset.UtcNow);
        var pageId = await watch.ClipToSentinelAsync(context.User.Username, item, null, ct);
        var link = $"/admin/sentinel?page={pageId}";
        return SentinelAgentToolResult.Of(
            new { clipped = true, link },
            new SentinelAgentChange($"Clipped \"{title}\" to Sentinel", "sentinel-page", pageId.ToString(), title, link, null));
    }

    private static string Host(string? url) => Uri.TryCreate(url, UriKind.Absolute, out var address) ? address.Host : "an article";
}
