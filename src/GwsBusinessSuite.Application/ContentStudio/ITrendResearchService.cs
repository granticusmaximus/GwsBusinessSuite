using GwsBusinessSuite.Application.Abstractions;

namespace GwsBusinessSuite.Application.ContentStudio;

public interface ITrendResearchService
{
    Task<TrendResearchResult> ResearchTrendsAsync(TrendResearchRequest request, CancellationToken cancellationToken = default);

    // Content Studio runs inside the Mac app: passing the Mac's local-first IOllamaService lets
    // trend synthesis run on the Mac directly (even when Tailscale is down) while keeping Hacker
    // News and dev.to fetching + 4-hour caching on the server.
    Task<TrendResearchResult> ResearchTrendsAsync(
        TrendResearchRequest request,
        IOllamaService modelRuntime,
        string? modelOverride = null,
        CancellationToken cancellationToken = default) =>
        ResearchTrendsAsync(request, cancellationToken);
}