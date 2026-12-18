using GwsBusinessSuite.Application.Abstractions;

namespace GwsBusinessSuite.Application.ContentStudio;

public interface IContentStudioService
{
    Task<IReadOnlyList<ContentStudioDraftSummary>> ListDraftsAsync(CancellationToken cancellationToken = default);
    Task<IReadOnlyList<ContentStudioSeriesView>> ListSeriesAsync(CancellationToken cancellationToken = default) =>
        throw new NotSupportedException("This Content Studio implementation does not support article series.");
    Task<ContentStudioSeriesView> CreateSeriesAsync(CreateArticleSeriesRequest request, CancellationToken cancellationToken = default) =>
        throw new NotSupportedException("This Content Studio implementation does not support article series.");
    Task<int> CountPendingReviewAsync(CancellationToken cancellationToken = default);
    Task<ArticleGenerationResult?> GetDraftAsync(Guid draftId, CancellationToken cancellationToken = default);
    Task<ArticleGenerationResult> GenerateArticleAsync(
        ArticleGenerationRequest request,
        CancellationToken cancellationToken = default);
    // Same generation as GenerateArticleAsync, but yields markdown fragments as Ollama streams
    // them so the UI can show the article being written rather than a blank wait for the whole
    // multi-minute CPU-only generation - see ContentStudioGenerationChunk.
    IAsyncEnumerable<ContentStudioGenerationChunk> GenerateArticleStreamAsync(
        ArticleGenerationRequest request,
        CancellationToken cancellationToken = default);
    Task<ArticleGenerationResult?> RequestRevisionAsync(
        DraftRevisionRequest request,
        CancellationToken cancellationToken = default);

    // Same generation/revision pipelines as above (prompt, compile-and-repair, affiliate slots,
    // persistence), but every model call goes to modelRuntime instead of this server's own Ollama.
    // Content Studio passes a BrowserLocalOllamaService here so the heavy generation runs on the
    // Ollama of the machine the browser is on, while the server only builds prompts and saves.
    IAsyncEnumerable<ContentStudioGenerationChunk> GenerateArticleStreamAsync(
        ArticleGenerationRequest request,
        IOllamaService modelRuntime,
        CancellationToken cancellationToken = default) =>
        throw new NotSupportedException("This Content Studio implementation does not support a caller-supplied model runtime.");
    Task<ArticleGenerationResult?> RequestRevisionAsync(
        DraftRevisionRequest request,
        IOllamaService modelRuntime,
        CancellationToken cancellationToken = default) =>
        throw new NotSupportedException("This Content Studio implementation does not support a caller-supplied model runtime.");
    Task<ArticleGenerationResult?> GenerateHeroImageAsync(
        DraftHeroImageGenerationRequest request,
        CancellationToken cancellationToken = default);
    Task<ArticleGenerationResult?> UploadHeroImageAsync(
        DraftHeroImageUploadRequest request,
        CancellationToken cancellationToken = default);
    Task<IReadOnlyList<ContentStudioRevisionView>> GetRevisionHistoryAsync(
        Guid draftId,
        CancellationToken cancellationToken = default);
    Task<ContentStudioRevisionDiff?> GetRevisionDiffAsync(
        Guid draftId,
        Guid revisionId,
        CancellationToken cancellationToken = default);
    Task<ArticleGenerationResult?> RestoreRevisionAsync(
        DraftRevisionRestoreRequest request,
        CancellationToken cancellationToken = default);
    Task<ArticleGenerationResult?> UpdateDraftMarkdownAsync(
        DraftMarkdownUpdateRequest request,
        CancellationToken cancellationToken = default);
    Task<ArticleGenerationResult?> ApproveDraftAsync(
        DraftDecisionRequest request,
        CancellationToken cancellationToken = default);
    Task<ArticleGenerationResult?> PublishDraftToSiteAsync(
        DraftPublishRequest request,
        CancellationToken cancellationToken = default);
    Task<ArticleGenerationResult?> RejectDraftAsync(
        DraftDecisionRequest request,
        CancellationToken cancellationToken = default);
    Task RecordAffiliatePlacementInteractionAsync(
        AffiliatePlacementInteractionRequest request,
        CancellationToken cancellationToken = default);
    Task<bool> DeleteDraftAsync(Guid draftId, CancellationToken cancellationToken = default);

    // AI Studio v2 — Architectural Blueprint, Local Mac Visuals, 4-Layer Fact-Check, and Series Factory.
    Task<ArticleBlueprint> GenerateBlueprintAsync(
        ArticleGenerationRequest request,
        IOllamaService modelRuntime,
        CancellationToken cancellationToken = default) =>
        throw new NotSupportedException("This Content Studio implementation does not support article blueprints.");

    Task<ArticleGenerationResult?> GenerateHeroImageAsync(
        DraftHeroImageGenerationRequest request,
        IOllamaService modelRuntime,
        CancellationToken cancellationToken = default) =>
        throw new NotSupportedException("This Content Studio implementation does not support caller-supplied hero image generation.");

    Task<InlineImageGenerationResult?> GenerateInlineImageAsync(
        DraftInlineImageGenerationRequest request,
        IOllamaService modelRuntime,
        CancellationToken cancellationToken = default) =>
        throw new NotSupportedException("This Content Studio implementation does not support inline image generation.");

    Task<ArticleVerificationReport?> VerifyDraftAsync(
        Guid draftId,
        IOllamaService? modelRuntime = null,
        string? modelOverride = null,
        CancellationToken cancellationToken = default) =>
        throw new NotSupportedException("This Content Studio implementation does not support full draft verification.");

