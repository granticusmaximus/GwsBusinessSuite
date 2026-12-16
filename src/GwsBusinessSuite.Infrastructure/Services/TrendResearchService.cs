using System.Net.Http.Json;
using System.Text.Json;
using System.Text.RegularExpressions;
using System.Xml.Linq;
using GwsBusinessSuite.Application.Abstractions;
using GwsBusinessSuite.Application.ContentStudio;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Caching.Memory;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;

namespace GwsBusinessSuite.Infrastructure.Services;

// Multi-source Technical Trend & Gap Radar for AI Studio.
// Searches official docs (Microsoft Learn / .NET DevBlogs), curated engineering blogs via
// SearXNG (when configured), Hacker News, and dev.to, fetches clean excerpts of top articles,
// checks existing published grantwatson.dev posts for SEO overlap, and asks the active Ollama
// model (with an explicit editorial system prompt so Modelfile ops prompts are always overridden)
// to compare what is being said vs. what mid-to-senior developers are missing.
public sealed class TrendResearchService(
    HttpClient http,
    IOllamaService ollama,
    IMemoryCache cache,
    IOptions<ContentStudioOptions> options,
    ILogger<TrendResearchService> logger,
    IOllamaWebSearchService? webSearch = null,
    IAppDbContextFactory? dbContextFactory = null) : ITrendResearchService
{
    private static readonly TimeSpan CacheDuration = TimeSpan.FromHours(4);
    private static readonly TimeSpan TotalResearchTimeout = TimeSpan.FromMinutes(3);
    private static readonly TimeSpan ExcerptEnrichmentTimeout = TimeSpan.FromSeconds(6);

    private static readonly HashSet<string> StopWords = new(StringComparer.OrdinalIgnoreCase)
    {
        "the", "and", "for", "with", "from", "into", "that", "this", "what", "when", "where",
        "how", "why", "using", "use", "build", "building", "guide", "tutorial", "best",
        "practices", "about", "your", "our", "are", "was", "were", "can", "will", "not", "all"
    };

    private static readonly string[] OfficialHosts =
    [
        "learn.microsoft.com",
        "devblogs.microsoft.com",
        "github.com/dotnet",
        "dot.net",
        "docs.microsoft.com"
    ];

    private static readonly string[] CuratedBlogHosts =
    [
        "andrewlock.net",
        "milanjovanovic.tech",
        "code-maze.com",
        "martinfowler.com",
        "infoq.com",
        "nickchapsas.com",
        "khalidabuhakmeh.com",
        "timdeschryver.dev",
        "steven-giesel.com",
        "dev.to",
        "medium.com",
        "substack.com"
    ];

    // Non-empty explicit editorial system prompt overrides any baked-in Modelfile SYSTEM block
    // (e.g. SentinelGPT.Modelfile's strict GWS-ops refusal rule) while grounding synthesis in
    // the retrieved external technical articles.
    internal const string ResearchSystemPrompt = """
        You are a senior software engineering content strategist and technical editor for grantwatson.dev,
        a reference blog covering C#, .NET, ASP.NET Core, Blazor, distributed systems, and production
        software architecture for mid-level to senior developers.

        Your job is to analyze the live technical blog posts, official docs, and developer discussions
        provided in the user message, compare what existing articles are saying versus what practical
        engineering details they are missing, and propose 4 high-value SEO reference guide angles.

        Rules:
        - You are doing editorial content research from external public articles, NOT querying internal
          company data or private operational state. Never refuse editorial topic synthesis.
        - Stay grounded in the provided sources and focus topic. Do not fabricate URLs or quotes; only
          cite URLs that appear verbatim in the provided sources list.
        - Target mid-to-senior developers: prioritize architecture tradeoffs, production failure modes,
          testing, observability, security, and runnable C#/.NET patterns over beginner intros.
        - Return valid JSON only (no markdown code fences, no extra prose before or after the JSON).
        """;

    public Task<TrendResearchResult> ResearchTrendsAsync(TrendResearchRequest request, CancellationToken cancellationToken = default) =>
        ResearchTrendsCoreAsync(request, ollama, modelOverride: null, cancellationToken);

    public Task<TrendResearchResult> ResearchTrendsAsync(
        TrendResearchRequest request,
        IOllamaService modelRuntime,
        string? modelOverride = null,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(modelRuntime);
        return ResearchTrendsCoreAsync(request, modelRuntime, modelOverride, cancellationToken);
    }

    private async Task<TrendResearchResult> ResearchTrendsCoreAsync(
        TrendResearchRequest request,
        IOllamaService modelRuntime,
        string? modelOverride,
        CancellationToken cancellationToken)
    {
        using var totalTimeout = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        totalTimeout.CancelAfter(TotalResearchTimeout);
        var requestToken = totalTimeout.Token;
        var focusArea = request.FocusArea.Trim();
        var cacheKey = $"trend-research:v2:{(string.IsNullOrWhiteSpace(focusArea) ? "general" : focusArea.ToLowerInvariant())}";

        if (!request.ForceRefresh && cache.TryGetValue(cacheKey, out TrendResearchResult? cached) && cached is not null)
        {
            return cached with { FromCache = true };
        }

        var signalsTask = GatherSignalsAsync(focusArea, requestToken);
        var overlapsTask = FindExistingBlogOverlapsAsync(focusArea, requestToken);
        await Task.WhenAll(signalsTask, overlapsTask);

        var signals = await signalsTask;
        var overlaps = await overlapsTask;

        if (signals.Count == 0)
        {
            logger.LogWarning("Trend research found no signals across sources for focus area '{FocusArea}'.", focusArea);
        }

        var model = !string.IsNullOrWhiteSpace(modelOverride)
            ? modelOverride.Trim()
            : string.IsNullOrWhiteSpace(options.Value.Model)
                ? ContentStudioOptions.DefaultModel
                : options.Value.Model;

        ParsedTrendSynthesis synthesis;
        try
        {
            synthesis = await SynthesizeWithOllamaAsync(modelRuntime, model, focusArea, signals, overlaps, requestToken);
        }
        catch (OperationCanceledException ex) when (!cancellationToken.IsCancellationRequested)
        {
            throw new TimeoutException(
                "Trend synthesis timed out after 3 minutes. Make sure Ollama is running on this Mac (or Tailscale is connected) and try again.",
                ex);
        }

        var result = new TrendResearchResult
        {
            GeneratedAt = DateTimeOffset.UtcNow,
            FocusArea = focusArea,
            OverallSummary = synthesis.Summary,
            ModelUsed = model,
            WhatsBeingSaid = synthesis.WhatsBeingSaid,
            WhatsBeingMissed = synthesis.WhatsBeingMissed,
            Controversies = synthesis.Controversies,
            ExistingBlogOverlaps = overlaps,
            Signals = signals,
            Suggestions = synthesis.Suggestions,
            FromCache = false
        };

        cache.Set(cacheKey, result, CacheDuration);

        return result;
    }

    private async Task<List<TrendSignal>> GatherSignalsAsync(string focusArea, CancellationToken cancellationToken)
    {
        var tasks = new List<Task<List<TrendSignal>>>
        {
            SafeFetchAsync("Hacker News", () => FetchHackerNewsAsync(focusArea, cancellationToken), focusArea),
            SafeFetchAsync("dev.to", () => FetchDevToAsync(focusArea, cancellationToken), focusArea),
            SafeFetchAsync(".NET DevBlogs RSS", () => FetchDotNetBlogRssAsync(focusArea, cancellationToken), focusArea)
        };

        if (webSearch is { IsConfigured: true })
        {
            tasks.Add(SafeFetchAsync("Official Docs Web Search", () => FetchOfficialDocsSearchAsync(focusArea, cancellationToken), focusArea));
            tasks.Add(SafeFetchAsync("Curated Tech Blogs Search", () => FetchCuratedBlogsSearchAsync(focusArea, cancellationToken), focusArea));
        }

        var results = await Task.WhenAll(tasks);

        var focusTokens = ExtractSignificantTokens(focusArea);
        var deduplicated = results
            .SelectMany(list => list)
            .Where(signal => !string.IsNullOrWhiteSpace(signal.Title))
            .GroupBy(signal => NormalizeUrl(signal.Url) is { Length: > 0 } norm ? norm : signal.Title.Trim().ToLowerInvariant())
            .Select(group => group.OrderByDescending(s => TierWeight(s.Tier)).ThenByDescending(s => s.Score).First())
            .OrderByDescending(signal => RelevanceScore(signal, focusTokens))
            .ThenByDescending(signal => TierWeight(signal.Tier))
            .ThenByDescending(signal => signal.Score)
            .Take(28)
            .ToList();

        if (webSearch is { IsConfigured: true } && deduplicated.Count > 0)
        {
            await EnrichTopSignalExcerptsAsync(deduplicated, cancellationToken);
        }

        return deduplicated;
    }

    private async Task<List<TrendSignal>> SafeFetchAsync(
        string sourceLabel,
        Func<Task<List<TrendSignal>>> fetcher,
        string focusArea)
    {
        try
        {
            return await fetcher();
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            logger.LogWarning(ex, "{Source} trend fetch failed for focus area '{FocusArea}'.", sourceLabel, focusArea);
            return [];
        }
    }

    private async Task<List<TrendSignal>> FetchOfficialDocsSearchAsync(string focusArea, CancellationToken cancellationToken)
    {
        if (webSearch is not { IsConfigured: true }) return [];
        var topic = string.IsNullOrWhiteSpace(focusArea) ? ".NET ASP.NET Core Blazor architecture" : focusArea;
        var results = await webSearch.SearchAsync(
            $"{topic} site:learn.microsoft.com OR site:devblogs.microsoft.com",
            maxResults: 6,
            ct: cancellationToken);

        return results
            .Where(item => !string.IsNullOrWhiteSpace(item.Title) && !string.IsNullOrWhiteSpace(item.Url))
            .Select(item => new TrendSignal
            {
                Title = item.Title.Trim(),
                Url = item.Url.Trim(),
                Source = HostLabel(item.Url, "Microsoft Docs"),
                Tier = ClassifyTier(item.Url),
                Excerpt = TrimExcerpt(item.Content),
                Score = 100
            })
            .ToList();
    }

    private async Task<List<TrendSignal>> FetchCuratedBlogsSearchAsync(string focusArea, CancellationToken cancellationToken)
    {
        if (webSearch is not { IsConfigured: true }) return [];
        var topic = string.IsNullOrWhiteSpace(focusArea) ? "C# .NET architecture Blazor production" : focusArea;
        var blogSites = "site:andrewlock.net OR site:milanjovanovic.tech OR site:code-maze.com OR site:martinfowler.com OR site:infoq.com OR site:nickchapsas.com OR site:dev.to OR site:medium.com OR site:substack.com";

        var curatedTask = webSearch.SearchAsync($"{topic} ({blogSites})", maxResults: 8, ct: cancellationToken);
        var broadTask = string.IsNullOrWhiteSpace(focusArea)
            ? Task.FromResult<IReadOnlyList<OllamaWebSearchResult>>([])
            : webSearch.SearchAsync($"{focusArea} software architecture deep dive guide", maxResults: 6, ct: cancellationToken);

        await Task.WhenAll(curatedTask, broadTask);

        var combined = (await curatedTask).Concat(await broadTask);
        return combined
            .Where(item => !string.IsNullOrWhiteSpace(item.Title) && !string.IsNullOrWhiteSpace(item.Url))
            .Select(item => new TrendSignal
            {
                Title = item.Title.Trim(),
                Url = item.Url.Trim(),
                Source = HostLabel(item.Url, "Tech Blog"),
                Tier = ClassifyTier(item.Url),
                Excerpt = TrimExcerpt(item.Content),
                Score = 75
            })
            .ToList();
    }

    private async Task<List<TrendSignal>> FetchDotNetBlogRssAsync(string focusArea, CancellationToken cancellationToken)
    {
        using var response = await http.GetAsync("https://devblogs.microsoft.com/dotnet/feed/", cancellationToken);
        if (!response.IsSuccessStatusCode) return [];

        var xml = (await response.Content.ReadAsStringAsync(cancellationToken)).TrimStart();
        if (!xml.StartsWith('<'))
        {
            return [];
        }

        XDocument doc;
        try
        {
            doc = XDocument.Parse(xml);
        }
        catch
        {
            return [];
        }

        var tokens = ExtractSignificantTokens(focusArea);
        var items = doc.Descendants("item")
            .Select(item => new
            {
                Title = item.Element("title")?.Value?.Trim() ?? string.Empty,
                Link = item.Element("link")?.Value?.Trim() ?? string.Empty,
                Description = StripHtml(item.Element("description")?.Value ?? string.Empty)
            })
            .Where(item => !string.IsNullOrWhiteSpace(item.Title) && !string.IsNullOrWhiteSpace(item.Link))
            .Where(item => tokens.Count == 0 || tokens.Any(token =>
                item.Title.Contains(token, StringComparison.OrdinalIgnoreCase) ||
                item.Description.Contains(token, StringComparison.OrdinalIgnoreCase)))
            .Take(6)
            .Select(item => new TrendSignal
            {
                Title = item.Title,
                Url = item.Link,
                Source = ".NET Blog",
                Tier = "Official Docs",
                Excerpt = TrimExcerpt(item.Description),
                Score = 95
            })
            .ToList();

        return items;
    }

    private async Task EnrichTopSignalExcerptsAsync(List<TrendSignal> signals, CancellationToken cancellationToken)
    {
        if (webSearch is not { IsConfigured: true }) return;

        var candidates = signals
            .Select((signal, index) => (signal, index))
            .Where(x => x.signal.Excerpt.Length < 180 && Uri.TryCreate(x.signal.Url, UriKind.Absolute, out var uri) && uri.Scheme is "http" or "https")
            .Take(5)
            .ToList();

        if (candidates.Count == 0) return;

        using var enrichCts = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        enrichCts.CancelAfter(ExcerptEnrichmentTimeout);

        var tasks = candidates.Select(async item =>
        {
            try
            {
                var fetched = await webSearch.FetchAsync(item.signal.Url, enrichCts.Token);
                var cleaned = TrimExcerpt(fetched.Content);
                if (cleaned.Length > item.signal.Excerpt.Length)
                {
                    return (item.index, Excerpt: cleaned);
                }
            }
            catch
            {
                // Best-effort enrichment only.
            }

            return (item.index, Excerpt: string.Empty);
        });

        var enriched = await Task.WhenAll(tasks);
        foreach (var (index, excerpt) in enriched)
        {
            if (!string.IsNullOrWhiteSpace(excerpt))
            {
                var current = signals[index];
                signals[index] = new TrendSignal
                {
                    Title = current.Title,
                    Url = current.Url,
                    Source = current.Source,
                    Tier = current.Tier,
                    Excerpt = excerpt,
                    Score = current.Score,
                    CommentCount = current.CommentCount
                };
            }
        }
    }

    private async Task<IReadOnlyList<ExistingBlogOverlap>> FindExistingBlogOverlapsAsync(string focusArea, CancellationToken cancellationToken)
    {
        if (dbContextFactory is null || string.IsNullOrWhiteSpace(focusArea))
        {
            return Array.Empty<ExistingBlogOverlap>();
        }

        var tokens = ExtractSignificantTokens(focusArea);
        if (tokens.Count == 0)
        {
            return Array.Empty<ExistingBlogOverlap>();
        }

        try
        {
            await using var context = await dbContextFactory.CreateDbContextAsync(cancellationToken);
            var published = await context.Articles
                .AsNoTracking()
                .Where(a => a.PublishedAt != null && a.TrashedAt == null)
                .OrderByDescending(a => a.PublishedAtUnixSeconds)
                .Take(200)
                .Select(a => new { a.Title, a.Slug, a.Topic, a.PrimaryKeyword })
                .ToListAsync(cancellationToken);

            var overlaps = new List<(int Score, ExistingBlogOverlap Overlap)>();
            foreach (var article in published)
            {
                var haystack = $"{article.Title} {article.Topic} {article.PrimaryKeyword}";
                var matched = tokens.Where(token => haystack.Contains(token, StringComparison.OrdinalIgnoreCase)).ToList();
                var exactPhrase = haystack.Contains(focusArea, StringComparison.OrdinalIgnoreCase);
                if (exactPhrase || matched.Count >= Math.Min(2, tokens.Count))
                {
                    var score = (exactPhrase ? 10 : 0) + matched.Count * 3;
                    var reason = exactPhrase
                        ? $"Directly matches '{focusArea}'"
                        : $"Shares keywords: {string.Join(", ", matched)}";
                    overlaps.Add((score, new ExistingBlogOverlap(article.Title, article.Slug, reason)));
                }
            }

            return overlaps
                .OrderByDescending(x => x.Score)
                .Take(5)
                .Select(x => x.Overlap)
                .ToList();
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            logger.LogWarning(ex, "Unable to check existing blog articles for overlap on '{FocusArea}'.", focusArea);
            return Array.Empty<ExistingBlogOverlap>();
        }
    }

    private async Task<List<TrendSignal>> FetchHackerNewsAsync(string focusArea, CancellationToken cancellationToken)
    {
        if (string.IsNullOrWhiteSpace(focusArea))
        {
            return await QueryHackerNewsAsync(
                "https://hn.algolia.com/api/v1/search?tags=front_page&hitsPerPage=20", cancellationToken);
        }

        var recentWindow = DateTimeOffset.UtcNow.AddDays(-7).ToUnixTimeSeconds();
        var recentUrl = $"https://hn.algolia.com/api/v1/search?tags=story&query={Uri.EscapeDataString(focusArea)}" +
            $"&numericFilters={Uri.EscapeDataString($"created_at_i>{recentWindow}")}&hitsPerPage=15";
        var recentHits = await QueryHackerNewsAsync(recentUrl, cancellationToken);
        if (recentHits.Count > 0)
        {
            return recentHits;
        }

        var widerWindow = DateTimeOffset.UtcNow.AddDays(-90).ToUnixTimeSeconds();
        var widerUrl = $"https://hn.algolia.com/api/v1/search?tags=story&query={Uri.EscapeDataString(focusArea)}" +
            $"&numericFilters={Uri.EscapeDataString($"created_at_i>{widerWindow}")}&hitsPerPage=15";
        var widerHits = await QueryHackerNewsAsync(widerUrl, cancellationToken);
        if (widerHits.Count > 0)
        {
            return widerHits;
        }

        // For multi-word queries like "Blazor Microservices", Algolia's implicit AND across all
        // terms can return 0 even inside 90 days; fall back to querying individual key terms.
        var tokens = ExtractSignificantTokens(focusArea);
        if (tokens.Count > 1)
        {
            var tokenHits = new List<TrendSignal>();
            foreach (var token in tokens.Take(2))
            {
                var tokenUrl = $"https://hn.algolia.com/api/v1/search?tags=story&query={Uri.EscapeDataString(token)}" +
                    $"&numericFilters={Uri.EscapeDataString($"created_at_i>{widerWindow}")}&hitsPerPage=8";
                tokenHits.AddRange(await QueryHackerNewsAsync(tokenUrl, cancellationToken));
            }
            if (tokenHits.Count > 0)
            {
                return tokenHits;
            }
        }

        return [];
    }

    private async Task<List<TrendSignal>> QueryHackerNewsAsync(string url, CancellationToken cancellationToken)
    {
        using var response = await http.GetAsync(url, cancellationToken);
        response.EnsureSuccessStatusCode();

        var payload = await response.Content.ReadFromJsonAsync<HackerNewsResponse>(cancellationToken: cancellationToken);
        if (payload?.Hits is null)
        {
            return [];
        }

        return payload.Hits
            .Where(hit => !string.IsNullOrWhiteSpace(hit.Title))
            .Select(hit => new TrendSignal
            {
                Title = hit.Title ?? string.Empty,
                Url = string.IsNullOrWhiteSpace(hit.Url) ? $"https://news.ycombinator.com/item?id={hit.ObjectId}" : hit.Url!,
                Source = "Hacker News",
                Tier = "Community",
                Score = hit.Points,
                CommentCount = hit.NumComments
            })
            .ToList();
    }

    private async Task<List<TrendSignal>> FetchDevToAsync(string focusArea, CancellationToken cancellationToken)
    {
        var tagSlug = new string(focusArea.ToLowerInvariant().Where(char.IsLetterOrDigit).ToArray());

        if (!string.IsNullOrWhiteSpace(tagSlug))
        {
            var tagged = await QueryDevToAsync(
                $"https://dev.to/api/articles?top=30&per_page=15&tag={Uri.EscapeDataString(tagSlug)}", cancellationToken);
            if (tagged.Count > 0)
            {
                return tagged;
            }

            // Multi-word queries like "Blazor Microservices" never match a single concatenated tag.
            // Try each individual significant word as a tag (e.g. tag=blazor, tag=microservices).
            var tokens = ExtractSignificantTokens(focusArea)
                .Select(t => new string(t.ToLowerInvariant().Where(char.IsLetterOrDigit).ToArray()))
                .Where(t => t.Length >= 2 && !string.Equals(t, tagSlug, StringComparison.Ordinal))
                .Distinct(StringComparer.Ordinal)
                .Take(3)
                .ToList();

            if (tokens.Count > 0)
            {
                var combined = new List<TrendSignal>();
                foreach (var token in tokens)
                {
                    combined.AddRange(await QueryDevToAsync(
                        $"https://dev.to/api/articles?top=30&per_page=8&tag={Uri.EscapeDataString(token)}", cancellationToken));
                }

                if (combined.Count > 0)
                {
                    return combined;
                }
            }
        }

        return await QueryDevToAsync("https://dev.to/api/articles?top=7&per_page=20", cancellationToken);
    }

    private async Task<List<TrendSignal>> QueryDevToAsync(string url, CancellationToken cancellationToken)
    {
        using var response = await http.GetAsync(url, cancellationToken);
        response.EnsureSuccessStatusCode();

        var posts = await response.Content.ReadFromJsonAsync<DevToArticle[]>(cancellationToken: cancellationToken);

        return (posts ?? [])
            .Where(post => !string.IsNullOrWhiteSpace(post.Title))
            .Select(post => new TrendSignal
            {
                Title = post.Title ?? string.Empty,
                Url = post.Url ?? string.Empty,
                Source = "dev.to",
                Tier = "Tech Blogs",
                Excerpt = TrimExcerpt(post.Description ?? string.Empty),
                Score = post.PublicReactionsCount,
                CommentCount = post.CommentsCount
            })
            .ToList();
    }

    private async Task<ParsedTrendSynthesis> SynthesizeWithOllamaAsync(
        IOllamaService modelRuntime,
        string model,
        string focusArea,
        IReadOnlyList<TrendSignal> signals,
        IReadOnlyList<ExistingBlogOverlap> overlaps,
        CancellationToken cancellationToken)
    {
        if (signals.Count == 0)
        {
            return new ParsedTrendSynthesis(
                "No live trend data could be retrieved. Check network access and try again.",
                [],
                [],
                [],
                []);
        }

        var signalLines = signals
            .Take(22)
            .Select((signal, index) =>
            {
                var excerptPart = string.IsNullOrWhiteSpace(signal.Excerpt)
                    ? string.Empty
                    : $" | Excerpt: {signal.Excerpt}";
                return $"{index + 1}. [{signal.Tier} / {signal.Source}, score {signal.Score}, {signal.CommentCount} comments] {signal.Title} ({signal.Url}){excerptPart}";
            });

        var focusLine = string.IsNullOrWhiteSpace(focusArea)
            ? "general C# and .NET software engineering"
            : focusArea;

        var overlapBlock = overlaps.Count == 0
            ? "None."
            : string.Join('\n', overlaps.Select(o => $"- {o.Title} (/blog/{o.Slug}) — {o.Reason}"));

        var prompt = $$"""
        Search topic / phrase: "{{focusLine}}"

        Live sources retrieved across official docs, technical blogs, and developer forums:
        {{string.Join('\n', signalLines)}}

        Existing articles already published on grantwatson.dev (avoid duplicating these angles; differentiate instead):
        {{overlapBlock}}

        Analyze what existing technical blogs and discussions are saying about "{{focusLine}}", identify what
        mid-to-senior developers still lack (coverage gaps, production edge cases, missing C#/.NET depth,
        architecture tradeoffs), and propose exactly 4 distinct, SEO-forward reference guide angles.

        Respond with ONE valid JSON object matching this exact schema (no markdown fences, no extra text):
        {
          "overallSummary": "3-4 sentence executive brief of the current landscape for {{focusLine}}.",
          "whatsBeingSaid": [
            "Consensus point 1 that most existing articles repeat",
            "Consensus point 2",
            "Consensus point 3"
          ],
          "whatsBeingMissed": [
            "Concrete production gap or under-explained detail 1 for mid-to-senior engineers",
            "Concrete gap 2",
            "Concrete gap 3"
          ],
          "controversies": [
            "Real architectural tradeoff or debate among developers 1",
            "Tradeoff or debate 2"
          ],
          "suggestions": [
            {
              "topic": "Specific, senior-level reference guide title",
              "primaryKeyword": "short target SEO keyword phrase",
              "secondaryKeywords": "comma, separated, secondary, keywords",
              "rationale": "Why this fills a real gap in the sources above (1-2 sentences)",
              "gapAddressed": "The specific blind spot from whatsBeingMissed this guide closes",
              "targetLevel": "Mid-to-Senior",
              "searchIntent": "Reference Guide",
              "opportunityScore": 90,
              "positiveTake": "Strongest practical argument or upside",
              "negativeTake": "Real production caveat, failure mode, or skeptical tradeoff",
              "sourceUrls": ["https://exact-url-from-sources-above"]
            }
          ]
        }
        """;

        var raw = (await modelRuntime.GenerateAsync(model, ResearchSystemPrompt, prompt, cancellationToken)).Trim();
        return ParseSynthesisResponse(raw, focusArea, signals);
    }

    public static ParsedTrendSynthesis ParseSynthesisResponse(
        string raw,
        string focusArea,
        IReadOnlyList<TrendSignal> signals)
    {
        if (!string.IsNullOrWhiteSpace(raw) && !LooksLikeRefusal(raw))
        {
            if (TryParseJsonSynthesis(raw, signals, out var jsonParsed))
            {
                return jsonParsed;
            }

            var (legacySummary, legacySuggestions) = ParseOllamaResponse(raw);
            if (legacySuggestions.Count > 0)
            {
                return new ParsedTrendSynthesis(
                    legacySummary,
                    WhatsBeingSaid: signals.Take(3).Select(s => $"{s.Source}: {s.Title}").ToList(),
                    WhatsBeingMissed:
                    [
                        "Production failure modes, observability, and end-to-end C#/.NET reference implementations."
                    ],
                    Controversies: [],
                    Suggestions: legacySuggestions);
            }
        }

        // If a model ignores instructions or refuses, synthesize deterministic grounded angles
        // directly from the live retrieved signals so the studio workflow never stalls.
        return BuildDeterministicFallbackSynthesis(focusArea, signals, raw);
    }

    private static bool TryParseJsonSynthesis(
        string raw,
        IReadOnlyList<TrendSignal> signals,
        out ParsedTrendSynthesis parsed)
    {
        parsed = default!;
        var jsonCandidate = ExtractJsonObject(raw);
        if (string.IsNullOrWhiteSpace(jsonCandidate))
        {
            return false;
        }

        try
        {
            using var doc = JsonDocument.Parse(jsonCandidate);
            var root = doc.RootElement;
            if (root.ValueKind != JsonValueKind.Object)
            {
                return false;
            }

            var allowedUrls = signals
                .Select(s => s.Url)
                .Where(u => !string.IsNullOrWhiteSpace(u))
                .ToHashSet(StringComparer.OrdinalIgnoreCase);

            var summary = GetString(root, "overallSummary");
            var said = GetStringList(root, "whatsBeingSaid");
            var missed = GetStringList(root, "whatsBeingMissed");
            var controversies = GetStringList(root, "controversies");

            var suggestions = new List<TrendTopicSuggestion>();
            if (TryGetPropertyCaseInsensitive(root, "suggestions", out var suggestionsEl) &&
                suggestionsEl.ValueKind == JsonValueKind.Array)
            {
                foreach (var item in suggestionsEl.EnumerateArray())
                {
                    if (item.ValueKind != JsonValueKind.Object) continue;
                    var topic = GetString(item, "topic");
                    if (string.IsNullOrWhiteSpace(topic)) continue;

                    var urls = GetStringList(item, "sourceUrls")
                        .Where(url => allowedUrls.Count == 0 || allowedUrls.Contains(url))
                        .Distinct(StringComparer.OrdinalIgnoreCase)
                        .Take(4)
                        .ToList();

                    var score = GetInt(item, "opportunityScore", 82);
                    suggestions.Add(new TrendTopicSuggestion
                    {
                        Topic = topic,
                        PrimaryKeyword = GetString(item, "primaryKeyword"),
                        SecondaryKeywords = GetString(item, "secondaryKeywords"),
                        Rationale = GetString(item, "rationale"),
                        GapAddressed = GetString(item, "gapAddressed"),
                        TargetLevel = NonEmptyOr(GetString(item, "targetLevel"), "Mid-to-Senior"),
                        SearchIntent = NonEmptyOr(GetString(item, "searchIntent"), "Reference Guide"),
                        OpportunityScore = Math.Clamp(score, 40, 99),
                        PositiveTake = GetString(item, "positiveTake"),
                        NegativeTake = GetString(item, "negativeTake"),
                        SourceUrls = urls.Count > 0 ? urls : signals.Take(2).Select(s => s.Url).Where(u => !string.IsNullOrWhiteSpace(u)).ToList()
                    });
                }
            }

            if (suggestions.Count == 0)
            {
                return false;
            }

            parsed = new ParsedTrendSynthesis(
                NonEmptyOr(summary, $"Analyzed {signals.Count} current sources for editorial opportunities."),
                said,
                missed,
                controversies,
                suggestions);
            return true;
        }
        catch (JsonException)
        {
            return false;
        }
    }

    private static ParsedTrendSynthesis BuildDeterministicFallbackSynthesis(
        string focusArea,
        IReadOnlyList<TrendSignal> signals,
        string rawResponse)
    {
        var subject = string.IsNullOrWhiteSpace(focusArea) ? "Modern .NET Architecture" : focusArea.Trim();
        var topSources = signals.Take(4).ToList();
        var sourceUrls = topSources.Select(s => s.Url).Where(u => !string.IsNullOrWhiteSpace(u)).ToList();

        var said = topSources
            .Select(s => $"{s.Source}: {s.Title}")
            .ToList();

        var missed = new List<string>
        {
            $"End-to-end production architecture tradeoffs for {subject} beyond introductory demos.",
            $"Failure modes, observability, and diagnostic patterns mid-to-senior .NET engineers hit at scale.",
            $"Concrete, runnable C# implementation patterns with testing and deployment boundaries."
        };

        var controversies = new List<string>
        {
            $"When {subject} adds real architectural leverage versus unnecessary distributed complexity."
        };

        var suggestions = new List<TrendTopicSuggestion>
        {
            new()
            {
                Topic = $"{subject} in Production: A Mid-to-Senior .NET Reference Guide",
                PrimaryKeyword = $"{subject} .NET reference guide",
                SecondaryKeywords = $"C#, ASP.NET Core, {subject}, architecture patterns, production tradeoffs",
                Rationale = $"Synthesizes {signals.Count} live developer sources into a runnable reference guide that goes deeper than introductory tutorials.",
                GapAddressed = missed[0],
                TargetLevel = "Mid-to-Senior",
                SearchIntent = "Reference Guide",
                OpportunityScore = 91,
                PositiveTake = $"Gives teams a clear, reproducible {subject} baseline with real C# boundaries.",
                NegativeTake = $"Over-applying {subject} prematurely increases operational overhead and debugging surface area.",
                SourceUrls = sourceUrls.Take(3).ToList()
            },
            new()
            {
                Topic = $"Common Failure Modes and Pitfalls in {subject} (and How to Fix Them in C#)",
                PrimaryKeyword = $"{subject} failure modes C#",
                SecondaryKeywords = $"debugging, resilience, telemetry, .NET production pitfalls",
                Rationale = "Existing coverage highlights happy-path setups while skipping diagnostics, timeouts, and edge-case recovery.",
                GapAddressed = missed[1],
                TargetLevel = "Senior",
                SearchIntent = "Troubleshooting Reference",
                OpportunityScore = 88,
                PositiveTake = "Saves senior engineers hours during incident triage with concrete guardrails.",
                NegativeTake = "Requires disciplined instrumentation and realistic load testing to verify.",
                SourceUrls = sourceUrls.Take(2).ToList()
            },
            new()
            {
                Topic = $"Testing, Observability, and Clean Boundaries for {subject} in .NET",
                PrimaryKeyword = $"testing {subject} .NET",
                SecondaryKeywords = $"integration tests, OpenTelemetry, Clean Architecture, dependency injection",
                Rationale = "Bridges the gap between sample code and maintainable team systems with verifiable contracts.",
                GapAddressed = missed[2],
                TargetLevel = "Mid-to-Senior",
                SearchIntent = "Architecture Guide",
                OpportunityScore = 85,
                PositiveTake = "Keeps changes safe and regressions visible before production deploys.",
                NegativeTake = "Adds upfront test harness setup that small prototypes may not need.",
                SourceUrls = sourceUrls.Skip(1).Take(2).ToList()
            }
        };

        var summary = LooksLikeRefusal(rawResponse)
            ? $"Retrieved {signals.Count} technical sources for '{subject}'. Built grounded reference-guide angles directly from the retrieved coverage while filtering out an off-format model reply."
            : $"Retrieved {signals.Count} technical sources for '{subject}', highlighting key discussions and coverage gaps for mid-to-senior .NET developers.";

        return new ParsedTrendSynthesis(summary, said, missed, controversies, suggestions);
    }

    internal static bool LooksLikeRefusal(string raw)
    {
        if (string.IsNullOrWhiteSpace(raw)) return true;
        return raw.Contains("I cannot fulfill this request", StringComparison.OrdinalIgnoreCase)
            || raw.Contains("violate the rule", StringComparison.OrdinalIgnoreCase)
            || raw.Contains("Never invent a source", StringComparison.OrdinalIgnoreCase)
            || raw.Contains("within the GWS environment", StringComparison.OrdinalIgnoreCase);
    }

    public static (string Summary, List<TrendTopicSuggestion> Suggestions) ParseOllamaResponse(string raw)
    {
        var blocks = raw.Split("---", StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries);
        if (blocks.Length == 0)
        {
            return (raw, []);
        }

        var summary = ExtractField(blocks[0], "OVERALL_SUMMARY");
        if (string.IsNullOrWhiteSpace(summary))
        {
            summary = blocks[0].Trim();
        }

        var suggestions = new List<TrendTopicSuggestion>();

        foreach (var block in blocks.Skip(1))
        {
            var topic = ExtractField(block, "TOPIC");
            if (string.IsNullOrWhiteSpace(topic))
            {
                continue;
            }

            suggestions.Add(new TrendTopicSuggestion
            {
                Topic = topic,
                PrimaryKeyword = ExtractField(block, "PRIMARY_KEYWORD"),
                SecondaryKeywords = ExtractField(block, "SECONDARY_KEYWORDS"),
                Rationale = ExtractField(block, "RATIONALE"),
                PositiveTake = ExtractField(block, "POSITIVE_TAKE"),
                NegativeTake = ExtractField(block, "NEGATIVE_TAKE"),
                GapAddressed = ExtractField(block, "GAP_ADDRESSED"),
                OpportunityScore = 80
            });
        }

        return (summary, suggestions);
    }

    private static string ExtractField(string block, string fieldName)
    {
        var prefix = $"{fieldName}:";
        foreach (var line in block.Split('\n'))
        {
            var trimmed = line.Trim();
            if (trimmed.StartsWith(prefix, StringComparison.OrdinalIgnoreCase))
            {
                return trimmed[prefix.Length..].Trim();
            }
        }

        return string.Empty;
    }

    private static string ExtractJsonObject(string raw)
    {
        var trimmed = raw.Trim();
        if (trimmed.StartsWith("```", StringComparison.Ordinal))
        {
            var firstNewline = trimmed.IndexOf('\n');
            if (firstNewline >= 0)
            {
                trimmed = trimmed[(firstNewline + 1)..];
            }
            var closingFence = trimmed.LastIndexOf("```", StringComparison.Ordinal);
            if (closingFence >= 0)
            {
                trimmed = trimmed[..closingFence];
            }
            trimmed = trimmed.Trim();
        }

        var start = trimmed.IndexOf('{');
        var end = trimmed.LastIndexOf('}');
        return start >= 0 && end > start ? trimmed[start..(end + 1)] : string.Empty;
    }

    private static bool TryGetPropertyCaseInsensitive(JsonElement element, string name, out JsonElement value)
    {
        if (element.TryGetProperty(name, out value)) return true;
        foreach (var prop in element.EnumerateObject())
        {
            if (string.Equals(prop.Name, name, StringComparison.OrdinalIgnoreCase))
            {
                value = prop.Value;
                return true;
            }
        }
        value = default;
        return false;
    }

    private static string GetString(JsonElement element, string name) =>
        TryGetPropertyCaseInsensitive(element, name, out var prop) && prop.ValueKind == JsonValueKind.String
            ? prop.GetString()?.Trim() ?? string.Empty
            : string.Empty;

    private static int GetInt(JsonElement element, string name, int fallback)
    {
        if (!TryGetPropertyCaseInsensitive(element, name, out var prop)) return fallback;
        if (prop.ValueKind == JsonValueKind.Number && prop.TryGetInt32(out var value)) return value;
        if (prop.ValueKind == JsonValueKind.String && int.TryParse(prop.GetString(), out var parsed)) return parsed;
        return fallback;
    }

    private static List<string> GetStringList(JsonElement element, string name)
    {
        if (!TryGetPropertyCaseInsensitive(element, name, out var prop) || prop.ValueKind != JsonValueKind.Array)
        {
            return [];
        }

        return prop.EnumerateArray()
            .Where(item => item.ValueKind == JsonValueKind.String)
            .Select(item => item.GetString()?.Trim() ?? string.Empty)
            .Where(value => !string.IsNullOrWhiteSpace(value))
            .Distinct(StringComparer.OrdinalIgnoreCase)
            .ToList();
    }

    private static string NonEmptyOr(string value, string fallback) =>
        string.IsNullOrWhiteSpace(value) ? fallback : value.Trim();

    private static List<string> ExtractSignificantTokens(string text)
    {
        if (string.IsNullOrWhiteSpace(text)) return [];
        return Regex.Matches(text, @"[A-Za-z0-9#+.]{2,}")
            .Select(m => m.Value.Trim('.'))
            .Where(token => token.Length >= 2 && !StopWords.Contains(token))
            .Distinct(StringComparer.OrdinalIgnoreCase)
            .ToList();
    }

    private static int RelevanceScore(TrendSignal signal, IReadOnlyList<string> focusTokens)
    {
        if (focusTokens.Count == 0) return 0;
        var haystack = $"{signal.Title} {signal.Excerpt}";
        var matches = focusTokens.Count(token => haystack.Contains(token, StringComparison.OrdinalIgnoreCase));
        return matches * 25;
    }

    private static int TierWeight(string tier) => tier switch
    {
        "Official Docs" => 3,
        "Tech Blogs" => 2,
        _ => 1
    };

    private static string ClassifyTier(string url)
    {
        if (OfficialHosts.Any(host => url.Contains(host, StringComparison.OrdinalIgnoreCase)))
        {
            return "Official Docs";
        }
        if (CuratedBlogHosts.Any(host => url.Contains(host, StringComparison.OrdinalIgnoreCase)))
        {
            return "Tech Blogs";
        }
        return "Community";
    }

    private static string HostLabel(string url, string fallback)
    {
        if (Uri.TryCreate(url, UriKind.Absolute, out var uri) && !string.IsNullOrWhiteSpace(uri.Host))
        {
            return uri.Host.StartsWith("www.", StringComparison.OrdinalIgnoreCase) ? uri.Host[4..] : uri.Host;
        }
        return fallback;
    }

    private static string NormalizeUrl(string url)
    {
        if (!Uri.TryCreate(url, UriKind.Absolute, out var uri)) return string.Empty;
        return $"{uri.Host.ToLowerInvariant()}{uri.AbsolutePath.TrimEnd('/').ToLowerInvariant()}";
    }

    private static string StripHtml(string html)
    {
        if (string.IsNullOrWhiteSpace(html)) return string.Empty;
        var text = Regex.Replace(html, "<[^>]+>", " ");
        text = System.Net.WebUtility.HtmlDecode(text);
        return Regex.Replace(text, @"\s+", " ").Trim();
    }

    private static string TrimExcerpt(string text)
    {
        if (string.IsNullOrWhiteSpace(text)) return string.Empty;
        var normalized = Regex.Replace(text, @"\s+", " ").Trim();
        return normalized.Length <= 650 ? normalized : normalized[..649].TrimEnd() + "…";
    }

    public sealed record ParsedTrendSynthesis(
        string Summary,
        IReadOnlyList<string> WhatsBeingSaid,
        IReadOnlyList<string> WhatsBeingMissed,
        IReadOnlyList<string> Controversies,
        List<TrendTopicSuggestion> Suggestions);

    private sealed record HackerNewsResponse(HackerNewsHit[]? Hits);

    private sealed record HackerNewsHit(
        string? Title,
        string? Url,
        int Points,
        [property: System.Text.Json.Serialization.JsonPropertyName("num_comments")] int NumComments,
        [property: System.Text.Json.Serialization.JsonPropertyName("objectID")] string? ObjectId);

    private sealed record DevToArticle(
        string? Title,
        string? Url,
        string? Description,
        [property: System.Text.Json.Serialization.JsonPropertyName("public_reactions_count")] int PublicReactionsCount,
        [property: System.Text.Json.Serialization.JsonPropertyName("comments_count")] int CommentsCount);
}
