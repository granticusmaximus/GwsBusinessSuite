using System.Text.Json;

namespace GwsBusinessSuite.Application.ContentStudio;

public sealed record LocalOllamaModelInfo(
    string Name,
    long SizeBytes,
    IReadOnlyList<string> Capabilities);

public sealed record ContentStudioModelPlan(
    string WriterModel,
    string CoderModel,
    string FastModel,
    string? ImageModel,
    IReadOnlyList<string> TextModels,
    IReadOnlyList<string> ImageModels,
    IReadOnlyList<string> EmbeddingModels,
    string RoutingReason = "");

/// <summary>
/// Routes Content Studio tasks across the Ollama models installed on the user's Mac by capability
/// and strength: strong general writer for prose, code-specialized model for Roslyn repair, fast
/// model for research/blueprints/claims, and image-capable model (e.g. Z-Image Turbo) for hero
/// and inline visuals. Never exposes embedding or image models in text model pickers.
/// </summary>
public static class ContentStudioModelRouter
{
    private static readonly string[] EmbeddingNameTokens =
    [
        "embed",
        "bge-",
        "mxbai",
        "snowflake-arctic-embed",
        "all-minilm"
    ];

    private static readonly string[] ImageNameTokens =
    [
        "mflux/",
        "z-image",
        "flux2",
        "flux",
        "qwen-image",
        "sdxl",
        "stable-diffusion",
        "imagen",
        "dall-e",
        "kolors"
    ];

    private static readonly string[] WriterPriorityPrefixes =
    [
        "qwen3.6",
        "qwen3:32b",
        "qwen3:30b",
        "qwen3:14b",
        "phi4",
        "gemma3:27b",
        "gemma3:12b",
        "gemma4",
        "deepseek-r1:14b",
        "qwen3:latest",
        "qwen3:8b",
        "sentinelgpt",
        "llama3.3",
        "llama3.1",
        "llama3.2"
    ];

    private static readonly string[] CoderPriorityPrefixes =
    [
        "qwen2.5-coder",
        "qwen3-coder",
        "deepseek-coder",
        "codellama",
        "starcoder",
        "qwen3.6",
        "phi4",
        "qwen3:14b"
    ];

    private static readonly string[] FastPriorityPrefixes =
    [
        "gemma4",
        "qwen3:latest",
        "qwen3:8b",
        "gemma3:latest",
        "gemma3:4b",
        "llama3.2",
        "phi4",
        "gemma3:12b",
        "sentinelgpt",
        "qwen3.6"
    ];

    private static readonly string[] ImagePriorityPrefixes =
    [
        "mflux/flux2-klein-4b",
        "x/flux2-klein:4b",
        "x/flux2-klein",
        "mflux/z-image-turbo",
        "x/z-image-turbo",
        "z-image-turbo",
        "z-image",
        "mflux/flux-schnell",
        "x/flux",
        "flux"
    ];

    public static int RecommendedStepsForImageModel(string? modelName)
    {
        if (string.IsNullOrWhiteSpace(modelName)) return 4;
        var lower = modelName.Trim().ToLowerInvariant();
        if (lower.Contains("z-image", StringComparison.Ordinal)) return 8;
        if (lower.Contains("klein", StringComparison.Ordinal) || lower.Contains("schnell", StringComparison.Ordinal)) return 4;
        return 8;
    }

    public static string? PickVisionQaModel(IEnumerable<string> availableTextModels)
    {
        string[] visionPrefixes = ["gemma4", "qwen3-vl", "qwen2.5vl", "qwen2-vl", "llama3.2-vision", "llava", "minicpm-v", "moondream"];
        var list = availableTextModels.Where(m => !string.IsNullOrWhiteSpace(m)).ToList();
        foreach (var prefix in visionPrefixes)
        {
            var match = list.FirstOrDefault(m => m.StartsWith(prefix, StringComparison.OrdinalIgnoreCase));
            if (match is not null) return match;
        }
        return null;
    }

