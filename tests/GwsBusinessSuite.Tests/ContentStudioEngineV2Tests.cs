using System.Net;
using System.Text;
using FluentAssertions;
using GwsBusinessSuite.Application.Abstractions;
using GwsBusinessSuite.Application.AffiliateSuggestions;
using GwsBusinessSuite.Application.CmsBuilder;
using GwsBusinessSuite.Application.ContentStudio;
using GwsBusinessSuite.Application.Growth;
using GwsBusinessSuite.Application.Settings;
using GwsBusinessSuite.Domain.Entities;
using GwsBusinessSuite.Infrastructure.Data;
using GwsBusinessSuite.Infrastructure.Services;
using Microsoft.Data.Sqlite;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Caching.Memory;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;
using SkiaSharp;

namespace GwsBusinessSuite.Tests;

public sealed class ContentStudioEngineV2Tests : IDisposable
{
    private readonly SqliteConnection _connection;
    private readonly DbContextOptions<ApplicationDbContext> _dbOptions;
    private readonly TestDbContextFactory _dbFactory;

    public ContentStudioEngineV2Tests()
    {
        _connection = new SqliteConnection("Data Source=:memory:");
        _connection.Open();
        _dbOptions = new DbContextOptionsBuilder<ApplicationDbContext>()
            .UseSqlite(_connection)
            .Options;
        using var context = new ApplicationDbContext(_dbOptions);
        context.Database.EnsureCreated();
        _dbFactory = new TestDbContextFactory(_dbOptions);
    }

    public void Dispose() => _connection.Dispose();

    [Fact]
    public void ModelRouter_ShouldRouteAppleSiliconRosterByCapability_AndExcludeEmbeddingAndImageModelsFromText()
    {
        var installed = new List<LocalOllamaModelInfo>
        {
            new("qwen3.6:latest", 23_000_000_000, ["completion", "tools", "thinking"]),
            new("qwen2.5-coder:latest", 4_700_000_000, ["completion"]),
            new("gemma4:latest", 9_600_000_000, ["completion", "vision", "thinking"]),
            new("sentinelgpt:latest", 9_600_000_000, ["completion", "vision", "tools"]),
            new("x/z-image-turbo:latest", 12_700_000_000, ["image"]),
            new("embeddinggemma:latest", 620_000_000, ["embedding"]),
            new("nomic-embed-text:latest", 274_000_000, ["embedding"])
        };

        var plan = ContentStudioModelRouter.Resolve(installed);

        plan.WriterModel.Should().Be("qwen3.6:latest");
        plan.CoderModel.Should().Be("qwen2.5-coder:latest");
        plan.FastModel.Should().Be("gemma4:latest");
        plan.ImageModel.Should().Be("x/z-image-turbo:latest");
        plan.ImageModels.Should().Equal("x/z-image-turbo:latest");
        plan.EmbeddingModels.Should().BeEquivalentTo(["embeddinggemma:latest", "nomic-embed-text:latest"]);
        plan.TextModels.Should().NotContain("x/z-image-turbo:latest");
        plan.TextModels.Should().NotContain("embeddinggemma:latest");
        plan.TextModels.Should().NotContain("nomic-embed-text:latest");
    }

    [Fact]
    public async Task TrendResearch_ShouldPassNonEmptyEditorialSystemPrompt_GatherMultiSourceDocs_AndDetectBlogOverlap()
    {
        await using (var seed = new ApplicationDbContext(_dbOptions))
        {
            seed.Articles.Add(new Article
            {
                Title = "Blazor Microservices Gateway Architecture with YARP",
                Slug = "blazor-microservices-gateway-yarp",
                Topic = "Blazor Microservices",
                PrimaryKeyword = "Blazor Microservices",
                BodyMarkdown = "Body",
                Status = ArticleStatuses.Published,
                PublishedAt = DateTimeOffset.UtcNow.AddDays(-5)
            });
            await seed.SaveChangesAsync();
        }

        var handler = new StubHttpHandler(request =>
        {
            var url = request.RequestUri!.AbsoluteUri;
            if (url.Contains("hn.algolia.com"))
            {
                return JsonResponse("""{"hits":[{"title":"Scaling Blazor Server with Microservices","url":"https://news.example.com/blazor-ms","points":88,"num_comments":41,"objectID":"101"}]}""");
            }
            if (url.Contains("dev.to"))
            {
                return JsonResponse("""[{"title":"Blazor Microservices Auth Pitfalls","url":"https://dev.to/author/blazor-ms","description":"Practical auth lessons","public_reactions_count":33,"comments_count":9}]""");
            }
            return new HttpResponseMessage(HttpStatusCode.NotFound);
        });

        var webSearch = new FakeWebSearchService(
            [
                new OllamaWebSearchResult("ASP.NET Core Blazor hosting models", "https://learn.microsoft.com/en-us/aspnet/core/blazor/hosting-models", "Official Blazor hosting documentation."),
                new OllamaWebSearchResult("Building resilient microservices in .NET", "https://andrewlock.net/resilient-microservices-dotnet", "Deep dive into YARP, Polly, and service boundaries.")
            ]);

        var ollama = new CapturingOllamaService("""
            {
              "overallSummary": "Engineering blogs cover YARP routing and Blazor hosting models, but skip end-to-end failure isolation.",
              "whatsBeingSaid": [
                "Use YARP as a BFF gateway in front of Blazor Web App.",
                "Separate interactive UI state from downstream HTTP microservices."
              ],
              "whatsBeingMissed": [
                "Handling SignalR circuit reconnect storms during downstream microservice restarts.",
                "Propagating OpenTelemetry trace context from Blazor circuits through YARP."
              ],
              "controversies": [
                "Modular monolith vs. split microservices for small .NET teams."
              ],
              "suggestions": [
                {
                  "topic": "Surviving Microservice Outages in Blazor Web Apps with YARP and Polly",
                  "primaryKeyword": "Blazor microservices resilience",
                  "secondaryKeywords": "YARP, Polly, SignalR circuits, OpenTelemetry",
                  "rationale": "Closes the production failure-isolation gap left open by introductory tutorials.",
                  "gapAddressed": "Handling SignalR circuit reconnect storms during downstream microservice restarts.",
                  "targetLevel": "Senior",
                  "searchIntent": "Reference Guide",
                  "opportunityScore": 94,
                  "positiveTake": "Clear BFF boundaries keep circuit latency predictable.",
                  "negativeTake": "Distributed hops complicate debugging when trace correlation is missing.",
                  "sourceUrls": ["https://learn.microsoft.com/en-us/aspnet/core/blazor/hosting-models", "https://andrewlock.net/resilient-microservices-dotnet"]
                }
              ]
            }
            """);

        var service = new TrendResearchService(
            new HttpClient(handler),
            ollama,
            new MemoryCache(new MemoryCacheOptions()),
            Options.Create(new ContentStudioOptions()),
            NullLogger<TrendResearchService>.Instance,
            webSearch,
            _dbFactory);

        var result = await service.ResearchTrendsAsync(
            new TrendResearchRequest { FocusArea = "Blazor Microservices", ForceRefresh = true },
            ollama,
            modelOverride: "gemma4:latest");

        ollama.LastSystemPrompt.Should().NotBeNullOrWhiteSpace();
        ollama.LastSystemPrompt.Should().Contain("editorial");
        result.ModelUsed.Should().Be("gemma4:latest");
        result.WhatsBeingSaid.Should().HaveCount(2);
        result.WhatsBeingMissed.Should().HaveCount(2);
        result.Controversies.Should().ContainSingle();
        result.ExistingBlogOverlaps.Should().ContainSingle(o => o.Slug == "blazor-microservices-gateway-yarp");
        result.Signals.Should().Contain(s => s.Tier == "Official Docs" && s.Url.Contains("learn.microsoft.com"));
        result.Signals.Should().Contain(s => s.Tier == "Tech Blogs" && s.Url.Contains("andrewlock.net"));
        result.Suggestions.Should().ContainSingle();
        result.Suggestions[0].OpportunityScore.Should().Be(94);
        result.Suggestions[0].GapAddressed.Should().Contain("SignalR circuit");
        result.Suggestions[0].SourceUrls.Should().Contain("https://andrewlock.net/resilient-microservices-dotnet");
    }

