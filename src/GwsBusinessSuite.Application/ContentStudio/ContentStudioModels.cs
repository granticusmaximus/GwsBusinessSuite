using GwsBusinessSuite.Domain.Entities;

namespace GwsBusinessSuite.Application.ContentStudio;

public sealed class ArticleGenerationRequest
{
    public Guid? SeriesId { get; init; }
    public string Topic { get; init; } = string.Empty;
    public string TargetAudience { get; init; } = string.Empty;
    public string PrimaryKeyword { get; init; } = string.Empty;
    public string SecondaryKeywords { get; init; } = string.Empty;
    // Set only by a trusted caller-supplied runtime (the native Mac app's local Ollama). The
    // server-owned generation overload deliberately ignores this value.
    public string? Model { get; init; }
    public string? CoderModel { get; init; }
    public string? FastModel { get; init; }
    public string? ImageModel { get; init; }
    public ArticleResearchContext? ResearchContext { get; init; }
    public ArticleBlueprint? Blueprint { get; init; }
    public bool IncludeSourceBasisOnPublish { get; init; } = true;
}

// A published article the model may link to by its real slug. Verified finding: none of this
// site's 39 published articles link to another - the generator previously had no idea other
// articles existed, so it never could.
public sealed record ExistingArticleLink(string Title, string Slug);

public sealed class DraftRevisionRequest
{
    public Guid DraftId { get; init; }
    public string RequestedModifications { get; init; } = string.Empty;
    public string PerformedBy { get; init; } = "content-studio";
    public string? Model { get; init; }
    public string? CoderModel { get; init; }
    public string? TargetSectionHeading { get; init; }
    public string? CurrentMarkdownOverride { get; init; }
    public bool SaveAsEditorialRule { get; init; }
}

public sealed class DraftMarkdownUpdateRequest
{
    public Guid DraftId { get; init; }
    public string Markdown { get; init; } = string.Empty;
    public string PerformedBy { get; init; } = "content-studio";
}

public sealed class DraftDecisionRequest
{
    public Guid DraftId { get; init; }
    public string Notes { get; init; } = string.Empty;
    public string PerformedBy { get; init; } = "content-studio";
}

public sealed class DraftHeroImageGenerationRequest
{
    public Guid DraftId { get; init; }
    public string Prompt { get; init; } = string.Empty;
    public string PerformedBy { get; init; } = "content-studio";
    public string? Model { get; init; }
    public bool BrandStamp { get; init; } = true;
    public HeroBadgePosition? BadgePosition { get; init; }
    public int? Width { get; init; }
    public int? Height { get; init; }
    public int? Steps { get; init; }
    public int? Seed { get; init; }
    public string? StylePresetId { get; init; }
    public bool OptimizeAsJpeg { get; init; }
}

public sealed class DraftHeroImageUploadRequest
{
    public Guid DraftId { get; init; }
    public string DataUri { get; init; } = string.Empty;
    public string PerformedBy { get; init; } = "content-studio";
}

public sealed class DraftRevisionRestoreRequest
{
    public Guid DraftId { get; init; }
    public Guid RevisionId { get; init; }
    public string PerformedBy { get; init; } = "content-studio";
}

public sealed class DraftPublishRequest
{
    public Guid DraftId { get; init; }
    public string Notes { get; init; } = string.Empty;
    public string PerformedBy { get; init; } = "content-studio";
    public DateTimeOffset? PublishAt { get; init; }
    public bool QueueSocialPosts { get; init; }
    public bool? IncludeSourceBasisOnPublish { get; init; }
}

public sealed class AffiliatePlacementInteractionRequest
{
    public Guid DraftId { get; init; }
    public string SlotToken { get; init; } = string.Empty;
    public string EventType { get; init; } = AffiliateInteractionEventTypes.Impression;
    public string PerformedBy { get; init; } = "content-studio";
}

public sealed class ArticleGenerationResult
{
    public Guid? SeriesId { get; init; }
    public string SeriesTitle { get; init; } = string.Empty;
    public int? SeriesOrder { get; init; }
    public Guid DraftId { get; init; }
    public string Topic { get; init; } = string.Empty;
    public string TargetAudience { get; init; } = string.Empty;
    public string PrimaryKeyword { get; init; } = string.Empty;
    public string SecondaryKeywords { get; init; } = string.Empty;
    public string Title { get; init; } = string.Empty;
    public string Slug { get; init; } = string.Empty;
    public string Author { get; init; } = "GWS Editorial";
    public string Markdown { get; init; } = string.Empty;
    public string RenderedMarkdown { get; init; } = string.Empty;
    public string PublishMarkdown { get; init; } = string.Empty;
    public string MetaTitle { get; init; } = string.Empty;
    public string MetaDescription { get; init; } = string.Empty;
    public string Keywords { get; init; } = string.Empty;
    public string CanonicalUrl { get; init; } = string.Empty;
    public string Status { get; init; } = string.Empty;
    public string SourceNotes { get; init; } = string.Empty;
    public string RequestedModifications { get; init; } = string.Empty;
    public int RevisionNumber { get; init; }
    public DateTimeOffset CreatedAt { get; init; }
    public DateTimeOffset? UpdatedAt { get; init; }
    public DateTimeOffset? ApprovedAt { get; init; }
    public DateTimeOffset? RejectedAt { get; init; }
    public DateTimeOffset? ScheduledPublishAt { get; init; }
    public bool IncludeSourceBasisOnPublish { get; init; } = true;
    public string WriterModelUsed { get; init; } = string.Empty;
    public ArticleResearchContext? ResearchContext { get; init; }
    public ArticleVerificationReport? VerificationReport { get; init; }
    public IReadOnlyList<ArticleVisualAsset> VisualAssets { get; init; } = Array.Empty<ArticleVisualAsset>();
    public IReadOnlyList<ArticleAffiliatePlacementView> AffiliatePlacements { get; init; } = Array.Empty<ArticleAffiliatePlacementView>();
    public ArticleHeroImagePreview HeroImage { get; init; } = ArticleHeroImagePreview.Empty;
    public IReadOnlyList<ContentStudioWorkflowEntry> WorkflowHistory { get; init; } = Array.Empty<ContentStudioWorkflowEntry>();
}