    public static ContentStudioModelPlan Resolve(
        IReadOnlyList<LocalOllamaModelInfo> models,
        string? preferredWriterModel = null,
        string? preferredImageModel = null,
        IReadOnlyList<ModelOutcomeSummary>? historicalOutcomes = null,
        string? topicHint = null)
    {
        var distinct = models
            .Where(m => !string.IsNullOrWhiteSpace(m.Name))
            .GroupBy(m => m.Name.Trim(), StringComparer.OrdinalIgnoreCase)
            .Select(g => g.First())
            .ToList();

        var imageModels = distinct
            .Where(IsImageModel)
            .OrderBy(m => PriorityIndex(m.Name, ImagePriorityPrefixes))
            .ThenByDescending(m => m.SizeBytes)
            .ThenBy(m => m.Name, StringComparer.OrdinalIgnoreCase)
            .Select(m => m.Name)
            .ToList();

        var embeddingModels = distinct
            .Where(m => !IsImageModel(m) && IsEmbeddingModel(m))
            .OrderBy(m => m.Name, StringComparer.OrdinalIgnoreCase)
            .Select(m => m.Name)
            .ToList();

        var textCandidates = distinct
            .Where(m => !IsImageModel(m) && !IsEmbeddingModel(m))
            .ToList();

        var outcomeLookup = (historicalOutcomes ?? Array.Empty<ModelOutcomeSummary>())
            .Where(o => !string.IsNullOrWhiteSpace(o.ModelName) && o.DraftsGenerated >= 2)
            .GroupBy(o => o.ModelName.Trim(), StringComparer.OrdinalIgnoreCase)
            .ToDictionary(g => g.Key, g => g.First(), StringComparer.OrdinalIgnoreCase);

        var isCodeHeavyTopic = !string.IsNullOrWhiteSpace(topicHint) &&
            (topicHint.Contains("C#", StringComparison.OrdinalIgnoreCase)
             || topicHint.Contains("EF Core", StringComparison.OrdinalIgnoreCase)
             || topicHint.Contains("SQL", StringComparison.OrdinalIgnoreCase)
             || topicHint.Contains("async", StringComparison.OrdinalIgnoreCase)
             || topicHint.Contains("Roslyn", StringComparison.OrdinalIgnoreCase)
             || topicHint.Contains("benchmark", StringComparison.OrdinalIgnoreCase)
             || topicHint.Contains("API", StringComparison.OrdinalIgnoreCase));

        double ScoreWriterCandidate(LocalOllamaModelInfo candidate)
        {
            var baseIdx = PriorityIndex(candidate.Name, WriterPriorityPrefixes);
            var baseScore = Math.Max(10.0, 100.0 - baseIdx * 6.0);
            if (!outcomeLookup.TryGetValue(candidate.Name, out var stats))
            {
                return baseScore;
            }

            var roslynWeight = isCodeHeavyTopic ? 1.25 : 1.0;
            var outcomeBoost = (stats.CompositeScore - 65.0) * 1.4
                + (stats.FirstPassRoslynRate * 100.0 - 70.0) * 0.25 * roslynWeight;
            return baseScore + outcomeBoost;
        }

        var textModels = textCandidates
            .OrderByDescending(ScoreWriterCandidate)
            .ThenByDescending(m => m.SizeBytes)
            .ThenBy(m => m.Name, StringComparer.OrdinalIgnoreCase)
            .Select(m => m.Name)
            .ToList();

        string writerModel;
        string routingReason;
        if (!string.IsNullOrWhiteSpace(preferredWriterModel) &&
            textCandidates.Any(m => string.Equals(m.Name, preferredWriterModel.Trim(), StringComparison.OrdinalIgnoreCase)))
        {
            writerModel = textCandidates.First(m => string.Equals(m.Name, preferredWriterModel.Trim(), StringComparison.OrdinalIgnoreCase)).Name;
            routingReason = outcomeLookup.TryGetValue(writerModel, out var prefStats)
                ? $"Selected {writerModel} (history: {prefStats.DraftsGenerated} draft(s), {prefStats.FirstPassRoslynRate * 100:0}% 1st-pass compile, {prefStats.AverageSeoScore:0} avg SEO)."
                : $"Using selected writer model {writerModel}.";
        }
        else if (textModels.Count > 0)
        {
            writerModel = textModels[0];
            routingReason = outcomeLookup.TryGetValue(writerModel, out var winStats)
                ? $"Outcome-smart pick: {writerModel} (score {winStats.CompositeScore:0}, {winStats.FirstPassRoslynRate * 100:0}% 1st-pass compile, {winStats.AverageSeoScore:0} avg SEO across {winStats.DraftsGenerated} draft(s))."
                : $"Capability-smart pick: {writerModel} (strongest installed Mac writer model).";
        }
        else
        {
            writerModel = string.Empty;
            routingReason = "No local text models detected.";
        }

        var coderModel = PickBest(textCandidates, CoderPriorityPrefixes)
            ?? writerModel;

        var fastModel = PickBest(textCandidates, FastPriorityPrefixes)
            ?? writerModel;

        var imageModel = !string.IsNullOrWhiteSpace(preferredImageModel) &&
                         imageModels.Contains(preferredImageModel.Trim(), StringComparer.OrdinalIgnoreCase)
            ? imageModels.First(m => string.Equals(m, preferredImageModel.Trim(), StringComparison.OrdinalIgnoreCase))
            : imageModels.FirstOrDefault();

        return new ContentStudioModelPlan(
            WriterModel: writerModel,
            CoderModel: coderModel,
            FastModel: fastModel,
            ImageModel: imageModel,
            TextModels: textModels,
            ImageModels: imageModels,
            EmbeddingModels: embeddingModels,
            RoutingReason: routingReason);
    }