    [Fact]
    public async Task TrendResearch_ShouldRecoverDeterministically_WhenModelRefusesWithModelfileRule()
    {
        var handler = new StubHttpHandler(request =>
        {
            var url = request.RequestUri!.AbsoluteUri;
            return url.Contains("hn.algolia.com")
                ? JsonResponse("""{"hits":[{"title":"Blazor Microservices in 2026","url":"https://example.com/blazor","points":50,"num_comments":12,"objectID":"1"}]}""")
                : JsonResponse("""[{"title":"C# Distributed Systems","url":"https://dev.to/c/dist","public_reactions_count":20,"comments_count":3}]""");
        });

        var refusingOllama = new CapturingOllamaService(
            "I cannot fulfill this request. Generating this structured output would violate the rule: \"Never invent a source, quote, API, application state, person, decision, or action result.\"");

        var service = new TrendResearchService(
            new HttpClient(handler),
            refusingOllama,
            new MemoryCache(new MemoryCacheOptions()),
            Options.Create(new ContentStudioOptions()),
            NullLogger<TrendResearchService>.Instance);

        var result = await service.ResearchTrendsAsync(
            new TrendResearchRequest { FocusArea = "Blazor Microservices" },
            refusingOllama,
            modelOverride: "sentinelgpt:latest");

        result.Suggestions.Should().HaveCountGreaterThanOrEqualTo(3);
        result.WhatsBeingMissed.Should().NotBeEmpty();
        result.OverallSummary.Should().NotContain("I cannot fulfill");
    }

    [Fact]
    public async Task ContentStudio_ShouldGenerateBlueprint_AndPersistResearchContextOnDraft()
    {
        await using var context = new ApplicationDbContext(_dbOptions);
        var ollama = new CapturingOllamaService(
            """
            {
              "title": "Blazor Microservices Resilience with YARP",
              "targetDotNetVersion": ".NET 10 / C# 14",
              "targetAudience": "Mid-to-senior C# and .NET developers",
              "primaryKeyword": "Blazor microservices resilience",
              "secondaryKeywords": "YARP, Polly, SignalR",
              "plannedHeroImagePrompt": "Isometric microservices gateway diagram in navy and amber, no text",
              "sections": [
                {
                  "heading": "Why Blazor circuits amplify downstream timeouts",
                  "keyPoints": "Explain thread pool and circuit backpressure.",
                  "plannedCodeExample": "Typed HttpClient with standard resilience handler",
                  "plannedVisualKind": "Mermaid"
                }
              ]
            }
            """);

        var studio = new ContentStudioService(
            context,
            _dbFactory,
            ollama,
            new EmptyOfferScoringService(),
            new NoOpAffiliateSuggestionService(),
            new StubSiteSettingsService(),
            Options.Create(new ContentStudioOptions()),
            NullLogger<ContentStudioService>.Instance);

        var research = new ArticleResearchContext
        {
            SearchQuery = "Blazor Microservices",
            OverallSummary = "Blogs cover basics but omit circuit resilience.",
            WhatsBeingSaid = ["Use YARP as a BFF."],
            WhatsBeingMissed = ["Circuit timeout isolation."],
            SelectedTopic = "Blazor Microservices Resilience with YARP",
            SelectedGapAddressed = "Circuit timeout isolation.",
            Sources = [new ArticleResearchSource("Blazor Hosting", "https://learn.microsoft.com/blazor", "learn.microsoft.com", "Official Docs")]
        };

        var request = new ArticleGenerationRequest
        {
            Topic = "Blazor Microservices Resilience with YARP",
            TargetAudience = "Mid-to-senior C# and .NET developers",
            PrimaryKeyword = "Blazor microservices resilience",
            SecondaryKeywords = "YARP, Polly",
            FastModel = "gemma4:latest",
            Model = "qwen3.6:latest",
            ResearchContext = research
        };

        var blueprint = await studio.GenerateBlueprintAsync(request, ollama);

        blueprint.Title.Should().Be("Blazor Microservices Resilience with YARP");
        blueprint.Sections.Should().ContainSingle();
        ollama.LastModel.Should().Be("gemma4:latest");

        var prompt = ContentStudioService.BuildPrompt(new ArticleGenerationRequest
        {
            Topic = request.Topic,
            TargetAudience = request.TargetAudience,
            PrimaryKeyword = request.PrimaryKeyword,
            SecondaryKeywords = request.SecondaryKeywords,
            ResearchContext = research,
            Blueprint = blueprint
        });
        prompt.Should().Contain("Circuit timeout isolation.");
        prompt.Should().Contain("https://learn.microsoft.com/blazor");
        prompt.Should().Contain("Why Blazor circuits amplify downstream timeouts");

        // Stream generation and confirm ResearchContext persists and reloads.
        var writerOllama = new CapturingOllamaService(
            "# Blazor Microservices Resilience with YARP\n\nThis guide covers Blazor microservices resilience for .NET 10.\n\n```csharp\nvar count = new[] { 1, 2, 3 }.Length;\n```\n");

        ArticleGenerationResult? saved = null;
        await foreach (var chunk in studio.GenerateArticleStreamAsync(
            new ArticleGenerationRequest
            {
                Topic = request.Topic,
                TargetAudience = request.TargetAudience,
                PrimaryKeyword = request.PrimaryKeyword,
                SecondaryKeywords = request.SecondaryKeywords,
                Model = "qwen3.6:latest",
                ResearchContext = research,
                Blueprint = blueprint,
                IncludeSourceBasisOnPublish = true
            },
            writerOllama))
        {
            if (chunk.CompletedDraft is not null) saved = chunk.CompletedDraft;
        }

        saved.Should().NotBeNull();
        saved!.IncludeSourceBasisOnPublish.Should().BeTrue();
        saved.ResearchContext.Should().NotBeNull();
        saved.ResearchContext!.SearchQuery.Should().Be("Blazor Microservices");
        saved.ResearchContext.SelectedGapAddressed.Should().Be("Circuit timeout isolation.");
        saved.ResearchContext.Sources.Should().ContainSingle(s => s.Url == "https://learn.microsoft.com/blazor");
    }