// Mirrors SentinelAiStreamChunk's Delta/CompletedRun shape for the same reason: lets
// GenerateArticleStreamAsync's caller (ContentStudio.razor) render the article as it's written
// instead of waiting on a blank screen for a multi-minute CPU-only generation, then swap in the
// final persisted result once it lands. FlaggedClaimCount is only meaningful on the completion
// chunk (Delta chunks always report 0) - see ContentStudioService.ExtractVerifyFlags.
public sealed record ContentStudioGenerationChunk(string? Delta, ArticleGenerationResult? CompletedDraft, int FlaggedClaimCount = 0);

public sealed class ScoredAffiliateOfferView
{
    public string AdvertiserId { get; init; } = string.Empty;
    public string AdvertiserName { get; init; } = string.Empty;
    public string LinkName { get; init; } = string.Empty;
    public string Category { get; init; } = string.Empty;
    public string TrackingUrl { get; init; } = string.Empty;
    public string? ImageUrl { get; init; }
    public double Score { get; init; }
}

public sealed class ArticleAffiliatePlacementView
{
    public string SlotToken { get; init; } = string.Empty;
    public string AdvertiserId { get; init; } = string.Empty;
    public string AdvertiserName { get; init; } = string.Empty;
    public string LinkName { get; init; } = string.Empty;
    public string Category { get; init; } = string.Empty;
    public string TrackingUrl { get; init; } = string.Empty;
    public string? ImageUrl { get; init; }
    public string CallToActionText { get; init; } = "Explore Offer";
    public int SortOrder { get; init; }
    public int Impressions { get; init; }
    public int Clicks { get; init; }
    public double ClickThroughRate { get; init; }
    public double Current7DayClickThroughRate { get; init; }
    public double Previous7DayClickThroughRate { get; init; }
    public double ClickThroughRateDelta7Day { get; init; }
}

public sealed class ContentStudioDraftSummary
{
    public Guid DraftId { get; init; }
    public string Topic { get; init; } = string.Empty;
    public string Title { get; init; } = string.Empty;
    public string Status { get; init; } = string.Empty;
    public int RevisionNumber { get; init; }
    public DateTimeOffset CreatedAt { get; init; }
    public DateTimeOffset? UpdatedAt { get; init; }
    public Guid? SeriesId { get; init; }
    public string SeriesTitle { get; init; } = string.Empty;
    public int? SeriesOrder { get; init; }
    public DateTimeOffset? ScheduledPublishAt { get; init; }
}

public sealed record CreateArticleSeriesRequest(string Title, string Premise, string PerformedBy);

public sealed class ContentStudioSeriesView
{
    public Guid SeriesId { get; init; }
    public string Title { get; init; } = string.Empty;
    public string Premise { get; init; } = string.Empty;
    public int DefaultCadenceDays { get; init; } = 3;
    public SeriesPlan? Plan { get; init; }
    public int ArticleCount { get; init; }
    public int NextArticleOrder { get; init; } = 1;
    public IReadOnlyList<ContentStudioDraftSummary> Articles { get; init; } = Array.Empty<ContentStudioDraftSummary>();
}

public sealed class ContentStudioWorkflowEntry
{
    public string EventType { get; init; } = string.Empty;
    public string Notes { get; init; } = string.Empty;
    public string PerformedBy { get; init; } = string.Empty;
    public DateTimeOffset OccurredAt { get; init; }
}

public sealed class ContentStudioRevisionView
{
    public Guid RevisionId { get; init; }
    public int VersionNumber { get; init; }
    public string ChangeType { get; init; } = string.Empty;
    public string Notes { get; init; } = string.Empty;
    public string PerformedBy { get; init; } = string.Empty;
    public DateTimeOffset CreatedAt { get; init; }
}

public sealed class ContentStudioRevisionDiff
{
    public int VersionNumber { get; init; }
    public int? PreviousVersionNumber { get; init; }
    public IReadOnlyList<ContentStudioDiffLine> Lines { get; init; } = Array.Empty<ContentStudioDiffLine>();
}

public sealed class ContentStudioDiffLine
{
    public string Kind { get; init; } = "unchanged";
    public string Text { get; init; } = string.Empty;
}

public sealed class ArticleHeroImagePreview
{
    public static ArticleHeroImagePreview Empty { get; } = new();

    public string AltText  { get; init; } = string.Empty;
    public string DataUri  { get; init; } = string.Empty;
    public string Caption  { get; init; } = string.Empty;
    public string Prompt { get; init; } = string.Empty;
    public bool IsGeneratedByOllama { get; init; }
    public string ConfiguredModel { get; init; } = string.Empty;
}