    public static ContentStudioModelPlan ResolveFromNames(
        IReadOnlyList<string> modelNames,
        string? preferredWriterModel = null,
        string? preferredImageModel = null) =>
        Resolve(
            modelNames.Select(name => new LocalOllamaModelInfo(name, 0, Array.Empty<string>())).ToList(),
            preferredWriterModel,
            preferredImageModel);

    public static bool IsImageModel(LocalOllamaModelInfo model)
    {
        if (model.Capabilities.Any(cap => string.Equals(cap, "image", StringComparison.OrdinalIgnoreCase)))
        {
            return true;
        }

        return ImageNameTokens.Any(token => model.Name.Contains(token, StringComparison.OrdinalIgnoreCase));
    }

    public static bool IsEmbeddingModel(LocalOllamaModelInfo model)
    {
        var hasEmbedding = model.Capabilities.Any(cap => string.Equals(cap, "embedding", StringComparison.OrdinalIgnoreCase));
        var hasCompletion = model.Capabilities.Any(cap => string.Equals(cap, "completion", StringComparison.OrdinalIgnoreCase));
        if (hasEmbedding && !hasCompletion)
        {
            return true;
        }

        return EmbeddingNameTokens.Any(token => model.Name.Contains(token, StringComparison.OrdinalIgnoreCase));
    }

    private static string? PickBest(IReadOnlyList<LocalOllamaModelInfo> candidates, string[] priorities)
    {
        if (candidates.Count == 0)
        {
            return null;
        }

        return candidates
            .OrderBy(m => PriorityIndex(m.Name, priorities))
            .ThenByDescending(m => m.SizeBytes)
            .ThenBy(m => m.Name, StringComparer.OrdinalIgnoreCase)
            .First()
            .Name;
    }

    private static int PriorityIndex(string modelName, string[] prefixes)
    {
        for (var i = 0; i < prefixes.Length; i++)
        {
            var prefix = prefixes[i];
            if (string.Equals(modelName, prefix, StringComparison.OrdinalIgnoreCase) ||
                modelName.StartsWith(prefix + ":", StringComparison.OrdinalIgnoreCase) ||
                modelName.StartsWith(prefix, StringComparison.OrdinalIgnoreCase))
            {
                return i;
            }
        }

        return prefixes.Length + 1;
    }
}

public sealed record ArticleResearchSource(
    string Title,
    string Url,
    string Source,
    string Tier,
    string Excerpt = "");

public sealed class ArticleResearchContext
{
    public string SearchQuery { get; init; } = string.Empty;
    public DateTimeOffset ResearchedAt { get; init; } = DateTimeOffset.UtcNow;
    public string OverallSummary { get; init; } = string.Empty;
    public IReadOnlyList<string> WhatsBeingSaid { get; init; } = Array.Empty<string>();
    public IReadOnlyList<string> WhatsBeingMissed { get; init; } = Array.Empty<string>();
    public IReadOnlyList<string> Controversies { get; init; } = Array.Empty<string>();
    public string SelectedTopic { get; init; } = string.Empty;
    public string SelectedRationale { get; init; } = string.Empty;
    public string SelectedGapAddressed { get; init; } = string.Empty;
    public string SelectedTargetLevel { get; init; } = "Mid-to-Senior";
    public string SelectedPositiveTake { get; init; } = string.Empty;
    public string SelectedNegativeTake { get; init; } = string.Empty;
    public string ModelUsed { get; init; } = string.Empty;
    public IReadOnlyList<ArticleResearchSource> Sources { get; init; } = Array.Empty<ArticleResearchSource>();
}

