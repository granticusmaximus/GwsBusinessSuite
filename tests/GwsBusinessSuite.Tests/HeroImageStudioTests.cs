using FluentAssertions;
using GwsBusinessSuite.Application.Abstractions;
using GwsBusinessSuite.Application.AffiliateSuggestions;
using GwsBusinessSuite.Application.ContentStudio;
using GwsBusinessSuite.Application.Settings;
using GwsBusinessSuite.Domain.Entities;
using GwsBusinessSuite.Infrastructure.Data;
using Microsoft.Data.Sqlite;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;
using SkiaSharp;

namespace GwsBusinessSuite.Tests;

public sealed class HeroImageStudioTests
{
    [Fact]
    public void ModelRouter_ShouldPreferApacheMfluxKlein_AndRecommendOptimalStepsAndVisionQa()
    {
        var models = new List<LocalOllamaModelInfo>
        {
            new("qwen3:14b", 9_000_000_000, ["completion"]),
            new("gemma4:latest", 5_500_000_000, ["completion", "vision"]),
            new("x/z-image-turbo:latest", 6_000_000_000, ["image"]),
            new("x/flux2-klein:4b", 4_500_000_000, ["image"]),
            new("mflux/flux2-klein-4b", 4_400_000_000, ["image"]),
            new("nomic-embed-text:latest", 274_000_000, ["embedding"])
        };

        var plan = ContentStudioModelRouter.Resolve(models);

        plan.ImageModel.Should().Be("mflux/flux2-klein-4b");
        plan.ImageModels.Should().Equal("mflux/flux2-klein-4b", "x/flux2-klein:4b", "x/z-image-turbo:latest");
        plan.TextModels.Should().NotContain(m => m.Contains("flux", StringComparison.OrdinalIgnoreCase) || m.Contains("z-image", StringComparison.OrdinalIgnoreCase));

        ContentStudioModelRouter.RecommendedStepsForImageModel("mflux/flux2-klein-4b").Should().Be(4);
        ContentStudioModelRouter.RecommendedStepsForImageModel("x/flux2-klein:4b").Should().Be(4);
        ContentStudioModelRouter.RecommendedStepsForImageModel("mflux/z-image-turbo").Should().Be(8);
        ContentStudioModelRouter.RecommendedStepsForImageModel("x/z-image-turbo:latest").Should().Be(8);
        ContentStudioModelRouter.PickVisionQaModel(plan.TextModels).Should().Be("gemma4:latest");
        ContentStudioModelRouter.PickVisionQaModel(["qwen3:14b", "phi4:latest"]).Should().BeNull();
    }

    [Fact]
    public void ProcessHeroImageBase64_ShouldCropSquareTo16By9_EncodeJpeg_AndRespectBadgePosition()
    {
        var squarePng = CreateSolidPngBase64(512, 512, new SKColor(26, 40, 64));

        var stampedJpeg = ArticleImageBrandingService.ProcessHeroImageBase64(
            $"data:image/png;base64,{squarePng}",
            new HeroImagePostProcessOptions(1344, 768, HeroBadgePosition.BottomRight, EncodeAsJpeg: true, JpegQuality: 90));

        stampedJpeg.MimeType.Should().Be("image/jpeg");
        stampedJpeg.BrandStamped.Should().BeTrue();
        stampedJpeg.Width.Should().Be(1344);
        stampedJpeg.Height.Should().Be(768);
        using (var decoded = SKBitmap.Decode(Convert.FromBase64String(stampedJpeg.Base64)))
        {
            decoded.Should().NotBeNull();
            decoded!.Width.Should().Be(1344);
            decoded.Height.Should().Be(768);
        }

        var noBadgePng = ArticleImageBrandingService.ProcessHeroImageBase64(
            squarePng,
            new HeroImagePostProcessOptions(1200, 624, HeroBadgePosition.None, EncodeAsJpeg: false));
        noBadgePng.MimeType.Should().Be("image/png");
        noBadgePng.BrandStamped.Should().BeFalse();
        noBadgePng.Width.Should().Be(1200);
        noBadgePng.Height.Should().Be(624);

        var leftBadge = ArticleImageBrandingService.ProcessHeroImageBase64(
            squarePng,
            new HeroImagePostProcessOptions(1344, 768, HeroBadgePosition.BottomLeft, EncodeAsJpeg: false));
        leftBadge.BrandStamped.Should().BeTrue();
        leftBadge.Base64.Should().NotBe(noBadgePng.Base64);
    }