    [Fact]
    public void BrandBadgeStamping_ShouldPreserveDimensionsAndStampOfficialGrantWatsonFaviconColorsInBottomRight()
    {
        var rawPng = CreateSolidPngBytes(320, 200, SKColors.White);

        var (stampedBytes, stamped) = ArticleImageBrandingService.StampBrandBadge(rawPng);

        stamped.Should().BeTrue();
        using var decoded = SKBitmap.Decode(stampedBytes);
        decoded.Should().NotBeNull();
        decoded!.Width.Should().Be(320);
        decoded.Height.Should().Be(200);

        // Top-left corner stays untouched white.
        var topLeft = decoded.GetPixel(5, 5);
        topLeft.Red.Should().Be(255);
        topLeft.Green.Should().Be(255);
        topLeft.Blue.Should().Be(255);

        // Bottom-right region contains the official navy (#17243A) and amber (#F59E0B) badge pixels.
        var hasNavy = false;
        var hasAmber = false;
        for (var y = 140; y < 195; y++)
        {
            for (var x = 250; x < 315; x++)
            {
                var p = decoded.GetPixel(x, y);
                if (p.Red < 45 && p.Green < 55 && p.Blue is >= 45 and <= 80) hasNavy = true;
                if (p.Red > 210 && p.Green is >= 130 and <= 185 && p.Blue < 45) hasAmber = true;
            }
        }
        hasNavy.Should().BeTrue("the official #17243A dark navy badge background must be stamped");
        hasAmber.Should().BeTrue("the official #F59E0B amber accent dot must be stamped");
    }

    [Fact]
    public async Task SurgicalCodeRepair_ShouldUseCoderModelAndPatchOnlyTheFailingCSharpBlock()
    {
        await using var context = new ApplicationDbContext(_dbOptions);
        const string initialDraft = """
            # Resilient HTTP Clients in .NET

            UNIQUE_PROSE_SENTINEL_MARKER stays completely intact across surgical repair.

            ```csharp
            var items = new[] { "alpha", "beta" };
            var count = items.Length;
            ```

            ```csharp
            using var client = new HttpClient();
            var value = await client.GetImaginaryMagicJsonAsync("https://example.com");
            ```
            """;

        var scriptedOllama = new ScriptedOllamaService(
            streamReply: initialDraft,
            generateReplies:
            [
                """
                ```csharp
                using var client = new HttpClient();
                var value = await client.GetStringAsync("https://example.com");
                ```
                """
            ]);

        var studio = new ContentStudioService(
            context,
            _dbFactory,
            scriptedOllama,
            new EmptyOfferScoringService(),
            new NoOpAffiliateSuggestionService(),
            new StubSiteSettingsService(),
            Options.Create(new ContentStudioOptions()),
            NullLogger<ContentStudioService>.Instance);

        ArticleGenerationResult? saved = null;
        await foreach (var chunk in studio.GenerateArticleStreamAsync(
            new ArticleGenerationRequest
            {
                Topic = "Resilient HTTP Clients in .NET",
                TargetAudience = "Senior .NET engineers",
                PrimaryKeyword = "Resilient HTTP Clients",
                Model = "qwen3.6:latest",
                CoderModel = "qwen2.5-coder:latest"
            },
            scriptedOllama))
        {
            if (chunk.CompletedDraft is not null) saved = chunk.CompletedDraft;
        }

        saved.Should().NotBeNull();
        scriptedOllama.GenerateCalls.Should().ContainSingle(c => c.Model == "qwen2.5-coder:latest");
        saved!.Markdown.Should().Contain("UNIQUE_PROSE_SENTINEL_MARKER");
        saved.Markdown.Should().Contain("GetStringAsync");
        saved.Markdown.Should().NotContain("GetImaginaryMagicJsonAsync");
        GeneratedCodeVerifier.Verify(saved.Markdown).IsClean.Should().BeTrue();
    }