public sealed class ArticleBlueprintSection
{
    public string Heading { get; set; } = string.Empty;
    public string KeyPoints { get; set; } = string.Empty;
    public string PlannedCodeExample { get; set; } = string.Empty;
    public string PlannedVisualKind { get; set; } = string.Empty;
}

public sealed class ArticleBlueprint
{
    public string Title { get; set; } = string.Empty;
    public string TargetDotNetVersion { get; set; } = ".NET 10 / C# 14";
    public string TargetAudience { get; set; } = "Mid-to-senior C# and .NET developers";
    public string PrimaryKeyword { get; set; } = string.Empty;
    public string SecondaryKeywords { get; set; } = string.Empty;
    public string PlannedHeroImagePrompt { get; set; } = string.Empty;
    public List<ArticleBlueprintSection> Sections { get; set; } = new();
}

public sealed record CodeBlockVerificationView(
    int BlockNumber,
    string Language,
    bool Passed,
    IReadOnlyList<string> Diagnostics,
    IReadOnlyList<string> Warnings);

public sealed record LinkVerificationView(
    string Url,
    bool IsInternal,
    bool IsValid,
    int? StatusCode,
    string Note);

public sealed record SeoReferenceScorecard(
    int OverallScore,
    int WordCount,
    int EstimatedMinutes,
    int CodeBlockCount,
    int MaxCodeLineLength,
    bool HasPrimaryKeywordInTitle,
    bool HasPrimaryKeywordInIntro,
    int InternalLinkCount,
    int VerifyPlaceholderCount,
    IReadOnlyList<string> HypeWordsFound,
    IReadOnlyList<string> Checks);

public sealed class ArticleVerificationReport
{
    public DateTimeOffset VerifiedAt { get; init; } = DateTimeOffset.UtcNow;
    public int CodeBlocksChecked { get; init; }
    public int CodeBlocksPassed { get; init; }
    public IReadOnlyList<CodeBlockVerificationView> CodeBlocks { get; init; } = Array.Empty<CodeBlockVerificationView>();
    public IReadOnlyList<ArticleFactCheckFinding> Claims { get; init; } = Array.Empty<ArticleFactCheckFinding>();
    public IReadOnlyList<LinkVerificationView> Links { get; init; } = Array.Empty<LinkVerificationView>();
    public SeoReferenceScorecard? Scorecard { get; init; }
    public bool ReadyToPublish { get; init; }
    public IReadOnlyList<string> BlockingIssues { get; init; } = Array.Empty<string>();
    public IReadOnlyList<string> Warnings { get; init; } = Array.Empty<string>();
}

public sealed class ArticleVisualAsset
{
    public Guid Id { get; init; } = Guid.NewGuid();
    public string Kind { get; init; } = "Inline"; // Hero | Inline | Diagram
    public string Prompt { get; init; } = string.Empty;
    public string UrlOrDataUri { get; init; } = string.Empty;
    public string AltText { get; init; } = string.Empty;
    public string Model { get; init; } = string.Empty;
    public bool BrandStamped { get; init; }
    public DateTimeOffset CreatedAt { get; init; } = DateTimeOffset.UtcNow;
}

public sealed class SeriesPlanPart
{
    public int Order { get; set; }
    public string Title { get; set; } = string.Empty;
    public string PrimaryKeyword { get; set; } = string.Empty;
    public string SecondaryKeywords { get; set; } = string.Empty;
    public string Goal { get; set; } = string.Empty;
    public string KeyApisAndCode { get; set; } = string.Empty;
    public string ContinuityBridge { get; set; } = string.Empty;
}

public sealed class SeriesPlan
{
    public string SeriesTitle { get; set; } = string.Empty;
    public string Premise { get; set; } = string.Empty;
    public string SharedSampleDomain { get; set; } = string.Empty;
    public string TargetAudience { get; set; } = "Mid-to-senior C# and .NET developers";
    public int DefaultCadenceDays { get; set; } = 3;
    public List<SeriesPlanPart> Parts { get; set; } = new();
}

