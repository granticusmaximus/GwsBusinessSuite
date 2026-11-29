using System.Globalization;
using System.Text.Json.Nodes;
using GwsBusinessSuite.Application.SentinelAgent;
using GwsBusinessSuite.Domain.Entities;
using GwsBusinessSuite.WorldNewsKit;

namespace GwsBusinessSuite.Infrastructure.Services.SentinelAgent;

// World News stories for the agent (29-11-26, /story and /news): one story with what its outlets say,
// stories like it, and what each country's press leads with. Searching is ResearchAgentTools'
// search_world_news. World News is an Admin page.
public sealed class WorldNewsAgentTools(WorldNewsService news) : ISentinelAgentToolset
{
    private static readonly string[] Roles = [AppRoles.Admin];
    private const int Voices = 6;

    public SentinelAgentArea Area { get; } = new("news", "World News stories: one story's coverage, similar stories, front pages",
        ["story", "stories", "outlet", "headline", "front page", "coverage", "world news", "reporting"]);

    public IEnumerable<ISentinelAgentTool> Tools =>
    [
        new SentinelAgentTool(
            "get_story",
            "One World News story by its id: its headline, how many outlets and countries cover it, its summary, how the coverage compares, and what several outlets report (their own headlines and summaries).",
            SentinelAgentJson.Schema(("id", "string", "The story's id (from the page details, a search result or a story link)", true)),
            SentinelAgentRisk.Read, Roles,
            _ => "Reading the story's coverage",
            GetStoryAsync),
        new SentinelAgentTool(
            "similar_stories",
            "Stories from the last week most like one World News story, by its id.",
            SentinelAgentJson.Schema(("id", "string", "The story's id", true)),
            SentinelAgentRisk.Read, Roles,
            _ => "Finding similar stories",
            SimilarAsync),
        new SentinelAgentTool(
            "front_pages",
            "What each country's own press leads with today (the top stories by country). Optionally only some countries.",
            SentinelAgentJson.Schema(("countries", "string", "Countries separated by commas, e.g. \"United Kingdom, Japan\"; leave out for all", false)),
            SentinelAgentRisk.Read, Roles,
            args => args.OptionalText("countries") is { } some ? $"Reading front pages in {some}" : "Reading the world's front pages",
            FrontPagesAsync)
    ];

    private async Task<SentinelAgentToolResult> GetStoryAsync(JsonObject args, SentinelAgentToolContext context, CancellationToken ct)
    {
        var id = StoryId(args.Text("id"));
        var story = await Task.Run(() => news.Store.Event(id), ct)
            ?? throw new SentinelAgentToolException($"There's no World News story with the id '{id}' (stories are merged and pruned as coverage changes).");
        var (summary, reports) = await Task.Run(() => (news.Store.LatestSummary(id), news.Store.ArticlesForEvent(id)), ct);
        return SentinelAgentToolResult.Of(new
        {
            headline = story.Headline ?? story.Title,
            outlets = story.OutletCount,
            reports = story.ArticleCount,
            countries = story.Countries,
            languages = story.Languages,
            first = story.FirstSeen.ToLocalTime().ToString("dd-MM-yy HH:mm", CultureInfo.InvariantCulture),
            latest = story.LastSeen.ToLocalTime().ToString("dd-MM-yy HH:mm", CultureInfo.InvariantCulture),
            summary = summary?.Text,
            howTheCoverageCompares = summary?.Comparison,
            whatOutletsSay = OverwatchBrief.Voices(reports, Voices).Select(r => new
            {
                outlet = r.Outlet,
                country = r.Country,
                headline = r.DisplayTitle,
                said = r.English?.Summary ?? r.DisplayDescription,
                url = r.Url
            }),
            link = $"/admin/world-news/events/{Uri.EscapeDataString(id)}"
        });
    }

    private async Task<SentinelAgentToolResult> SimilarAsync(JsonObject args, SentinelAgentToolContext context, CancellationToken ct)
    {
        var found = await news.SimilarToAsync(StoryId(args.Text("id")), ct);
        return SentinelAgentToolResult.Of(new
        {
            stories = found.Stories.Take(8).Select(s => new
            {
                id = s.Event.Id,
                headline = s.Event.Headline ?? s.Event.Title,
                outlets = s.Event.OutletCount,
                latest = s.Event.LastSeen.ToLocalTime().ToString("dd-MM-yy", CultureInfo.InvariantCulture),
                link = $"/admin/world-news/events/{Uri.EscapeDataString(s.Event.Id)}"
            }),
            note = found.Note
        });
    }

    private async Task<SentinelAgentToolResult> FrontPagesAsync(JsonObject args, SentinelAgentToolContext context, CancellationToken ct)
    {
        var asked = args.OptionalText("countries")?.Split(',', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries) ?? [];
        var countries = asked.Length == 0
            ? FrontPages.Countries
            : FrontPages.Countries.Where(c => asked.Any(a => c.Contains(a, StringComparison.OrdinalIgnoreCase) || a.Contains(c, StringComparison.OrdinalIgnoreCase))).ToList();
        if (countries.Count == 0) throw new SentinelAgentToolException($"World News has no front page for {string.Join(", ", asked)}. It has: {string.Join(", ", FrontPages.Countries)}.");
        var pages = await Task.Run(() => news.Store.FrontPagesSince(DateTimeOffset.UtcNow.AddHours(-24), countries, 3), ct);
        return SentinelAgentToolResult.Of(new
        {
            frontPages = pages.Select(p => new
            {
                country = p.Country,
                leads = p.Leads.Select(l => new { headline = l.Story.Headline ?? l.Story.Title, outlets = l.Outlets, id = l.Story.Id })
            })
        });
    }

    // A story link pasted in ("/admin/world-news/events/abc123") works as its id.
    private static string StoryId(string text)
    {
        var trimmed = text.Trim().TrimEnd('/');
        var slash = trimmed.LastIndexOf('/');
        return Uri.UnescapeDataString(slash >= 0 ? trimmed[(slash + 1)..] : trimmed);
    }
}