    Task<ArticleGenerationResult?> FixClaimFromSourceAsync(
        Guid draftId,
        string claim,
        string sourceSummary,
        IOllamaService modelRuntime,
        string? modelOverride = null,
        string performedBy = "content-studio",
        CancellationToken cancellationToken = default) =>
        throw new NotSupportedException("This Content Studio implementation does not support surgical claim fixes.");

    Task<ArticleGenerationResult?> UpdateSourceBasisOptionAsync(
        Guid draftId,
        bool includeSourceBasisOnPublish,
        string performedBy = "content-studio",
        CancellationToken cancellationToken = default) =>
        throw new NotSupportedException("This Content Studio implementation does not support source-basis publish options.");

    Task<SeriesPlan> PlanSeriesAsync(
        SeriesPlanRequest request,
        IOllamaService modelRuntime,
        CancellationToken cancellationToken = default) =>
        throw new NotSupportedException("This Content Studio implementation does not support AI series planning.");

    Task<ContentStudioSeriesView> SaveSeriesPlanAsync(
        Guid? existingSeriesId,
        SeriesPlan plan,
        string performedBy = "content-studio",
        CancellationToken cancellationToken = default) =>
        throw new NotSupportedException("This Content Studio implementation does not support saving series plans.");

    Task<ContentStudioJobView> StartSeriesBatchJobAsync(
        Guid seriesId,
        string? writerModel,
        string? coderModel,
        string? fastModel,
        string? imageModel,
        bool generateHeroImages,
        string performedBy = "content-studio",
        CancellationToken cancellationToken = default) =>
        throw new NotSupportedException("This Content Studio implementation does not support series batch jobs.");

    Task<ContentStudioJobView?> AdvanceSeriesBatchJobStepAsync(
        Guid jobId,
        IOllamaService modelRuntime,
        CancellationToken cancellationToken = default) =>
        throw new NotSupportedException("This Content Studio implementation does not support series batch jobs.");

    Task<IReadOnlyList<ContentStudioJobView>> ListJobsAsync(CancellationToken cancellationToken = default) =>
        Task.FromResult<IReadOnlyList<ContentStudioJobView>>(Array.Empty<ContentStudioJobView>());

    Task<IReadOnlyList<SeriesSchedulePreviewItem>> PreviewSeriesScheduleAsync(
        SeriesSchedulePublishRequest request,
        CancellationToken cancellationToken = default) =>
        throw new NotSupportedException("This Content Studio implementation does not support staggered series scheduling.");

    Task<SeriesSchedulePublishResult> ScheduleSeriesPublishAsync(
        SeriesSchedulePublishRequest request,
        CancellationToken cancellationToken = default) =>
        throw new NotSupportedException("This Content Studio implementation does not support staggered series scheduling.");

    // Unit 4: Outcome-smart routing telemetry, SentinelGPT Editorial Learning Loop, & JSONL export.
    Task<IReadOnlyList<ModelOutcomeSummary>> GetModelLeaderboardAsync(CancellationToken cancellationToken = default) =>
        Task.FromResult<IReadOnlyList<ModelOutcomeSummary>>(Array.Empty<ModelOutcomeSummary>());

    Task<IReadOnlyList<EditorialMemoryView>> ListEditorialMemoriesAsync(CancellationToken cancellationToken = default) =>
        Task.FromResult<IReadOnlyList<EditorialMemoryView>>(Array.Empty<EditorialMemoryView>());

    Task<EditorialMemoryView> AddEditorialRuleAsync(
        CreateEditorialRuleRequest request,
        CancellationToken cancellationToken = default) =>
        throw new NotSupportedException("This Content Studio implementation does not support editorial memory rules.");

    Task<EditorialMemoryView?> UpdateEditorialMemoryAsync(
        Guid memoryId,
        bool? isActive,
        bool? isPinned,
        CancellationToken cancellationToken = default) =>
        throw new NotSupportedException("This Content Studio implementation does not support editorial memory rules.");

    Task<bool> DeleteEditorialMemoryAsync(Guid memoryId, CancellationToken cancellationToken = default) =>
        Task.FromResult(false);

    Task<TrainingDatasetExportResult> ExportApprovedTrainingDatasetJsonlAsync(CancellationToken cancellationToken = default) =>
        throw new NotSupportedException("This Content Studio implementation does not support training dataset export.");

    // Local Hero Image Studio: Art Director prompt architect, 3-concept generator, and local Vision QA.
    Task<string> CraftHeroImageBriefAsync(
        Guid draftId,
        string? stylePresetId,
        string? steeringInstruction,
        string? textModel,
        IOllamaService modelRuntime,
        CancellationToken cancellationToken = default) =>
        throw new NotSupportedException("This Content Studio implementation does not support Art Director image briefs.");

    Task<IReadOnlyList<HeroImageConceptDraft>> CraftHeroConceptSetAsync(
        Guid draftId,
        string? textModel,
        IOllamaService modelRuntime,
        CancellationToken cancellationToken = default) =>
        throw new NotSupportedException("This Content Studio implementation does not support Art Director concept sets.");

    Task<HeroImageVisionQaReport> EvaluateHeroImageQualityAsync(
        string base64OrDataUri,
        string articleTitle,
        string? visionModel,
        IOllamaService modelRuntime,
        CancellationToken cancellationToken = default) =>
        Task.FromResult(new HeroImageVisionQaReport(false, true, 0, false, true, "Vision QA not configured.", string.Empty, string.Empty));
}