public sealed class SeriesPlanRequest
{
    public string TopicOrPremise { get; init; } = string.Empty;
    public string TargetAudience { get; init; } = "Mid-to-senior C# and .NET developers";
    public int PartCount { get; init; } = 4;
    public int DefaultCadenceDays { get; init; } = 3;
    public ArticleResearchContext? ResearchContext { get; init; }
    public string? Model { get; init; }
}

public sealed class SeriesSchedulePublishRequest
{
    public Guid SeriesId { get; init; }
    public DateTimeOffset StartAt { get; init; }
    public string CadencePreset { get; init; } = "Every3Days"; // Every2Days | Every3Days | TueThu | Weekly | Custom
    public int CustomCadenceDays { get; init; } = 3;
    public bool IncludePendingDrafts { get; init; }
    public bool QueueSocialPosts { get; init; }
    public string PerformedBy { get; init; } = "content-studio";
    public IReadOnlyList<Guid>? DraftIds { get; init; }
}

public sealed record SeriesSchedulePreviewItem(
    Guid DraftId,
    int SeriesOrder,
    string Title,
    string Status,
    DateTimeOffset ScheduledPublishAt,
    bool WillPublish);

public sealed record SeriesSchedulePublishResult(
    Guid SeriesId,
    int ScheduledCount,
    int SocialDraftsQueued,
    IReadOnlyList<SeriesSchedulePreviewItem> Items);

public sealed class ContentStudioJobView
{
    public Guid JobId { get; init; }
    public string Kind { get; init; } = string.Empty;
    public string Status { get; init; } = string.Empty;
    public string Title { get; init; } = string.Empty;
    public Guid? SeriesId { get; init; }
    public Guid? DraftId { get; init; }
    public int CompletedSteps { get; init; }
    public int TotalSteps { get; init; }
    public string CurrentStage { get; init; } = string.Empty;
    public string ErrorMessage { get; init; } = string.Empty;
    public DateTimeOffset CreatedAt { get; init; }
    public DateTimeOffset? CompletedAt { get; init; }
}

public sealed class DraftInlineImageGenerationRequest
{
    public Guid DraftId { get; init; }
    public string Prompt { get; init; } = string.Empty;
    public string AltText { get; init; } = string.Empty;
    public string? Model { get; init; }
    public bool BrandStamp { get; init; } = true;
    public string PerformedBy { get; init; } = "content-studio";
}

public sealed record InlineImageGenerationResult(
    ArticleVisualAsset Asset,
    string MarkdownSnippet,
    ArticleGenerationResult Draft);

public sealed record MarkdownSectionSpan(
    string Heading,
    int StartIndex,
    int Length,
    string Content);

public sealed record ModelOutcomeSummary(
    string ModelName,
    int DraftsGenerated,
    int ApprovedCount,
    int RejectedCount,
    double ApprovalRate,
    double FirstPassRoslynRate,
    double AverageSeoScore,
    double AverageEditDistance,
    double CompositeScore);

public sealed record EditorialMemoryView(
    Guid Id,
    string Kind,
    string Title,
    string TopicTags,
    string Content,
    string SourceModel,
    Guid? SourceDraftId,
    int QualityScore,
    bool IsPinned,
    bool IsActive,
    int TimesApplied,
    DateTimeOffset CreatedAt);

public sealed record CreateEditorialRuleRequest(
    string Title,
    string Content,
    string TopicTags,
    bool IsPinned,
    string PerformedBy);

public sealed record TrainingDatasetExportResult(
    int SampleCount,
    string JsonlContent,
    string FileName);

// Local Hero Image Studio presets, Art Director concepts, and Vision QA critic models (17-12-26).
public sealed record HeroImageStylePreset(
    string Id,
    string Label,
    string Summary,
    string ArtDirectionClause);

public sealed record HeroImageAspectPreset(
    string Id,
    string Label,
    int Width,
    int Height);

public sealed record HeroImageRefinementChip(
    string Id,
    string Label,
    string SteeringInstruction);

public sealed record HeroImageConceptDraft(
    string Label,
    string StylePresetId,
    string Prompt,
    int Seed,
    string Rationale);

public sealed record HeroImageVisionQaReport(
    bool Evaluated,
    bool Passed,
    int Score,
    bool HasUnwantedText,
    bool BadgeCornerClear,
    string Summary,
    string SuggestedFix,
    string ModelUsed);

public sealed record HeroImageVariantResult(
    string Label,
    string StylePresetId,
    string Prompt,
    string DataUri,
    int Seed,
    int Width,
    int Height,
    string Model,
    HeroImageVisionQaReport? VisionQa = null);