    [Fact]
    public void SanitizeAndDefaultHeroPrompts_ShouldNeverEmitHexCodes()
    {
        var cleaned = ContentStudioService.SanitizeDiffusionPrompt(
            "```\n\"Architectural studio scene in #17243A and #F59E0B with crisp lighting\"\n```");
        cleaned.Should().NotContain("#17243A").And.NotContain("#F59E0B").And.NotContain("```");

        foreach (var style in HeroImageStudioPresets.Styles)
        {
            var prompt = ContentStudioService.BuildDefaultHeroImagePrompt(
                "Zero-Allocation Parsing in .NET 10",
                "Span<T> parsing",
                style.Id,
                "Keep the framing calm.");
            prompt.Should().NotMatchRegex("#[0-9A-Fa-f]{3,6}");
            prompt.Should().Contain("no text");
            prompt.Should().Contain("Keep the framing calm.");
        }
    }

    [Fact]
    public async Task ArtDirector_ConceptTriad_VisionQa_AndSizedMfluxGeneration_ShouldWorkEndToEnd()
    {
        var (db, factory, connection) = await CreateDbAsync();
        await using var _ = connection;
        var draft = new SeoArticleDraft
        {
            Title = "Lock-Free Channels in .NET 10",
            Topic = "System.Threading.Channels",
            TargetAudience = "Senior .NET engineers",
            Slug = "lock-free-channels-dotnet-10",
            PrimaryKeyword = "System.Threading.Channels",
            MetaDescription = "Designing bounded producer-consumer pipelines without lock contention.",
            ArticleMarkdown = "## Why Channels Beat BlockingCollection\n\nHigh-throughput messaging.\n\n## Backpressure Strategies\n\nBounded capacity.",
            Status = SeoArticleDraftStatuses.PendingReview,
            CreatedBy = "grantwatson"
        };
        db.SeoArticleDrafts.Add(draft);
        await db.SaveChangesAsync();

        var fakeRuntime = new FakeHeroRuntime
        {
            GenerateResponse = "Brushed steel conduits channeling luminous cool blue glass spheres through an anodized slate manifold with subtle warm amber rim light, shallow depth of field, calm dark bottom-right corner, no text.",
            ConceptJsonResponse = """
                {
                  "concepts": [
                    { "label": "Conduit Architecture", "stylePresetId": "editorial-architectural", "rationale": "Visualizes bounded channels.", "prompt": "Precision isometric brushed steel conduits guiding luminous glass orbs across midnight slate planes, subtle warm amber highlight, calm bottom-right negative space, no text." },
                    { "label": "Optical Manifold", "stylePresetId": "dark-studio-hardware", "rationale": "Macro studio hardware feel.", "prompt": "Cinematic macro photography of dark anodized aluminum valves and cool blue optical prisms with warm amber edge light, crisp studio bokeh, uncluttered bottom-right corner, no text." },
                    { "label": "Minimal Flow Planes", "stylePresetId": "minimalist-geometry", "rationale": "Calm geometric flow.", "prompt": "Minimalist Swiss 3D matte slate planes aligned in parallel rhythm with one warm amber focal prism and soft studio shadows, generous calm dark bottom-right space, no text." }
                  ]
                }
                """,
            VisionQaJsonResponse = """
                {
                  "score": 91,
                  "hasUnwantedText": false,
                  "badgeCornerClear": true,
                  "summary": "Crisp lighting and clean negative space in the badge corner.",
                  "suggestedFix": ""
                }
                """,
            ImageResultBase64 = CreateSolidPngBase64(1344, 768, new SKColor(23, 36, 58))
        };

        var service = CreateService(db, factory, fakeRuntime);

        var brief = await service.CraftHeroImageBriefAsync(
            draft.Id, "dark-studio-hardware", "Warmer amber rim light", "gemma4:latest", fakeRuntime);
        brief.Should().Contain("Brushed steel conduits");
        brief.Should().NotContain("#");

        var concepts = await service.CraftHeroConceptSetAsync(draft.Id, "gemma4:latest", fakeRuntime);
        concepts.Should().HaveCount(3);
        concepts.Select(c => c.StylePresetId).Should().OnlyHaveUniqueItems();

        var updated = await service.GenerateHeroImageAsync(
            new DraftHeroImageGenerationRequest
            {
                DraftId = draft.Id,
                Prompt = brief,
                Model = "mflux/flux2-klein-4b",
                BrandStamp = true,
                BadgePosition = HeroBadgePosition.BottomRight,
                Width = 1344,
                Height = 768,
                Steps = 4,
                Seed = 4242,
                OptimizeAsJpeg = true,
                PerformedBy = "grantwatson"
            },
            fakeRuntime);

        updated.Should().NotBeNull();
        fakeRuntime.LastImageModel.Should().Be("mflux/flux2-klein-4b");
        fakeRuntime.LastImageOptions.Should().Be(new OllamaImageOptions(1344, 768, 4, 4242));
        updated!.HeroImage.ConfiguredModel.Should().Be("mflux/flux2-klein-4b");
        updated.HeroImage.DataUri.Should().StartWith("data:image/jpeg;base64,");
        updated.VisualAssets.Should().Contain(a => a.Kind == "Hero" && a.BrandStamped);
        var persistedDraft = await db.SeoArticleDrafts.AsNoTracking().SingleAsync(x => x.Id == draft.Id);
        persistedDraft.HeroImageProvider.Should().Be("LocalMacMflux");

        var qa = await service.EvaluateHeroImageQualityAsync(
            updated.HeroImage.DataUri, updated.Title, "gemma4:latest", fakeRuntime);
        qa.Evaluated.Should().BeTrue();
        qa.Passed.Should().BeTrue();
        qa.Score.Should().Be(91);
        qa.HasUnwantedText.Should().BeFalse();
        fakeRuntime.LastVisionImageCount.Should().Be(1);
    }

