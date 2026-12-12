using GwsBusinessSuite.Application.Intelligence;
using GwsBusinessSuite.Application.NewsIntelligence;
using Microsoft.Extensions.Logging;

namespace GwsBusinessSuite.Infrastructure.Services.Intelligence;

// Adverse news over what the app already reads (unit C, 11-12-26): World News' last 30 days of
// reports and Media Watch's crawl index. Nothing is fetched from the web for it.
public sealed class AdverseNewsSearch(WorldNewsService worldNews, IWebCrawlService crawl, ILogger<AdverseNewsSearch> logger) : IAdverseNewsSearch
{
    public const int Days = 30;
    private const int MaxStories = 15;
    private const int MaxPages = 30;

    public async Task<IReadOnlyList<NewsMention>> SearchAsync(string name, CancellationToken cancellationToken = default)
    {
        name = (name ?? string.Empty).Trim();
        if (NameMatcher.Normalize(name).Split(' ', StringSplitOptions.RemoveEmptyEntries).Length < 2) return [];
        var phrase = "\"" + name.Replace("\"", string.Empty) + "\"";
        var found = new List<NewsMention>();

        try
        {
            var since = DateTimeOffset.UtcNow.AddDays(-Days);
            var reports = await Task.Run(() => worldNews.Store.EventsMatchingText(phrase, since, MaxStories)
                .SelectMany(hit => worldNews.Store.ArticlesForEvent(hit.EventId))
                .Where(a => a.IsReadable)
                .ToList(), cancellationToken);
            found.AddRange(reports.Select(a => AdverseNews.Mention(name, a.DisplayTitle, a.DisplayDescription, a.Url, a.Outlet, a.SeenAt, AdverseNews.WorldNews))
                .OfType<NewsMention>());
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            logger.LogInformation(ex, "Adverse news: World News couldn't be searched");
        }

        try
        {
            var pages = await crawl.SearchAsync(phrase, MaxPages, cancellationToken);
            found.AddRange(pages.Select(p => AdverseNews.Mention(name, p.Title, p.Snippet, p.Url, p.Host, p.PublishedAt ?? p.FetchedAt, AdverseNews.MediaWatch))
                .OfType<NewsMention>());
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            logger.LogInformation(ex, "Adverse news: the Media Watch crawl couldn't be searched");
        }
        return AdverseNews.Merge(found);
    }
}
