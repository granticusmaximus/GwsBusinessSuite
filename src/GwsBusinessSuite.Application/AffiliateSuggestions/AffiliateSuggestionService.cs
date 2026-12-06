using GwsBusinessSuite.Application.Abstractions;
using GwsBusinessSuite.Application.Articles;
using GwsBusinessSuite.Application.ContentStudio;
using GwsBusinessSuite.Domain.Entities;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;

namespace GwsBusinessSuite.Application.AffiliateSuggestions;

public sealed class AffiliateSuggestionService(
    IAppDbContext db,
    IOllamaService ollama,
    IOptions<ContentStudioOptions> options,
    ILogger<AffiliateSuggestionService> logger,
    GwsBusinessSuite.Application.Abstractions.AiRetryBackoff? aiBackoff = null) : IAffiliateSuggestionService
{
    // An article whose pick timed out waits before the scheduled run tries it again (06-12-26).
    private static readonly GwsBusinessSuite.Application.Abstractions.AiRetryBackoff SharedBackoff = new();
    private readonly GwsBusinessSuite.Application.Abstractions.AiRetryBackoff _backoff = aiBackoff ?? SharedBackoff;
    private static string BackoffKey(Guid articleId) => "affiliate-ai:" + articleId;

    private const int MaxSuggestionsPerArticle = 3;
    private const int MaxCandidateOffers = 40;
    private const int MaxArticleBodyChars = 3000;
    // IOllamaService's HttpClient carries a 2-hour outer timeout by design - this call is
    // reachable both from CjAdsSyncBackgroundService's scheduled sweep and directly from
    // AffiliateSuggestions.razor / ArticleEditorDetail.razor button clicks, so without its
    // own bound a wedged Ollama could hold the single global OllamaWorkloadScheduler lease
    // for up to 2 hours from a live page click - freezing every AI feature app-wide.
    private static readonly TimeSpan GenerateSuggestionsTimeout = TimeSpan.FromSeconds(30);

    public async Task<GenerateSuggestionsResult> GenerateForArticleAsync(Guid articleId, CancellationToken cancellationToken = default)
    {
        var article = await db.Articles
            .Where(x => x.Id == articleId && x.TrashedAt == null)
            .FirstOrDefaultAsync(cancellationToken);

        if (article is null)
        {
            return new GenerateSuggestionsResult { IsSuccess = false, Message = "Article not found." };
        }

        var candidates = await LoadCandidateOffersAsync(cancellationToken);
        if (candidates.Count == 0)
        {
            return new GenerateSuggestionsResult
            {
                IsSuccess = false,
                Message = "No affiliate offers are available to suggest from yet. Sync links in CJ Ads Manager first."
            };
        }

        var picks = await PickOffersForArticleAsync(article, candidates, cancellationToken);

        var existingPending = await db.ArticleAffiliateSuggestions
            .Where(x => x.ArticleId == articleId && x.Status == ArticleAffiliateSuggestionStatuses.Pending)
            .ToListAsync(cancellationToken);
        if (existingPending.Count > 0)
        {
            db.ArticleAffiliateSuggestions.RemoveRange(existingPending);
        }

        var created = 0;
        var rank = 1;
        foreach (var pick in picks.Take(MaxSuggestionsPerArticle))
        {
            db.ArticleAffiliateSuggestions.Add(new ArticleAffiliateSuggestion
            {
                ArticleId = articleId,
                AffiliateOfferId = pick.Offer.Id,
                AdvertiserId = pick.Offer.AdvertiserId,
                AdvertiserName = pick.Offer.AdvertiserName,
                LinkName = pick.Offer.LinkName,
                Category = pick.Offer.Category ?? string.Empty,
                TrackingUrl = pick.Offer.TrackingUrl ?? string.Empty,
                ImageUrl = pick.Offer.ImageUrl,
                Reasoning = pick.Reasoning,
                Rank = rank,
                Status = ArticleAffiliateSuggestionStatuses.Pending,
                CreatedBy = "ai-affiliate-match"
            });
            created += 1;
            rank += 1;
        }

        await db.SaveChangesAsync(cancellationToken);

        return new GenerateSuggestionsResult
        {
            IsSuccess = true,
            Message = created > 0
                ? $"Suggested {created} affiliate offer(s) for \"{article.Title}\"."
                : $"No sufficiently relevant offers were found for \"{article.Title}\".",
            ArticlesProcessed = 1,
            SuggestionsCreated = created
        };
    }

    public async Task<GenerateSuggestionsResult> GenerateForAllArticlesAsync(CancellationToken cancellationToken = default)
    {
        var articleIds = await LoadOrderedArticleIdsAsync(excludeAlreadyMatched: false, cancellationToken);
        return await GenerateForArticlesAsync(articleIds, cancellationToken);
    }

    // Only targets articles with no suggestions and no applied placements yet, so a
    // scheduled run (see CjAdsSyncBackgroundService) doesn't keep re-churning Ollama
    // calls and replacing suggestions the admin already dismissed or applied - it just
    // catches newly published articles that have never been matched at all.
    public async Task<GenerateSuggestionsResult> GenerateForUnmatchedArticlesAsync(CancellationToken cancellationToken = default)
    {
        var articleIds = (await LoadOrderedArticleIdsAsync(excludeAlreadyMatched: true, cancellationToken))
            .Where(id => _backoff.IsDue(BackoffKey(id))).ToList();
        return await GenerateForArticlesAsync(articleIds, cancellationToken, stopWhenAiBusy: true);
    }

    private async Task<List<Guid>> LoadOrderedArticleIdsAsync(bool excludeAlreadyMatched, CancellationToken cancellationToken)
    {
        // SQLite can't translate ORDER BY on a DateTimeOffset column, so order
        // client-side after materializing (same pattern used elsewhere in this app).
        var articles = await db.Articles
            .Where(x => x.TrashedAt == null)
            .Select(x => new { x.Id, x.PublishedAt, x.CreatedAt })
            .ToListAsync(cancellationToken);

        var excluded = new HashSet<Guid>();
        if (excludeAlreadyMatched)
        {
            var suggested = await db.ArticleAffiliateSuggestions.Select(x => x.ArticleId).Distinct().ToListAsync(cancellationToken);
            var placed = await db.ArticleAffiliatePlacements.Select(x => x.ArticleId).Distinct().ToListAsync(cancellationToken);
            excluded = new HashSet<Guid>(suggested.Concat(placed));
        }

        return articles
            .Where(x => !excluded.Contains(x.Id))
            .OrderByDescending(x => x.PublishedAt ?? x.CreatedAt)
            .Select(x => x.Id)
            .ToList();
    }

    // stopWhenAiBusy: the scheduled run stops at the first AI timeout; the rest wait for the next run.
    private async Task<GenerateSuggestionsResult> GenerateForArticlesAsync(List<Guid> articleIds, CancellationToken cancellationToken, bool stopWhenAiBusy = false)
    {
        var processed = 0;
        var failed = 0;
        var totalCreated = 0;
        var failures = new List<string>();

        foreach (var articleId in articleIds)
        {
            cancellationToken.ThrowIfCancellationRequested();

            try
            {
                GenerateSuggestionsResult result;
                try { result = await GenerateForArticleAsync(articleId, cancellationToken); }
                catch (GwsBusinessSuite.Application.Abstractions.AiBusyException) when (stopWhenAiBusy) { break; }
                if (stopWhenAiBusy && !_backoff.IsDue(BackoffKey(articleId))) break;
                if (result.IsSuccess)
                {
                    processed += 1;
                    totalCreated += result.SuggestionsCreated;
                }
                else
                {
                    failed += 1;
                    failures.Add(result.Message);
                }
            }
            catch (Exception ex)
            {
                failed += 1;
                failures.Add($"Article {articleId}: {ex.Message}");
                logger.LogWarning(ex, "Affiliate suggestion generation failed for article {ArticleId}.", articleId);
            }
        }

        return new GenerateSuggestionsResult
        {
            IsSuccess = failed == 0,
            Message = $"Generated suggestions for {processed} of {articleIds.Count} articles ({totalCreated} total suggestions).",
            ArticlesProcessed = processed,
            ArticlesFailed = failed,
            SuggestionsCreated = totalCreated,
            FailureMessages = failures
        };
    }

    public async Task<IReadOnlyList<ArticleSuggestionGroupView>> ListPendingSuggestionsAsync(CancellationToken cancellationToken = default)
    {
        var suggestions = await db.ArticleAffiliateSuggestions
            .AsNoTracking()
            .Where(x => x.Status == ArticleAffiliateSuggestionStatuses.Pending)
            .ToListAsync(cancellationToken);

        if (suggestions.Count == 0)
        {
            return Array.Empty<ArticleSuggestionGroupView>();
        }

        var articleIds = suggestions.Select(x => x.ArticleId).Distinct().ToList();
        var articles = await db.Articles
            .AsNoTracking()
            .Where(x => articleIds.Contains(x.Id))
            .ToDictionaryAsync(x => x.Id, cancellationToken);

        return suggestions
            .GroupBy(x => x.ArticleId)
            .Where(group => articles.ContainsKey(group.Key))
            .Select(group =>
            {
                var article = articles[group.Key];
                return new ArticleSuggestionGroupView
                {
                    ArticleId = group.Key,
                    ArticleTitle = article.Title,
                    ArticleSlug = article.Slug,
                    ArticleStatus = article.Status,
                    Suggestions = group
                        .OrderBy(x => x.Rank)
                        .Select(x => new AffiliateSuggestionView
                        {
                            Id = x.Id,
                            AdvertiserId = x.AdvertiserId,
                            AdvertiserName = x.AdvertiserName,
                            LinkName = x.LinkName,
                            Category = x.Category,
                            TrackingUrl = x.TrackingUrl,
                            ImageUrl = x.ImageUrl,
                            Reasoning = x.Reasoning,
                            Rank = x.Rank,
                            Status = x.Status
                        })
                        .ToList()
                };
            })
            .OrderByDescending(group => articles[group.ArticleId].PublishedAt ?? articles[group.ArticleId].CreatedAt)
            .ToList();
    }

    public async Task ApplySuggestionAsync(Guid suggestionId, CancellationToken cancellationToken = default)
    {
        var suggestion = await db.ArticleAffiliateSuggestions.FindAsync([suggestionId], cancellationToken);
        if (suggestion is null || suggestion.Status != ArticleAffiliateSuggestionStatuses.Pending)
        {
            return;
        }

        await ApplySuggestionInternalAsync(suggestion, cancellationToken);
        await db.SaveChangesAsync(cancellationToken);
    }

    public async Task ApplyAllForArticleAsync(Guid articleId, CancellationToken cancellationToken = default)
    {
        var pending = await db.ArticleAffiliateSuggestions
            .Where(x => x.ArticleId == articleId && x.Status == ArticleAffiliateSuggestionStatuses.Pending)
            .OrderBy(x => x.Rank)
            .ToListAsync(cancellationToken);

        foreach (var suggestion in pending)
        {
            await ApplySuggestionInternalAsync(suggestion, cancellationToken);
        }

        if (pending.Count > 0)
        {
            await db.SaveChangesAsync(cancellationToken);
        }
    }

    public async Task DismissSuggestionAsync(Guid suggestionId, CancellationToken cancellationToken = default)
    {
        var suggestion = await db.ArticleAffiliateSuggestions.FindAsync([suggestionId], cancellationToken);
        if (suggestion is null)
        {
            return;
        }

        suggestion.Status = ArticleAffiliateSuggestionStatuses.Dismissed;
        suggestion.UpdatedAt = DateTimeOffset.UtcNow;
        suggestion.UpdatedBy = "admin";
        await db.SaveChangesAsync(cancellationToken);
    }

    // Applies one suggestion: creates the ArticleAffiliatePlacement row AND actually inserts
    // its slot token into the article's markdown (spread across the body by placement count
    // rather than clustered at the end - see InsertSlotToken). Caller is responsible for
    // SaveChangesAsync; kept separate so ApplyAllForArticleAsync can batch 3 inserts into one
    // save instead of three round-trips.
    private async Task ApplySuggestionInternalAsync(ArticleAffiliateSuggestion suggestion, CancellationToken cancellationToken)
    {
        var article = await db.Articles.FindAsync([suggestion.ArticleId], cancellationToken);
        if (article is null)
        {
            suggestion.Status = ArticleAffiliateSuggestionStatuses.Dismissed;
            return;
        }

        var existingPlacementCount = await db.ArticleAffiliatePlacements
            .CountAsync(x => x.ArticleId == article.Id, cancellationToken);

        var slotToken = ArticleMarkdownRenderer.GenerateSlotToken();
        article.BodyMarkdown = InsertSlotToken(article.BodyMarkdown, slotToken, existingPlacementCount);
        article.UpdatedAt = DateTimeOffset.UtcNow;
        article.UpdatedBy = "ai-affiliate-match";

        db.ArticleAffiliatePlacements.Add(new ArticleAffiliatePlacement
        {
            ArticleId = article.Id,
            SlotToken = slotToken,
            AdvertiserId = suggestion.AdvertiserId,
            AdvertiserName = suggestion.AdvertiserName,
            LinkName = suggestion.LinkName,
            Category = suggestion.Category,
            TrackingUrl = suggestion.TrackingUrl,
            ImageUrl = suggestion.ImageUrl,
            CallToActionText = "Explore Offer",
            SortOrder = existingPlacementCount,
            CreatedBy = "ai-affiliate-match"
        });

        suggestion.Status = ArticleAffiliateSuggestionStatuses.Applied;
        suggestion.UpdatedAt = DateTimeOffset.UtcNow;
        suggestion.UpdatedBy = "ai-affiliate-match";
    }

    // Placements 0/1/2 land at roughly the 1/4, 1/2, and 3/4 marks of the article (by
    // paragraph, not character count) instead of all clustering at the end - a reader hitting
    // "Explore Offer" cards back-to-back reads as spammy. Falls back to a plain append for
    // very short articles that don't have enough paragraph breaks to spread across.
    private static string InsertSlotToken(string bodyMarkdown, string slotToken, int existingPlacementCount)
    {
        var paragraphs = bodyMarkdown.Split("\n\n", StringSplitOptions.None);
        if (paragraphs.Length < 4)
        {
            return string.IsNullOrWhiteSpace(bodyMarkdown)
                ? slotToken
                : $"{bodyMarkdown.TrimEnd()}\n\n{slotToken}";
        }

        var fraction = existingPlacementCount switch
        {
            0 => 0.25,
            1 => 0.5,
            _ => 0.75
        };

        var insertAt = Math.Clamp((int)Math.Round(paragraphs.Length * fraction), 1, paragraphs.Length - 1);
        var result = new List<string>(paragraphs);
        result.Insert(insertAt, slotToken);
        return string.Join("\n\n", result);
    }

    private async Task<List<AffiliateOffer>> LoadCandidateOffersAsync(CancellationToken cancellationToken)
    {
        // SQLite can't translate range comparisons (>=) on DateTimeOffset columns (nor
        // ORDER BY on one) - the PromotionEndsAt cutoff and UpdatedAt/CreatedAt ordering
        // both happen in memory below, after the null-check filters (which are fine
        // server-side) narrow things down.
        var candidates = await db.AffiliateOffers
            .AsNoTracking()
            .Where(x => x.LinkName != x.AdvertiserId) // catalog offers only, not the roster placeholder row
            .Where(x => x.TrackingUrl != null && x.TrackingUrl != string.Empty)
            .ToListAsync(cancellationToken);

        var now = DateTimeOffset.UtcNow;
        return candidates
            .Where(x => x.PromotionEndsAt == null || x.PromotionEndsAt >= now)
            .OrderByDescending(x => x.UpdatedAt ?? x.CreatedAt)
            .Take(MaxCandidateOffers)
            .ToList();
    }

    private async Task<List<(AffiliateOffer Offer, string Reasoning)>> PickOffersForArticleAsync(
        Article article,
        List<AffiliateOffer> candidates,
        CancellationToken cancellationToken)
    {
        var model = string.IsNullOrWhiteSpace(options.Value.Model) ? ContentStudioOptions.DefaultModel : options.Value.Model;

        // Cheap first (06-12-26): offers that share no meaningful word with the article can't be "genuinely,
        // topically relevant", so they aren't sent, and an article no offer matches skips the AI entirely.
        candidates = RelevantOffers(article, candidates);
        if (candidates.Count == 0) return [];

        var candidateLines = candidates
            .Select((offer, index) => $"[{index + 1}] {offer.AdvertiserName} - {offer.LinkName} (category: {(string.IsNullOrWhiteSpace(offer.Category) ? "General" : offer.Category)})");

        var bodyExcerpt = article.BodyMarkdown.Length > MaxArticleBodyChars
            ? article.BodyMarkdown[..MaxArticleBodyChars] + "..."
            : article.BodyMarkdown;

        var prompt = $$"""
            You are choosing affiliate ad placements for a blog article. Below is the article,
            followed by a numbered list of available affiliate offers. Choose up to 3 offers
            that are genuinely, topically relevant to THIS SPECIFIC article - not just generically
            popular. If fewer than 3 are truly relevant, choose fewer, or none at all if nothing
            fits. Never invent an offer number that isn't in the list.

            ARTICLE TITLE: {{article.Title}}
            ARTICLE KEYWORDS: {{article.PrimaryKeyword}} {{article.SecondaryKeywords}}
            ARTICLE CONTENT:
            {{bodyExcerpt}}

            AVAILABLE OFFERS:
            {{string.Join('\n', candidateLines)}}

            Respond using exactly this plain-text format, one block per selected offer (zero
            blocks if none are relevant), each block separated by a line containing only ---,
            with no other commentary:

            OFFER_INDEX: <number from the list above>
            REASON: <one sentence on why this offer fits this specific article>
            """;

        using var timeoutCts = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        timeoutCts.CancelAfter(GenerateSuggestionsTimeout);
        try
        {
            var raw = (await ollama.GenerateAsync(model, string.Empty, prompt, timeoutCts.Token)).Trim();
            _backoff.Succeeded(BackoffKey(article.Id));
            return ParsePicks(raw, candidates);
        }
        catch (OperationCanceledException) when (!cancellationToken.IsCancellationRequested)
        {
            // Only our own bound fired, not the caller's token - degrade gracefully (no
            // picks for this article) rather than surface this as a hard failure, mirroring
            // NewsIntelligenceService.BatchSummarizeAsync's Ollama-unavailable handling.
            var wait = _backoff.Failed(BackoffKey(article.Id));
            logger.LogInformation("Affiliate offer selection skipped (Ollama unavailable or timed out) for article {ArticleId}; tried again in {Wait}", article.Id, wait);
            return [];
        }
    }

    private const int MaxRelevantOffers = 15;

    // Offers sharing at least one meaningful word (4+ letters, not a stopword) with the article's title,
    // keywords or text, most overlap first.
    public static List<AffiliateOffer> RelevantOffers(Article article, IReadOnlyList<AffiliateOffer> candidates)
    {
        var body = article.BodyMarkdown.Length > MaxArticleBodyChars ? article.BodyMarkdown[..MaxArticleBodyChars] : article.BodyMarkdown;
        var articleWords = Words($"{article.Title} {article.PrimaryKeyword} {article.SecondaryKeywords} {body}");
        return candidates
            .Select(offer => (Offer: offer, Overlap: Words($"{offer.AdvertiserName} {offer.LinkName} {offer.Category}").Count(articleWords.Contains)))
            .Where(scored => scored.Overlap > 0)
            .OrderByDescending(scored => scored.Overlap)
            .Take(MaxRelevantOffers)
            .Select(scored => scored.Offer)
            .ToList();
    }

    private static readonly HashSet<string> StopWords = new(StringComparer.OrdinalIgnoreCase)
    {
        "with", "your", "from", "that", "this", "have", "more", "best", "free", "save", "shop", "today", "online", "deal", "deals",
        "offer", "offers", "code", "codes", "coupon", "sale", "plus", "only", "just", "what", "when", "will", "about", "their", "they",
        "into", "than", "then", "them", "these", "those", "were", "been", "here", "there", "also", "most", "some", "such", "very",
        "general", "click", "visit", "home", "link", "text", "banner", "default"
    };

    private static HashSet<string> Words(string text) =>
        System.Text.RegularExpressions.Regex.Matches(text ?? string.Empty, @"[A-Za-z]{4,}")
            .Select(m => m.Value.ToLowerInvariant())
            .Where(w => !StopWords.Contains(w))
            .ToHashSet(StringComparer.Ordinal);

    private static List<(AffiliateOffer Offer, string Reasoning)> ParsePicks(string raw, List<AffiliateOffer> candidates)
    {
        var results = new List<(AffiliateOffer, string)>();
        var seen = new HashSet<int>();

        foreach (var block in raw.Split("---", StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries))
        {
            var indexText = ExtractField(block, "OFFER_INDEX");
            var reason = ExtractField(block, "REASON");

            if (!int.TryParse(indexText, out var index))
            {
                continue;
            }

            var zeroBasedIndex = index - 1;
            if (zeroBasedIndex < 0 || zeroBasedIndex >= candidates.Count || !seen.Add(zeroBasedIndex))
            {
                continue;
            }

            results.Add((candidates[zeroBasedIndex], string.IsNullOrWhiteSpace(reason) ? "Relevant to this article's topic." : reason));

            if (results.Count >= MaxSuggestionsPerArticle)
            {
                break;
            }
        }

        return results;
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
}
