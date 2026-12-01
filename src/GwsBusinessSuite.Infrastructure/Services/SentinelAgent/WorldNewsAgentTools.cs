using System.Globalization;
using System.Text.Json.Nodes;
using GwsBusinessSuite.Application.Abstractions;
using GwsBusinessSuite.Application.SentinelAgent;
using GwsBusinessSuite.Domain.Entities;
using GwsBusinessSuite.WorldNewsKit;
using Microsoft.EntityFrameworkCore;

namespace GwsBusinessSuite.Infrastructure.Services.SentinelAgent;

// World News stories for the agent (29-11-26, /story and /news): one story with what its outlets say,
// stories like it, and what each country's press leads with. Searching is ResearchAgentTools'
// search_world_news. World News is an Admin page.
public sealed class WorldNewsAgentTools(WorldNewsService news, IAppDbContext db) : ISentinelAgentToolset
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
            FrontPagesAsync),
        new SentinelAgentTool("analyze_world_news_story",
            "Start or follow the World News desk's analysis for a story. Use world_news_analysis_status to check a pending run.",
            SentinelAgentJson.Schema(("id", "string", "Story ID or link", true)),
            SentinelAgentRisk.Change, Roles, _ => "Starting story analysis", StartAnalysisAsync, ownerAdminOnly: true),
        new SentinelAgentTool("world_news_analysis_status",
            "Check whether World News story analysis is running and read the latest saved synthesis.",
            SentinelAgentJson.Schema(("id", "string", "Story ID or link", true)),
            SentinelAgentRisk.Read, Roles, _ => "Checking story analysis", AnalysisStatusAsync, ownerAdminOnly: true),
        new SentinelAgentTool("compare_world_news_stories",
            "Read two separate World News records side by side, including their dates, places and distinct outlet reports, before proposing a merge.",
            PairSchema, SentinelAgentRisk.Read, Roles, _ => "Comparing two news stories", CompareAsync, ownerAdminOnly: true),
        new SentinelAgentTool("merge_world_news_stories",
            "Propose merging two World News records about the same event. Compare the stories first. The merge requires confirmation.",
            PairSchema, SentinelAgentRisk.Confirm, Roles, _ => "Proposing a World News merge", MergeAsync,
            preview: PreviewMergeAsync, ownerAdminOnly: true),
        CorrectionTool("split_world_news_reports", "Split selected reports into a separate story.", move: false),
        CorrectionTool("move_world_news_reports", "Move selected reports into an existing story.", move: true)
    ];

    private static readonly string PairSchema = SentinelAgentJson.Schema(
        ("firstId", "string", "First story ID or link", true), ("secondId", "string", "Second story ID or link", true));

    private async Task RequireOwnerAsync(SentinelAgentToolContext context, CancellationToken ct)
    {
        if (!context.User.IsOwnerAdmin || !await db.AppUsers.AsNoTracking().AnyAsync(user =>
                user.Username == SentinelAgentUser.OwnerAdminUsername && user.IsActive && user.Role == AppRoles.Admin, ct))
            throw new SentinelAgentToolException("This action requires the active grantwatson Admin account.");
    }

    private EventOverview RequireStory(string id) => news.Store.Event(id)
        ?? throw new SentinelAgentToolException($"World News story '{id}' no longer exists.");

    private async Task<SentinelAgentToolResult> StartAnalysisAsync(JsonObject args, SentinelAgentToolContext context, CancellationToken ct)
    {
        await RequireOwnerAsync(context, ct);
        var story = RequireStory(StoryId(args.Text("id")));
        var task = news.AnalyzeAsync(story.Id);
        try
        {
            var analysis = await task.WaitAsync(TimeSpan.FromSeconds(4), ct);
            return AnalysisResult(story.Id, null, analysis);
        }
        catch (TimeoutException)
        {
            _ = ObserveAnalysisAsync(task);
            return AnalysisResult(story.Id, news.AnalysisStatus(story.Id) ?? "Analysis requested", news.Store.LatestAnalysis(story.Id));
        }
        catch (InvalidOperationException ex)
        {
            throw new SentinelAgentToolException(ex.Message);
        }
    }

    private static async Task ObserveAnalysisAsync(Task<EventAnalysis> task)
    {
        try { await task; }
        catch (Exception) when (task.IsFaulted || task.IsCanceled) { /* The service records analysis failures. */ }
    }

    private async Task<SentinelAgentToolResult> AnalysisStatusAsync(JsonObject args, SentinelAgentToolContext context, CancellationToken ct)
    {
        await RequireOwnerAsync(context, ct);
        var story = RequireStory(StoryId(args.Text("id")));
        return AnalysisResult(story.Id, news.AnalysisStatus(story.Id), news.Store.LatestAnalysis(story.Id));
    }

    private static SentinelAgentToolResult AnalysisResult(string id, string? running, EventAnalysis? analysis) =>
        SentinelAgentToolResult.Of(new
        {
            id, link = StoryLink(id), running, saved = analysis is not null,
            analysis = analysis is null ? null : new { analysis.Summary, analysis.Claim, analysis.Agreed, analysis.Disputes, analysis.CreatedAt }
        });

    private async Task<SentinelAgentToolResult> CompareAsync(JsonObject args, SentinelAgentToolContext context, CancellationToken ct)
    {
        await RequireOwnerAsync(context, ct);
        var (first, second) = Pair(args);
        object Describe(EventOverview story) => new
        {
            story.Id, title = story.Headline ?? story.Title, story.Countries, story.FirstSeen, story.LastSeen,
            reports = OverwatchBrief.Voices(news.Store.ArticlesForEvent(story.Id), Voices)
                .Select(report => new { report.Id, report.Outlet, report.DisplayTitle, report.Url })
        };
        return SentinelAgentToolResult.Of(new { first = Describe(first), second = Describe(second) });
    }

    private async Task<string> PreviewMergeAsync(JsonObject args, SentinelAgentToolContext context, CancellationToken ct)
    {
        await RequireOwnerAsync(context, ct);
        var (first, second) = Pair(args);
        return $"Merge '{first.Headline ?? first.Title}' ({first.ArticleCount} reports) and " +
            $"'{second.Headline ?? second.Title}' ({second.ArticleCount} reports) into one story.";
    }

    private async Task<SentinelAgentToolResult> MergeAsync(JsonObject args, SentinelAgentToolContext context, CancellationToken ct)
    {
        await RequireOwnerAsync(context, ct);
        var (first, second) = Pair(args);
        var id = await news.MergeAsync(first.Id, second.Id, context.User.Username, ct)
            ?? throw new SentinelAgentToolException("World News did not merge these stories.");
        var merged = RequireStory(id);
        var title = merged.Headline ?? merged.Title;
        return SentinelAgentToolResult.Of(new { id, title, merged.ArticleCount, link = StoryLink(id) },
            new SentinelAgentChange($"Merged two World News stories into '{title}'", "world news story", id, title, StoryLink(id), null));
    }

    private (EventOverview First, EventOverview Second) Pair(JsonObject args)
    {
        var first = StoryId(args.Text("firstId"));
        var second = StoryId(args.Text("secondId"));
        if (first == second) throw new SentinelAgentToolException("Choose two different stories.");
        return (RequireStory(first), RequireStory(second));
    }

    private static string StoryLink(string id) => $"/admin/world-news/events/{Uri.EscapeDataString(id)}";

    private SentinelAgentTool CorrectionTool(string name, string description, bool move) =>
        new(name, description + " Requires confirmation.",
            SentinelAgentJson.Schema(("firstId", "string", "Current story ID or link", true),
                ("secondId", "string", "Destination story ID or link, required for a move", move),
                ("reportIds", "string", "Comma-separated report IDs from get_story or compare_world_news_stories", true)),
            SentinelAgentRisk.Confirm, Roles, _ => description,
            async (args, context, ct) =>
            {
                await RequireOwnerAsync(context, ct);
                var (source, destination, reports) = Correction(args, move);
                var id = destination is null
                    ? await news.SplitAsync(source.Id, reports.Select(report => report.Id).ToArray(), context.User.Username, ct)
                    : await news.MoveAsync(source.Id, destination.Id, reports.Select(report => report.Id).ToArray(), context.User.Username, ct)
                        ? destination.Id : null;
                if (id is null) throw new SentinelAgentToolException("World News could not apply this correction.");
                return SentinelAgentToolResult.Of(new { id, link = StoryLink(id) },
                    new SentinelAgentChange($"{(move ? "Moved" : "Split")} {reports.Count} reports", "world news story",
                        id, RequireStory(id).Title, StoryLink(id), null));
            },
            preview: async (args, context, ct) =>
            {
                await RequireOwnerAsync(context, ct);
                var (source, destination, reports) = Correction(args, move);
                return $"{(move ? "Move" : "Split")} {reports.Count} reports from '{source.Headline ?? source.Title}' " +
                    (destination is null ? "into a new story" : $"into '{destination.Headline ?? destination.Title}'") +
                    ": " + string.Join("; ", reports.Select(report => $"{report.Outlet}: {report.DisplayTitle}"));
            }, ownerAdminOnly: true);

    private (EventOverview Source, EventOverview? Destination, List<WorldArticle> Reports) Correction(JsonObject args, bool move)
    {
        var source = RequireStory(StoryId(args.Text("firstId")));
        var destination = move ? RequireStory(StoryId(args.Text("secondId"))) : null;
        if (destination?.Id == source.Id) throw new SentinelAgentToolException("Choose a different destination story.");
        var ids = args.Text("reportIds").Split(',', StringSplitOptions.TrimEntries | StringSplitOptions.RemoveEmptyEntries)
            .ToHashSet(StringComparer.Ordinal);
        if (ids.Count is < 1 or > 10) throw new SentinelAgentToolException("Choose 1 to 10 report IDs.");
        var reports = news.Store.ArticlesForEvent(source.Id).Where(report => ids.Contains(report.Id)).ToList();
        if (reports.Count != ids.Count) throw new SentinelAgentToolException("One or more reports are no longer in this story.");
        return (source, destination, reports);
    }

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
                id = r.Id,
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
