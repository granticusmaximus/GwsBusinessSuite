using GwsBusinessSuite.Application.Abstractions;
using GwsBusinessSuite.Application.AffiliateSuggestions;
using GwsBusinessSuite.Application.Articles;
using GwsBusinessSuite.Application.Campaigns;
using GwsBusinessSuite.Application.ContentStudio;
using GwsBusinessSuite.Application.Growth;
using GwsBusinessSuite.Application.Localization;
using GwsBusinessSuite.Application.SeoAudit;
using GwsBusinessSuite.Domain.Entities;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;

namespace GwsBusinessSuite.Infrastructure.Services;

// Unified Editorial Workbench backend (18-12-26): revisions for manual & AI articles, inline
// SentinelGPT assist for every post, one-click Publish & Distribute, real background scheduled
// article publishing, bulk article actions, and the site-wide SEO heatmap.
public sealed class ArticleWorkbenchService(
    IAppDbContextFactory dbFactory,
    TimeProvider timeProvider,
    IPublicContentCacheInvalidator cacheInvalidator,
    ILogger<ArticleWorkbenchService> logger,
    IOllamaService? ollama = null,
    IOptions<ContentStudioOptions>? studioOptions = null,
    ISocialPublishingService? socialPublishing = null,
    IContentLocalizationService? localizationService = null,
    IAffiliateSuggestionService? affiliateSuggestions = null,
    IArticleAlertService? articleAlertService = null,
    ISeoAuditService? seoAuditService = null) : IArticleWorkbenchService
{
    private const int MaxRevisionsPerArticle = 40;

    private string ActiveModel => string.IsNullOrWhiteSpace(studioOptions?.Value.Model)
        ? ContentStudioOptions.DefaultModel
        : studioOptions.Value.Model.Trim();

    public async Task<ArticleRevisionSummary> SaveRevisionAsync(
        Guid articleId,
        string savedBy,
        string summary,
        CancellationToken ct = default)
    {
        await using var db = await dbFactory.CreateDbContextAsync(ct);
        var article = await db.Articles.AsNoTracking()
            .FirstOrDefaultAsync(a => a.Id == articleId, ct)
            ?? throw new InvalidOperationException($"Article {articleId} was not found.");

        var latestNum = await db.ArticleRevisions.AsNoTracking()
            .Where(r => r.ArticleId == articleId)
            .OrderByDescending(r => r.RevisionNumber)
            .Select(r => (int?)r.RevisionNumber)
            .FirstOrDefaultAsync(ct) ?? 0;

        var now = timeProvider.GetUtcNow();
        var rev = new ArticleRevision
        {
            ArticleId = articleId,
            RevisionNumber = latestNum + 1,
            Title = article.Title,
            Slug = article.Slug,
            MetaDescription = article.MetaDescription,
            BodyMarkdown = article.BodyMarkdown,
            SavedBy = string.IsNullOrWhiteSpace(savedBy) ? "editor" : savedBy.Trim(),
            Summary = string.IsNullOrWhiteSpace(summary) ? "Saved snapshot" : summary.Trim(),
            CreatedAt = now,
            CreatedBy = string.IsNullOrWhiteSpace(savedBy) ? "editor" : savedBy.Trim()
        };
        db.ArticleRevisions.Add(rev);
        await db.SaveChangesAsync(ct);

        // Trim oldest revisions beyond cap.
        var overflow = await db.ArticleRevisions
            .Where(r => r.ArticleId == articleId)
            .OrderByDescending(r => r.RevisionNumber)
            .Skip(MaxRevisionsPerArticle)
            .ToListAsync(ct);
        if (overflow.Count > 0)
        {
            db.ArticleRevisions.RemoveRange(overflow);
            await db.SaveChangesAsync(ct);
        }

        return new ArticleRevisionSummary(
            rev.Id,
            rev.RevisionNumber,
            rev.Title,
            rev.SavedBy,
            rev.Summary,
            rev.CreatedAt,
            CountWords(rev.BodyMarkdown));
    }

    public async Task<IReadOnlyList<ArticleRevisionSummary>> ListRevisionsAsync(Guid articleId, CancellationToken ct = default)
    {
        await using var db = await dbFactory.CreateDbContextAsync(ct);
        var rows = await db.ArticleRevisions.AsNoTracking()
            .Where(r => r.ArticleId == articleId)
            .OrderByDescending(r => r.RevisionNumber)
            .Take(MaxRevisionsPerArticle)
            .Select(r => new { r.Id, r.RevisionNumber, r.Title, r.SavedBy, r.Summary, r.CreatedAt, r.BodyMarkdown })
            .ToListAsync(ct);

        return rows
            .Select(r => new ArticleRevisionSummary(r.Id, r.RevisionNumber, r.Title, r.SavedBy, r.Summary, r.CreatedAt, CountWords(r.BodyMarkdown)))
            .ToList();
    }

    public async Task<ArticleRevisionDetail?> GetRevisionAsync(Guid revisionId, CancellationToken ct = default)
    {
        await using var db = await dbFactory.CreateDbContextAsync(ct);
        var rev = await db.ArticleRevisions.AsNoTracking()
            .FirstOrDefaultAsync(r => r.Id == revisionId, ct);
        return rev is null
            ? null
            : new ArticleRevisionDetail(rev.Id, rev.RevisionNumber, rev.Title, rev.Slug, rev.MetaDescription, rev.BodyMarkdown, rev.SavedBy, rev.Summary, rev.CreatedAt);
    }

    public async Task<Article?> RestoreRevisionAsync(Guid revisionId, string actor, CancellationToken ct = default)
    {
        await using var db = await dbFactory.CreateDbContextAsync(ct);
        var rev = await db.ArticleRevisions.AsNoTracking()
            .FirstOrDefaultAsync(r => r.Id == revisionId, ct);
        if (rev is null) return null;

        var article = await db.Articles.FirstOrDefaultAsync(a => a.Id == rev.ArticleId, ct);
        if (article is null) return null;

        // Snapshot current state before restoring so restore is always reversible.
        var latestNum = await db.ArticleRevisions.AsNoTracking()
            .Where(r => r.ArticleId == article.Id)
            .OrderByDescending(r => r.RevisionNumber)
            .Select(r => (int?)r.RevisionNumber)
            .FirstOrDefaultAsync(ct) ?? 0;

        var now = timeProvider.GetUtcNow();
        db.ArticleRevisions.Add(new ArticleRevision
        {
            ArticleId = article.Id,
            RevisionNumber = latestNum + 1,
            Title = article.Title,
            Slug = article.Slug,
            MetaDescription = article.MetaDescription,
            BodyMarkdown = article.BodyMarkdown,
            SavedBy = actor,
            Summary = $"Before restoring revision #{rev.RevisionNumber}",
            CreatedAt = now,
            CreatedBy = actor
        });

        article.Title = rev.Title;
        article.MetaDescription = rev.MetaDescription;
        article.BodyMarkdown = rev.BodyMarkdown;
        article.EstimatedReadingTime = LiveSeoEvaluator.EstimateReadingTime(CountWords(rev.BodyMarkdown));
        article.UpdatedAt = now;
        article.UpdatedBy = actor;

        await db.SaveChangesAsync(ct);
        await cacheInvalidator.InvalidateAsync(ct);
        return article;
    }

    public async Task<string> InlineAssistAsync(
        string mode,
        string title,
        string bodyMarkdown,
        string? primaryKeyword,
        string? instruction,
        CancellationToken ct = default)
    {
        var ai = ollama ?? throw new InvalidOperationException("SentinelGPT (Ollama) is not configured in this environment.");

        var (systemPrompt, userPrompt) = mode switch
        {
            ArticleInlineAssistModes.MetaDescription => (
                "You are an SEO editor. Write a single compelling meta description between 130 and 158 characters. Include the primary keyword naturally if supplied. Output ONLY the plain meta description text with no quotes or markdown.",
                $"Title: {title}\nPrimary keyword: {primaryKeyword ?? "(none)"}\nExcerpt:\n{Truncate(bodyMarkdown, 2500)}"),
            ArticleInlineAssistModes.SeoOutline => (
                "You are a senior software engineering technical editor. Produce a crisp Markdown H2/H3 section outline with brief bullet notes under each heading tailored for mid-to-senior developers. Output ONLY Markdown.",
                $"Title: {title}\nPrimary keyword: {primaryKeyword ?? "(none)"}\nNotes: {instruction ?? "Create a clear, deep engineering guide outline."}\nCurrent draft:\n{Truncate(bodyMarkdown, 3000)}"),
            ArticleInlineAssistModes.Tighten => (
                "You are a technical editor. Tighten the following Markdown article: cut fluff, sharpen technical precision, preserve every code block, link, and {{CJ_AD_*}} token intact. Output ONLY the revised Markdown.",
                $"Title: {title}\nNotes: {instruction ?? "Tighten prose and improve scanability."}\n\n{bodyMarkdown}"),
            ArticleInlineAssistModes.Expand => (
                "You are a principal software engineer writing a reference-grade blog post. Expand the draft with concrete architecture trade-offs, edge cases, and practical takeaways while preserving existing links and {{CJ_AD_*}} tokens. Output ONLY the expanded Markdown.",
                $"Title: {title}\nPrimary keyword: {primaryKeyword ?? "(none)"}\nNotes: {instruction ?? "Add practical depth and edge-case guidance."}\n\n{bodyMarkdown}"),
            ArticleInlineAssistModes.CodeExample => (
                "You are a senior .NET/software engineer. Add a clean, idiomatic, production-ready fenced code block illustrating the requested concept, plus a brief explanation. Output ONLY Markdown.",
                $"Article title: {title}\nRequest: {instruction ?? "Add a practical code example that demonstrates this article's main point."}\nContext:\n{Truncate(bodyMarkdown, 2500)}"),
            ArticleInlineAssistModes.FixHeadings => (
                "You are an accessibility and SEO technical editor. Fix heading hierarchy in this Markdown so it uses clean H2/H3 structure without skipping levels, preserving all text, code blocks, links, and {{CJ_AD_*}} tokens. Output ONLY the updated Markdown.",
                bodyMarkdown),
            _ => (
                "You are a senior technical editor revising a software engineering blog post. Apply the user's exact revision notes cleanly while preserving Markdown structure, code blocks, and any {{CJ_AD_*}} slot tokens. Output ONLY the revised Markdown.",
                $"Title: {title}\nPrimary keyword: {primaryKeyword ?? "(none)"}\nRevision notes: {instruction ?? "Improve clarity and technical precision."}\n\n{bodyMarkdown}")
        };

        var response = await ai.GenerateAsync(ActiveModel, systemPrompt, userPrompt, numCtx: 8192, ct);
        return response.Trim();
    }

    public async Task<ArticlePublishDistributionResult> PublishAndDistributeAsync(
        ArticlePublishDistributionRequest request,
        CancellationToken ct = default)
    {
        await using var db = await dbFactory.CreateDbContextAsync(ct);
        var article = await db.Articles.FirstOrDefaultAsync(a => a.Id == request.ArticleId && a.TrashedAt == null, ct)
            ?? throw new InvalidOperationException($"Article {request.ArticleId} was not found.");

        var now = timeProvider.GetUtcNow();
        var publishAt = request.ScheduledAtUtc ?? now;
        var isScheduled = publishAt > now;

        article.Status = ArticleStatuses.Published;
        article.PublishedAt = publishAt;
        article.ScheduledPublishTriggerPending = isScheduled;
        if (string.IsNullOrWhiteSpace(article.EstimatedReadingTime))
        {
            article.EstimatedReadingTime = LiveSeoEvaluator.EstimateReadingTime(CountWords(article.BodyMarkdown));
        }
        article.UpdatedAt = now;
        article.UpdatedBy = request.Actor;

        await db.SaveChangesAsync(ct);
        await cacheInvalidator.InvalidateAsync(ct);

        await SaveRevisionAsync(article.Id, request.Actor, isScheduled ? $"Scheduled for {publishAt.ToLocalTime():dd-MM-yy HH:mm}" : "Published live", ct);

        var notes = new List<string>
        {
            isScheduled
                ? $"Scheduled to go live automatically at {publishAt.ToLocalTime():dd-MM-yy HH:mm}."
                : "Published live to /blog/" + article.Slug + "."
        };

        var socialDraftsCreated = 0;
        if (request.GenerateSocialDrafts && socialPublishing is not null)
        {
            try
            {
                var accounts = await socialPublishing.GetAccountsAsync(ct);
                var activeAccounts = accounts.Where(a => a.IsEnabled).ToList();
                if (activeAccounts.Count > 0)
                {
                    var postUrl = $"/blog/{article.Slug}";
                    var targets = new List<SocialTargetDraft>();
                    IReadOnlyDictionary<Guid, string>? variants = null;
                    try
                    {
                        variants = await socialPublishing.GenerateVariantsAsync(
                            article.Title, postUrl, activeAccounts.Select(a => a.Id).ToList(), ct);
                    }
                    catch (Exception ex) when (ex is not OperationCanceledException)
                    {
                        logger.LogInformation(ex, "Social variant AI generation fell back to structured teaser for article {ArticleId}.", article.Id);
                    }

                    foreach (var account in activeAccounts)
                    {
                        var copy = variants is not null && variants.TryGetValue(account.Id, out var generated) && !string.IsNullOrWhiteSpace(generated)
                            ? generated
                            : $"{article.Title}\n\n{(string.IsNullOrWhiteSpace(article.MetaDescription) ? "New technical guide now live." : article.MetaDescription)}\n\n{postUrl}";
                        targets.Add(new SocialTargetDraft(account.Id, copy));
                    }

                    await socialPublishing.SaveDraftAsync(
                        article.Title,
                        postUrl,
                        targets,
                        isScheduled ? publishAt : null,
                        ct);
                    socialDraftsCreated = targets.Count;
                    notes.Add($"Created social draft covering {targets.Count} connected channel(s).");
                }
                else
                {
                    notes.Add("No enabled social channels configured yet — skipped social draft.");
                }
            }
            catch (Exception ex) when (ex is not OperationCanceledException)
            {
                logger.LogWarning(ex, "Social draft generation failed during publish for article {ArticleId}.", article.Id);
                notes.Add($"Social draft skipped: {ex.Message}");
            }
        }

        var translationsCreated = 0;
        if (request.TranslationLanguages.Count > 0 && localizationService is not null)
        {
            foreach (var lang in request.TranslationLanguages.Where(l => !string.IsNullOrWhiteSpace(l)).Distinct(StringComparer.OrdinalIgnoreCase))
            {
                try
                {
                    await localizationService.GenerateTranslationAsync(
                        ContentLocalizationContentTypes.Article,
                        article.Id,
                        lang.Trim(),
                        ActiveModel,
                        request.Actor,
                        ct);
                    translationsCreated++;
                }
                catch (Exception ex) when (ex is not OperationCanceledException)
                {
                    logger.LogWarning(ex, "Translation generation ({Lang}) failed during publish for article {ArticleId}.", lang, article.Id);
                    notes.Add($"Translation ({lang}) skipped: {ex.Message}");
                }
            }

            if (translationsCreated > 0)
            {
                notes.Add($"Generated {translationsCreated} draft translation(s) ready for review.");
            }
        }

        var affiliatesFound = 0;
        if (request.RefreshAffiliateSuggestions && affiliateSuggestions is not null)
        {
            try
            {
                var result = await affiliateSuggestions.GenerateForArticleAsync(article.Id, ct);
                affiliatesFound = result.SuggestionsCreated;
                if (affiliatesFound > 0)
                {
                    notes.Add($"Matched {affiliatesFound} affiliate offer suggestion(s).");
                }
            }
            catch (Exception ex) when (ex is not OperationCanceledException)
            {
                logger.LogInformation(ex, "Affiliate suggestion refresh skipped for article {ArticleId}.", article.Id);
            }
        }

        var alertSweepTriggered = false;
        if (request.QueueArticleAlert && !isScheduled && articleAlertService is not null)
        {
            try
            {
                await articleAlertService.ProcessAsync(ct);
                alertSweepTriggered = true;
                notes.Add("Queued article-alert email sweep for active subscriber campaigns.");
            }
            catch (Exception ex) when (ex is not OperationCanceledException)
            {
                logger.LogWarning(ex, "Article alert sweep failed during publish for article {ArticleId}.", article.Id);
                notes.Add("Article alert sweep deferred to background runner.");
            }
        }

        return new ArticlePublishDistributionResult(
            Published: true,
            IsScheduled: isScheduled,
            SocialDraftsCreated: socialDraftsCreated,
            TranslationsCreated: translationsCreated,
            AffiliateSuggestionsFound: affiliatesFound,
            AlertSweepTriggered: alertSweepTriggered,
            Notes: notes);
    }

    public async Task<int> RunScheduledArticlePublishSweepAsync(CancellationToken ct = default)
    {
        await using var db = await dbFactory.CreateDbContextAsync(ct);
        var now = timeProvider.GetUtcNow();
        var nowUnix = now.ToUnixTimeSeconds();

        var due = await db.Articles
            .Where(a => a.TrashedAt == null
                && a.Status == ArticleStatuses.Published
                && a.ScheduledPublishTriggerPending
                && a.PublishedAtUnixSeconds != null
                && a.PublishedAtUnixSeconds <= nowUnix)
            .OrderBy(a => a.PublishedAtUnixSeconds)
            .ThenBy(a => a.Id)
            .Take(25)
            .ToListAsync(ct);

        if (due.Count == 0) return 0;

        foreach (var article in due)
        {
            article.ScheduledPublishTriggerPending = false;
            article.UpdatedAt = now;
            article.UpdatedBy = "scheduled-publish";
        }
        await db.SaveChangesAsync(ct);
        await cacheInvalidator.InvalidateAsync(ct);

        if (affiliateSuggestions is not null)
        {
            foreach (var article in due)
            {
                try { await affiliateSuggestions.GenerateForArticleAsync(article.Id, ct); }
                catch (Exception ex) when (ex is not OperationCanceledException)
                {
                    logger.LogInformation(ex, "Post-schedule affiliate match skipped for article {ArticleId}.", article.Id);
                }
            }
        }

        if (articleAlertService is not null)
        {
            try { await articleAlertService.ProcessAsync(ct); }
            catch (Exception ex) when (ex is not OperationCanceledException)
            {
                logger.LogWarning(ex, "Article alert sweep failed after scheduled article publish.");
            }
        }

        return due.Count;
    }

    public async Task<IReadOnlyList<SiteSeoHeatmapRow>> GetSiteSeoHeatmapAsync(CancellationToken ct = default)
    {
        await using var db = await dbFactory.CreateDbContextAsync(ct);
        var articles = await db.Articles.AsNoTracking()
            .Where(a => a.TrashedAt == null)
            .OrderBy(a => a.Id)
            .Select(a => new
            {
                a.Id, a.Title, a.Slug, a.Status, a.MetaDescription, a.BodyMarkdown, a.PrimaryKeyword,
                HasHero = !string.IsNullOrWhiteSpace(a.HeroImageUrl) || !string.IsNullOrWhiteSpace(a.HeroImageDataUri),
                a.HeroImageAltText
            })
            .ToListAsync(ct);

        var pages = await db.CmsPages.AsNoTracking()
            .Where(p => p.TrashedAt == null && p.Region == null)
            .OrderBy(p => p.Id)
            .Select(p => new { p.Id, p.Title, p.Slug, p.Status, p.MetaTitle, p.MetaDescription, p.BlocksJson })
            .ToListAsync(ct);

        var latestRuns = (await db.SeoAuditRuns.AsNoTracking()
                .OrderBy(r => r.Id)
                .Select(r => new { r.ContentType, r.ContentId, r.Score, r.CreatedAt })
                .ToListAsync(ct))
            .GroupBy(r => (r.ContentType, r.ContentId))
            .ToDictionary(g => g.Key, g => g.OrderByDescending(x => x.CreatedAt).First());

        var rows = new List<SiteSeoHeatmapRow>(articles.Count + pages.Count);
        foreach (var a in articles)
        {
            var report = LiveSeoEvaluator.EvaluateArticle(a.Title, a.Slug, a.MetaDescription, a.BodyMarkdown, a.PrimaryKeyword, a.HasHero, a.HeroImageAltText);
            latestRuns.TryGetValue((SeoAuditContentTypes.Article, a.Id), out var run);
            rows.Add(new SiteSeoHeatmapRow(
                a.Id,
                SeoAuditContentTypes.Article,
                a.Title,
                "/blog/" + a.Slug,
                a.Status,
                report.Score,
                run?.Score,
                run?.CreatedAt,
                report.Findings.Count(f => f.Status == SeoAuditFindingStatuses.Fail),
                report.Findings.Count(f => f.Status == SeoAuditFindingStatuses.Warning),
                $"/admin/article-editor/{a.Id}"));
        }

        foreach (var p in pages)
        {
            var report = LiveSeoEvaluator.EvaluateCmsPage(p.Title, p.MetaTitle, p.MetaDescription, p.Slug, p.BlocksJson);
            latestRuns.TryGetValue((SeoAuditContentTypes.CmsPage, p.Id), out var run);
            rows.Add(new SiteSeoHeatmapRow(
                p.Id,
                SeoAuditContentTypes.CmsPage,
                p.Title,
                "/" + p.Slug,
                p.Status,
                report.Score,
                run?.Score,
                run?.CreatedAt,
                report.Findings.Count(f => f.Status == SeoAuditFindingStatuses.Fail),
                report.Findings.Count(f => f.Status == SeoAuditFindingStatuses.Warning),
                $"/admin/pages/{p.Id}/edit"));
        }

        return rows.OrderBy(r => r.LiveScore).ThenBy(r => r.Title, StringComparer.OrdinalIgnoreCase).ToList();
    }

    public async Task<int> BulkUpdateArticlesAsync(
        IReadOnlyList<Guid> articleIds,
        string action,
        Guid? categoryId,
        DateTimeOffset? scheduleAtUtc,
        string actor,
        CancellationToken ct = default)
    {
        if (articleIds.Count == 0) return 0;

        if (string.Equals(action, ArticleBulkActions.BatchSeoAudit, StringComparison.OrdinalIgnoreCase))
        {
            if (seoAuditService is null) return 0;
            var audited = 0;
            foreach (var id in articleIds.Distinct())
            {
                try
                {
                    await seoAuditService.AuditArticleAsync(id, null, null, ct);
                    audited++;
                }
                catch (Exception ex) when (ex is not OperationCanceledException)
                {
                    logger.LogWarning(ex, "Batch SEO audit failed for article {ArticleId}.", id);
                }
            }
            return audited;
        }

        await using var db = await dbFactory.CreateDbContextAsync(ct);
        var now = timeProvider.GetUtcNow();
        var targets = await db.Articles
            .Where(a => articleIds.Contains(a.Id) && a.TrashedAt == null)
            .OrderBy(a => a.Id)
            .ToListAsync(ct);

        if (targets.Count == 0) return 0;

        foreach (var article in targets)
        {
            switch (action)
            {
                case ArticleBulkActions.Publish:
                    article.Status = ArticleStatuses.Published;
                    article.PublishedAt ??= now;
                    article.ScheduledPublishTriggerPending = article.PublishedAt > now;
                    break;
                case ArticleBulkActions.Unpublish:
                    article.Status = ArticleStatuses.Draft;
                    article.ScheduledPublishTriggerPending = false;
                    break;
                case ArticleBulkActions.Schedule:
                    if (scheduleAtUtc is null || scheduleAtUtc <= now)
                        throw new InvalidOperationException("Pick a future date and time to schedule selected articles.");
                    article.Status = ArticleStatuses.Published;
                    article.PublishedAt = scheduleAtUtc.Value;
                    article.ScheduledPublishTriggerPending = true;
                    break;
                case ArticleBulkActions.AssignCategory:
                    article.CategoryId = categoryId;
                    break;
                case ArticleBulkActions.Trash:
                    article.TrashedAt = now;
                    article.ScheduledPublishTriggerPending = false;
                    break;
                default:
                    throw new InvalidOperationException($"Unsupported bulk action '{action}'.");
            }
            article.UpdatedAt = now;
            article.UpdatedBy = actor;
        }

        await db.SaveChangesAsync(ct);
        await cacheInvalidator.InvalidateAsync(ct);
        return targets.Count;
    }

    private static int CountWords(string text) =>
        string.IsNullOrWhiteSpace(text) ? 0 : text.Split((char[]?)null, StringSplitOptions.RemoveEmptyEntries).Length;

    private static string Truncate(string value, int max) =>
        string.IsNullOrEmpty(value) || value.Length <= max ? value : value[..max];
}