    [Fact]
    public async Task VerifyDraftAsync_ShouldRunAllFourLayers_FlagBlockers_AndSupportLocalVisualAndClaimFixes()
    {
        await using (var seed = new ApplicationDbContext(_dbOptions))
        {
            seed.Articles.Add(new Article
            {
                Title = "Existing Live Guide",
                Slug = "existing-live-guide",
                Topic = "Existing",
                BodyMarkdown = "Body",
                Status = ArticleStatuses.Published,
                PublishedAt = DateTimeOffset.UtcNow.AddDays(-2)
            });
            await seed.SaveChangesAsync();
        }

        await using var context = new ApplicationDbContext(_dbOptions);
        var draftMarkdown = """
            # Blazor Microservices Reference Guide

            This Blazor Microservices reference guide links to [an existing post](/blog/existing-live-guide) and [a broken post](/blog/does-not-exist).

            .NET 10 always increases throughput by 900% in every workload. [VERIFY: confirm exact benchmark]

            ```csharp
            var ok = string.Join(",", new[] { "a", "b" });
            ```
            """;

        var fakeMedia = new FakeMediaLibraryService();
        var webSearch = new FakeWebSearchService(
            [new OllamaWebSearchResult(".NET 10 Performance", "https://devblogs.microsoft.com/dotnet/performance-dotnet-10", ".NET 10 improves throughput selectively depending on workload; no universal 900% claim.")]);

        var verifyOllama = new ScriptedOllamaService(
            streamReply: draftMarkdown,
            generateReplies:
            [
                """{"verdict":"Contradicted","confidence":95,"reason":"Official .NET 10 docs do not support a universal 900% throughput gain."}""",
                """{"verdict":"Supported","confidence":92,"reason":"Consistent with official documentation."}""",
                """
                # Blazor Microservices Reference Guide

                This Blazor Microservices reference guide links to [an existing post](/blog/existing-live-guide).

                .NET 10 delivers targeted throughput improvements depending on workload profile.

                ```csharp
                var ok = string.Join(",", new[] { "a", "b" });
                ```
                """
            ],
            imageBase64: Convert.ToBase64String(CreateSolidPngBytes(256, 160, SKColors.LightGray)));

        var studio = new ContentStudioService(
            context,
            _dbFactory,
            verifyOllama,
            new EmptyOfferScoringService(),
            new NoOpAffiliateSuggestionService(),
            new StubSiteSettingsService(),
            Options.Create(new ContentStudioOptions()),
            NullLogger<ContentStudioService>.Instance,
            mediaLibrary: fakeMedia,
            webSearch: webSearch);

        ArticleGenerationResult? draft = null;
        await foreach (var chunk in studio.GenerateArticleStreamAsync(
            new ArticleGenerationRequest
            {
                Topic = "Blazor Microservices Reference Guide",
                PrimaryKeyword = "Blazor Microservices",
                TargetAudience = "Mid-to-senior developers",
                Model = "qwen3.6:latest",
                ResearchContext = new ArticleResearchContext
                {
                    SearchQuery = "Blazor Microservices",
                    SelectedGapAddressed = "Circuit failure isolation.",
                    Sources = [new ArticleResearchSource(".NET Docs", "https://learn.microsoft.com/dotnet", "learn.microsoft.com", "Official Docs")]
                },
                IncludeSourceBasisOnPublish = true
            },
            verifyOllama))
        {
            if (chunk.CompletedDraft is not null) draft = chunk.CompletedDraft;
        }

        draft.Should().NotBeNull();

        var report = await studio.VerifyDraftAsync(draft!.DraftId, verifyOllama, "gemma4:latest");
        report.Should().NotBeNull();
        report!.ReadyToPublish.Should().BeFalse();
        report.CodeBlocksChecked.Should().Be(1);
        report.CodeBlocksPassed.Should().Be(1);
        report.Claims.Should().Contain(c => c.Verdict == "Contradicted");
        report.Links.Should().Contain(l => l.Url == "/blog/existing-live-guide" && l.IsValid);
        report.Links.Should().Contain(l => l.Url == "/blog/does-not-exist" && !l.IsValid);
        report.BlockingIssues.Should().Contain(i => i.Contains("[VERIFY"));
        report.BlockingIssues.Should().Contain(i => i.Contains("broken internal"));
        report.BlockingIssues.Should().Contain(i => i.Contains("contradicted"));

        // Local Mac hero image + inline illustration with brand stamp + MediaLibrary upload.
        var heroUpdated = await studio.GenerateHeroImageAsync(
            new DraftHeroImageGenerationRequest
            {
                DraftId = draft.DraftId,
                Prompt = "Isometric .NET architecture",
                Model = "x/z-image-turbo:latest",
                BrandStamp = true,
                PerformedBy = "grant"
            },
            verifyOllama);
        heroUpdated.Should().NotBeNull();
        heroUpdated!.HeroImage.ConfiguredModel.Should().Be("x/z-image-turbo:latest");
        heroUpdated.HeroImage.DataUri.Should().StartWith("data:image/png;base64,");
        heroUpdated.VisualAssets.Should().Contain(a => a.Kind == "Hero" && a.BrandStamped);

        var inline = await studio.GenerateInlineImageAsync(
            new DraftInlineImageGenerationRequest
            {
                DraftId = draft.DraftId,
                Prompt = "Request pipeline diagram",
                AltText = "Request pipeline",
                Model = "x/z-image-turbo:latest",
                BrandStamp = true,
                PerformedBy = "grant"
            },
            verifyOllama);
        inline.Should().NotBeNull();
        inline!.Asset.UrlOrDataUri.Should().StartWith("/media/");
        inline.MarkdownSnippet.Should().Be($"![Request pipeline]({inline.Asset.UrlOrDataUri})");
        inline.Asset.BrandStamped.Should().BeTrue();

        // Surgical claim fix updates draft markdown.
        var fixedDraft = await studio.FixClaimFromSourceAsync(
            draft.DraftId,
            ".NET 10 always increases throughput by 900% in every workload.",
            "Official .NET 10 docs show workload-dependent improvements.",
            verifyOllama,
            "qwen3.6:latest",
            "grant");
        fixedDraft.Should().NotBeNull();
        fixedDraft!.Markdown.Should().NotContain("[VERIFY:");

        // Approve & publish appends Technical Basis & References cleanly once.
        await studio.ApproveDraftAsync(new DraftDecisionRequest { DraftId = draft.DraftId, PerformedBy = "grant" });
        await studio.PublishDraftToSiteAsync(new DraftPublishRequest { DraftId = draft.DraftId, PerformedBy = "grant" });

        await using var checkDb = new ApplicationDbContext(_dbOptions);
        var liveArticle = await checkDb.Articles.FirstAsync(a => a.SourceDraftId == draft.DraftId);
        liveArticle.BodyMarkdown.Should().Contain("## Technical Basis & References");
        liveArticle.BodyMarkdown.Should().Contain("https://learn.microsoft.com/dotnet");
    }

    [Fact]
    public void ComputeStaggeredDates_ShouldHandleEveryNDaysWeeklyAndTueThuPresets()
    {
        var mondayMorning = new DateTimeOffset(2027, 1, 4, 14, 0, 0, TimeSpan.Zero); // Monday

        var every3 = ContentStudioService.ComputeStaggeredDates(mondayMorning, 3, "Every3Days");
        every3.Should().Equal(
            mondayMorning,
            mondayMorning.AddDays(3),
            mondayMorning.AddDays(6));

        var tueThu = ContentStudioService.ComputeStaggeredDates(mondayMorning, 4, "TueThu");
        tueThu.Select(d => d.DayOfWeek).Should().Equal(
            DayOfWeek.Tuesday,
            DayOfWeek.Thursday,
            DayOfWeek.Tuesday,
            DayOfWeek.Thursday);
        tueThu[0].Should().Be(new DateTimeOffset(2027, 1, 5, 14, 0, 0, TimeSpan.Zero));
        tueThu[1].Should().Be(new DateTimeOffset(2027, 1, 7, 14, 0, 0, TimeSpan.Zero));
        tueThu[2].Should().Be(new DateTimeOffset(2027, 1, 12, 14, 0, 0, TimeSpan.Zero));
    }

