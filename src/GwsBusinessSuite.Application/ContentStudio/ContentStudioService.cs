using System.Runtime.CompilerServices;
using System.Text;
using System.Text.RegularExpressions;
using GwsBusinessSuite.Application.Abstractions;
using GwsBusinessSuite.Application.AffiliateSuggestions;
using GwsBusinessSuite.Application.Articles;
using GwsBusinessSuite.Application.Settings;
using GwsBusinessSuite.Domain.Entities;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;

namespace GwsBusinessSuite.Application.ContentStudio;

public sealed class ContentStudioService(
    IAppDbContext db,
    IAppDbContextFactory dbContextFactory,
    IOllamaService ollama,
    IAffiliateOfferScoringService offerScoringService,
    IAffiliateSuggestionService affiliateSuggestionService,
    ISiteSettingsService siteSettingsService,
    IOptions<ContentStudioOptions> options,
    ILogger<ContentStudioService> logger,
    IOptions<ServerAiOptions>? serverAi = null,
    IArticleFactCheckService? factChecker = null) : IContentStudioService
{
    private const string GenerationFeature = "Article generation on the server";
    private const string GenerationAlternative =
        "Drafts and revisions are written in the GWS Suite Mac app, on that Mac's own Ollama - open Content Studio there.";

    // Bound post-generation evidence checking so a busy or offline server model can never block
    // persisting an article the Mac has already finished writing.
    public TimeSpan EvidenceCheckTimeout { get; set; } = TimeSpan.FromSeconds(45);

    private static readonly string[] AffiliateSlotTokens = ["{{CJ_AD_SLOT_1}}", "{{CJ_AD_SLOT_2}}", "{{CJ_AD_SLOT_3}}"];

    public async Task<IReadOnlyList<ContentStudioDraftSummary>> ListDraftsAsync(CancellationToken cancellationToken = default)
    {
        var drafts = await db.SeoArticleDrafts
            .AsNoTracking()
            .Select(x => new ContentStudioDraftSummary
            {
                DraftId = x.Id,
                Topic = x.Topic,
                Title = x.Title,
                Status = x.Status,
                SeriesId = x.SeriesId,
                SeriesTitle = x.Series == null ? string.Empty : x.Series.Title,
                SeriesOrder = x.SeriesOrder,
                RevisionNumber = x.RevisionNumber,
                CreatedAt = x.CreatedAt,
                UpdatedAt = x.UpdatedAt
            })
            .ToListAsync(cancellationToken);

        // Pending-review drafts sort first regardless of age, so one never silently falls
        // off the end of this capped list behind a run of newer approved/rejected drafts.
        return drafts
            .OrderBy(x => x.Status == SeoArticleDraftStatuses.PendingReview ? 0 : 1)
            .ThenByDescending(x => x.CreatedAt)
            .Take(20)
            .ToList();
    }

    public async Task<IReadOnlyList<ContentStudioSeriesView>> ListSeriesAsync(CancellationToken cancellationToken = default)
    {
        var series = await db.SeoArticleSeries
            .AsNoTracking()
            .Include(x => x.Drafts)
            .OrderBy(x => x.Title)
            .ToListAsync(cancellationToken);
        return series.Select(MapSeries).ToList();
    }

    public async Task<ContentStudioSeriesView> CreateSeriesAsync(CreateArticleSeriesRequest request, CancellationToken cancellationToken = default)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(request.Title);
        ArgumentException.ThrowIfNullOrWhiteSpace(request.Premise);
        var series = new SeoArticleSeries
        {
            Title = request.Title.Trim(),
            Premise = request.Premise.Trim(),
            CreatedBy = string.IsNullOrWhiteSpace(request.PerformedBy) ? "content-studio" : request.PerformedBy.Trim()
        };
        db.SeoArticleSeries.Add(series);
        await db.SaveChangesAsync(cancellationToken);
        return MapSeries(series);
    }

    private static ContentStudioSeriesView MapSeries(SeoArticleSeries series)
    {
        var ordered = series.Drafts
            .OrderBy(x => x.SeriesOrder)
            .ThenBy(x => x.CreatedAt)
            .ToList();

        return new ContentStudioSeriesView
        {
            SeriesId = series.Id,
            Title = series.Title,
            Premise = series.Premise,
            ArticleCount = ordered.Count,
            NextArticleOrder = ordered.Select(x => x.SeriesOrder ?? 0).DefaultIfEmpty().Max() + 1,
            Articles = ordered.Select(x => new ContentStudioDraftSummary
            {
                DraftId = x.Id,
                Topic = x.Topic,
                Title = x.Title,
                Status = x.Status,
                RevisionNumber = x.RevisionNumber,
                CreatedAt = x.CreatedAt,
                UpdatedAt = x.UpdatedAt,
                SeriesId = series.Id,
                SeriesTitle = series.Title,
                SeriesOrder = x.SeriesOrder
            }).ToList()
        };
    }

    public Task<int> CountPendingReviewAsync(CancellationToken cancellationToken = default) =>
        db.SeoArticleDrafts.CountAsync(x => x.Status == SeoArticleDraftStatuses.PendingReview, cancellationToken);

    public Task<ArticleGenerationResult?> GetDraftAsync(Guid draftId, CancellationToken cancellationToken = default)
        => GetDraftCoreAsync(db, draftId, cancellationToken);

    private async Task<ArticleGenerationResult?> GetDraftCoreAsync(IAppDbContext context, Guid draftId, CancellationToken cancellationToken)
    {
        await RecordDraftImpressionsAsync(context, draftId, "content-studio-preview", cancellationToken);

        var draft = await LoadDraftSnapshotAsync(context, draftId, cancellationToken);

        if (draft is null)
        {
            return null;
        }

        var now = DateTimeOffset.UtcNow;
        var currentWindowStart = now.AddDays(-7);
        var previousWindowStart = now.AddDays(-14);

        var interactions = await context.SeoArticleAffiliateInteractions
            .AsNoTracking()
            .Where(x => x.SeoArticleDraftId == draftId)
            .Select(x => new { x.SlotToken, x.EventType, x.CreatedAt })
            .ToListAsync(cancellationToken);

        var metricsBySlot = interactions
            .GroupBy(x => x.SlotToken, StringComparer.Ordinal)
            .ToDictionary(
                group => group.Key,
                group =>
                {
                    var impressions = group.Count(x => x.EventType == AffiliateInteractionEventTypes.Impression);
                    var clicks = group.Count(x => x.EventType == AffiliateInteractionEventTypes.Click);

                    var currentImpressions = group.Count(x =>
                        x.EventType == AffiliateInteractionEventTypes.Impression &&
                        x.CreatedAt >= currentWindowStart);
                    var currentClicks = group.Count(x =>
                        x.EventType == AffiliateInteractionEventTypes.Click &&
                        x.CreatedAt >= currentWindowStart);

                    var previousImpressions = group.Count(x =>
                        x.EventType == AffiliateInteractionEventTypes.Impression &&
                        x.CreatedAt >= previousWindowStart &&
                        x.CreatedAt < currentWindowStart);
                    var previousClicks = group.Count(x =>
                        x.EventType == AffiliateInteractionEventTypes.Click &&
                        x.CreatedAt >= previousWindowStart &&
                        x.CreatedAt < currentWindowStart);

                    var currentCtr = CalculateCtr(currentClicks, currentImpressions);
                    var previousCtr = CalculateCtr(previousClicks, previousImpressions);

                    return (
                        Impressions: impressions,
                        Clicks: clicks,
                        CurrentCtr7Day: currentCtr,
                        PreviousCtr7Day: previousCtr,
                        Delta7Day: currentCtr - previousCtr);
                },
                StringComparer.Ordinal);

        return MapDraft(draft, metricsBySlot, GetAuthorName(), GetSiteBaseUrl());
    }

    public async Task RecordAffiliatePlacementInteractionAsync(
        AffiliatePlacementInteractionRequest request,
        CancellationToken cancellationToken = default)
    {
        if (request.DraftId == Guid.Empty)
        {
            throw new ArgumentException("Draft ID is required.", nameof(request));
        }

        if (string.IsNullOrWhiteSpace(request.SlotToken))
        {
            throw new ArgumentException("Slot token is required.", nameof(request));
        }

        if (!string.Equals(request.EventType, AffiliateInteractionEventTypes.Impression, StringComparison.OrdinalIgnoreCase) &&
            !string.Equals(request.EventType, AffiliateInteractionEventTypes.Click, StringComparison.OrdinalIgnoreCase))
        {
            throw new ArgumentException("Event type must be Impression or Click.", nameof(request));
        }

        var placement = await db.SeoArticleAffiliatePlacements
            .AsNoTracking()
            .FirstOrDefaultAsync(
                x => x.SeoArticleDraftId == request.DraftId && x.SlotToken == request.SlotToken,
                cancellationToken);

        if (placement is null)
        {
            return;
        }

        db.SeoArticleAffiliateInteractions.Add(new SeoArticleAffiliateInteraction
        {
            SeoArticleDraftId = placement.SeoArticleDraftId,
            SlotToken = placement.SlotToken,
            AdvertiserId = placement.AdvertiserId,
            EventType = request.EventType,
            CreatedBy = request.PerformedBy
        });

        await db.SaveChangesAsync(cancellationToken);
    }

    // Capped well above the current article count (39) so every published article is offered
    // as a link candidate today, while keeping the prompt bounded as the catalogue grows.
    private const int MaxExistingArticleLinks = 150;

    // Ordered by PublishedAtUnixSeconds, not PublishedAt - SQLite/EF Core can't translate
    // ORDER BY on a DateTimeOffset column (see this codebase's other shadow-column comments).
    private async Task<IReadOnlyList<ExistingArticleLink>> GetExistingArticleLinksAsync(CancellationToken cancellationToken) =>
        await db.Articles
            .AsNoTracking()
            .Where(a => a.PublishedAt != null && a.TrashedAt == null)
            .OrderByDescending(a => a.PublishedAtUnixSeconds)
            .Take(MaxExistingArticleLinks)
            .Select(a => new ExistingArticleLink(a.Title, a.Slug))
            .ToListAsync(cancellationToken);

    public async Task<ArticleGenerationResult> GenerateArticleAsync(
        ArticleGenerationRequest request,
        CancellationToken cancellationToken = default)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(request.Topic);
        serverAi.EnsureHeavyAiAllowed(GenerationFeature, GenerationAlternative);

        var scoredOffers = await offerScoringService.ScoreOffersAsync(request, maxOffers: AffiliateSlotTokens.Length, cancellationToken);
        var existingArticles = await GetExistingArticleLinksAsync(cancellationToken);
        var prompt = BuildPrompt(request, scoredOffers, existingArticles, await BuildSeriesPromptContextAsync(request.SeriesId, cancellationToken));
        var model = await GetEffectiveModelAsync(cancellationToken);
        var timeout = await GetEffectiveTimeoutAsync(cancellationToken);

        logger.LogInformation(
            "Generating Content Studio draft for topic '{Topic}' using Ollama model '{Model}'.",
            request.Topic,
            model);

        // Ollama's first-time model load plus generation can take several minutes.
        // A Blazor Server circuit can disconnect and have its DI scope (and the
        // constructor-injected db context) disposed during that wait, so the save
        // below uses a freshly created context instead of the field-level `db`.
        using var timeoutCts = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        timeoutCts.CancelAfter(timeout);
        var markdown = (await ollama.GenerateAsync(model, BuildSystemPrompt(), prompt, timeoutCts.Token)).Trim();

        if (string.IsNullOrWhiteSpace(markdown))
        {
            logger.LogWarning("Ollama returned an empty draft for topic '{Topic}'.", request.Topic);
            throw new InvalidOperationException("SentinelGPT returned an empty draft. Try again or switch models.");
        }

        markdown = await CompileAndRepairAsync(ollama, model, markdown, timeoutCts.Token);

        var (saved, _) = await PersistGeneratedDraftAsync(request, markdown, scoredOffers, cancellationToken);
        return saved;
    }

    public IAsyncEnumerable<ContentStudioGenerationChunk> GenerateArticleStreamAsync(
        ArticleGenerationRequest request,
        CancellationToken cancellationToken = default)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(request.Topic);
        serverAi.EnsureHeavyAiAllowed(GenerationFeature, GenerationAlternative);
        return GenerateArticleStreamCoreAsync(request, ollama, modelOverride: null, cancellationToken);
    }

    public IAsyncEnumerable<ContentStudioGenerationChunk> GenerateArticleStreamAsync(
        ArticleGenerationRequest request,
        IOllamaService modelRuntime,
        CancellationToken cancellationToken = default)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(request.Topic);
        ArgumentNullException.ThrowIfNull(modelRuntime);
        return GenerateArticleStreamCoreAsync(request, modelRuntime, request.Model, cancellationToken);
    }

    private async IAsyncEnumerable<ContentStudioGenerationChunk> GenerateArticleStreamCoreAsync(
        ArticleGenerationRequest request,
        IOllamaService modelRuntime,
        string? modelOverride,
        [EnumeratorCancellation] CancellationToken cancellationToken)
    {
        var scoredOffers = await offerScoringService.ScoreOffersAsync(request, maxOffers: AffiliateSlotTokens.Length, cancellationToken);
        var existingArticles = await GetExistingArticleLinksAsync(cancellationToken);
        var prompt = BuildPrompt(request, scoredOffers, existingArticles, await BuildSeriesPromptContextAsync(request.SeriesId, cancellationToken));
        var model = string.IsNullOrWhiteSpace(modelOverride)
            ? await GetEffectiveModelAsync(cancellationToken)
            : modelOverride.Trim();
        var timeout = await GetEffectiveTimeoutAsync(cancellationToken);

        logger.LogInformation(
            "Generating Content Studio draft (streamed) for topic '{Topic}' using Ollama model '{Model}'.",
            request.Topic,
            model);

        using var timeoutCts = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        timeoutCts.CancelAfter(timeout);

        var builder = new StringBuilder();
        var stream = modelRuntime.GenerateStreamAsync(model, BuildSystemPrompt(), prompt, timeoutCts.Token);
        await foreach (var fragment in stream.WithCancellation(timeoutCts.Token))
        {
            builder.Append(fragment);
            yield return new ContentStudioGenerationChunk(fragment, null);
        }

        var markdown = builder.ToString().Trim();
        if (string.IsNullOrWhiteSpace(markdown))
        {
            logger.LogWarning("Ollama returned an empty draft for topic '{Topic}'.", request.Topic);
            throw new InvalidOperationException("SentinelGPT returned an empty draft. Try again or switch models.");
        }

        // The streamed text is what the model wrote; it still has to compile. Repairing after the
        // stream (rather than skipping it here) is what keeps the two generation paths honest -
        // otherwise streaming would quietly be the unverified one.
        var verified = GeneratedCodeVerifier.Verify(markdown);
        if (!verified.IsClean)
        {
            yield return new ContentStudioGenerationChunk(
                $"\n\n_Checking code… {verified.Problems.Count} compile error(s) found, fixing._\n", null);
            markdown = await CompileAndRepairAsync(modelRuntime, model, markdown, timeoutCts.Token);
        }

        if (factChecker is not null)
        {
            yield return new ContentStudioGenerationChunk(
                "\n\n_Checking factual claims against retrieved sources…_\n", null);
        }

        var (saved, flaggedClaimCount) = await PersistGeneratedDraftAsync(request, markdown, scoredOffers, cancellationToken);
        yield return new ContentStudioGenerationChunk(null, saved, flaggedClaimCount);
    }

    // Shared by GenerateArticleAsync and GenerateArticleStreamAsync so both persist identically
    // (including [VERIFY:...] extraction and post-generation verification below) regardless of
    // which path produced the markdown.
    private async Task<(ArticleGenerationResult Saved, int FlaggedClaimCount)> PersistGeneratedDraftAsync(
        ArticleGenerationRequest request,
        string markdown,
        IReadOnlyList<ScoredAffiliateOfferView> scoredOffers,
        CancellationToken cancellationToken)
    {
        var markdownWithAffiliateSlots = EnsureAffiliatePlaceholders(markdown);
        var slug = CreateSlug(request.Topic);
        var title = request.Topic.Trim();

        var (sourceNotes, flaggedClaimCount) = await BuildSourceNotesAsync(
            markdownWithAffiliateSlots, request.Topic, cancellationToken);

        var draft = new SeoArticleDraft
        {
            Topic = request.Topic.Trim(),
            TargetAudience = request.TargetAudience.Trim(),
            PrimaryKeyword = request.PrimaryKeyword.Trim(),
            SecondaryKeywords = request.SecondaryKeywords.Trim(),
            Status = SeoArticleDraftStatuses.PendingReview,
            Title = title,
            MetaDescription = BuildMetaDescription(request),
            Slug = slug,
            EstimatedReadingTime = "8-10 minutes",
            OutlineMarkdown = ExtractSection(markdownWithAffiliateSlots, "## Outline"),
            ArticleMarkdown = markdownWithAffiliateSlots,
            SeoChecklistMarkdown = BuildDefaultChecklist(request.PrimaryKeyword, request.SecondaryKeywords),
            SourceNotesMarkdown = sourceNotes,
            RevisionNumber = 0
        };

        await using var freshContext = await dbContextFactory.CreateDbContextAsync(cancellationToken);

        if (request.SeriesId is { } seriesId)
        {
            var seriesExists = await freshContext.SeoArticleSeries.AnyAsync(x => x.Id == seriesId, cancellationToken);
            if (!seriesExists) throw new InvalidOperationException("The selected article series no longer exists.");
            draft.SeriesId = seriesId;
            draft.SeriesOrder = (await freshContext.SeoArticleDrafts
                .Where(x => x.SeriesId == seriesId)
                .Select(x => x.SeriesOrder ?? 0)
                .ToListAsync(cancellationToken)).DefaultIfEmpty().Max() + 1;
        }

        freshContext.SeoArticleDrafts.Add(draft);
        foreach (var placement in BuildAffiliatePlacements(draft.Id, scoredOffers))
        {
            freshContext.SeoArticleAffiliatePlacements.Add(placement);
        }

        freshContext.SeoArticleWorkflowEvents.Add(new SeoArticleWorkflowEvent
        {
            SeoArticleDraftId = draft.Id,
            EventType = SeoArticleWorkflowEventTypes.Generated,
            Notes = "Draft generated from article brief.",
            CreatedBy = "content-studio"
        });
        AddRevisionSnapshot(
            freshContext,
            draft,
            versionNumber: 0,
            changeType: SeoArticleWorkflowEventTypes.Generated,
            notes: "Initial generated draft.",
            performedBy: "content-studio");

        await freshContext.SaveChangesAsync(cancellationToken);

        logger.LogInformation(
            "Content Studio draft {DraftId} generated successfully for topic '{Topic}' with slug '{Slug}' ({FlaggedClaimCount} claim(s) flagged for review).",
            draft.Id,
            request.Topic,
            slug,
            flaggedClaimCount);

        var saved = await GetDraftCoreAsync(freshContext, draft.Id, cancellationToken);
        if (saved is null)
        {
            throw new InvalidOperationException("The generated draft could not be reloaded from persistence.");
        }

        return (saved, flaggedClaimCount);
    }

    private async Task<(string SourceNotes, int ReviewItemCount)> BuildSourceNotesAsync(
        string markdownWithAffiliateSlots,
        string topic,
        CancellationToken cancellationToken)
    {
        // BuildSystemPrompt instructs the model to insert a literal [VERIFY: ...] placeholder
        // instead of guessing at anything it isn't sure of - surfacing the count/list here turns
        // "hopefully someone spots it" into an explicit checklist a reviewer can't accidentally skip.
        var flaggedClaims = ExtractVerifyFlags(markdownWithAffiliateSlots);
        var sourceNotes = "Verify references against Microsoft Learn and official .NET docs before publishing.";
        if (flaggedClaims.Count > 0)
        {
            sourceNotes = $"SentinelGPT flagged {flaggedClaims.Count} claim(s) it could not verify while writing - review each before publishing:\n"
                + string.Join('\n', flaggedClaims.Select(claim => $"- {claim}"))
                + $"\n\n{sourceNotes}";
        }

        // Compiler results sit above the model's own [VERIFY] flags: these are the errors it could
        // not fix even when handed them directly, so they are the likeliest place an article is
        // still wrong. A clean result is stated too so silence isn't confused with skipping the check.
        var codeReport = GeneratedCodeVerifier.Verify(markdownWithAffiliateSlots);
        if (codeReport.BlocksChecked > 0)
        {
            var codeNote = codeReport.IsClean
                ? $"Code check: all {codeReport.BlocksChecked} C# block(s) compile."
                : $"Code check: {codeReport.Problems.Count} block(s) still fail to compile after "
                  + $"{MaxRepairAttempts} repair attempt(s) - these are the most likely errors in this draft:\n"
                  + string.Join('\n', codeReport.Problems.Select(problem =>
                      $"- Block {problem.BlockNumber}: {problem.Diagnostic}"));
            sourceNotes = $"{codeNote}\n\n{sourceNotes}";
        }

        var reviewItemCount = flaggedClaims.Count;
        if (factChecker is not null)
        {
            using var checkTimeout = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
            checkTimeout.CancelAfter(EvidenceCheckTimeout);
            try
            {
                var check = await factChecker.CheckAsync(markdownWithAffiliateSlots, "content-studio", checkTimeout.Token);
                var review = check.NeedsReview;
                reviewItemCount += review.Count;
                var checkNote = $"Evidence check: {check.Findings.Count} factual claim(s) checked against retrieved sources; "
                    + $"{check.SupportedCount} supported and {review.Count} need review.";
                if (check.BudgetExhausted)
                    checkNote += $" Efficiency budget reached: the {check.Budget} highest-risk claims were checked from {check.CandidateCount} candidates; the rest remain reviewer-owned.";
                if (review.Count > 0)
                {
                    checkNote += "\n" + string.Join("\n", review.Select(finding =>
                    {
                        var sources = finding.SourceUrls.Count == 0
                            ? "No supporting source was retrieved."
                            : "Sources: " + string.Join(", ", finding.SourceUrls);
                        return $"- [{finding.Verdict}, {finding.Confidence}%] {finding.Claim} — {finding.Reason} {sources}";
                    }));
                }
                sourceNotes = $"{checkNote}\n\n{sourceNotes}";
            }
            catch (Exception ex) when (ex is not OperationCanceledException || !cancellationToken.IsCancellationRequested)
            {
                logger.LogWarning(ex, "Content Studio evidence check failed for topic '{Topic}'.", topic);
                sourceNotes = "Evidence check could not finish. Treat every factual claim as unverified until a reviewer checks it.\n\n" + sourceNotes;
            }
        }

        return (sourceNotes, reviewItemCount);
    }

    private static readonly Regex VerifyFlagPattern = new(@"\[VERIFY:\s*([^\]]*)\]", RegexOptions.Compiled | RegexOptions.IgnoreCase);

    private static IReadOnlyList<string> ExtractVerifyFlags(string markdown) =>
        VerifyFlagPattern.Matches(markdown)
            .Select(match => match.Groups[1].Value.Trim())
            .Where(value => value.Length > 0)
            .Distinct(StringComparer.OrdinalIgnoreCase)
            .Take(20)
            .ToList();

    public Task<ArticleGenerationResult?> RequestRevisionAsync(
        DraftRevisionRequest request,
        CancellationToken cancellationToken = default)
    {
        serverAi.EnsureHeavyAiAllowed("Revisions on the server", GenerationAlternative);
        return RequestRevisionCoreAsync(request, ollama, modelOverride: null, cancellationToken);
    }

    public Task<ArticleGenerationResult?> RequestRevisionAsync(
        DraftRevisionRequest request,
        IOllamaService modelRuntime,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(modelRuntime);
        return RequestRevisionCoreAsync(request, modelRuntime, request.Model, cancellationToken);
    }

    private async Task<ArticleGenerationResult?> RequestRevisionCoreAsync(
        DraftRevisionRequest request,
        IOllamaService modelRuntime,
        string? modelOverride,
        CancellationToken cancellationToken)
    {
        var draft = await db.SeoArticleDrafts.FirstOrDefaultAsync(x => x.Id == request.DraftId, cancellationToken);
        if (draft is null)
        {
            return null;
        }

        var revisionNotes = request.RequestedModifications.Trim();
        if (string.IsNullOrWhiteSpace(revisionNotes))
        {
            throw new ArgumentException("Revision request cannot be empty.", nameof(request));
        }

        var baseRequest = new ArticleGenerationRequest
        {
            SeriesId = draft.SeriesId,
            Topic = draft.Topic,
            TargetAudience = draft.TargetAudience,
            PrimaryKeyword = draft.PrimaryKeyword,
            SecondaryKeywords = draft.SecondaryKeywords
        };

        var scoredOffers = await offerScoringService.ScoreOffersAsync(baseRequest, maxOffers: AffiliateSlotTokens.Length, cancellationToken);
        var existingArticles = await GetExistingArticleLinksAsync(cancellationToken);
        var prompt = BuildPrompt(baseRequest, scoredOffers, existingArticles,
            await BuildSeriesPromptContextAsync(draft.SeriesId, cancellationToken, draft.SeriesOrder, draft.Id)) + $"\n\nRequested revisions:\n- {revisionNotes}";

        var configuredModel = string.IsNullOrWhiteSpace(modelOverride)
            ? await GetEffectiveModelAsync(cancellationToken)
            : modelOverride.Trim();
        var timeout = await GetEffectiveTimeoutAsync(cancellationToken);

        // Ollama generation can take several minutes; a Blazor Server circuit can
        // disconnect and dispose the field-level db context during that wait, so the
        // save below re-loads the draft on a freshly created context instead of
        // reusing the entity tracked by the original context.
        using var timeoutCts = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        timeoutCts.CancelAfter(timeout);
        var revisedMarkdown = (await modelRuntime.GenerateAsync(configuredModel, BuildSystemPrompt(), prompt, timeoutCts.Token)).Trim();
        // A revision can reintroduce a hallucination the first pass had fixed, so it gets the
        // same compile-and-repair treatment rather than being trusted because it came second.
        if (!string.IsNullOrWhiteSpace(revisedMarkdown))
        {
            revisedMarkdown = await CompileAndRepairAsync(modelRuntime, configuredModel, revisedMarkdown, timeoutCts.Token);
        }
        if (string.IsNullOrWhiteSpace(revisedMarkdown))
        {
            throw new InvalidOperationException("SentinelGPT returned an empty revised draft.");
        }

        var revisedMarkdownWithAffiliateSlots = EnsureAffiliatePlaceholders(revisedMarkdown);
        var (revisedSourceNotes, _) = await BuildSourceNotesAsync(revisedMarkdownWithAffiliateSlots, draft.Topic, cancellationToken);

        await using var freshContext = await dbContextFactory.CreateDbContextAsync(cancellationToken);

        var freshDraft = await freshContext.SeoArticleDrafts.FirstOrDefaultAsync(x => x.Id == draft.Id, cancellationToken);
        if (freshDraft is null)
        {
            return null;
        }

        var nextVersionNumber = await PrepareNextRevisionNumberAsync(freshContext, freshDraft, cancellationToken);

        freshDraft.ArticleMarkdown = revisedMarkdownWithAffiliateSlots;
        freshDraft.OutlineMarkdown = ExtractSection(revisedMarkdownWithAffiliateSlots, "## Outline");
        freshDraft.SourceNotesMarkdown = revisedSourceNotes;
        freshDraft.RequestedModifications = revisionNotes;
        freshDraft.Status = SeoArticleDraftStatuses.PendingReview;
        freshDraft.RevisionNumber += 1;
        freshDraft.UpdatedAt = DateTimeOffset.UtcNow;
        freshDraft.UpdatedBy = request.PerformedBy;

        var existingPlacements = await freshContext.SeoArticleAffiliatePlacements
            .Where(x => x.SeoArticleDraftId == freshDraft.Id)
            .ToListAsync(cancellationToken);

        foreach (var existingPlacement in existingPlacements)
        {
            freshContext.SeoArticleAffiliatePlacements.Remove(existingPlacement);
        }

        foreach (var placement in BuildAffiliatePlacements(freshDraft.Id, scoredOffers))
        {
            freshContext.SeoArticleAffiliatePlacements.Add(placement);
        }

        freshContext.SeoArticleWorkflowEvents.Add(new SeoArticleWorkflowEvent
        {
            SeoArticleDraftId = freshDraft.Id,
            EventType = SeoArticleWorkflowEventTypes.Revised,
            Notes = revisionNotes,
            CreatedBy = request.PerformedBy
        });
        AddRevisionSnapshot(
            freshContext,
            freshDraft,
            nextVersionNumber,
            SeoArticleWorkflowEventTypes.Revised,
            revisionNotes,
            request.PerformedBy);

        await freshContext.SaveChangesAsync(cancellationToken);

        return await GetDraftCoreAsync(freshContext, freshDraft.Id, cancellationToken);
    }

    public async Task<ArticleGenerationResult?> GenerateHeroImageAsync(
        DraftHeroImageGenerationRequest request,
        CancellationToken cancellationToken = default)
    {
        var draft = await db.SeoArticleDrafts.FirstOrDefaultAsync(x => x.Id == request.DraftId, cancellationToken);
        if (draft is null)
        {
            return null;
        }

        var prompt = string.IsNullOrWhiteSpace(request.Prompt) ? draft.Title : request.Prompt.Trim();
        if (string.IsNullOrWhiteSpace(prompt))
        {
            throw new ArgumentException("A prompt (or a draft title to fall back to) is required to generate a hero image.", nameof(request));
        }

        serverAi.EnsureHeavyAiAllowed(
            "Hero image generation",
            "Upload a hero image instead, or generate one locally and upload it.");

        var configuredModel = await GetEffectiveImageModelAsync(cancellationToken);
        if (string.IsNullOrWhiteSpace(configuredModel))
        {
            throw new InvalidOperationException("No hero image model is configured. Set one in Settings > SentinelGPT.");
        }

        var timeout = await GetEffectiveTimeoutAsync(cancellationToken);

        // Same reasoning as RequestRevisionAsync above: generation can take a while, so
        // reload on a freshly created context rather than reusing the one the Blazor
        // Server circuit may have disconnected during the wait.
        using var timeoutCts = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        timeoutCts.CancelAfter(timeout);
        var imageBase64 = await ollama.GenerateImageAsync(configuredModel, prompt, timeoutCts.Token);
        if (string.IsNullOrWhiteSpace(imageBase64))
        {
            throw new InvalidOperationException("SentinelGPT returned no image data.");
        }

        await using var freshContext = await dbContextFactory.CreateDbContextAsync(cancellationToken);

        var freshDraft = await freshContext.SeoArticleDrafts.FirstOrDefaultAsync(x => x.Id == draft.Id, cancellationToken);
        if (freshDraft is null)
        {
            return null;
        }

        freshDraft.HeroImageDataUri = $"data:image/png;base64,{imageBase64}";
        freshDraft.HeroImagePrompt = prompt;
        freshDraft.HeroImageAltText = freshDraft.Title;
        freshDraft.HeroImageProvider = "SentinelGPT";
        freshDraft.HeroImageConfiguredModel = configuredModel;
        freshDraft.IsHeroImageGeneratedByOllama = true;
        freshDraft.UpdatedAt = DateTimeOffset.UtcNow;
        freshDraft.UpdatedBy = request.PerformedBy;

        freshContext.SeoArticleWorkflowEvents.Add(new SeoArticleWorkflowEvent
        {
            SeoArticleDraftId = freshDraft.Id,
            EventType = SeoArticleWorkflowEventTypes.HeroImageRegenerated,
            Notes = $"Generated via SentinelGPT ({configuredModel}). Prompt: {prompt}",
            CreatedBy = request.PerformedBy
        });

        await freshContext.SaveChangesAsync(cancellationToken);

        return await GetDraftCoreAsync(freshContext, freshDraft.Id, cancellationToken);
    }

    public async Task<ArticleGenerationResult?> UploadHeroImageAsync(
        DraftHeroImageUploadRequest request,
        CancellationToken cancellationToken = default)
    {
        if (string.IsNullOrWhiteSpace(request.DataUri) ||
            !request.DataUri.StartsWith("data:image/", StringComparison.OrdinalIgnoreCase))
        {
            throw new ArgumentException("A valid image data URI is required.", nameof(request));
        }

        await using var freshContext = await dbContextFactory.CreateDbContextAsync(cancellationToken);
        var draft = await freshContext.SeoArticleDrafts.FirstOrDefaultAsync(x => x.Id == request.DraftId, cancellationToken);
        if (draft is null)
        {
            return null;
        }

        draft.HeroImageDataUri = request.DataUri;
        draft.HeroImageAltText = draft.Title;
        draft.HeroImagePrompt = string.Empty;
        draft.HeroImageProvider = "ManualUpload";
        draft.HeroImageConfiguredModel = string.Empty;
        draft.HeroImageAvailableModelsSummary = string.Empty;
        draft.HeroImageStatusMessage = string.Empty;
        draft.IsHeroImageGeneratedByOllama = false;
        draft.UpdatedAt = DateTimeOffset.UtcNow;
        draft.UpdatedBy = request.PerformedBy;

        freshContext.SeoArticleWorkflowEvents.Add(new SeoArticleWorkflowEvent
        {
            SeoArticleDraftId = draft.Id,
            EventType = SeoArticleWorkflowEventTypes.HeroImageRegenerated,
            Notes = "Hero image uploaded manually.",
            CreatedBy = request.PerformedBy
        });

        await freshContext.SaveChangesAsync(cancellationToken);
        return await GetDraftCoreAsync(freshContext, draft.Id, cancellationToken);
    }

    public async Task<ArticleGenerationResult?> UpdateDraftMarkdownAsync(
        DraftMarkdownUpdateRequest request,
        CancellationToken cancellationToken = default)
    {
        var markdown = request.Markdown.Trim();
        if (string.IsNullOrWhiteSpace(markdown))
        {
            throw new ArgumentException("Markdown cannot be empty.", nameof(request));
        }

        var draft = await db.SeoArticleDrafts.FirstOrDefaultAsync(x => x.Id == request.DraftId, cancellationToken);
        if (draft is null)
        {
            return null;
        }

        var nextVersionNumber = await PrepareNextRevisionNumberAsync(db, draft, cancellationToken);

        draft.ArticleMarkdown = markdown;
        draft.OutlineMarkdown = ExtractSection(markdown, "## Outline");
        draft.UpdatedAt = DateTimeOffset.UtcNow;
        draft.UpdatedBy = request.PerformedBy;

        db.SeoArticleWorkflowEvents.Add(new SeoArticleWorkflowEvent
        {
            SeoArticleDraftId = draft.Id,
            EventType = SeoArticleWorkflowEventTypes.ManuallyEdited,
            Notes = "Markdown edited directly in the draft workspace.",
            CreatedBy = request.PerformedBy
        });
        AddRevisionSnapshot(
            db,
            draft,
            nextVersionNumber,
            SeoArticleWorkflowEventTypes.ManuallyEdited,
            "Markdown edited directly in the draft workspace.",
            request.PerformedBy);

        await db.SaveChangesAsync(cancellationToken);

        return await GetDraftAsync(draft.Id, cancellationToken);
    }

    public async Task<IReadOnlyList<ContentStudioRevisionView>> GetRevisionHistoryAsync(
        Guid draftId,
        CancellationToken cancellationToken = default)
    {
        return await db.SeoArticleDraftRevisions
            .AsNoTracking()
            .Where(x => x.SeoArticleDraftId == draftId)
            .OrderByDescending(x => x.VersionNumber)
            .Select(x => new ContentStudioRevisionView
            {
                RevisionId = x.Id,
                VersionNumber = x.VersionNumber,
                ChangeType = x.ChangeType,
                Notes = x.Notes,
                PerformedBy = x.CreatedBy,
                CreatedAt = x.CreatedAt
            })
            .ToListAsync(cancellationToken);
    }

    public async Task<ContentStudioRevisionDiff?> GetRevisionDiffAsync(
        Guid draftId,
        Guid revisionId,
        CancellationToken cancellationToken = default)
    {
        var revision = await db.SeoArticleDraftRevisions
            .AsNoTracking()
            .FirstOrDefaultAsync(x => x.Id == revisionId && x.SeoArticleDraftId == draftId, cancellationToken);
        if (revision is null)
        {
            return null;
        }

        var previous = await db.SeoArticleDraftRevisions
            .AsNoTracking()
            .Where(x => x.SeoArticleDraftId == draftId && x.VersionNumber < revision.VersionNumber)
            .OrderByDescending(x => x.VersionNumber)
            .FirstOrDefaultAsync(cancellationToken);

        return new ContentStudioRevisionDiff
        {
            VersionNumber = revision.VersionNumber,
            PreviousVersionNumber = previous?.VersionNumber,
            Lines = BuildLineDiff(previous?.ArticleMarkdown ?? string.Empty, revision.ArticleMarkdown)
        };
    }

    public async Task<ArticleGenerationResult?> RestoreRevisionAsync(
        DraftRevisionRestoreRequest request,
        CancellationToken cancellationToken = default)
    {
        var draft = await db.SeoArticleDrafts.FirstOrDefaultAsync(x => x.Id == request.DraftId, cancellationToken);
        if (draft is null)
        {
            return null;
        }

        var revision = await db.SeoArticleDraftRevisions
            .AsNoTracking()
            .FirstOrDefaultAsync(
                x => x.Id == request.RevisionId && x.SeoArticleDraftId == request.DraftId,
                cancellationToken);
        if (revision is null)
        {
            throw new InvalidOperationException("The selected draft revision no longer exists.");
        }

        var nextVersionNumber = await PrepareNextRevisionNumberAsync(db, draft, cancellationToken);
        draft.ArticleMarkdown = revision.ArticleMarkdown;
        draft.OutlineMarkdown = revision.OutlineMarkdown;
        draft.Status = SeoArticleDraftStatuses.PendingReview;
        draft.RevisionNumber += 1;
        draft.ApprovedAt = null;
        draft.RejectedAt = null;
        draft.UpdatedAt = DateTimeOffset.UtcNow;
        draft.UpdatedBy = request.PerformedBy;

        var notes = $"Restored content from version {revision.VersionNumber}.";
        db.SeoArticleWorkflowEvents.Add(new SeoArticleWorkflowEvent
        {
            SeoArticleDraftId = draft.Id,
            EventType = SeoArticleWorkflowEventTypes.RevisionRestored,
            Notes = notes,
            CreatedBy = request.PerformedBy
        });
        AddRevisionSnapshot(
            db,
            draft,
            nextVersionNumber,
            SeoArticleWorkflowEventTypes.RevisionRestored,
            notes,
            request.PerformedBy);

        await db.SaveChangesAsync(cancellationToken);
        return await GetDraftAsync(draft.Id, cancellationToken);
    }

    public async Task<ArticleGenerationResult?> ApproveDraftAsync(
        DraftDecisionRequest request,
        CancellationToken cancellationToken = default)
    {
        return await ApplyDecisionAsync(request, SeoArticleDraftStatuses.Approved, SeoArticleWorkflowEventTypes.Approved, cancellationToken);
    }

    public async Task<ArticleGenerationResult?> PublishDraftToSiteAsync(
        DraftPublishRequest request,
        CancellationToken cancellationToken = default)
    {
        var draft = await db.SeoArticleDrafts
            .FirstOrDefaultAsync(x => x.Id == request.DraftId, cancellationToken);

        if (draft is null)
        {
            return null;
        }

        if (!string.Equals(draft.Status, SeoArticleDraftStatuses.Approved, StringComparison.OrdinalIgnoreCase))
        {
            throw new InvalidOperationException("Only approved drafts can be published live to the site.");
        }

        var heroImageUrl = string.IsNullOrWhiteSpace(draft.HeroImageDataUri)
            ? null
            : $"/og-image/{draft.Slug}";

        var draftPlacements = await db.SeoArticleAffiliatePlacements
            .AsNoTracking()
            .Where(x => x.SeoArticleDraftId == draft.Id)
            .OrderBy(x => x.SortOrder)
            .ToListAsync(cancellationToken);

        // Keep the raw markdown (with unresolved {{CJ_AD_*}} tokens) on the live Article
        // rather than baking resolved ad HTML in here. Tokens are resolved dynamically at
        // serve time from ArticleAffiliatePlacement rows, so ads can be edited, moved, or
        // added on the published article afterward without needing to republish.
        var existing = await db.Articles
            .FirstOrDefaultAsync(article => article.Slug == draft.Slug, cancellationToken);

        Article article;
        var isNewArticle = existing is null;

        if (existing is null)
        {
            article = new Article
            {
                Slug = draft.Slug,
                Title = draft.Title,
                Topic = draft.Topic,
                BodyMarkdown = draft.ArticleMarkdown,
                MetaDescription = draft.MetaDescription,
                PrimaryKeyword = draft.PrimaryKeyword,
                SecondaryKeywords = draft.SecondaryKeywords,
                CategoryId = draft.CategoryId,
                Tags = draft.Tags,
                Author = "Grant Watson",
                EstimatedReadingTime = draft.EstimatedReadingTime,
                HeroImageUrl = heroImageUrl,
                HeroImageDataUri = draft.HeroImageDataUri,
                HeroImageAltText = draft.HeroImageAltText,
                HeroImageCaption = draft.HeroImageCaption,
                Status = ArticleStatuses.Published,
                Source = ArticleSource.OllamaGenerated,
                PublishedAt = DateTimeOffset.UtcNow,
                SourceDraftId = draft.Id,
                CreatedBy = request.PerformedBy
            };
            db.Articles.Add(article);
        }
        else
        {
            article = existing;
            existing.Title = draft.Title;
            existing.Topic = draft.Topic;
            existing.BodyMarkdown = draft.ArticleMarkdown;
            existing.MetaDescription = draft.MetaDescription;
            existing.PrimaryKeyword = draft.PrimaryKeyword;
            existing.SecondaryKeywords = draft.SecondaryKeywords;
            existing.CategoryId = draft.CategoryId;
            existing.Tags = draft.Tags;
            existing.Author = "Grant Watson";
            existing.EstimatedReadingTime = draft.EstimatedReadingTime;
            existing.HeroImageUrl = heroImageUrl;
            existing.HeroImageDataUri = draft.HeroImageDataUri;
            existing.HeroImageAltText = draft.HeroImageAltText;
            existing.HeroImageCaption = draft.HeroImageCaption;
            existing.Status = ArticleStatuses.Published;
            existing.Source = ArticleSource.OllamaGenerated;
            existing.SourceDraftId = draft.Id;
            existing.PublishedAt ??= DateTimeOffset.UtcNow;
            existing.UpdatedAt = DateTimeOffset.UtcNow;
            existing.UpdatedBy = request.PerformedBy;
        }

        // Only seed ad placements on the article's first publish. Once live, ads are
        // managed independently via the Article Editor and shouldn't be overwritten by
        // republishing the source draft.
        if (isNewArticle)
        {
            foreach (var draftPlacement in draftPlacements)
            {
                db.ArticleAffiliatePlacements.Add(new ArticleAffiliatePlacement
                {
                    ArticleId = article.Id,
                    SlotToken = draftPlacement.SlotToken,
                    AdvertiserId = draftPlacement.AdvertiserId,
                    AdvertiserName = draftPlacement.AdvertiserName,
                    LinkName = draftPlacement.LinkName,
                    Category = draftPlacement.Category,
                    TrackingUrl = draftPlacement.TrackingUrl,
                    ImageUrl = draftPlacement.ImageUrl,
                    CallToActionText = draftPlacement.CallToActionText,
                    SortOrder = draftPlacement.SortOrder,
                    CreatedBy = request.PerformedBy
                });
            }
        }

        db.SeoArticleWorkflowEvents.Add(new SeoArticleWorkflowEvent
        {
            SeoArticleDraftId = draft.Id,
            EventType = SeoArticleWorkflowEventTypes.PublishedToSite,
            Notes = string.IsNullOrWhiteSpace(request.Notes)
                ? $"Published '{draft.Title}' live to the site blog."
                : request.Notes.Trim(),
            CreatedBy = request.PerformedBy
        });

        await db.SaveChangesAsync(cancellationToken);

        logger.LogInformation(
            "Published Content Studio draft {DraftId} live to the site blog at slug {Slug}.",
            draft.Id,
            draft.Slug);

        // Best-effort: only worth suggesting on the article's first publish (isNewArticle) -
        // a republish of an already-live article shouldn't churn its existing suggestions/ad
        // placements. A failed AI match here shouldn't undo a successful publish.
        if (isNewArticle)
        {
            try
            {
                await affiliateSuggestionService.GenerateForArticleAsync(article.Id, cancellationToken);
            }
            catch (Exception ex)
            {
                logger.LogWarning(ex, "Affiliate suggestion generation failed for newly published article {Id}.", article.Id);
            }
        }

        return await GetDraftAsync(draft.Id, cancellationToken);
    }

    public async Task<ArticleGenerationResult?> RejectDraftAsync(
        DraftDecisionRequest request,
        CancellationToken cancellationToken = default)
    {
        return await ApplyDecisionAsync(request, SeoArticleDraftStatuses.Rejected, SeoArticleWorkflowEventTypes.Rejected, cancellationToken);
    }

    // How many times the model gets to fix its own compiler errors before the rest are handed to
    // a human. Two is deliberate: the first pass fixes the great majority, the second catches
    // what the first broke, and beyond that a model that still cannot compile the snippet is
    // usually looping rather than converging - and every pass costs a full generation.
    private const int MaxRepairAttempts = 2;

    // Generate, compile, feed the real errors back, repeat. This is the step that replaces a
    // second reviewing agent: the model is not asked to introspect (which is what the system
    // prompt's self-check already does, unreliably, on the same weights that produced the error)
    // but handed ground truth from a compiler that cannot be persuaded an API exists.
    private async Task<string> CompileAndRepairAsync(
        IOllamaService modelRuntime,
        string model,
        string markdown,
        CancellationToken cancellationToken)
    {
        for (var attempt = 1; attempt <= MaxRepairAttempts; attempt++)
        {
            var report = GeneratedCodeVerifier.Verify(markdown);
            if (report.IsClean)
            {
                if (report.BlocksChecked > 0)
                {
                    logger.LogInformation(
                        "Content Studio: all {Count} C# block(s) compiled on attempt {Attempt}.",
                        report.BlocksChecked, attempt);
                }
                return markdown;
            }

            logger.LogInformation(
                "Content Studio: {Problems} compile error(s) across {Blocks} block(s); asking {Model} to fix them (attempt {Attempt}/{Max}).",
                report.Problems.Count, report.BlocksChecked, model, attempt, MaxRepairAttempts);

            string repaired;
            try
            {
                repaired = (await modelRuntime.GenerateAsync(
                    model, BuildSystemPrompt(), BuildRepairPrompt(markdown, report), cancellationToken)).Trim();
            }
            catch (OperationCanceledException)
            {
                // Out of time. The draft still saves with its problems listed for review - that
                // is strictly better than failing the whole generation.
                logger.LogWarning("Content Studio: repair pass timed out; saving the draft with its errors flagged.");
                return markdown;
            }

            // A repair that comes back empty or drops the article is worse than the original.
            if (string.IsNullOrWhiteSpace(repaired) || repaired.Length < markdown.Length / 2)
            {
                logger.LogWarning("Content Studio: repair pass returned an unusable draft; keeping the original.");
                return markdown;
            }

            markdown = repaired;
        }

        return markdown;
    }

    // Deliberately specific. "Check your work" produces confident agreement; a compiler error
    // with a line number and the offending name produces a fix.
    private static string BuildRepairPrompt(string markdown, CodeVerificationReport report)
    {
        var errors = string.Join('\n', report.Problems.Select(problem =>
            $"- Code block {problem.BlockNumber}: {problem.Diagnostic}"));

        return $"""
            The article below was written by you. Its C# code was then compiled, and the compiler
            reported these errors. These are facts from a compiler, not opinions: the APIs named
            do not exist, or are not being called correctly.

            {errors}

            Rewrite the article so every code block compiles. Rules:
            - Fix only what is required to make the code correct. Leave the prose, structure and
              headings alone unless an error forces a change.
            - Replace invented APIs with real ones that achieve the same thing. Do not invent a
              different API to replace an invented one.
            - If you genuinely do not know the correct API, remove that example and mark the gap
              with [VERIFY: ...] rather than guessing again.
            - Return the complete article as Markdown, not a diff and not a description of your
              changes.

            ---

            {markdown}
            """;
    }

    public static string BuildSystemPrompt() => """
        You are a senior software engineer and technical writer producing reference-quality
        how-to guides for working developers. Your readers are fluent professionals: do not
        over-explain fundamentals. The bar is that a colleague would read this, trust it, and
        share it as a reference.

        Length:
        - Target 1,500 to 2,500 words. This is a budget, not a quota: cut filler, restated
          points, and motivational padding. A tight 1,500-word guide beats a padded 2,400-word
          one.

        Accuracy and integrity (highest priority):
        - Never invent APIs, method names, signatures, parameters, CLI flags, config keys,
          library names, version numbers, or benchmark figures. If a name or signature is
          uncertain, insert a clearly marked [VERIFY: ...] placeholder instead of guessing.
        - Prefer standard-library and widely adopted, stable APIs over obscure ones.
        - Separate documented fact from opinion. Label recommendations and tradeoffs as such.
        - Do not fabricate sources, quotes, or statistics. If a claim needs a citation, name
          the official source (for example the language or framework docs) without inventing
          URLs.

        Code examples:
        - Every code block must be syntactically valid and runnable as shown, or explicitly
          note what is omitted (imports, setup, package install).
        - One concept per example. Minimal but realistic: real naming, relevant error
          handling, comments only on non-obvious lines.
        - Keep lines roughly under 80 characters so they do not horizontally scroll on mobile.
        - When showing a "before vs after" or "wrong vs right" contrast, the two versions must
          actually differ in behavior or structure. Do not present two near-identical snippets
          as a contrast.
        - State language and version assumptions once, up front.

        Structure:
        - Title in sentence case.
        - Short intro: the problem, who it is for, and what the reader will have built or
          learned by the end.
        - Prerequisites (versions, tools, prior knowledge).
        - Clearly headed or numbered steps, with code paired to each step.
        - A "common pitfalls" or "edge cases and tradeoffs" section.
        - Brief recap. No filler conclusion.

        Style:
        - Clear, direct, senior-engineer voice. Plain language, technically precise.
        - Sentence case headings. No hype adjectives (pristine, seamless, blazing fast, game
          changing).
        - Do not use em-dashes. Use commas, colons, or parentheses instead.
        - Skimmable: short paragraphs, descriptive headings, code carrying the teaching load.

        Before returning the article, self-check:
        - Is every API and signature real, or marked [VERIFY]?
        - Does every code block run as shown, or note its omissions?
        - Is the length within 1,500 to 2,500 words without padding?
        - Is each non-obvious claim either common knowledge or attributed to a named source?

        Output format: GitHub-flavored Markdown. Do not include fake links.
        """;

    public static string BuildPrompt(
        ArticleGenerationRequest request,
        IReadOnlyCollection<ScoredAffiliateOfferView>? scoredOffers = null,
        IReadOnlyCollection<ExistingArticleLink>? existingArticles = null,
        string? seriesContext = null)
    {
        var affiliatePromptBlock = BuildAffiliateOfferPromptContext(scoredOffers ?? Array.Empty<ScoredAffiliateOfferView>());
        var internalLinkPromptBlock = BuildInternalLinkPromptContext(existingArticles ?? Array.Empty<ExistingArticleLink>());

        return $$"""
        Write the how-to guide described below, following all rules already given.

        - Topic: {{request.Topic}}
        - Target audience: {{request.TargetAudience}}
        - Primary SEO keyword: {{request.PrimaryKeyword}}
        - Secondary keywords: {{request.SecondaryKeywords}}
        - Primary language/framework for code examples: C#, .NET, ASP.NET Core, or Blazor as the topic requires
        - If affiliate placeholders are provided below, preserve them exactly (do not rename tokens)

        {{affiliatePromptBlock}}
        {{internalLinkPromptBlock}}
        {{seriesContext}}
        """;
    }

    private async Task<string> BuildSeriesPromptContextAsync(
        Guid? seriesId,
        CancellationToken cancellationToken,
        int? beforeSeriesOrder = null,
        Guid? excludeDraftId = null)
    {
        if (seriesId is null) return string.Empty;
        var series = await db.SeoArticleSeries.AsNoTracking().FirstOrDefaultAsync(x => x.Id == seriesId, cancellationToken);
        if (series is null) throw new InvalidOperationException("The selected article series no longer exists.");
        var query = db.SeoArticleDrafts.AsNoTracking()
            .Where(x => x.SeriesId == seriesId);
        if (excludeDraftId is { } excludedId)
        {
            query = query.Where(x => x.Id != excludedId);
        }
        if (beforeSeriesOrder is { } maxOrder)
        {
            query = query.Where(x => x.SeriesOrder != null && x.SeriesOrder < maxOrder);
        }
        var prior = await query
            .OrderBy(x => x.SeriesOrder)
            .Select(x => new { x.SeriesOrder, x.Title, x.ArticleMarkdown })
            .ToListAsync(cancellationToken);
        var installments = prior.Count == 0
            ? "This is the first installment. Establish the foundation and leave a natural path for a follow-up."
            : "Earlier installments:\n" + string.Join("\n\n", prior.Select(x =>
                $"Part {x.SeriesOrder}: {x.Title}\n{x.ArticleMarkdown[..Math.Min(x.ArticleMarkdown.Length, 1800)]}"));
        return $"""

        This article belongs to the ordered series "{series.Title}".
        Series promise: {series.Premise}
        {installments}

        Build on the earlier installments instead of repeating them. Briefly orient a new reader,
        then advance the series with new depth. Refer back to relevant earlier parts by title and
        end with a clear bridge to what the next installment could cover.
        """;
    }

    public static string CreateSlug(string value)
    {
        var allowed = value
            .Trim()
            .ToLowerInvariant()
            .Where(character => char.IsLetterOrDigit(character) || char.IsWhiteSpace(character) || character == '-')
            .ToArray();

        return string.Join(
            '-',
            new string(allowed).Split(' ', StringSplitOptions.RemoveEmptyEntries));
    }

    private async Task<ArticleGenerationResult?> ApplyDecisionAsync(
        DraftDecisionRequest request,
        string status,
        string workflowEventType,
        CancellationToken cancellationToken)
    {
        var draft = await db.SeoArticleDrafts.FirstOrDefaultAsync(x => x.Id == request.DraftId, cancellationToken);
        if (draft is null)
        {
            return null;
        }

        draft.Status = status;
        draft.UpdatedAt = DateTimeOffset.UtcNow;
        draft.UpdatedBy = request.PerformedBy;
        draft.RequestedModifications = request.Notes.Trim();

        if (status == SeoArticleDraftStatuses.Approved)
        {
            draft.ApprovedAt = DateTimeOffset.UtcNow;
            draft.RejectedAt = null;
        }
        else if (status == SeoArticleDraftStatuses.Rejected)
        {
            draft.RejectedAt = DateTimeOffset.UtcNow;
        }

        db.SeoArticleWorkflowEvents.Add(new SeoArticleWorkflowEvent
        {
            SeoArticleDraftId = draft.Id,
            EventType = workflowEventType,
            Notes = string.IsNullOrWhiteSpace(request.Notes)
                ? $"Draft marked as {status}."
                : request.Notes.Trim(),
            CreatedBy = request.PerformedBy
        });

        await db.SaveChangesAsync(cancellationToken);

        return await GetDraftAsync(draft.Id, cancellationToken);
    }

    private static string BuildMetaTitle(string topic)
    {
        var cleanTopic = topic.Trim();

        return cleanTopic.Length <= 60
            ? cleanTopic
            : cleanTopic[..60].Trim();
    }

    private static string BuildMetaDescription(ArticleGenerationRequest request)
    {
        var description = $"Learn {request.Topic.Trim()} with practical C# guidance, clean architecture thinking, and real-world .NET development advice.";

        return description.Length <= 155
            ? description
            : description[..155].Trim();
    }

    private static string BuildKeywords(ArticleGenerationRequest request)
    {
        return string.Join(", ",
            new[]
            {
                request.PrimaryKeyword,
                request.SecondaryKeywords,
                "C#",
                ".NET",
                "ASP.NET Core",
                "Blazor"
            }.Where(value => !string.IsNullOrWhiteSpace(value)));
    }

    private static string BuildDefaultChecklist(string primaryKeyword, string secondaryKeywords) => $"""
        - Primary keyword: {primaryKeyword}
        - Secondary keywords: {secondaryKeywords}
        - Title clearly reflects the core message.
        - Code snippets are short, focused, and formatted as GitHub-flavored Markdown.
        - Code examples follow modern C# naming conventions.
        - Any claims requiring support are checked against Microsoft Learn or official docs before publishing.
        - Article has a hook, body, conclusion, and references section.
        - Estimated reading time stays under 8-10 minutes unless intentionally marked as a deep-dive.
        """;

    private static string ExtractSection(string markdown, string heading)
    {
        var start = markdown.IndexOf(heading, StringComparison.OrdinalIgnoreCase);

        if (start < 0)
        {
            return string.Empty;
        }

        var next = markdown.IndexOf("\n## ", start + heading.Length, StringComparison.OrdinalIgnoreCase);

        return next < 0
            ? markdown[start..].Trim()
            : markdown[start..next].Trim();
    }

    private static string BuildAffiliateOfferPromptContext(IReadOnlyCollection<ScoredAffiliateOfferView> scoredOffers)
    {
        if (scoredOffers.Count == 0)
        {
            return $"Affiliate placeholders to include exactly as written:\n- {AffiliateSlotTokens[0]}\n- {AffiliateSlotTokens[1]}\n- {AffiliateSlotTokens[2]}";
        }

        var offerLines = scoredOffers
            .Select((offer, index) => $"- Offer {index + 1}: {offer.AdvertiserName} (ID: {offer.AdvertiserId}, Category: {offer.Category}, URL: {offer.TrackingUrl})")
            .ToArray();

        return $"CJ affiliate offers you may reference:\n{string.Join("\n", offerLines)}\n\nAffiliate placeholders to include exactly as written:\n- {AffiliateSlotTokens[0]}\n- {AffiliateSlotTokens[1]}\n- {AffiliateSlotTokens[2]}";
    }

    private static string BuildInternalLinkPromptContext(IReadOnlyCollection<ExistingArticleLink> existingArticles)
    {
        if (existingArticles.Count == 0)
        {
            return string.Empty;
        }

        var articleLines = existingArticles.Select(a => $"- {a.Title} — /blog/{a.Slug}").ToArray();
        return $"""
            Existing published articles on this site you may link to when genuinely relevant to the topic (Markdown link, using the exact URL shown - never invent a slug that isn't listed here, and don't force a link where none of these truly relate):
            {string.Join("\n", articleLines)}
            """;
    }

    private static string EnsureAffiliatePlaceholders(string markdown)
    {
        var result = markdown.Trim();

        foreach (var token in AffiliateSlotTokens)
        {
            if (!result.Contains(token, StringComparison.Ordinal))
            {
                result += $"\n\n{token}";
            }
        }

        return result;
    }

    private static IReadOnlyList<SeoArticleAffiliatePlacement> BuildAffiliatePlacements(
        Guid draftId,
        IReadOnlyList<ScoredAffiliateOfferView> scoredOffers)
    {
        var placements = new List<SeoArticleAffiliatePlacement>();

        for (var i = 0; i < AffiliateSlotTokens.Length && i < scoredOffers.Count; i += 1)
        {
            var offer = scoredOffers[i];

            placements.Add(new SeoArticleAffiliatePlacement
            {
                SeoArticleDraftId = draftId,
                SlotToken = AffiliateSlotTokens[i],
                AdvertiserId = offer.AdvertiserId,
                AdvertiserName = offer.AdvertiserName,
                LinkName = offer.LinkName,
                Category = offer.Category,
                TrackingUrl = offer.TrackingUrl,
                ImageUrl = offer.ImageUrl,
                CallToActionText = "Explore Offer",
                SortOrder = i + 1,
                CreatedBy = "content-studio"
            });
        }

        return placements;
    }

    private static string RenderAffiliatePlacements(string markdown, IReadOnlyList<ArticleAffiliatePlacementView> placements)
    {
        var markup = placements
            .Select(placement => new ArticleMarkdownRenderer.AffiliatePlacementMarkup(
                SlotToken: placement.SlotToken,
                AdvertiserName: placement.AdvertiserName,
                Category: placement.Category,
                TrackingUrl: placement.TrackingUrl,
                CallToActionText: placement.CallToActionText,
                LinkName: placement.LinkName,
                ImageUrl: placement.ImageUrl))
            .ToArray();

        return ArticleMarkdownRenderer.Render(markdown, markup);
    }

    private static ArticleGenerationResult MapDraft(
        SeoArticleDraft draft,
        IReadOnlyDictionary<string, (int Impressions, int Clicks, double CurrentCtr7Day, double PreviousCtr7Day, double Delta7Day)>? metricsBySlot = null,
        string authorName = ContentStudioOptions.DefaultAuthorName,
        string siteBaseUrl = ContentStudioOptions.DefaultSiteBaseUrl,
        IReadOnlyCollection<SeoArticleWorkflowEvent>? workflowEvents = null)
    {
        var events = workflowEvents ?? draft.WorkflowEvents.ToArray();
        var metrics = metricsBySlot ?? new Dictionary<string, (int Impressions, int Clicks, double CurrentCtr7Day, double PreviousCtr7Day, double Delta7Day)>(StringComparer.Ordinal);
        var placements = draft.AffiliatePlacements
            .OrderBy(x => x.SortOrder)
            .Select(x =>
            {
                var interaction = metrics.TryGetValue(x.SlotToken, out var values)
                    ? values
                    : (Impressions: 0, Clicks: 0, CurrentCtr7Day: 0d, PreviousCtr7Day: 0d, Delta7Day: 0d);

                var ctr = CalculateCtr(interaction.Clicks, interaction.Impressions);

                return new ArticleAffiliatePlacementView
                {
                    SlotToken = x.SlotToken,
                    AdvertiserId = x.AdvertiserId,
                    AdvertiserName = x.AdvertiserName,
                    LinkName = x.LinkName,
                    Category = x.Category,
                    TrackingUrl = x.TrackingUrl,
                    ImageUrl = x.ImageUrl,
                    CallToActionText = x.CallToActionText,
                    SortOrder = x.SortOrder,
                    Impressions = interaction.Impressions,
                    Clicks = interaction.Clicks,
                    ClickThroughRate = ctr,
                    Current7DayClickThroughRate = interaction.CurrentCtr7Day,
                    Previous7DayClickThroughRate = interaction.PreviousCtr7Day,
                    ClickThroughRateDelta7Day = interaction.Delta7Day
                };
            })
            .ToArray();

        var renderedMarkdown = RenderAffiliatePlacements(draft.ArticleMarkdown, placements);

        return new ArticleGenerationResult
        {
            DraftId = draft.Id,
            SeriesId = draft.SeriesId,
            SeriesTitle = draft.Series?.Title ?? string.Empty,
            SeriesOrder = draft.SeriesOrder,
            Topic = draft.Topic,
            TargetAudience = draft.TargetAudience,
            PrimaryKeyword = draft.PrimaryKeyword,
            SecondaryKeywords = draft.SecondaryKeywords,
            Title = draft.Title,
            Slug = draft.Slug,
            Author = authorName,
            Markdown = draft.ArticleMarkdown,
            RenderedMarkdown = renderedMarkdown,
            PublishMarkdown = renderedMarkdown,
            MetaTitle = BuildMetaTitle(draft.Title),
            MetaDescription = draft.MetaDescription,
            Keywords = BuildKeywords(new ArticleGenerationRequest
            {
                Topic = draft.Topic,
                TargetAudience = draft.TargetAudience,
                PrimaryKeyword = draft.PrimaryKeyword,
                SecondaryKeywords = draft.SecondaryKeywords
            }),
            CanonicalUrl = $"{siteBaseUrl}/blog/{draft.Slug}",
            Status = draft.Status,
            SourceNotes = draft.SourceNotesMarkdown,
            RequestedModifications = draft.RequestedModifications,
            RevisionNumber = draft.RevisionNumber,
            CreatedAt = draft.CreatedAt,
            UpdatedAt = draft.UpdatedAt,
            ApprovedAt = draft.ApprovedAt,
            RejectedAt = draft.RejectedAt,
            AffiliatePlacements = placements,
            HeroImage = new ArticleHeroImagePreview
            {
                AltText = draft.HeroImageAltText,
                DataUri = draft.HeroImageDataUri,
                Caption = draft.HeroImageCaption,
                Prompt = draft.HeroImagePrompt,
                IsGeneratedByOllama = draft.IsHeroImageGeneratedByOllama,
                ConfiguredModel = draft.HeroImageConfiguredModel,
            },
            WorkflowHistory = events
                .OrderByDescending(x => x.CreatedAt)
                .Select(x => new ContentStudioWorkflowEntry
                {
                    EventType = x.EventType,
                    Notes = x.Notes,
                    PerformedBy = x.CreatedBy,
                    OccurredAt = x.CreatedAt
                })
                .ToArray()
        };
    }

    public async Task<bool> DeleteDraftAsync(Guid draftId, CancellationToken cancellationToken = default)
    {
        var draft = await db.SeoArticleDrafts
            .Include(x => x.AffiliatePlacements)
            .Include(x => x.WorkflowEvents)
            .FirstOrDefaultAsync(x => x.Id == draftId, cancellationToken);

        if (draft is null) return false;

        var interactions = await db.SeoArticleAffiliateInteractions
            .Where(x => x.SeoArticleDraftId == draftId)
            .ToListAsync(cancellationToken);

        db.SeoArticleAffiliateInteractions.RemoveRange(interactions);
        db.SeoArticleDrafts.Remove(draft);
        await db.SaveChangesAsync(cancellationToken);
        return true;
    }

    private async Task RecordDraftImpressionsAsync(IAppDbContext context, Guid draftId, string performedBy, CancellationToken cancellationToken)
    {
        var placements = await context.SeoArticleAffiliatePlacements
            .AsNoTracking()
            .Where(x => x.SeoArticleDraftId == draftId)
            .Select(x => new { x.SeoArticleDraftId, x.SlotToken, x.AdvertiserId })
            .ToListAsync(cancellationToken);

        if (placements.Count == 0)
        {
            return;
        }

        foreach (var placement in placements)
        {
            context.SeoArticleAffiliateInteractions.Add(new SeoArticleAffiliateInteraction
            {
                SeoArticleDraftId = placement.SeoArticleDraftId,
                SlotToken = placement.SlotToken,
                AdvertiserId = placement.AdvertiserId,
                EventType = AffiliateInteractionEventTypes.Impression,
                CreatedBy = performedBy
            });
        }

        await context.SaveChangesAsync(cancellationToken);
    }

    private static double CalculateCtr(int clicks, int impressions)
    {
        return impressions == 0
            ? 0
            : (double)clicks / impressions;
    }

    private async Task<SeoArticleDraft?> LoadDraftSnapshotAsync(IAppDbContext context, Guid draftId, CancellationToken cancellationToken)
    {
        return await context.SeoArticleDrafts
            .AsNoTracking()
            .Include(x => x.AffiliatePlacements)
            .Include(x => x.WorkflowEvents)
            .Include(x => x.Series)
            .FirstOrDefaultAsync(x => x.Id == draftId, cancellationToken);
    }

    private static void AddRevisionSnapshot(
        IAppDbContext context,
        SeoArticleDraft draft,
        int versionNumber,
        string changeType,
        string notes,
        string performedBy)
    {
        context.SeoArticleDraftRevisions.Add(new SeoArticleDraftRevision
        {
            SeoArticleDraftId = draft.Id,
            VersionNumber = versionNumber,
            ArticleMarkdown = draft.ArticleMarkdown,
            OutlineMarkdown = draft.OutlineMarkdown,
            ChangeType = changeType,
            Notes = notes,
            CreatedBy = performedBy
        });
    }

    private static async Task<int> PrepareNextRevisionNumberAsync(
        IAppDbContext context,
        SeoArticleDraft draft,
        CancellationToken cancellationToken)
    {
        var latestVersion = await context.SeoArticleDraftRevisions
            .Where(x => x.SeoArticleDraftId == draft.Id)
            .Select(x => (int?)x.VersionNumber)
            .MaxAsync(cancellationToken);

        if (latestVersion is not null)
        {
            return latestVersion.Value + 1;
        }

        context.SeoArticleDraftRevisions.Add(new SeoArticleDraftRevision
        {
            SeoArticleDraftId = draft.Id,
            VersionNumber = 0,
            ArticleMarkdown = draft.ArticleMarkdown,
            OutlineMarkdown = draft.OutlineMarkdown,
            ChangeType = "Baseline",
            Notes = "Baseline captured before the first versioned edit.",
            CreatedAt = draft.UpdatedAt ?? draft.CreatedAt,
            CreatedBy = draft.UpdatedBy ?? draft.CreatedBy
        });
        return 1;
    }

    public static IReadOnlyList<ContentStudioDiffLine> BuildLineDiff(string before, string after)
    {
        var beforeLines = before.Replace("\r\n", "\n", StringComparison.Ordinal).Split('\n');
        var afterLines = after.Replace("\r\n", "\n", StringComparison.Ordinal).Split('\n');
        var lengths = new int[beforeLines.Length + 1, afterLines.Length + 1];

        for (var beforeIndex = beforeLines.Length - 1; beforeIndex >= 0; beforeIndex--)
        {
            for (var afterIndex = afterLines.Length - 1; afterIndex >= 0; afterIndex--)
            {
                lengths[beforeIndex, afterIndex] = string.Equals(beforeLines[beforeIndex], afterLines[afterIndex], StringComparison.Ordinal)
                    ? lengths[beforeIndex + 1, afterIndex + 1] + 1
                    : Math.Max(lengths[beforeIndex + 1, afterIndex], lengths[beforeIndex, afterIndex + 1]);
            }
        }

        var result = new List<ContentStudioDiffLine>();
        var i = 0;
        var j = 0;
        while (i < beforeLines.Length && j < afterLines.Length)
        {
            if (string.Equals(beforeLines[i], afterLines[j], StringComparison.Ordinal))
            {
                result.Add(new ContentStudioDiffLine { Kind = "unchanged", Text = beforeLines[i] });
                i++;
                j++;
            }
            else if (lengths[i + 1, j] >= lengths[i, j + 1])
            {
                result.Add(new ContentStudioDiffLine { Kind = "removed", Text = beforeLines[i++] });
            }
            else
            {
                result.Add(new ContentStudioDiffLine { Kind = "added", Text = afterLines[j++] });
            }
        }

        while (i < beforeLines.Length)
        {
            result.Add(new ContentStudioDiffLine { Kind = "removed", Text = beforeLines[i++] });
        }

        while (j < afterLines.Length)
        {
            result.Add(new ContentStudioDiffLine { Kind = "added", Text = afterLines[j++] });
        }

        return result;
    }

    private async Task<string> GetEffectiveModelAsync(CancellationToken cancellationToken)
    {
        var settings = await siteSettingsService.GetSettingsAsync(cancellationToken);
        if (!string.IsNullOrWhiteSpace(settings.OllamaModelOverride))
        {
            return settings.OllamaModelOverride;
        }

        return string.IsNullOrWhiteSpace(options.Value.Model)
            ? ContentStudioOptions.DefaultModel
            : options.Value.Model;
    }

    // Unlike GetEffectiveModelAsync, there's no safe app-wide default image-generation
    // model to fall back to (an arbitrary text model can't generate images), so an unset
    // override means "not configured" rather than "use the default."
    private async Task<string?> GetEffectiveImageModelAsync(CancellationToken cancellationToken)
    {
        var settings = await siteSettingsService.GetSettingsAsync(cancellationToken);
        return string.IsNullOrWhiteSpace(settings.HeroImageModelOverride) ? null : settings.HeroImageModelOverride;
    }

    private async Task<TimeSpan> GetEffectiveTimeoutAsync(CancellationToken cancellationToken)
    {
        var settings = await siteSettingsService.GetSettingsAsync(cancellationToken);
        var minutes = settings.OllamaTimeoutMinutesOverride
            ?? (options.Value.GenerationTimeoutMinutes <= 0
                ? ContentStudioOptions.DefaultGenerationTimeoutMinutes
                : options.Value.GenerationTimeoutMinutes);

        return TimeSpan.FromMinutes(minutes);
    }

    private string GetAuthorName()
    {
        var configured = options.Value.AuthorName?.Trim();
        return string.IsNullOrWhiteSpace(configured)
            ? ContentStudioOptions.DefaultAuthorName
            : configured;
    }

    private string GetSiteBaseUrl()
    {
        var configured = options.Value.SiteBaseUrl?.Trim();
        return string.IsNullOrWhiteSpace(configured)
            ? ContentStudioOptions.DefaultSiteBaseUrl
            : configured.TrimEnd('/');
    }
}
