using System.Runtime.CompilerServices;
using System.Text;
using System.Text.RegularExpressions;
using GwsBusinessSuite.Application.Abstractions;
using GwsBusinessSuite.Application.AffiliateSuggestions;
using GwsBusinessSuite.Application.Articles;
using GwsBusinessSuite.Application.CmsBuilder;
using GwsBusinessSuite.Application.Growth;
using GwsBusinessSuite.Application.Settings;
using GwsBusinessSuite.Domain.Entities;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;

namespace GwsBusinessSuite.Application.ContentStudio;

public sealed partial class ContentStudioService(
    IAppDbContext db,
    IAppDbContextFactory dbContextFactory,
    IOllamaService ollama,
    IAffiliateOfferScoringService offerScoringService,
    IAffiliateSuggestionService affiliateSuggestionService,
    ISiteSettingsService siteSettingsService,
    IOptions<ContentStudioOptions> options,
    ILogger<ContentStudioService> logger,
    IOptions<ServerAiOptions>? serverAi = null,
    IArticleFactCheckService? factChecker = null,
    IMediaLibraryService? mediaLibrary = null,
    IOllamaWebSearchService? webSearch = null,
    HttpClient? linkCheckHttp = null,
    ISocialPublishingService? socialPublishingService = null) : IContentStudioService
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
                ScheduledPublishAt = x.ScheduledPublishAt,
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
            DefaultCadenceDays = series.DefaultCadenceDays > 0 ? series.DefaultCadenceDays : 3,
            Plan = ContentStudioJson.Deserialize<SeriesPlan>(series.SeriesBibleJson),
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
                SeriesOrder = x.SeriesOrder,
                ScheduledPublishAt = x.ScheduledPublishAt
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
        var model = await GetEffectiveModelAsync(cancellationToken);
        var editorialLearning = await BuildEditorialLearningPromptContextAsync(request, model, cancellationToken);
        var prompt = BuildPrompt(request, scoredOffers, existingArticles,
            await BuildSeriesPromptContextAsync(request.SeriesId, cancellationToken), editorialLearning);
        var timeout = await GetEffectiveTimeoutAsync(cancellationToken);

        logger.LogInformation(
            "Generating Content Studio draft for topic '{Topic}' using Ollama model '{Model}'.",
            request.Topic,
            model);

        using var timeoutCts = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        timeoutCts.CancelAfter(timeout);
        var markdown = (await ollama.GenerateAsync(model, BuildSystemPrompt(), prompt, timeoutCts.Token)).Trim();

        if (string.IsNullOrWhiteSpace(markdown))
        {
            logger.LogWarning("Ollama returned an empty draft for topic '{Topic}'.", request.Topic);
            throw new InvalidOperationException("SentinelGPT returned an empty draft. Try again or switch models.");
        }

        var firstPassReport = GeneratedCodeVerifier.Verify(markdown);
        var repairModel = !string.IsNullOrWhiteSpace(request.CoderModel) ? request.CoderModel.Trim() : model;
        markdown = await CompileAndRepairAsync(ollama, repairModel, markdown, timeoutCts.Token);

        var (saved, _) = await PersistGeneratedDraftAsync(
            request, markdown, scoredOffers, existingArticles, model, repairModel,
            firstPassReport.IsClean, firstPassReport.Problems.Count, cancellationToken);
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
        var model = string.IsNullOrWhiteSpace(modelOverride)
            ? await GetEffectiveModelAsync(cancellationToken)
            : modelOverride.Trim();
        var editorialLearning = await BuildEditorialLearningPromptContextAsync(request, model, cancellationToken);
        var prompt = BuildPrompt(request, scoredOffers, existingArticles,
            await BuildSeriesPromptContextAsync(request.SeriesId, cancellationToken), editorialLearning);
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
        var repairModel = !string.IsNullOrWhiteSpace(request.CoderModel) ? request.CoderModel.Trim() : model;
        if (!verified.IsClean)
        {
            yield return new ContentStudioGenerationChunk(
                $"\n\n_Checking code… {verified.Problems.Count} compile error(s) found, running surgical repair on {repairModel}._\n", null);
            markdown = await CompileAndRepairAsync(modelRuntime, repairModel, markdown, timeoutCts.Token);
        }

        if (factChecker is not null)
        {
            yield return new ContentStudioGenerationChunk(
                "\n\n_Checking factual claims against retrieved sources…_\n", null);
        }

        var (saved, flaggedClaimCount) = await PersistGeneratedDraftAsync(
            request, markdown, scoredOffers, existingArticles, model, repairModel,
            verified.IsClean, verified.Problems.Count, cancellationToken);
        yield return new ContentStudioGenerationChunk(null, saved, flaggedClaimCount);
    }

    // Shared by GenerateArticleAsync and GenerateArticleStreamAsync so both persist identically
    // (including [VERIFY:...] extraction and post-generation verification below) regardless of
    // which path produced the markdown.
    private async Task<(ArticleGenerationResult Saved, int FlaggedClaimCount)> PersistGeneratedDraftAsync(
        ArticleGenerationRequest request,
        string markdown,
        IReadOnlyList<ScoredAffiliateOfferView> scoredOffers,
        IReadOnlyList<ExistingArticleLink> existingArticles,
        string writerModel,
        string coderModel,
        bool firstPassRoslynClean,
        int firstPassRoslynErrorCount,
        CancellationToken cancellationToken)
    {
        var markdownWithAffiliateSlots = EnsureAffiliatePlaceholders(markdown);
        var slug = CreateSlug(request.Topic);
        var title = request.Topic.Trim();

        var (sourceNotes, flaggedClaimCount, initialClaims) = await BuildSourceNotesWithFindingsAsync(
            markdownWithAffiliateSlots, request.Topic, cancellationToken);

        var publishedSlugs = existingArticles
            .Select(a => a.Slug)
            .ToHashSet(StringComparer.OrdinalIgnoreCase);
        var initialCodeReport = GeneratedCodeVerifier.Verify(markdownWithAffiliateSlots);
        var initialScorecard = ContentStudioVerificationEngine.BuildScorecard(
            title, request.PrimaryKeyword, markdownWithAffiliateSlots, initialCodeReport);
        var initialVerification = await ContentStudioVerificationEngine.VerifyAsync(
            title,
            request.PrimaryKeyword,
            markdownWithAffiliateSlots,
            publishedSlugs,
            localModelRuntime: null,
            modelName: null,
            webSearch: null,
            fallbackFactChecker: null,
            linkHttpClient: null,
            cancellationToken);
        if (initialClaims.Count > 0)
        {
            initialVerification = new ArticleVerificationReport
            {
                VerifiedAt = initialVerification.VerifiedAt,
                CodeBlocksChecked = initialVerification.CodeBlocksChecked,
                CodeBlocksPassed = initialVerification.CodeBlocksPassed,
                CodeBlocks = initialVerification.CodeBlocks,
                Claims = initialClaims,
                Links = initialVerification.Links,
                Scorecard = initialVerification.Scorecard,
                ReadyToPublish = initialVerification.ReadyToPublish &&
                    !initialClaims.Any(c => c.Verdict is "Contradicted" or "NeedsRevision"),
                BlockingIssues = initialVerification.BlockingIssues,
                Warnings = initialVerification.Warnings
            };
        }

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
            EstimatedReadingTime = $"{initialScorecard.EstimatedMinutes} min",
            OutlineMarkdown = ExtractSection(markdownWithAffiliateSlots, "## Outline"),
            ArticleMarkdown = markdownWithAffiliateSlots,
            SeoChecklistMarkdown = BuildDefaultChecklist(request.PrimaryKeyword, request.SecondaryKeywords),
            SourceNotesMarkdown = sourceNotes,
            ResearchContextJson = request.ResearchContext is null ? string.Empty : ContentStudioJson.Serialize(request.ResearchContext),
            VerificationReportJson = ContentStudioJson.Serialize(initialVerification),
            IncludeSourceBasisOnPublish = request.IncludeSourceBasisOnPublish,
            WriterModelUsed = writerModel,
            InitialRoslynPassed = firstPassRoslynClean,
            InitialMarkdownSnapshot = markdownWithAffiliateSlots,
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
        freshContext.ContentStudioModelOutcomes.Add(new ContentStudioModelOutcome
        {
            DraftId = draft.Id,
            ModelName = writerModel,
            CoderModelName = coderModel,
            TopicCategory = ClassifyTopicCategory(request.Topic, request.PrimaryKeyword),
            FirstPassRoslynClean = firstPassRoslynClean,
            RoslynErrorCount = firstPassRoslynErrorCount,
            SeoScore = initialScorecard.OverallScore,
            ClaimPassRate = initialClaims.Count == 0
                ? 1.0
                : (double)initialClaims.Count(c => string.Equals(c.Verdict, "Supported", StringComparison.OrdinalIgnoreCase)) / initialClaims.Count,
            EditDistanceRatio = 0.0,
            RevisionCount = 0,
            OutcomeStatus = ContentStudioOutcomeStatuses.Pending,
            CreatedBy = "content-studio"
        });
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
        var (notes, count, _) = await BuildSourceNotesWithFindingsAsync(markdownWithAffiliateSlots, topic, cancellationToken);
        return (notes, count);
    }

    private async Task<(string SourceNotes, int ReviewItemCount, IReadOnlyList<ArticleFactCheckFinding> Findings)> BuildSourceNotesWithFindingsAsync(
        string markdownWithAffiliateSlots,
        string topic,
        CancellationToken cancellationToken)
    {
        var findings = new List<ArticleFactCheckFinding>();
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
                findings.AddRange(check.Findings);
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

        return (sourceNotes, reviewItemCount, findings);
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
        var draft = await db.SeoArticleDrafts.AsNoTracking().FirstOrDefaultAsync(x => x.Id == request.DraftId, cancellationToken);
        if (draft is null)
        {
            return null;
        }

        var revisionNotes = request.RequestedModifications.Trim();
        if (string.IsNullOrWhiteSpace(revisionNotes))
        {
            throw new ArgumentException("Revision request cannot be empty.", nameof(request));
        }

        var researchContext = ContentStudioJson.Deserialize<ArticleResearchContext>(draft.ResearchContextJson);
        var baseMarkdown = !string.IsNullOrWhiteSpace(request.CurrentMarkdownOverride)
            ? request.CurrentMarkdownOverride.Trim()
            : draft.ArticleMarkdown;

        var baseRequest = new ArticleGenerationRequest
        {
            SeriesId = draft.SeriesId,
            Topic = draft.Topic,
            TargetAudience = draft.TargetAudience,
            PrimaryKeyword = draft.PrimaryKeyword,
            SecondaryKeywords = draft.SecondaryKeywords,
            ResearchContext = researchContext
        };

        var scoredOffers = await offerScoringService.ScoreOffersAsync(baseRequest, maxOffers: AffiliateSlotTokens.Length, cancellationToken);
        var existingArticles = await GetExistingArticleLinksAsync(cancellationToken);
        var seriesContext = await BuildSeriesPromptContextAsync(draft.SeriesId, cancellationToken, draft.SeriesOrder, draft.Id);

        var configuredModel = string.IsNullOrWhiteSpace(modelOverride)
            ? await GetEffectiveModelAsync(cancellationToken)
            : modelOverride.Trim();
        var repairModel = !string.IsNullOrWhiteSpace(request.CoderModel)
            ? request.CoderModel.Trim()
            : configuredModel;
        var timeout = await GetEffectiveTimeoutAsync(cancellationToken);

        using var timeoutCts = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        timeoutCts.CancelAfter(timeout);

        string revisedMarkdown;
        var targetHeading = request.TargetSectionHeading?.Trim();
        var matchedSection = !string.IsNullOrWhiteSpace(targetHeading)
            ? ExtractMarkdownSections(baseMarkdown).FirstOrDefault(s =>
                string.Equals(s.Heading, targetHeading, StringComparison.OrdinalIgnoreCase))
            : null;

        if (matchedSection is not null)
        {
            // Fast surgical section-targeted modification: send ONLY the selected ## section so
            // untouched sections, inline images, and affiliate tokens cannot be mangled.
            var sectionSystemPrompt = """
                You are a senior C#/.NET technical editor performing a surgical revision on a single
                section of an existing developer reference guide.
                Apply ONLY the requested modification to this section. Preserve its exact `## ` heading
                unless the request explicitly asks to rename it. Never invent C#/.NET APIs or URLs.
                Return ONLY the revised Markdown for this single section (no extra commentary).
                """;
            var sectionPrompt = $"""
                Article title: {draft.Title}
                Primary SEO keyword: {draft.PrimaryKeyword}
                {BuildResearchPromptContext(researchContext)}

                Requested modification for section "## {matchedSection.Heading}":
                - {revisionNotes}

                Current section Markdown to edit in place:
                {matchedSection.Content}
                """;

            var revisedSection = (await modelRuntime.GenerateAsync(configuredModel, sectionSystemPrompt, sectionPrompt, timeoutCts.Token)).Trim();
            if (string.IsNullOrWhiteSpace(revisedSection))
            {
                throw new InvalidOperationException("SentinelGPT returned an empty section revision.");
            }

            revisedMarkdown = ReplaceMarkdownSection(baseMarkdown, matchedSection.Heading, revisedSection);
            revisedMarkdown = await CompileAndRepairAsync(modelRuntime, repairModel, revisedMarkdown, timeoutCts.Token);
        }
        else
        {
            // Full-article in-place revision: always pass the actual current draft markdown and
            // research context so untouched sections, inline images, and code stay intact.
            var revisionPrompt = BuildPrompt(baseRequest, scoredOffers, existingArticles, seriesContext) + $$$"""

                IMPORTANT — In-Place Revision Instructions:
                You are revising the existing article below, NOT starting over from scratch.
                - Apply the requested modifications cleanly and thoroughly.
                - Preserve all untouched sections, verified code examples, internal links, inline media links (`![...](/media/...)`), and `{{CJ_AD_SLOT_*}}` placeholders.
                - Return the complete revised Markdown article.

                Requested revisions:
                - {{{revisionNotes}}}

                Existing article Markdown to revise in place:
                ---
                {{{baseMarkdown}}}
                """;

            revisedMarkdown = (await modelRuntime.GenerateAsync(configuredModel, BuildSystemPrompt(), revisionPrompt, timeoutCts.Token)).Trim();
            if (!string.IsNullOrWhiteSpace(revisedMarkdown))
            {
                revisedMarkdown = PreserveInlineMediaLinks(baseMarkdown, revisedMarkdown);
                revisedMarkdown = await CompileAndRepairAsync(modelRuntime, repairModel, revisedMarkdown, timeoutCts.Token);
            }
        }

        if (string.IsNullOrWhiteSpace(revisedMarkdown))
        {
            throw new InvalidOperationException("SentinelGPT returned an empty revised draft.");
        }

        var revisedMarkdownWithAffiliateSlots = EnsureAffiliatePlaceholders(revisedMarkdown);
        var (revisedSourceNotes, _, revisedClaims) = await BuildSourceNotesWithFindingsAsync(revisedMarkdownWithAffiliateSlots, draft.Topic, cancellationToken);
        var publishedSlugs = existingArticles.Select(a => a.Slug).ToHashSet(StringComparer.OrdinalIgnoreCase);
        var revisedVerification = await ContentStudioVerificationEngine.VerifyAsync(
            draft.Title,
            draft.PrimaryKeyword,
            revisedMarkdownWithAffiliateSlots,
            publishedSlugs,
            localModelRuntime: null,
            modelName: null,
            webSearch: null,
            fallbackFactChecker: null,
            linkHttpClient: null,
            cancellationToken);
        if (revisedClaims.Count > 0)
        {
            revisedVerification = new ArticleVerificationReport
            {
                VerifiedAt = revisedVerification.VerifiedAt,
                CodeBlocksChecked = revisedVerification.CodeBlocksChecked,
                CodeBlocksPassed = revisedVerification.CodeBlocksPassed,
                CodeBlocks = revisedVerification.CodeBlocks,
                Claims = revisedClaims,
                Links = revisedVerification.Links,
                Scorecard = revisedVerification.Scorecard,
                ReadyToPublish = revisedVerification.ReadyToPublish &&
                    !revisedClaims.Any(c => c.Verdict is "Contradicted" or "NeedsRevision"),
                BlockingIssues = revisedVerification.BlockingIssues,
                Warnings = revisedVerification.Warnings
            };
        }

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
        freshDraft.VerificationReportJson = ContentStudioJson.Serialize(revisedVerification);
        if (revisedVerification.Scorecard is { } revisedScorecard)
        {
            freshDraft.EstimatedReadingTime = $"{revisedScorecard.EstimatedMinutes} min";
        }
        freshDraft.RequestedModifications = revisionNotes;
        freshDraft.Status = SeoArticleDraftStatuses.PendingReview;
        freshDraft.RevisionNumber += 1;
        freshDraft.UpdatedAt = DateTimeOffset.UtcNow;
        freshDraft.UpdatedBy = request.PerformedBy;

        var outcomeRow = (await freshContext.ContentStudioModelOutcomes
            .Where(x => x.DraftId == freshDraft.Id)
            .OrderBy(x => x.Id)
            .ToListAsync(cancellationToken))
            .OrderByDescending(x => x.CreatedAt)
            .FirstOrDefault();
        if (outcomeRow is not null)
        {
            outcomeRow.RevisionCount += 1;
            outcomeRow.SeoScore = revisedVerification.Scorecard?.OverallScore ?? outcomeRow.SeoScore;
            outcomeRow.UpdatedAt = DateTimeOffset.UtcNow;
        }

        if (request.SaveAsEditorialRule)
        {
            var scopePrefix = matchedSection is not null ? $"[{matchedSection.Heading}] " : string.Empty;
            freshContext.ContentStudioEditorialMemories.Add(new ContentStudioEditorialMemory
            {
                Kind = ContentStudioMemoryKinds.Rule,
                Title = $"{scopePrefix}{revisionNotes[..Math.Min(revisionNotes.Length, 64)]}",
                TopicTags = string.Join(", ", new[] { draft.PrimaryKeyword, draft.SecondaryKeywords }.Where(s => !string.IsNullOrWhiteSpace(s))),
                Content = revisionNotes,
                SourceModel = "RevisionFeedback",
                SourceDraftId = freshDraft.Id,
                QualityScore = 95,
                IsPinned = false,
                IsActive = true,
                CreatedBy = request.PerformedBy
            });
        }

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
        serverAi.EnsureHeavyAiAllowed(
            "Hero image generation",
            "Generate hero images directly on your Mac in the GWS Suite Mac app, or upload an image.");

        return await GenerateHeroImageCoreAsync(request, ollama, allowCallerModel: false, cancellationToken);
    }

    public Task<ArticleGenerationResult?> GenerateHeroImageAsync(
        DraftHeroImageGenerationRequest request,
        IOllamaService modelRuntime,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(modelRuntime);
        return GenerateHeroImageCoreAsync(request, modelRuntime, allowCallerModel: true, cancellationToken);
    }

    private async Task<ArticleGenerationResult?> GenerateHeroImageCoreAsync(
        DraftHeroImageGenerationRequest request,
        IOllamaService modelRuntime,
        bool allowCallerModel,
        CancellationToken cancellationToken)
    {
        var draft = await db.SeoArticleDrafts.AsNoTracking().FirstOrDefaultAsync(x => x.Id == request.DraftId, cancellationToken);
        if (draft is null)
        {
            return null;
        }

        var prompt = string.IsNullOrWhiteSpace(request.Prompt)
            ? (allowCallerModel ? BuildDefaultHeroImagePrompt(draft.Title, draft.PrimaryKeyword, request.StylePresetId) : draft.Title)
            : request.Prompt.Trim();
        if (string.IsNullOrWhiteSpace(prompt))
        {
            throw new ArgumentException("A prompt (or a draft title to fall back to) is required to generate a hero image.", nameof(request));
        }

        var configuredModel = allowCallerModel && !string.IsNullOrWhiteSpace(request.Model)
            ? request.Model.Trim()
            : await GetEffectiveImageModelAsync(cancellationToken);
        if (string.IsNullOrWhiteSpace(configuredModel))
        {
            throw new InvalidOperationException("No hero image model is selected or configured. Select a local Mac image model (e.g. mflux/flux2-klein-4b or x/z-image-turbo:latest) or set one in Settings > SentinelGPT.");
        }

        var timeout = await GetEffectiveTimeoutAsync(cancellationToken);
        var imageOptions = request.Width.HasValue || request.Height.HasValue || request.Steps.HasValue || request.Seed.HasValue
            ? new OllamaImageOptions(
                request.Width,
                request.Height,
                request.Steps ?? ContentStudioModelRouter.RecommendedStepsForImageModel(configuredModel),
                request.Seed)
            : (allowCallerModel
                ? new OllamaImageOptions(1344, 768, ContentStudioModelRouter.RecommendedStepsForImageModel(configuredModel), null)
                : null);

        using var timeoutCts = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        timeoutCts.CancelAfter(timeout);
        var imageBase64 = imageOptions is not null
            ? await modelRuntime.GenerateImageAsync(configuredModel, prompt, imageOptions, timeoutCts.Token)
            : await modelRuntime.GenerateImageAsync(configuredModel, prompt, timeoutCts.Token);
        if (string.IsNullOrWhiteSpace(imageBase64))
        {
            throw new InvalidOperationException("SentinelGPT returned no image data.");
        }

        var badgePosition = request.BrandStamp
            ? (request.BadgePosition ?? HeroBadgePosition.BottomRight)
            : HeroBadgePosition.None;

        string finalBase64;
        string finalMime;
        bool brandStamped;
        if (request.Width.HasValue || request.Height.HasValue || request.OptimizeAsJpeg || request.BadgePosition.HasValue)
        {
            var processed = ArticleImageBrandingService.ProcessHeroImageBase64(
                imageBase64,
                new HeroImagePostProcessOptions(
                    TargetWidth: request.Width ?? 1344,
                    TargetHeight: request.Height ?? 768,
                    BadgePosition: badgePosition,
                    EncodeAsJpeg: request.OptimizeAsJpeg,
                    JpegQuality: 90));
            finalBase64 = processed.Base64;
            finalMime = processed.MimeType;
            brandStamped = processed.BrandStamped;
        }
        else if (request.BrandStamp)
        {
            (finalBase64, brandStamped) = ArticleImageBrandingService.StampBrandBadgeBase64(imageBase64);
            finalMime = "image/png";
        }
        else
        {
            finalBase64 = ArticleImageBrandingService.StripDataUriPrefix(imageBase64);
            finalMime = "image/png";
            brandStamped = false;
        }

        await using var freshContext = await dbContextFactory.CreateDbContextAsync(cancellationToken);

        var freshDraft = await freshContext.SeoArticleDrafts.FirstOrDefaultAsync(x => x.Id == draft.Id, cancellationToken);
        if (freshDraft is null)
        {
            return null;
        }

        var dataUri = $"data:{finalMime};base64,{finalBase64}";
        freshDraft.HeroImageDataUri = dataUri;
        freshDraft.HeroImagePrompt = prompt;
        freshDraft.HeroImageAltText = freshDraft.Title;
        freshDraft.HeroImageProvider = configuredModel.StartsWith("mflux/", StringComparison.OrdinalIgnoreCase)
            ? "LocalMacMflux"
            : (allowCallerModel ? "LocalMacOllama" : "SentinelGPT");
        freshDraft.HeroImageConfiguredModel = configuredModel;
        freshDraft.IsHeroImageGeneratedByOllama = true;
        freshDraft.UpdatedAt = DateTimeOffset.UtcNow;
        freshDraft.UpdatedBy = request.PerformedBy;

        var assets = ContentStudioJson.Deserialize<List<ArticleVisualAsset>>(freshDraft.VisualAssetsJson) ?? [];
        assets.Insert(0, new ArticleVisualAsset
        {
            Kind = "Hero",
            Prompt = prompt,
            UrlOrDataUri = dataUri,
            AltText = freshDraft.Title,
            Model = configuredModel,
            BrandStamped = brandStamped,
            CreatedAt = DateTimeOffset.UtcNow
        });
        freshDraft.VisualAssetsJson = ContentStudioJson.Serialize(assets.Take(12).ToList());

        freshContext.SeoArticleWorkflowEvents.Add(new SeoArticleWorkflowEvent
        {
            SeoArticleDraftId = freshDraft.Id,
            EventType = SeoArticleWorkflowEventTypes.HeroImageRegenerated,
            Notes = $"Generated via {configuredModel}{(brandStamped ? " (brand badge stamped)" : "")}. Prompt: {prompt}",
            CreatedBy = request.PerformedBy
        });

        await freshContext.SaveChangesAsync(cancellationToken);

        return await GetDraftCoreAsync(freshContext, freshDraft.Id, cancellationToken);
    }

    public async Task<InlineImageGenerationResult?> GenerateInlineImageAsync(
        DraftInlineImageGenerationRequest request,
        IOllamaService modelRuntime,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(modelRuntime);
        ArgumentException.ThrowIfNullOrWhiteSpace(request.Prompt);

        var draft = await db.SeoArticleDrafts.AsNoTracking().FirstOrDefaultAsync(x => x.Id == request.DraftId, cancellationToken);
        if (draft is null)
        {
            return null;
        }

        var model = !string.IsNullOrWhiteSpace(request.Model)
            ? request.Model.Trim()
            : await GetEffectiveImageModelAsync(cancellationToken);
        if (string.IsNullOrWhiteSpace(model))
        {
            throw new InvalidOperationException("Select a local Mac image model (such as x/z-image-turbo:latest) before generating an inline illustration.");
        }

        var timeout = await GetEffectiveTimeoutAsync(cancellationToken);
        using var timeoutCts = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        timeoutCts.CancelAfter(timeout);

        var inlineOptions = new OllamaImageOptions(1152, 864, ContentStudioModelRouter.RecommendedStepsForImageModel(model), null);
        var rawBase64 = await modelRuntime.GenerateImageAsync(model, request.Prompt.Trim(), inlineOptions, timeoutCts.Token);
        if (string.IsNullOrWhiteSpace(rawBase64))
        {
            throw new InvalidOperationException("Image model returned no image data.");
        }

        var (finalBase64, brandStamped) = request.BrandStamp
            ? ArticleImageBrandingService.StampBrandBadgeBase64(rawBase64)
            : (rawBase64, false);

        var altText = string.IsNullOrWhiteSpace(request.AltText)
            ? $"{draft.Title} illustration"
            : request.AltText.Trim();

        var urlOrDataUri = $"data:image/png;base64,{finalBase64}";
        if (mediaLibrary is not null)
        {
            try
            {
                var bytes = Convert.FromBase64String(finalBase64);
                var safeSlug = string.IsNullOrWhiteSpace(draft.Slug) ? "article" : draft.Slug;
                var fileName = $"{safeSlug}-inline-{DateTimeOffset.UtcNow:yyyyMMddHHmmss}.png";
                var uploaded = await mediaLibrary.UploadAsync(fileName, bytes, altText, cancellationToken);
                urlOrDataUri = $"/media/{uploaded.Id}";
            }
            catch (Exception ex) when (ex is not OperationCanceledException)
            {
                logger.LogWarning(ex, "Inline image media library upload failed for draft {DraftId}; falling back to data URI.", draft.Id);
            }
        }

        var asset = new ArticleVisualAsset
        {
            Kind = "Inline",
            Prompt = request.Prompt.Trim(),
            UrlOrDataUri = urlOrDataUri,
            AltText = altText,
            Model = model,
            BrandStamped = brandStamped,
            CreatedAt = DateTimeOffset.UtcNow
        };

        await using var freshContext = await dbContextFactory.CreateDbContextAsync(cancellationToken);
        var freshDraft = await freshContext.SeoArticleDrafts.FirstOrDefaultAsync(x => x.Id == draft.Id, cancellationToken);
        if (freshDraft is null)
        {
            return null;
        }

        var existingAssets = ContentStudioJson.Deserialize<List<ArticleVisualAsset>>(freshDraft.VisualAssetsJson) ?? [];
        existingAssets.Add(asset);
        freshDraft.VisualAssetsJson = ContentStudioJson.Serialize(existingAssets.TakeLast(16).ToList());
        freshDraft.UpdatedAt = DateTimeOffset.UtcNow;
        freshDraft.UpdatedBy = request.PerformedBy;

        freshContext.SeoArticleWorkflowEvents.Add(new SeoArticleWorkflowEvent
        {
            SeoArticleDraftId = freshDraft.Id,
            EventType = SeoArticleWorkflowEventTypes.HeroImageRegenerated,
            Notes = $"Generated inline illustration via {model} ({urlOrDataUri}).",
            CreatedBy = request.PerformedBy
        });

        await freshContext.SaveChangesAsync(cancellationToken);
        var refreshed = await GetDraftCoreAsync(freshContext, freshDraft.Id, cancellationToken);
        var snippet = $"![{altText}]({urlOrDataUri})";
        return refreshed is null ? null : new InlineImageGenerationResult(asset, snippet, refreshed);
    }

    public async Task<ArticleVerificationReport?> VerifyDraftAsync(
        Guid draftId,
        IOllamaService? modelRuntime = null,
        string? modelOverride = null,
        CancellationToken cancellationToken = default)
    {
        await using var freshContext = await dbContextFactory.CreateDbContextAsync(cancellationToken);
        var draft = await freshContext.SeoArticleDrafts.FirstOrDefaultAsync(x => x.Id == draftId, cancellationToken);
        if (draft is null)
        {
            return null;
        }

        var slugs = (await freshContext.Articles
            .AsNoTracking()
            .Where(a => a.PublishedAt != null && a.TrashedAt == null)
            .Select(a => a.Slug)
            .ToListAsync(cancellationToken))
            .ToHashSet(StringComparer.OrdinalIgnoreCase);

        var effectiveModel = !string.IsNullOrWhiteSpace(modelOverride)
            ? modelOverride.Trim()
            : await GetEffectiveModelAsync(cancellationToken);

        var linkClient = linkCheckHttp;

        var report = await ContentStudioVerificationEngine.VerifyAsync(
            draft.Title,
            draft.PrimaryKeyword,
            draft.ArticleMarkdown,
            slugs,
            modelRuntime,
            effectiveModel,
            webSearch,
            factChecker,
            linkClient,
            cancellationToken);

        draft.VerificationReportJson = ContentStudioJson.Serialize(report);
        if (report.Scorecard is { } sc)
        {
            draft.EstimatedReadingTime = $"{sc.EstimatedMinutes} min";
        }

        var summaryLines = new List<string>
        {
            $"4-Layer Verification ({report.VerifiedAt.ToLocalTime():dd-MM-yy HH:mm}): {(report.ReadyToPublish ? "Ready to publish" : $"{report.BlockingIssues.Count} blocking issue(s)")} · SEO Reference Score {report.Scorecard?.OverallScore ?? 0}/100.",
            $"Code check: {report.CodeBlocksPassed}/{report.CodeBlocksChecked} C# block(s) compile cleanly."
        };
        if (report.Claims.Count > 0)
        {
            var supported = report.Claims.Count(c => string.Equals(c.Verdict, "Supported", StringComparison.OrdinalIgnoreCase));
            var review = report.Claims.Count - supported;
            summaryLines.Add($"Evidence check: {report.Claims.Count} claim(s) checked ({supported} supported, {review} need review).");
        }
        foreach (var blocker in report.BlockingIssues)
        {
            summaryLines.Add($"- BLOCKER: {blocker}");
        }
        draft.SourceNotesMarkdown = string.Join('\n', summaryLines);
        draft.UpdatedAt = DateTimeOffset.UtcNow;

        freshContext.SeoArticleWorkflowEvents.Add(new SeoArticleWorkflowEvent
        {
            SeoArticleDraftId = draft.Id,
            EventType = SeoArticleWorkflowEventTypes.ManuallyEdited,
            Notes = report.ReadyToPublish
                ? $"4-layer fact-check passed (Score {report.Scorecard?.OverallScore ?? 0}/100)."
                : $"4-layer fact-check found {report.BlockingIssues.Count} blocking issue(s).",
            CreatedBy = "content-studio-verifier"
        });

        await freshContext.SaveChangesAsync(cancellationToken);
        return report;
    }

    public async Task<ArticleGenerationResult?> FixClaimFromSourceAsync(
        Guid draftId,
        string claim,
        string sourceSummary,
        IOllamaService modelRuntime,
        string? modelOverride = null,
        string performedBy = "content-studio",
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(modelRuntime);
        ArgumentException.ThrowIfNullOrWhiteSpace(claim);

        var draft = await db.SeoArticleDrafts.AsNoTracking().FirstOrDefaultAsync(x => x.Id == draftId, cancellationToken);
        if (draft is null)
        {
            return null;
        }

        var model = !string.IsNullOrWhiteSpace(modelOverride)
            ? modelOverride.Trim()
            : await GetEffectiveModelAsync(cancellationToken);

        var systemPrompt = """
            You are a senior .NET technical editor making a surgical factual correction inside an existing Markdown article.
            Modify ONLY the sentence or paragraph containing the flagged claim so it aligns strictly with the verified evidence.
            Preserve every heading, every code block, every link, and every {{CJ_AD_SLOT_*}} token verbatim.
            Remove any resolved [VERIFY: ...] placeholder once corrected. Return ONLY the updated complete Markdown article.
            """;

        var userPrompt = $"""
            Flagged claim to fix:
            {claim.Trim()}

            Verified evidence / guidance:
            {sourceSummary.Trim()}

            Article Markdown:
            {draft.ArticleMarkdown}
            """;

        var timeout = await GetEffectiveTimeoutAsync(cancellationToken);
        using var timeoutCts = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        timeoutCts.CancelAfter(timeout);

        var updatedMarkdown = (await modelRuntime.GenerateAsync(model, systemPrompt, userPrompt, timeoutCts.Token)).Trim();
        if (string.IsNullOrWhiteSpace(updatedMarkdown) || updatedMarkdown.Length < draft.ArticleMarkdown.Length / 2)
        {
            throw new InvalidOperationException("The model did not return a complete revised article for the claim fix.");
        }

        updatedMarkdown = EnsureAffiliatePlaceholders(updatedMarkdown);

        await using var freshContext = await dbContextFactory.CreateDbContextAsync(cancellationToken);
        var freshDraft = await freshContext.SeoArticleDrafts.FirstOrDefaultAsync(x => x.Id == draftId, cancellationToken);
        if (freshDraft is null)
        {
            return null;
        }

        var nextVersionNumber = await PrepareNextRevisionNumberAsync(freshContext, freshDraft, cancellationToken);
        freshDraft.ArticleMarkdown = updatedMarkdown;
        freshDraft.OutlineMarkdown = ExtractSection(updatedMarkdown, "## Outline");
        freshDraft.RevisionNumber += 1;
        freshDraft.UpdatedAt = DateTimeOffset.UtcNow;
        freshDraft.UpdatedBy = performedBy;

        var note = $"Surgically corrected flagged claim: {claim.Trim()[..Math.Min(claim.Trim().Length, 120)]}";
        freshContext.SeoArticleWorkflowEvents.Add(new SeoArticleWorkflowEvent
        {
            SeoArticleDraftId = freshDraft.Id,
            EventType = SeoArticleWorkflowEventTypes.Revised,
            Notes = note,
            CreatedBy = performedBy
        });
        AddRevisionSnapshot(freshContext, freshDraft, nextVersionNumber, SeoArticleWorkflowEventTypes.Revised, note, performedBy);

        await freshContext.SaveChangesAsync(cancellationToken);
        return await GetDraftCoreAsync(freshContext, freshDraft.Id, cancellationToken);
    }

    public async Task<ArticleGenerationResult?> UpdateSourceBasisOptionAsync(
        Guid draftId,
        bool includeSourceBasisOnPublish,
        string performedBy = "content-studio",
        CancellationToken cancellationToken = default)
    {
        var draft = await db.SeoArticleDrafts.FirstOrDefaultAsync(x => x.Id == draftId, cancellationToken);
        if (draft is null)
        {
            return null;
        }

        draft.IncludeSourceBasisOnPublish = includeSourceBasisOnPublish;
        draft.UpdatedAt = DateTimeOffset.UtcNow;
        draft.UpdatedBy = performedBy;
        await db.SaveChangesAsync(cancellationToken);
        return await GetDraftAsync(draft.Id, cancellationToken);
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
        var includeBasis = request.IncludeSourceBasisOnPublish ?? draft.IncludeSourceBasisOnPublish;
        var researchContext = ContentStudioJson.Deserialize<ArticleResearchContext>(draft.ResearchContextJson);
        var bodyMarkdown = AppendTechnicalBasisSectionIfEnabled(draft.ArticleMarkdown, researchContext, includeBasis);
        var publishTimestamp = request.PublishAt ?? DateTimeOffset.UtcNow;
        var isScheduledFuture = publishTimestamp > DateTimeOffset.UtcNow.AddMinutes(1);
        draft.ScheduledPublishAt = request.PublishAt;
        if (request.IncludeSourceBasisOnPublish.HasValue)
        {
            draft.IncludeSourceBasisOnPublish = request.IncludeSourceBasisOnPublish.Value;
        }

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
                BodyMarkdown = bodyMarkdown,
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
                PublishedAt = publishTimestamp,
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
            existing.BodyMarkdown = bodyMarkdown;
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
            existing.PublishedAt = request.PublishAt ?? existing.PublishedAt ?? DateTimeOffset.UtcNow;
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
                ? isScheduledFuture
                    ? $"Scheduled '{draft.Title}' for release on {publishTimestamp.ToLocalTime():dd-MM-yy HH:mm}."
                    : $"Published '{draft.Title}' live to the site blog."
                : request.Notes.Trim(),
            CreatedBy = request.PerformedBy
        });

        await db.SaveChangesAsync(cancellationToken);

        logger.LogInformation(
            "Published Content Studio draft {DraftId} to the site blog at slug {Slug} (PublishedAt: {PublishedAt}).",
            draft.Id,
            draft.Slug,
            article.PublishedAt);

        if (request.QueueSocialPosts)
        {
            await TryQueueSocialLaunchDraftAsync(article, publishTimestamp, cancellationToken);
        }

        await RecordDecisionOutcomeAndDistillAsync(draft, ContentStudioOutcomeStatuses.Published, request.PerformedBy, cancellationToken);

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
                "Content Studio: {Problems} compile error(s) across {Blocks} block(s); running surgical repair with {Model} (attempt {Attempt}/{Max}).",
                report.Problems.Count, report.BlocksChecked, model, attempt, MaxRepairAttempts);

            var failingGroups = report.Problems
                .GroupBy(p => p.BlockNumber)
                .OrderByDescending(g => g.Key)
                .ToList();

            var anyChanged = false;
            foreach (var group in failingGroups)
            {
                var blockNumber = group.Key;
                var originalCode = group.First().Code;
                var blockErrors = group.Select(p => p.Diagnostic).ToList();

                string reply;
                try
                {
                    reply = (await modelRuntime.GenerateAsync(
                        model,
                        BuildSurgicalRepairSystemPrompt(),
                        BuildSurgicalBlockRepairPrompt(blockNumber, originalCode, blockErrors),
                        cancellationToken)).Trim();
                }
                catch (OperationCanceledException)
                {
                    logger.LogWarning("Content Studio: surgical repair pass timed out; saving the draft with remaining errors flagged.");
                    return markdown;
                }

                if (string.IsNullOrWhiteSpace(reply))
                {
                    continue;
                }

                // Backwards-compatible handling if a model or test returns a full rewritten article
                // instead of an isolated C# snippet.
                if (LooksLikeFullMarkdownArticle(reply, markdown.Length))
                {
                    markdown = reply;
                    anyChanged = true;
                    break;
                }

                var fixedCode = ExtractRepairedCodeSnippet(reply);
                if (string.IsNullOrWhiteSpace(fixedCode) || string.Equals(fixedCode.Trim(), originalCode.Trim(), StringComparison.Ordinal))
                {
                    continue;
                }

                markdown = GeneratedCodeVerifier.ReplaceCSharpBlock(markdown, blockNumber, fixedCode);
                anyChanged = true;
            }

            if (!anyChanged)
            {
                return markdown;
            }
        }

        return markdown;
    }

    private static string BuildSurgicalRepairSystemPrompt() => """
        You are a senior C#/.NET compiler repair assistant. Fix ONLY the provided C# snippet so it compiles
        against real .NET APIs without inventing methods or types. Return ONLY the repaired C# code inside a
        single ```csharp code block with no commentary.
        """;

    private static string BuildSurgicalBlockRepairPrompt(int blockNumber, string code, IReadOnlyList<string> diagnostics)
    {
        var errors = string.Join('\n', diagnostics.Select(d => $"- {d}"));
        return $"""
            Code block {blockNumber} failed Roslyn compilation with these real compiler errors:
            {errors}

            Rules:
            - Replace invented APIs or wrong overloads with real .NET standard library APIs.
            - Keep the snippet concise, idiomatic C#, and under 80 characters per line where possible.
            - Return ONLY the fixed C# code inside one ```csharp fence.

            Original C# block:
            ```csharp
            {code.TrimEnd()}
            ```
            """;
    }

    private static bool LooksLikeFullMarkdownArticle(string reply, int originalMarkdownLength)
    {
        var hasHeading = reply.StartsWith("# ", StringComparison.Ordinal) || reply.Contains("\n## ", StringComparison.Ordinal);
        return hasHeading && reply.Length >= Math.Max(120, originalMarkdownLength / 2);
    }

    internal static string ExtractRepairedCodeSnippet(string reply)
    {
        var match = Regex.Match(reply, @"```(?:csharp|cs|c#)?\s*\n(?<code>.*?)```", RegexOptions.Singleline | RegexOptions.IgnoreCase);
        return match.Success ? match.Groups["code"].Value : reply.Trim();
    }

    internal static string AppendTechnicalBasisSectionIfEnabled(
        string markdown,
        ArticleResearchContext? research,
        bool includeSourceBasis)
    {
        if (!includeSourceBasis || research is null || research.Sources.Count == 0)
        {
            return markdown;
        }

        if (markdown.Contains("## Technical Basis & References", StringComparison.OrdinalIgnoreCase))
        {
            return markdown;
        }

        var sb = new StringBuilder(markdown.TrimEnd());
        sb.AppendLine();
        sb.AppendLine();
        sb.AppendLine("## Technical Basis & References");
        sb.AppendLine();
        if (!string.IsNullOrWhiteSpace(research.SearchQuery))
        {
            sb.AppendLine($"This reference guide was researched around **{research.SearchQuery}** to address gaps commonly skipped in introductory coverage.");
            sb.AppendLine();
        }
        if (!string.IsNullOrWhiteSpace(research.SelectedGapAddressed))
        {
            sb.AppendLine($"**Key engineering gap addressed:** {research.SelectedGapAddressed}");
            sb.AppendLine();
        }
        sb.AppendLine("### Sources Compared");
        foreach (var source in research.Sources.Where(s => !string.IsNullOrWhiteSpace(s.Url)).Take(6))
        {
            sb.AppendLine($"- [{source.Title}]({source.Url}) ({source.Source})");
        }

        return sb.ToString().TrimEnd();
    }

    private async Task<int> TryQueueSocialLaunchDraftAsync(
        Article article,
        DateTimeOffset articlePublishAt,
        CancellationToken cancellationToken)
    {
        if (socialPublishingService is null)
        {
            return 0;
        }

        try
        {
            var accounts = await socialPublishingService.GetAccountsAsync(cancellationToken);
            var enabledAccounts = accounts.Where(a => a.IsEnabled).ToList();
            if (enabledAccounts.Count == 0)
            {
                return 0;
            }

            var siteBase = GetSiteBaseUrl();
            var articleUrl = $"{siteBase}/blog/{article.Slug}";
            var campaign = CreateSlug(article.PrimaryKeyword is { Length: > 0 } kw ? kw : article.Title);
            var launchAt = articlePublishAt.AddMinutes(30);
            var heroMediaUrl = string.IsNullOrWhiteSpace(article.HeroImageUrl)
                ? null
                : article.HeroImageUrl.StartsWith("http", StringComparison.OrdinalIgnoreCase)
                    ? article.HeroImageUrl
                    : $"{siteBase}{article.HeroImageUrl}";

            var targets = enabledAccounts.Select(account =>
            {
                var trackedUrl = SocialUtmBuilder.BuildUrl(
                    articleUrl,
                    source: account.Network.ToLowerInvariant(),
                    medium: "social",
                    campaign: campaign);
                var body = $"New .NET engineering guide: {article.Title}\n\n{article.MetaDescription}\n\nRead the full reference guide: {trackedUrl}";
                return new SocialTargetDraft(account.Id, body);
            }).ToList();

            var options = new SocialPostOptions(
                MediaUrl: heroMediaUrl,
                MediaAltText: string.IsNullOrWhiteSpace(article.HeroImageAltText) ? article.Title : article.HeroImageAltText,
                UtmSource: "social",
                UtmMedium: "social",
                UtmCampaign: campaign);

            await socialPublishingService.SaveDraftAsync(
                title: $"Launch: {article.Title}",
                sourceUrl: articleUrl,
                targets: targets,
                scheduledFor: launchAt,
                options: options,
                cancellationToken: cancellationToken);
            return 1;
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            logger.LogWarning(ex, "Unable to queue Growth Studio social launch draft for article {Slug}.", article.Slug);
            return 0;
        }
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

    public async Task<ArticleBlueprint> GenerateBlueprintAsync(
        ArticleGenerationRequest request,
        IOllamaService modelRuntime,
        CancellationToken cancellationToken = default)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(request.Topic);
        ArgumentNullException.ThrowIfNull(modelRuntime);

        var model = !string.IsNullOrWhiteSpace(request.FastModel)
            ? request.FastModel.Trim()
            : !string.IsNullOrWhiteSpace(request.Model)
                ? request.Model.Trim()
                : await GetEffectiveModelAsync(cancellationToken);

        var researchBlock = BuildResearchPromptContext(request.ResearchContext);
        var systemPrompt = """
            You are a principal .NET software architect designing the structural blueprint for a
            mid-to-senior developer reference guide on grantwatson.dev.
            Return ONLY valid JSON matching the exact requested schema (no prose, no markdown fences).
            Every section must plan concrete, verifiable C#/.NET code examples and architectural tradeoffs.
            """;

        var userPrompt = $$"""
            Create a tight architectural blueprint for this reference guide:
            - Topic: {{request.Topic.Trim()}}
            - Target audience: {{(string.IsNullOrWhiteSpace(request.TargetAudience) ? "Mid-to-senior C# and .NET developers" : request.TargetAudience.Trim())}}
            - Primary SEO keyword: {{request.PrimaryKeyword.Trim()}}
            - Secondary keywords: {{request.SecondaryKeywords.Trim()}}
            {{researchBlock}}

            Respond with ONE valid JSON object:
            {
              "title": "Refined sentence-case technical title",
              "targetDotNetVersion": ".NET 10 / C# 14",
              "targetAudience": "Mid-to-senior C# and .NET developers",
              "primaryKeyword": "primary SEO keyword",
              "secondaryKeywords": "comma, separated, secondary keywords",
              "plannedHeroImagePrompt": "Clean, editorial architectural illustration prompt with zero text in image",
              "sections": [
                {
                  "heading": "Section heading in sentence case",
                  "keyPoints": "Key engineering concepts, invariants, or tradeoffs covered",
                  "plannedCodeExample": "Exact C# class/method/pattern to demonstrate",
                  "plannedVisualKind": "None | Mermaid | Illustration"
                }
              ]
            }
            Include 5 to 7 sections covering: architectural problem, prerequisites/baseline, core C# implementation steps, failure modes & tradeoffs, testing/observability, and quick-reference recap.
            """;

        using var timeoutCts = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        timeoutCts.CancelAfter(TimeSpan.FromSeconds(90));

        string raw;
        try
        {
            raw = (await modelRuntime.GenerateAsync(model, systemPrompt, userPrompt, timeoutCts.Token)).Trim();
        }
        catch (Exception ex) when (ex is not OperationCanceledException || !cancellationToken.IsCancellationRequested)
        {
            logger.LogWarning(ex, "Blueprint generation fell back to deterministic outline for topic '{Topic}'.", request.Topic);
            return BuildFallbackBlueprint(request);
        }

        return ParseBlueprint(raw, request);
    }

    internal static ArticleBlueprint ParseBlueprint(string raw, ArticleGenerationRequest request)
    {
        var json = ExtractJsonObject(raw);
        if (!string.IsNullOrWhiteSpace(json))
        {
            var parsed = ContentStudioJson.Deserialize<ArticleBlueprint>(json);
            if (parsed is not null && parsed.Sections.Count > 0)
            {
                if (string.IsNullOrWhiteSpace(parsed.Title)) parsed.Title = request.Topic.Trim();
                if (string.IsNullOrWhiteSpace(parsed.TargetAudience)) parsed.TargetAudience = request.TargetAudience.Trim();
                if (string.IsNullOrWhiteSpace(parsed.PrimaryKeyword)) parsed.PrimaryKeyword = request.PrimaryKeyword.Trim();
                if (string.IsNullOrWhiteSpace(parsed.SecondaryKeywords)) parsed.SecondaryKeywords = request.SecondaryKeywords.Trim();
                if (string.IsNullOrWhiteSpace(parsed.PlannedHeroImagePrompt))
                {
                    parsed.PlannedHeroImagePrompt = BuildDefaultHeroImagePrompt(parsed.Title, parsed.PrimaryKeyword);
                }
                return parsed;
            }
        }

        return BuildFallbackBlueprint(request);
    }

    private static ArticleBlueprint BuildFallbackBlueprint(ArticleGenerationRequest request)
    {
        var title = request.Topic.Trim();
        return new ArticleBlueprint
        {
            Title = title,
            TargetDotNetVersion = ".NET 10 / C# 14",
            TargetAudience = string.IsNullOrWhiteSpace(request.TargetAudience)
                ? "Mid-to-senior C# and .NET developers"
                : request.TargetAudience.Trim(),
            PrimaryKeyword = request.PrimaryKeyword.Trim(),
            SecondaryKeywords = request.SecondaryKeywords.Trim(),
            PlannedHeroImagePrompt = BuildDefaultHeroImagePrompt(title, request.PrimaryKeyword),
            Sections =
            [
                new ArticleBlueprintSection
                {
                    Heading = "Architectural context and problem statement",
                    KeyPoints = "Define the production constraint, who this guide is for, and when NOT to use this pattern.",
                    PlannedCodeExample = "None (architecture overview)",
                    PlannedVisualKind = "Mermaid"
                },
                new ArticleBlueprintSection
                {
                    Heading = "Prerequisites and baseline boundaries",
                    KeyPoints = "Exact .NET version assumptions, project boundaries, and service contracts.",
                    PlannedCodeExample = "Core domain/application interface and record contracts",
                    PlannedVisualKind = "None"
                },
                new ArticleBlueprintSection
                {
                    Heading = "Core implementation pattern in C#",
                    KeyPoints = "Step-by-step clean implementation with real cancellation, error handling, and DI registration.",
                    PlannedCodeExample = "Runnable C# service implementation and DI wiring",
                    PlannedVisualKind = "None"
                },
                new ArticleBlueprintSection
                {
                    Heading = "Production pitfalls, failure modes, and tradeoffs",
                    KeyPoints = "Before vs. after contrast showing real failure cases and diagnostic guardrails.",
                    PlannedCodeExample = "Contrasting broken vs. resilient C# pattern",
                    PlannedVisualKind = "Illustration"
                },
                new ArticleBlueprintSection
                {
                    Heading = "Testing, observability, and quick reference",
                    KeyPoints = "Integration testing strategy, structured telemetry signals, and concise adoption checklist.",
                    PlannedCodeExample = "xUnit verification test for the core invariant",
                    PlannedVisualKind = "None"
                }
            ]
        };
    }

    public static string BuildDefaultHeroImagePrompt(
        string title,
        string primaryKeyword,
        string? stylePresetId = null,
        string? steeringInstruction = null)
    {
        var subject = string.IsNullOrWhiteSpace(primaryKeyword) ? title : $"{title} ({primaryKeyword})";
        var preset = HeroImageStudioPresets.GetStyle(stylePresetId);
        var steering = string.IsNullOrWhiteSpace(steeringInstruction)
            ? string.Empty
            : $" {steeringInstruction.Trim()}";
        return $"Widescreen editorial visual metaphor representing {subject}, {preset.ArtDirectionClause}.{steering} " +
               "Calm uncluttered dark negative space in the bottom-right corner, strictly no text, no letters, no labels, no logos, no watermarks.";
    }

    private static string ExtractJsonObject(string raw)
    {
        var trimmed = raw.Trim();
        if (trimmed.StartsWith("```", StringComparison.Ordinal))
        {
            var nl = trimmed.IndexOf('\n');
            if (nl >= 0) trimmed = trimmed[(nl + 1)..];
            var close = trimmed.LastIndexOf("```", StringComparison.Ordinal);
            if (close >= 0) trimmed = trimmed[..close];
            trimmed = trimmed.Trim();
        }
        var start = trimmed.IndexOf('{');
        var end = trimmed.LastIndexOf('}');
        return start >= 0 && end > start ? trimmed[start..(end + 1)] : string.Empty;
    }

    public static string BuildPrompt(
        ArticleGenerationRequest request,
        IReadOnlyCollection<ScoredAffiliateOfferView>? scoredOffers = null,
        IReadOnlyCollection<ExistingArticleLink>? existingArticles = null,
        string? seriesContext = null,
        string? editorialLearningContext = null)
    {
        var affiliatePromptBlock = BuildAffiliateOfferPromptContext(scoredOffers ?? Array.Empty<ScoredAffiliateOfferView>());
        var internalLinkPromptBlock = BuildInternalLinkPromptContext(existingArticles ?? Array.Empty<ExistingArticleLink>());
        var researchPromptBlock = BuildResearchPromptContext(request.ResearchContext);
        var blueprintPromptBlock = BuildBlueprintPromptContext(request.Blueprint);

        return $$"""
        Write the how-to guide described below, following all rules already given.

        - Topic: {{request.Topic}}
        - Target audience: {{request.TargetAudience}}
        - Primary SEO keyword: {{request.PrimaryKeyword}}
        - Secondary keywords: {{request.SecondaryKeywords}}
        - Primary language/framework for code examples: C#, .NET, ASP.NET Core, or Blazor as the topic requires
        - Write as an authoritative mid-to-senior engineering reference guide: include concrete architectural tradeoffs, failure modes, and a concise "Quick Reference" summary.
        - If affiliate placeholders are provided below, preserve them exactly (do not rename tokens)

        {{editorialLearningContext}}
        {{researchPromptBlock}}
        {{blueprintPromptBlock}}
        {{affiliatePromptBlock}}
        {{internalLinkPromptBlock}}
        {{seriesContext}}
        """;
    }

    private static string BuildResearchPromptContext(ArticleResearchContext? research)
    {
        if (research is null) return string.Empty;

        var sb = new StringBuilder();
        sb.AppendLine("Original Research & Prompt Basis (ground the article in these real findings and close the coverage gaps):");
        if (!string.IsNullOrWhiteSpace(research.SearchQuery))
        {
            sb.AppendLine($"- Search query investigated: {research.SearchQuery}");
        }
        if (!string.IsNullOrWhiteSpace(research.SelectedGapAddressed))
        {
            sb.AppendLine($"- Coverage gap this guide must close: {research.SelectedGapAddressed}");
        }
        if (!string.IsNullOrWhiteSpace(research.SelectedRationale))
        {
            sb.AppendLine($"- Angle rationale: {research.SelectedRationale}");
        }
        if (research.WhatsBeingSaid.Count > 0)
        {
            sb.AppendLine("- What existing articles already say (do not merely repeat surface points):");
            foreach (var point in research.WhatsBeingSaid.Take(4)) sb.AppendLine($"  * {point}");
        }
        if (research.WhatsBeingMissed.Count > 0)
        {
            sb.AppendLine("- What existing articles are missing (deliver concrete depth here):");
            foreach (var gap in research.WhatsBeingMissed.Take(4)) sb.AppendLine($"  * {gap}");
        }
        if (research.Controversies.Count > 0)
        {
            sb.AppendLine("- Active engineering tradeoffs/debates to address directly:");
            foreach (var debate in research.Controversies.Take(3)) sb.AppendLine($"  * {debate}");
        }
        if (research.Sources.Count > 0)
        {
            sb.AppendLine("- Verified source URLs discovered during research (only link to URLs listed verbatim here, never invent URLs):");
            foreach (var source in research.Sources.Take(6))
            {
                sb.AppendLine($"  * [{source.Tier} / {source.Source}] {source.Title} — {source.Url}");
            }
        }

        return sb.ToString().TrimEnd();
    }

    private static string BuildBlueprintPromptContext(ArticleBlueprint? blueprint)
    {
        if (blueprint is null || blueprint.Sections.Count == 0) return string.Empty;

        var sb = new StringBuilder();
        sb.AppendLine("Approved Architectural Blueprint (follow this section order and include each planned code/visual element):");
        sb.AppendLine($"- Target runtime: {blueprint.TargetDotNetVersion}");
        for (var i = 0; i < blueprint.Sections.Count; i++)
        {
            var s = blueprint.Sections[i];
            sb.AppendLine($"{i + 1}. ## {s.Heading}");
            if (!string.IsNullOrWhiteSpace(s.KeyPoints)) sb.AppendLine($"   - Key points: {s.KeyPoints}");
            if (!string.IsNullOrWhiteSpace(s.PlannedCodeExample)) sb.AppendLine($"   - Code example: {s.PlannedCodeExample}");
            if (!string.IsNullOrWhiteSpace(s.PlannedVisualKind) && !string.Equals(s.PlannedVisualKind, "None", StringComparison.OrdinalIgnoreCase))
            {
                sb.AppendLine($"   - Visual: Include a valid ```mermaid``` diagram if Mermaid is requested ({s.PlannedVisualKind})");
            }
        }
        return sb.ToString().TrimEnd();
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

        var seriesPlan = ContentStudioJson.Deserialize<SeriesPlan>(series.SeriesBibleJson);
        var sharedDomainBlock = seriesPlan is not null && !string.IsNullOrWhiteSpace(seriesPlan.SharedSampleDomain)
            ? $"Shared sample project/domain across all parts: {seriesPlan.SharedSampleDomain}\n"
            : string.Empty;

        var priorTypes = prior
            .SelectMany(x => GeneratedCodeVerifier.ExtractDeclaredTypeSignatures(x.ArticleMarkdown))
            .Distinct(StringComparer.Ordinal)
            .Take(20)
            .ToList();
        var typeSignatureBlock = priorTypes.Count > 0
            ? $"C# types introduced in earlier installments (reuse these exact names rather than reinventing them): {string.Join(", ", priorTypes)}\n"
            : string.Empty;

        var installments = prior.Count == 0
            ? "This is the first installment. Establish the foundation and leave a natural path for a follow-up."
            : "Earlier installments:\n" + string.Join("\n\n", prior.Select(x =>
                $"Part {x.SeriesOrder}: {x.Title}\n{x.ArticleMarkdown[..Math.Min(x.ArticleMarkdown.Length, 1800)]}"));
        return $"""

        This article belongs to the ordered series "{series.Title}".
        Series promise: {series.Premise}
        {sharedDomainBlock}{typeSignatureBlock}{installments}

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

        if (status == SeoArticleDraftStatuses.Approved)
        {
            await RecordDecisionOutcomeAndDistillAsync(draft, ContentStudioOutcomeStatuses.Approved, request.PerformedBy, cancellationToken);
        }
        else if (status == SeoArticleDraftStatuses.Rejected)
        {
            await RecordDecisionOutcomeAndDistillAsync(draft, ContentStudioOutcomeStatuses.Rejected, request.PerformedBy, cancellationToken);
        }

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
            ScheduledPublishAt = draft.ScheduledPublishAt,
            IncludeSourceBasisOnPublish = draft.IncludeSourceBasisOnPublish,
            WriterModelUsed = draft.WriterModelUsed,
            ResearchContext = ContentStudioJson.Deserialize<ArticleResearchContext>(draft.ResearchContextJson),
            VerificationReport = ContentStudioJson.Deserialize<ArticleVerificationReport>(draft.VerificationReportJson),
            VisualAssets = ContentStudioJson.Deserialize<List<ArticleVisualAsset>>(draft.VisualAssetsJson) ?? [],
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