    [Fact]
    public async Task SeriesFactory_ShouldRunRamBatchedPhases_CheckpointedInSqlite_AndScheduleStaggeredWithSocialDrafts()
    {
        await using var context = new ApplicationDbContext(_dbOptions);
        var planJson = """
            {
              "seriesTitle": "Production Blazor Microservices",
              "premise": "Build resilient Blazor Web Apps backed by .NET 10 microservices.",
              "sharedSampleDomain": "OrderFulfillmentGateway (.NET 10 + YARP)",
              "targetAudience": "Mid-to-senior C# engineers",
              "defaultCadenceDays": 3,
              "parts": [
                {
                  "order": 1,
                  "title": "Part 1: Defining BFF Contracts with YARP",
                  "primaryKeyword": "Blazor YARP BFF contracts",
                  "secondaryKeywords": "YARP, ASP.NET Core",
                  "goal": "Establish OrderFulfillmentGateway boundaries.",
                  "keyApisAndCode": "OrderFulfillmentGateway class",
                  "continuityBridge": "Next: resilient HTTP calls."
                },
                {
                  "order": 2,
                  "title": "Part 2: Circuit Resilience and Timeouts",
                  "primaryKeyword": "Blazor circuit resilience",
                  "secondaryKeywords": "Polly, HttpClient",
                  "goal": "Protect circuits from slow backends.",
                  "keyApisAndCode": "Timeout policies",
                  "continuityBridge": "Next: OpenTelemetry tracing."
                }
              ]
            }
            """;

        var batchOllama = new SeriesOrderTrackingOllamaService(
            planReply: planJson,
            partMarkdowns:
            [
                """
                # Part 1: Defining BFF Contracts with YARP

                ```csharp
                public sealed record OrderFulfillmentGateway(string Name);
                ```
                """,
                """
                # Part 2: Circuit Resilience and Timeouts

                ```csharp
                var ok = new[] { 1, 2 }.Length;
                ```
                """
            ],
            imageBase64: Convert.ToBase64String(CreateSolidPngBytes(240, 140, SKColors.White)));

        var fakeSocial = new RecordingSocialPublishingService();

        var studio = new ContentStudioService(
            context,
            _dbFactory,
            batchOllama,
            new EmptyOfferScoringService(),
            new NoOpAffiliateSuggestionService(),
            new StubSiteSettingsService(),
            Options.Create(new ContentStudioOptions()),
            NullLogger<ContentStudioService>.Instance,
            socialPublishingService: fakeSocial);

        var plan = await studio.PlanSeriesAsync(new SeriesPlanRequest
        {
            TopicOrPremise = "Production Blazor Microservices",
            PartCount = 2,
            DefaultCadenceDays = 3,
            Model = "gemma4:latest"
        }, batchOllama);

        plan.Parts.Should().HaveCount(2);
        plan.SharedSampleDomain.Should().Contain("OrderFulfillmentGateway");

        var savedSeries = await studio.SaveSeriesPlanAsync(null, plan, "grant");
        savedSeries.Plan.Should().NotBeNull();
        savedSeries.DefaultCadenceDays.Should().Be(3);

        var job = await studio.StartSeriesBatchJobAsync(
            savedSeries.SeriesId,
            writerModel: "qwen3.6:latest",
            coderModel: "qwen2.5-coder:latest",
            fastModel: "gemma4:latest",
            imageModel: "x/z-image-turbo:latest",
            generateHeroImages: true,
            performedBy: "grant");

        job.TotalSteps.Should().Be(4); // 2 text + 2 hero images

        ContentStudioJobView? current = job;
        while (current is not null && current.Status == ContentStudioJobStatuses.Running)
        {
            current = await studio.AdvanceSeriesBatchJobStepAsync(job.JobId, batchOllama);
        }

        current.Should().NotBeNull();
        current!.Status.Should().Be(ContentStudioJobStatuses.Completed);
        current.CompletedSteps.Should().Be(4);

        // RAM-batching invariant: ALL text generation calls happen before ANY image generation call!
        batchOllama.CallSequence.Should().Equal("plan", "text", "text", "image", "image");
        // Part 2 prompt received Part 1's declared C# type signature and shared domain!
        batchOllama.TextUserPrompts[1].Should().Contain("OrderFulfillmentGateway");

        // Staggered scheduled publishing starting 5 days from now, every 3 days, with social launch drafts.
        var startAt = DateTimeOffset.UtcNow.AddDays(5);
        var scheduled = await studio.ScheduleSeriesPublishAsync(new SeriesSchedulePublishRequest
        {
            SeriesId = savedSeries.SeriesId,
            StartAt = startAt,
            CadencePreset = "Every3Days",
            IncludePendingDrafts = true,
            QueueSocialPosts = true,
            PerformedBy = "grant"
        });

        scheduled.ScheduledCount.Should().Be(2);
        scheduled.SocialDraftsQueued.Should().Be(2);

        await using var verifyDb = new ApplicationDbContext(_dbOptions);
        var publishedArticles = await verifyDb.Articles
            .OrderBy(a => a.PublishedAtUnixSeconds)
            .ToListAsync();
        publishedArticles.Should().HaveCount(2);
        (publishedArticles[1].PublishedAt!.Value - publishedArticles[0].PublishedAt!.Value)
            .Should().BeCloseTo(TimeSpan.FromDays(3), TimeSpan.FromSeconds(5));

        fakeSocial.SavedDrafts.Should().HaveCount(2);
        fakeSocial.SavedDrafts[0].ScheduledFor.Should().BeCloseTo(startAt.AddMinutes(30), TimeSpan.FromSeconds(5));
        fakeSocial.SavedDrafts[0].Targets.Should().Contain(t => t.Content.Contains("utm_source=linkedin"));
        fakeSocial.SavedDrafts[0].Options?.MediaUrl.Should().Contain("/og-image/");
    }

    [Fact]
    public void BlogPostBody_ShouldRenderSeriesNavigationWithPreviousAndNextInstallments()
    {
        var nav = new ArticleSeriesNavigationView(
            SeriesTitle: "Production Blazor Microservices",
            CurrentPart: 2,
            TotalPublishedParts: 3,
            TotalPlannedParts: 4,
            Previous: new ArticleSeriesNavigationItem(1, "Defining BFF Contracts", "defining-bff-contracts"),
            Next: new ArticleSeriesNavigationItem(3, "OpenTelemetry Tracing", "opentelemetry-tracing"),
            PublishedParts:
            [
                new ArticleSeriesNavigationItem(1, "Defining BFF Contracts", "defining-bff-contracts"),
                new ArticleSeriesNavigationItem(2, "Circuit Resilience", "circuit-resilience"),
                new ArticleSeriesNavigationItem(3, "OpenTelemetry Tracing", "opentelemetry-tracing")
            ]);

        var html = PublicSiteHtmlRenderer.BlogPostBody(
            title: "Circuit Resilience",
            metaDescription: "Protect Blazor circuits.",
            author: "Grant Watson",
            publishedAt: DateTimeOffset.UtcNow,
            estimatedReadingTime: "7 min",
            primaryKeyword: "Blazor circuit resilience",
            heroImageUrl: null,
            heroImageAltText: string.Empty,
            heroImageCaption: string.Empty,
            bodyMarkdown: "## Overview\n\nContent.",
            slug: "circuit-resilience",
            seriesNavigation: nav);

        html.Should().Contain("blog-series-nav");
        html.Should().Contain("Series · Part 2 of 4");
        html.Should().Contain("Production Blazor Microservices");
        html.Should().Contain("/blog/defining-bff-contracts");
        html.Should().Contain("/blog/opentelemetry-tracing");
        html.Should().Contain("All published parts (3)");
    }

    [Fact]
    public void ModelRouter_ShouldPreferHistoricallyHigherScoringInstalledModel_WithClearRoutingReason()
    {
        var installed = new List<LocalOllamaModelInfo>
        {
            new("qwen3.6:latest", 23_000_000_000, ["completion"]),
            new("phi4:latest", 14_700_000_000, ["completion"]),
            new("qwen2.5-coder:latest", 4_700_000_000, ["completion"]),
            new("x/z-image-turbo:latest", 12_700_000_000, ["image"])
        };

        var outcomes = new List<ModelOutcomeSummary>
        {
            new("qwen3.6:latest", DraftsGenerated: 4, ApprovedCount: 1, RejectedCount: 3, ApprovalRate: 0.25, FirstPassRoslynRate: 0.25, AverageSeoScore: 68, AverageEditDistance: 0.65, CompositeScore: 42.0),
            new("phi4:latest", DraftsGenerated: 4, ApprovedCount: 4, RejectedCount: 0, ApprovalRate: 1.0, FirstPassRoslynRate: 1.0, AverageSeoScore: 95, AverageEditDistance: 0.08, CompositeScore: 95.8)
        };

        var plan = ContentStudioModelRouter.Resolve(installed, historicalOutcomes: outcomes, topicHint: "C# EF Core API benchmarks");

        plan.WriterModel.Should().Be("phi4:latest");
        plan.RoutingReason.Should().Contain("Outcome-smart pick: phi4:latest");
        plan.RoutingReason.Should().Contain("100% 1st-pass compile");
    }