public static class HeroImageStudioPresets
{
    public const string DefaultStyleId = "editorial-architectural";
    public const string DefaultAspectId = "blog-16-9";

    public static readonly IReadOnlyList<HeroImageStylePreset> Styles =
    [
        new(
            "editorial-architectural",
            "Editorial Architectural",
            "Isometric precision hardware & glass data-flow sculpture",
            "modern architectural editorial illustration with finely machined brushed steel, smoked glass conduits, deep midnight slate navy atmosphere, cool steel blue key lighting, subtle warm amber rim light, shallow depth of field, clean studio composition"),
        new(
            "dark-studio-hardware",
            "Dark Studio Hardware",
            "Moody macro product photography of dark metal & optical glass",
            "cinematic macro product photography on matte dark charcoal anodized aluminum, precision optical prisms and subtle warm amber edge glow, cool slate directional rim lighting, crisp studio bokeh, Leica editorial aesthetic"),
        new(
            "minimalist-geometry",
            "Minimalist Geometry",
            "Calm high-contrast Swiss geometric abstraction",
            "minimalist Swiss-inspired abstract 3D sculpture, layered matte slate and translucent frosted blue geometric planes intersecting cleanly with one restrained warm amber focal accent, soft architectural shadow play, generous calm negative space"),
        new(
            "photorealistic-environment",
            "Photorealistic Environment",
            "Atmospheric real-world engineering studio or server room",
            "photorealistic editorial photography of a refined modern software engineering environment at twilight, warm amber desk accent against deep slate blue glass reflections, natural depth of field, crisp 35mm architectural framing"),
        new(
            "technical-blueprint",
            "Technical Blueprint",
            "Clean illuminated CAD-style system topography without text",
            "clean tactile industrial design elevation and layered isometric topography rendered on deep midnight navy architectural vellum, luminous steel-blue structural lines and subtle warm amber energy paths, gallery-grade graphic print quality")
    ];

    public static readonly IReadOnlyList<HeroImageAspectPreset> Aspects =
    [
        new("blog-16-9", "Blog Hero (16:9 · 1344×768)", 1344, 768),
        new("og-card", "Social / OG Card (1200×624)", 1200, 624),
        new("inline-4-3", "Feature Card (4:3 · 1152×864)", 1152, 864),
        new("square-1-1", "Square (1:1 · 1024×1024)", 1024, 1024)
    ];

    public static readonly IReadOnlyList<HeroImageRefinementChip> Refinements =
    [
        new("more-minimal", "More minimal", "Simplify the scene dramatically with fewer objects, cleaner surfaces, and more calm negative space."),
        new("warmer-amber", "Warmer amber accent", "Introduce a richer warm amber rim light as a focal point contrasting against deep midnight slate shadows."),
        new("cleaner-corner", "Cleaner badge corner", "Keep the bottom-right corner calm, dark, and completely uncluttered so a small corner monogram stands out cleanly."),
        new("closer-framing", "Closer hero framing", "Move the camera closer onto the primary visual metaphor with shallower depth of field and stronger foreground detail."),
        new("wider-angle", "Wider architectural view", "Pull back to a wider, dramatic architectural three-quarter perspective showing clear spatial depth.")
    ];

    public static HeroImageStylePreset GetStyle(string? id) =>
        Styles.FirstOrDefault(s => string.Equals(s.Id, id, StringComparison.OrdinalIgnoreCase)) ?? Styles[0];

    public static HeroImageAspectPreset GetAspect(string? id) =>
        Aspects.FirstOrDefault(a => string.Equals(a.Id, id, StringComparison.OrdinalIgnoreCase)) ?? Aspects[0];
}

public static class ContentStudioJson
{
    public static readonly JsonSerializerOptions Options = new()
    {
        PropertyNamingPolicy = JsonNamingPolicy.CamelCase,
        PropertyNameCaseInsensitive = true,
        WriteIndented = false
    };

    public static string Serialize<T>(T value) =>
        JsonSerializer.Serialize(value, Options);

    public static T? Deserialize<T>(string? json)
    {
        if (string.IsNullOrWhiteSpace(json))
        {
            return default;
        }

        try
        {
            return JsonSerializer.Deserialize<T>(json, Options);
        }
        catch (JsonException)
        {
            return default;
        }
    }
}
