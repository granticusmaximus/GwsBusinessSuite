using System.Text.Json;
using GwsBusinessSuite.Application.Abstractions;
using GwsBusinessSuite.WorldNewsKit;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;

namespace GwsBusinessSuite.Infrastructure.Services;

public sealed partial class WorldNewsService
{
    public async Task<SharedWorldNewsPdf> SharePdfAsync(string eventId, CancellationToken cancellationToken = default)
    {
        var story = Story(eventId, null, readableOnly: false) ?? throw new InvalidOperationException("This story is no longer available.");
        if (story.Sources.Count == 0) throw new InvalidOperationException("This story has no source reports to share.");

        var sources = story.Sources.Select(source => source.Report).ToList();
        var missing = sources.Where(report => report.English is not { Summary.Length: > 0, Headline.Length: > 0 }
            || (!string.IsNullOrWhiteSpace(report.Snippet) && string.IsNullOrWhiteSpace(report.English.Description))).ToList();
        var translated = new Dictionary<string, ReportTranslation>(StringComparer.Ordinal);
        using var shared = MacRelayScope.ForSharedWork();
        await using var scope = _scopes.CreateAsyncScope();
        var model = missing.Count == 0 ? null : scope.ServiceProvider.GetRequiredService<IOllamaService>();
        foreach (var batch in missing.Chunk(HeadlineTranslator.ReportsPerCall))
        {
            cancellationToken.ThrowIfCancellationRequested();
            var results = await TranslateForShareAsync(model!, batch, cancellationToken);
            foreach (var result in results) translated[result.ArticleId] = result;
            foreach (var report in batch.Where(report => !translated.ContainsKey(report.Id)))
            {
                var retry = await TranslateForShareAsync(model!, [report], cancellationToken);
                foreach (var result in retry) translated[result.ArticleId] = result;
            }
        }

        var failed = missing.Where(report => !translated.ContainsKey(report.Id)).ToList();
        if (failed.Count > 0)
            throw new InvalidOperationException($"Could not complete the English translation for {failed.Count} source(s): " +
                string.Join(", ", failed.Select(report => report.Outlet).Distinct(StringComparer.OrdinalIgnoreCase)) + ". Please try again.");

        var completeSources = story.Sources.Select(source => translated.TryGetValue(source.Report.Id, out var translation)
            ? source with { Report = source.Report with { English = translation } } : source).ToList();
        var title = story.Event.Headline;
        if (string.IsNullOrWhiteSpace(title) || title == HeadlineTranslator.Pending)
            title = completeSources.OrderByDescending(source => source.Report.SeenAt).First().Report.DisplayTitle;
        story = story with { Event = story.Event with { Headline = title }, Sources = completeSources };
        var markdown = EventDocument.ToMarkdown(story, at => at.ToLocalGwsDateTime());
        var now = DateTimeOffset.UtcNow;
        var pdf = MarkdownPdf.Render(markdown, $"World News · made {now.ToLocalGwsDateTime()}");
        cancellationToken.ThrowIfCancellationRequested();
        return Store.SaveSharedPdf(eventId, title, "world-news-report.pdf", pdf, now);
    }

    private async Task<IReadOnlyList<ReportTranslation>> TranslateForShareAsync(
        IOllamaService model, IReadOnlyList<WorldArticle> batch, CancellationToken cancellationToken)
    {
        var raw = await model.GenerateAsync(_model, HeadlineTranslator.ReportSystemPrompt,
            HeadlineTranslator.ReportPrompt(batch), 16_384, cancellationToken);
        try
        {
            return HeadlineTranslator.ParseReports(raw, batch);
        }
        catch (JsonException ex)
        {
            _logger.LogWarning(ex, "World News shared PDF translation returned an invalid response for {Count} reports", batch.Count);
            return [];
        }
    }
}