    [Fact]
    public async Task RequestRevision_ShouldSupportSurgicalSectionEditing_InPlaceFullEditing_AndRuleCapture()
    {
        await using var context = new ApplicationDbContext(_dbOptions);
        const string initialDraft = """
            # Blazor YARP Gateway Guide

            ## Architecture

            Core architecture notes with ![Gateway diagram](/media/diagram-1).

            ## Common Pitfalls

            Watch out for default timeouts.
            """;

        var scripted = new ScriptedOllamaService(
            streamReply: initialDraft,
            generateReplies:
            [
                """
                ## Common Pitfalls

                Watch out for default timeouts and configure explicit Polly timeout handlers.

                ```csharp
                var timeout = TimeSpan.FromSeconds(15);
                ```
                """,
                """
                # Blazor YARP Gateway Guide

                ## Architecture

                UNSAVED_MANUAL_TWEAK architecture notes.

                ## Common Pitfalls

                Updated full-article pitfalls with SignalR reconnect guidance.
                """
            ]);

        var studio = new ContentStudioService(
            context,
            _dbFactory,
            scripted,
            new EmptyOfferScoringService(),
            new NoOpAffiliateSuggestionService(),
            new StubSiteSettingsService(),
            Options.Create(new ContentStudioOptions()),
            NullLogger<ContentStudioService>.Instance);

        ArticleGenerationResult? generated = null;
        await foreach (var chunk in studio.GenerateArticleStreamAsync(
            new ArticleGenerationRequest
            {
                Topic = "Blazor YARP Gateway Guide",
                PrimaryKeyword = "Blazor YARP Gateway",
                TargetAudience = "Senior .NET engineers",
                Model = "qwen3.6:latest",
                CoderModel = "qwen2.5-coder:latest"
            },
            scripted))
        {
            if (chunk.CompletedDraft is not null) generated = chunk.CompletedDraft;
        }
        generated.Should().NotBeNull();
        generated!.WriterModelUsed.Should().Be("qwen3.6:latest");

        // 1) Section-targeted surgical revision preserves unsaved edits in ## Architecture and inline media.
        var editedLocally = generated.Markdown.Replace("Core architecture notes", "UNSAVED_MANUAL_TWEAK architecture notes");
        var sectionRevised = await studio.RequestRevisionAsync(new DraftRevisionRequest
        {
            DraftId = generated.DraftId,
            RequestedModifications = "Add explicit Polly timeout code example.",
            TargetSectionHeading = "Common Pitfalls",
            CurrentMarkdownOverride = editedLocally,
            Model = "qwen3.6:latest",
            CoderModel = "qwen2.5-coder:latest",
            SaveAsEditorialRule = true,
            PerformedBy = "grant"
        }, scripted);

        sectionRevised.Should().NotBeNull();
        scripted.GenerateCalls[0].UserPrompt.Should().Contain("Current section Markdown to edit in place");
        scripted.GenerateCalls[0].UserPrompt.Should().NotContain("UNSAVED_MANUAL_TWEAK");
        sectionRevised!.Markdown.Should().Contain("UNSAVED_MANUAL_TWEAK architecture notes");
        sectionRevised.Markdown.Should().Contain("![Gateway diagram](/media/diagram-1)");
        sectionRevised.Markdown.Should().Contain("Polly timeout handlers");
        sectionRevised.VerificationReport.Should().NotBeNull();

        var memories = await studio.ListEditorialMemoriesAsync();
        memories.Should().ContainSingle(m => m.Kind == ContentStudioMemoryKinds.Rule && m.Content.Contains("Polly timeout"));

        // 2) Full-article in-place revision sends actual existing markdown AND preserves dropped /media/ links.
        var fullRevised = await studio.RequestRevisionAsync(new DraftRevisionRequest
        {
            DraftId = generated.DraftId,
            RequestedModifications = "Add SignalR reconnect guidance to Common Pitfalls.",
            Model = "qwen3.6:latest",
            PerformedBy = "grant"
        }, scripted);

        fullRevised.Should().NotBeNull();
        scripted.GenerateCalls[1].UserPrompt.Should().Contain("Existing article Markdown to revise in place:");
        scripted.GenerateCalls[1].UserPrompt.Should().Contain("UNSAVED_MANUAL_TWEAK");
        fullRevised!.Markdown.Should().Contain("SignalR reconnect guidance");
        fullRevised.Markdown.Should().Contain("![Gateway diagram](/media/diagram-1)");
    }

    [Fact]
    public async Task TeacherToStudentLearning_ShouldDistillApprovedExemplar_InjectIntoSentinelGpt_AndExportJsonl()
    {
        await using var context = new ApplicationDbContext(_dbOptions);
        const string teacherArticle = """
            # Resilient EF Core SQLite Patterns

            Production .NET 10 services using Resilient EF Core SQLite patterns need WAL mode and strict cancellation handling.

            ## Core Implementation

            ```csharp
            public sealed record SqliteWritePolicy(TimeSpan LockTimeout);
            ```
            """;

        var teacherOllama = new CapturingOllamaService(teacherArticle);
        var studio = new ContentStudioService(
            context,
            _dbFactory,
            teacherOllama,
            new EmptyOfferScoringService(),
            new NoOpAffiliateSuggestionService(),
            new StubSiteSettingsService(),
            Options.Create(new ContentStudioOptions()),
            NullLogger<ContentStudioService>.Instance);

        // Step 1: Teacher model (qwen3.6) drafts an article and Grant approves it.
        ArticleGenerationResult? teacherDraft = null;
        await foreach (var chunk in studio.GenerateArticleStreamAsync(
            new ArticleGenerationRequest
            {
                Topic = "Resilient EF Core SQLite Patterns",
                PrimaryKeyword = "EF Core SQLite",
                SecondaryKeywords = "WAL mode, CancellationToken",
                TargetAudience = "Mid-to-senior .NET developers",
                Model = "qwen3.6:latest"
            },
            teacherOllama))
        {
            if (chunk.CompletedDraft is not null) teacherDraft = chunk.CompletedDraft;
        }

        teacherDraft.Should().NotBeNull();
        await studio.ApproveDraftAsync(new DraftDecisionRequest { DraftId = teacherDraft!.DraftId, PerformedBy = "grant" });

        // Verify leaderboard telemetry & Golden Exemplar distillation.
        var leaderboard = await studio.GetModelLeaderboardAsync();
        leaderboard.Should().ContainSingle(r => r.ModelName == "qwen3.6:latest" && r.ApprovedCount == 1 && r.FirstPassRoslynRate == 1.0);

        var memories = await studio.ListEditorialMemoriesAsync();
        memories.Should().ContainSingle(m => m.Kind == ContentStudioMemoryKinds.GoldenExemplar && m.SourceModel == "qwen3.6:latest");

        // Step 2: Add a pinned editorial rule.
        await studio.AddEditorialRuleAsync(new CreateEditorialRuleRequest(
            Title: "Always accept CancellationToken",
            Content: "Every async repository or service method must accept CancellationToken cancellationToken = default.",
            TopicTags: "EF Core, SQLite, C#",
            IsPinned: true,
            PerformedBy: "grant"));

        // Step 3: Student model (sentinelgpt:latest) writes a new article and receives BOTH the rule & teacher exemplar!
        var studentOllama = new CapturingOllamaService("# EF Core SQLite Concurrency\n\nBody.\n\n```csharp\nvar n = 1;\n```\n");
        await foreach (var _ in studio.GenerateArticleStreamAsync(
            new ArticleGenerationRequest
            {
                Topic = "EF Core SQLite Concurrency",
                PrimaryKeyword = "EF Core SQLite concurrency",
                TargetAudience = "Mid-to-senior .NET developers",
                Model = "sentinelgpt:latest"
            },
            studentOllama))
        {
        }

        studentOllama.LastUserPrompt.Should().Contain("Every async repository or service method must accept CancellationToken");
        studentOllama.LastUserPrompt.Should().Contain("from qwen3.6:latest");
        studentOllama.LastUserPrompt.Should().Contain("SqliteWritePolicy");

        var updatedMemories = await studio.ListEditorialMemoriesAsync();
        updatedMemories.Should().OnlyContain(m => m.TimesApplied >= 1);

        // Step 4: Export approved MLX LoRA training dataset JSONL.
        var export = await studio.ExportApprovedTrainingDatasetJsonlAsync();
        export.SampleCount.Should().Be(1);
        export.JsonlContent.Should().Contain("\"messages\"");
        export.JsonlContent.Should().Contain("SqliteWritePolicy");
    }