    [Fact]
    public void PowerGateScript_ShouldExposeApacheMfluxModelsWithoutWakingOllama()
    {
        var root = Path.GetFullPath(Path.Combine(AppContext.BaseDirectory, "../../../../.."));
        var script = File.ReadAllText(Path.Combine(root, "scripts/ollama-power-gate.py"));

        script.Should().Contain("mflux/flux2-klein-4b")
            .And.Contain("mflux-generate-flux2")
            .And.Contain("merge_mflux_tags")
            .And.Contain("run_mflux_generate")
            .And.Contain("_mflux_lock")
            .And.NotContain("flux2-klein-9b");
    }

    private static string CreateSolidPngBase64(int width, int height, SKColor color)
    {
        using var surface = SKSurface.Create(new SKImageInfo(width, height));
        surface.Canvas.Clear(color);
        using var image = surface.Snapshot();
        using var data = image.Encode(SKEncodedImageFormat.Png, 90);
        return Convert.ToBase64String(data.ToArray());
    }

    private static async Task<(ApplicationDbContext Db, IAppDbContextFactory Factory, SqliteConnection Connection)> CreateDbAsync()
    {
        var connection = new SqliteConnection("Data Source=:memory:");
        await connection.OpenAsync();
        var options = new DbContextOptionsBuilder<ApplicationDbContext>()
            .UseSqlite(connection)
            .Options;
        var db = new ApplicationDbContext(options);
        await db.Database.EnsureCreatedAsync();
        return (db, new SqliteFactory(options), connection);
    }

    private static ContentStudioService CreateService(ApplicationDbContext db, IAppDbContextFactory factory, IOllamaService runtime) =>
        new(
            db,
            factory,
            runtime,
            new StubOfferScorer(),
            new StubAffiliateSuggestions(),
            new SiteSettingsService(db),
            Options.Create(new ContentStudioOptions()),
            NullLogger<ContentStudioService>.Instance);

    private sealed class SqliteFactory(DbContextOptions<ApplicationDbContext> options) : IAppDbContextFactory
    {
        public Task<IAppDbContext> CreateDbContextAsync(CancellationToken cancellationToken = default) =>
            Task.FromResult<IAppDbContext>(new ApplicationDbContext(options));
    }