    private static byte[] CreateSolidPngBytes(int width, int height, SKColor color)
    {
        using var surface = SKSurface.Create(new SKImageInfo(width, height, SKColorType.Rgba8888, SKAlphaType.Premul));
        surface.Canvas.Clear(color);
        using var snapshot = surface.Snapshot();
        using var data = snapshot.Encode(SKEncodedImageFormat.Png, 100);
        return data.ToArray();
    }

    private static HttpResponseMessage JsonResponse(string json) => new(HttpStatusCode.OK)
    {
        Content = new StringContent(json, Encoding.UTF8, "application/json")
    };

    private sealed class TestDbContextFactory(DbContextOptions<ApplicationDbContext> options) : IAppDbContextFactory
    {
        public Task<IAppDbContext> CreateDbContextAsync(CancellationToken cancellationToken = default) =>
            Task.FromResult<IAppDbContext>(new ApplicationDbContext(options));
    }

    private sealed class StubHttpHandler(Func<HttpRequestMessage, HttpResponseMessage> factory) : HttpMessageHandler
    {
        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken) =>
            Task.FromResult(factory(request));
    }

    private sealed class FakeWebSearchService(IReadOnlyList<OllamaWebSearchResult> results) : IOllamaWebSearchService
    {
        public bool IsConfigured => true;
        public Task<IReadOnlyList<OllamaWebSearchResult>> SearchAsync(string query, int? maxResults = null, CancellationToken ct = default) =>
            Task.FromResult(results);
        public Task<OllamaWebSearchResult> FetchAsync(string url, CancellationToken ct = default) =>
            Task.FromResult(new OllamaWebSearchResult("Fetched", url, "Detailed technical article excerpt covering YARP gateway timeouts and Blazor circuit resilience."));
    }

    private sealed class CapturingOllamaService(string reply) : IOllamaService
    {
        public string? LastModel { get; private set; }
        public string? LastSystemPrompt { get; private set; }
        public string? LastUserPrompt { get; private set; }

        public Task<string> GenerateAsync(string model, string systemPrompt, string userPrompt, CancellationToken ct = default)
        {
            LastModel = model;
            LastSystemPrompt = systemPrompt;
            LastUserPrompt = userPrompt;
            return Task.FromResult(reply);
        }

        public async IAsyncEnumerable<string> GenerateStreamAsync(
            string model,
            string systemPrompt,
            string userPrompt,
            [System.Runtime.CompilerServices.EnumeratorCancellation] CancellationToken ct = default)
        {
            LastModel = model;
            LastSystemPrompt = systemPrompt;
            LastUserPrompt = userPrompt;
            yield return reply;
            await Task.CompletedTask;
        }

        public Task<IReadOnlyCollection<string>> ListModelsAsync(CancellationToken ct = default) =>
            Task.FromResult<IReadOnlyCollection<string>>(["qwen3.6:latest", "gemma4:latest", "x/z-image-turbo:latest"]);
        public Task PullModelAsync(string model, CancellationToken ct = default) => Task.CompletedTask;
        public Task DeleteModelAsync(string model, CancellationToken ct = default) => Task.CompletedTask;
        public Task<string> GenerateImageAsync(string model, string prompt, CancellationToken ct = default) =>
            Task.FromResult(string.Empty);
    }

    private sealed class EmptyOfferScoringService : IAffiliateOfferScoringService
    {
        public Task<IReadOnlyList<ScoredAffiliateOfferView>> ScoreOffersAsync(ArticleGenerationRequest request, int maxOffers, CancellationToken cancellationToken = default) =>
            Task.FromResult<IReadOnlyList<ScoredAffiliateOfferView>>([]);
    }

    private sealed class NoOpAffiliateSuggestionService : IAffiliateSuggestionService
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

    private sealed class StubSiteSettingsService : ISiteSettingsService
    {
        public Task<SiteSettingsView> GetSettingsAsync(CancellationToken cancellationToken = default) =>
            Task.FromResult(new SiteSettingsView(10, null, "Grant Watson", null, null, null, 8));
        public Task SaveSettingsAsync(SiteSettingsView settings, CancellationToken cancellationToken = default) =>
            Task.CompletedTask;
    }

    private sealed class ScriptedOllamaService(
        string streamReply,
        IReadOnlyList<string> generateReplies,
        string imageBase64 = "") : IOllamaService
    {
        private int _index;
        public List<(string Model, string SystemPrompt, string UserPrompt)> GenerateCalls { get; } = new();

        public Task<string> GenerateAsync(string model, string systemPrompt, string userPrompt, CancellationToken ct = default)
        {
            GenerateCalls.Add((model, systemPrompt, userPrompt));
            var reply = _index < generateReplies.Count ? generateReplies[_index++] : generateReplies.LastOrDefault() ?? string.Empty;
            return Task.FromResult(reply);
        }

        public async IAsyncEnumerable<string> GenerateStreamAsync(
            string model,
            string systemPrompt,
            string userPrompt,
            [System.Runtime.CompilerServices.EnumeratorCancellation] CancellationToken ct = default)
        {
            yield return streamReply;
            await Task.CompletedTask;
        }

        public Task<IReadOnlyCollection<string>> ListModelsAsync(CancellationToken ct = default) =>
            Task.FromResult<IReadOnlyCollection<string>>(["qwen3.6:latest", "qwen2.5-coder:latest", "gemma4:latest", "x/z-image-turbo:latest"]);
        public Task PullModelAsync(string model, CancellationToken ct = default) => Task.CompletedTask;
        public Task DeleteModelAsync(string model, CancellationToken ct = default) => Task.CompletedTask;
        public Task<string> GenerateImageAsync(string model, string prompt, CancellationToken ct = default) =>
            Task.FromResult(imageBase64);
    }

    private sealed class FakeMediaLibraryService : IMediaLibraryService
    {
        public Task<IReadOnlyList<MediaAssetSummary>> ListAsync(CancellationToken cancellationToken = default) =>
            Task.FromResult<IReadOnlyList<MediaAssetSummary>>([]);
        public Task<MediaAssetSummary> UploadAsync(string fileName, byte[] content, string altText, CancellationToken cancellationToken = default)
        {
            var id = Guid.NewGuid();
            return Task.FromResult(new MediaAssetSummary
            {
                Id = id,
                FileName = fileName,
                ContentType = "image/png",
                SizeBytes = content.Length,
                AltText = altText,
                CreatedAt = DateTimeOffset.UtcNow,
                Url = $"/media/{id}"
            });
        }
        public Task<MediaAssetSummary?> ReplaceAsync(Guid mediaAssetId, string fileName, byte[] content, string altText, CancellationToken cancellationToken = default) =>
            Task.FromResult<MediaAssetSummary?>(null);
        public Task<(string ContentType, byte[] Content)?> GetContentAsync(Guid mediaAssetId, CancellationToken cancellationToken = default) =>
            Task.FromResult<(string, byte[])?>(null);
        public Task<(string ContentType, byte[] Content)?> GetThumbnailContentAsync(Guid mediaAssetId, CancellationToken cancellationToken = default) =>
            Task.FromResult<(string, byte[])?>(null);
        public Task<MediaAssetSummary?> UpdateAltTextAsync(Guid mediaAssetId, string altText, CancellationToken cancellationToken = default) =>
            Task.FromResult<MediaAssetSummary?>(null);
        public Task DeleteAsync(Guid mediaAssetId, CancellationToken cancellationToken = default) => Task.CompletedTask;
        public Task<MediaImage?> GetImageAsync(Guid mediaAssetId, int? width, bool acceptsWebp, CancellationToken cancellationToken = default) =>
            Task.FromResult<MediaImage?>(null);
        public Task<int> MoveToFilesAsync(int batchSize, CancellationToken cancellationToken = default) => Task.FromResult(0);
        public Task<int> ReleaseDatabaseCopiesAsync(TimeSpan gracePeriod, int batchSize, CancellationToken cancellationToken = default) => Task.FromResult(0);
    }

    private sealed class SeriesOrderTrackingOllamaService(
        string planReply,
        IReadOnlyList<string> partMarkdowns,
        string imageBase64) : IOllamaService
    {
        private int _partIndex;
        public List<string> CallSequence { get; } = new();
        public List<string> TextUserPrompts { get; } = new();

        public Task<string> GenerateAsync(string model, string systemPrompt, string userPrompt, CancellationToken ct = default)
        {
            CallSequence.Add("plan");
            return Task.FromResult(planReply);
        }

        public async IAsyncEnumerable<string> GenerateStreamAsync(
            string model,
            string systemPrompt,
            string userPrompt,
            [System.Runtime.CompilerServices.EnumeratorCancellation] CancellationToken ct = default)
        {
            CallSequence.Add("text");
            TextUserPrompts.Add(userPrompt);
            var reply = _partIndex < partMarkdowns.Count ? partMarkdowns[_partIndex++] : partMarkdowns[^1];
            yield return reply;
            await Task.CompletedTask;
        }

        public Task<string> GenerateImageAsync(string model, string prompt, CancellationToken ct = default)
        {
            CallSequence.Add("image");
            return Task.FromResult(imageBase64);
        }

        public Task<IReadOnlyCollection<string>> ListModelsAsync(CancellationToken ct = default) =>
            Task.FromResult<IReadOnlyCollection<string>>(["qwen3.6:latest", "x/z-image-turbo:latest"]);
        public Task PullModelAsync(string model, CancellationToken ct = default) => Task.CompletedTask;
        public Task DeleteModelAsync(string model, CancellationToken ct = default) => Task.CompletedTask;
    }

    private sealed class RecordingSocialPublishingService : ISocialPublishingService
    {
        public List<(string Title, string SourceUrl, IReadOnlyCollection<SocialTargetDraft> Targets, DateTimeOffset? ScheduledFor, SocialPostOptions? Options)> SavedDrafts { get; } = new();

        public Task<IReadOnlyList<SocialAccountView>> GetAccountsAsync(CancellationToken cancellationToken = default) =>
            Task.FromResult<IReadOnlyList<SocialAccountView>>(
            [
                new SocialAccountView(Guid.NewGuid(), "LinkedIn", "Grant Watson", "urn:li:person:1", IsEnabled: true, HasCredential: true, LastPublishedAt: null)
            ]);

        public Task SaveAccountAsync(SocialAccountInput input, CancellationToken cancellationToken = default) => Task.CompletedTask;
        public Task RemoveAccountAsync(Guid accountId, CancellationToken cancellationToken = default) => Task.CompletedTask;
        public Task<IReadOnlyList<SocialPostView>> GetPostsAsync(CancellationToken cancellationToken = default) =>
            Task.FromResult<IReadOnlyList<SocialPostView>>([]);
        public Task<IReadOnlyDictionary<Guid, string>> GenerateVariantsAsync(string topic, string sourceUrl, IReadOnlyCollection<Guid> accountIds, CancellationToken cancellationToken = default) =>
            Task.FromResult<IReadOnlyDictionary<Guid, string>>(new Dictionary<Guid, string>());
        public Task<Guid> SaveDraftAsync(string title, string sourceUrl, IReadOnlyCollection<SocialTargetDraft> targets, DateTimeOffset? scheduledFor, CancellationToken cancellationToken = default) =>
            SaveDraftAsync(title, sourceUrl, targets, scheduledFor, null, cancellationToken);
        public Task<Guid> SaveDraftAsync(string title, string sourceUrl, IReadOnlyCollection<SocialTargetDraft> targets, DateTimeOffset? scheduledFor, SocialPostOptions? options, CancellationToken cancellationToken = default)
        {
            SavedDrafts.Add((title, sourceUrl, targets, scheduledFor, options));
            return Task.FromResult(Guid.NewGuid());
        }
        public Task<SocialPublishResult> PublishAsync(Guid postId, CancellationToken cancellationToken = default) =>
            throw new NotSupportedException();
        public Task PublishDueAsync(CancellationToken cancellationToken = default) => Task.CompletedTask;
        public Task<IReadOnlyList<SocialPostAlertView>> ListAlertsAsync(bool unreadOnly, CancellationToken cancellationToken = default) =>
            Task.FromResult<IReadOnlyList<SocialPostAlertView>>([]);
        public Task MarkAlertReadAsync(Guid alertId, CancellationToken cancellationToken = default) => Task.CompletedTask;
        public Task MarkAllAlertsReadAsync(CancellationToken cancellationToken = default) => Task.CompletedTask;
        public Task<int> CountUnreadAlertsAsync(CancellationToken cancellationToken = default) => Task.FromResult(0);
    }
}