    private sealed class StubOfferScorer : IAffiliateOfferScoringService
    {
        public Task<IReadOnlyList<ScoredAffiliateOfferView>> ScoreOffersAsync(ArticleGenerationRequest request, int maxOffers, CancellationToken cancellationToken = default) =>
            Task.FromResult<IReadOnlyList<ScoredAffiliateOfferView>>([]);
    }

    private sealed class StubAffiliateSuggestions : IAffiliateSuggestionService
    {
        public Task<GenerateSuggestionsResult> GenerateForArticleAsync(Guid articleId, CancellationToken cancellationToken = default) =>
            Task.FromResult(new GenerateSuggestionsResult { IsSuccess = true });
        public Task<GenerateSuggestionsResult> GenerateForAllArticlesAsync(CancellationToken cancellationToken = default) =>
            Task.FromResult(new GenerateSuggestionsResult { IsSuccess = true });
        public Task<GenerateSuggestionsResult> GenerateForUnmatchedArticlesAsync(CancellationToken cancellationToken = default) =>
            Task.FromResult(new GenerateSuggestionsResult { IsSuccess = true });
        public Task<IReadOnlyList<ArticleSuggestionGroupView>> ListPendingSuggestionsAsync(CancellationToken cancellationToken = default) =>
            Task.FromResult<IReadOnlyList<ArticleSuggestionGroupView>>([]);
        public Task ApplySuggestionAsync(Guid suggestionId, CancellationToken cancellationToken = default) => Task.CompletedTask;
        public Task ApplyAllForArticleAsync(Guid articleId, CancellationToken cancellationToken = default) => Task.CompletedTask;
        public Task DismissSuggestionAsync(Guid suggestionId, CancellationToken cancellationToken = default) => Task.CompletedTask;
    }

    private sealed class FakeHeroRuntime : IOllamaService
    {
        public string GenerateResponse { get; set; } = string.Empty;
        public string ConceptJsonResponse { get; set; } = string.Empty;
        public string VisionQaJsonResponse { get; set; } = string.Empty;
        public string ImageResultBase64 { get; set; } = string.Empty;
        public string? LastImageModel { get; private set; }
        public OllamaImageOptions? LastImageOptions { get; private set; }
        public int LastVisionImageCount { get; private set; }

        public Task<string> GenerateAsync(string model, string systemPrompt, string userPrompt, CancellationToken ct = default) =>
            Task.FromResult(systemPrompt.Contains("\"concepts\"", StringComparison.OrdinalIgnoreCase)
                ? ConceptJsonResponse
                : GenerateResponse);

        public async IAsyncEnumerable<string> GenerateStreamAsync(string model, string systemPrompt, string userPrompt, [System.Runtime.CompilerServices.EnumeratorCancellation] CancellationToken ct = default)
        {
            await Task.CompletedTask;
            yield return GenerateResponse;
        }

        public Task<IReadOnlyCollection<string>> ListModelsAsync(CancellationToken ct = default) =>
            Task.FromResult<IReadOnlyCollection<string>>(["gemma4:latest", "mflux/flux2-klein-4b"]);

        public Task PullModelAsync(string model, CancellationToken ct = default) => Task.CompletedTask;
        public Task DeleteModelAsync(string model, CancellationToken ct = default) => Task.CompletedTask;

        public Task<string> GenerateImageAsync(string model, string prompt, CancellationToken ct = default) =>
            GenerateImageAsync(model, prompt, options: null, ct);

        public Task<string> GenerateImageAsync(string model, string prompt, OllamaImageOptions? options, CancellationToken ct = default)
        {
            LastImageModel = model;
            LastImageOptions = options;
            return Task.FromResult(ImageResultBase64);
        }

        public Task<OllamaChatResponse> ChatAsync(
            string model,
            IReadOnlyList<OllamaChatMessage> messages,
            IReadOnlyList<OllamaToolDefinition>? tools = null,
            CancellationToken ct = default)
        {
            LastVisionImageCount = messages.Sum(m => m.Images?.Count ?? 0);
            return Task.FromResult(new OllamaChatResponse(VisionQaJsonResponse, Array.Empty<OllamaToolCall>()));
        }
    }
}
