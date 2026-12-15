using GwsBusinessSuite.Application.AffiliateSuggestions;
using GwsBusinessSuite.Application.ContentStudio;
using GwsBusinessSuite.Application.Abstractions;
using GwsBusinessSuite.Application.Settings;
using GwsBusinessSuite.Domain.Entities;
using GwsBusinessSuite.Infrastructure.Data;
using Microsoft.Data.Sqlite;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;
using System.Reflection;
using GwsBusinessSuite.Infrastructure.Services;

namespace GwsBusinessSuite.Tests;

public sealed class ContentStudioServiceTests
{
    [Fact]
    public void CreateSlug_ShouldCreateCleanLowercaseSlug()
    {
        var slug = ContentStudioService.CreateSlug("Clean Architecture in Blazor Applications!");

        Assert.Equal("clean-architecture-in-blazor-applications", slug);
    }

    [Fact]
    public void BuildPrompt_ShouldIncludeTopicAndSeoKeyword()
    {
        var request = new ArticleGenerationRequest
        {
            Topic = "Clean Architecture in Blazor",
            TargetAudience = "Mid-level C# developers",
            PrimaryKeyword = "Blazor clean architecture",
            SecondaryKeywords = "ASP.NET Core, C#"
        };

        var prompt = ContentStudioService.BuildPrompt(request);

        Assert.Contains("Clean Architecture in Blazor", prompt);
        Assert.Contains("Blazor clean architecture", prompt);
        Assert.Contains("{{CJ_AD_SLOT_1}}", prompt);
    }

    [Fact]
    public void BuildPrompt_ShouldOmitInternalLinkSection_WhenNoExistingArticlesAreGiven()
    {
        var request = new ArticleGenerationRequest { Topic = "Clean Architecture in Blazor" };

        var prompt = ContentStudioService.BuildPrompt(request);

        Assert.DoesNotContain("Existing published articles on this site", prompt);
    }

    [Fact]
    public void BuildPrompt_ShouldListExistingArticlesByRealSlug_WhenProvided()
    {
        var request = new ArticleGenerationRequest { Topic = "Clean Architecture in Blazor" };
        var existingArticles = new[]
        {
            new ExistingArticleLink("Getting Started with EF Core", "getting-started-with-ef-core"),
            new ExistingArticleLink("ASP.NET Core Middleware Explained", "aspnet-core-middleware-explained")
        };

        var prompt = ContentStudioService.BuildPrompt(request, existingArticles: existingArticles);

        Assert.Contains("Existing published articles on this site", prompt);
        Assert.Contains("Getting Started with EF Core — /blog/getting-started-with-ef-core", prompt);
        Assert.Contains("ASP.NET Core Middleware Explained — /blog/aspnet-core-middleware-explained", prompt);
        Assert.Contains("never invent a slug", prompt);
    }

    [Fact]
    public void BuildPrompt_ShouldTellSeriesInstallmentToAdvanceEarlierArticles()
    {
        var prompt = ContentStudioService.BuildPrompt(
            new ArticleGenerationRequest { Topic = "Add observability" },
            seriesContext: "Series promise: build a production app\nPart 1: Start the architecture");

        Assert.Contains("Series promise: build a production app", prompt);
        Assert.Contains("Part 1: Start the architecture", prompt);
    }

    [Fact]
    public async Task Series_ShouldAssignSequentialOrderAndGroundTheNextPrompt()
    {
        var (db, factory) = await CreateDbAsync();
        var ollama = new FakeOllamaService { GenerateTextResult = "# Article\n\nGenerated body" };
        var service = CreateService(db, factory, ollama);
        var series = await service.CreateSeriesAsync(new CreateArticleSeriesRequest(
            "Production Blazor", "Build a production-ready Blazor application step by step.", "author"));

        var first = await service.GenerateArticleAsync(new ArticleGenerationRequest { Topic = "Architecture", SeriesId = series.SeriesId });
        var second = await service.GenerateArticleAsync(new ArticleGenerationRequest { Topic = "Observability", SeriesId = series.SeriesId });

        Assert.Equal(1, first.SeriesOrder);
        Assert.Equal(2, second.SeriesOrder);
        Assert.Contains("Earlier installments", ollama.LastUserPrompt);
        Assert.Contains("Part 1: Architecture", ollama.LastUserPrompt);
        var listed = Assert.Single(await service.ListSeriesAsync());
        Assert.Equal(2, listed.ArticleCount);
        Assert.Equal(new int?[] { 1, 2 }, listed.Articles.Select(x => x.SeriesOrder));
    }

    [Fact]
    public void EfficientFactCheck_ShouldSelectOnlyRiskBearingClaimsBeforeApplyingHardBudget()
    {
        var method = typeof(ContentStudioArticleFactCheckService).GetMethod(
            "SelectRiskyClaims", BindingFlags.NonPublic | BindingFlags.Static);
        var claims = Assert.IsAssignableFrom<IReadOnlyList<string>>(method!.Invoke(null,
            ["A calm introduction. .NET 10 requires a supported runtime. This is always 50% faster. Use dependency injection for services."]));

        Assert.Equal(3, ContentStudioArticleFactCheckService.ClaimBudget);
        Assert.Contains(claims, claim => claim.Contains(".NET 10", StringComparison.Ordinal));
        Assert.Contains(claims, claim => claim.Contains("50%", StringComparison.Ordinal));
        Assert.DoesNotContain(claims, claim => claim.Contains("calm introduction", StringComparison.Ordinal));
    }

    [Fact]
    public async Task GenerateArticleAsync_ShouldOfferOnlyPublishedNonTrashedArticles_AsInternalLinkCandidates()
    {
        var (db, factory) = await CreateDbAsync();
        var published = DateTimeOffset.UtcNow;
        db.Articles.Add(new Article
        {
            Slug = "published-article", Title = "A Published Article",
            PublishedAt = published, PublishedAtUnixSeconds = published.ToUnixTimeSeconds()
        });
        db.Articles.Add(new Article { Slug = "draft-article", Title = "A Draft Article", PublishedAt = null });
        db.Articles.Add(new Article
        {
            Slug = "trashed-article", Title = "A Trashed Article",
            PublishedAt = published, PublishedAtUnixSeconds = published.ToUnixTimeSeconds(),
            TrashedAt = published
        });
        await db.SaveChangesAsync();

        var ollama = new FakeOllamaService { GenerateTextResult = "# Title\n\nGenerated body" };
        var service = CreateService(db, factory, ollama);

        await service.GenerateArticleAsync(new ArticleGenerationRequest { Topic = "A New Topic" });

        Assert.Contains("A Published Article", ollama.LastUserPrompt);
        Assert.DoesNotContain("A Draft Article", ollama.LastUserPrompt);
        Assert.DoesNotContain("A Trashed Article", ollama.LastUserPrompt);
    }

    [Fact]
    public void BuildSystemPrompt_ShouldIncludeAccuracyLengthAndStyleRules()
    {
        var systemPrompt = ContentStudioService.BuildSystemPrompt();

        Assert.Contains("1,500 to 2,500 words", systemPrompt);
        Assert.Contains("[VERIFY:", systemPrompt);
        Assert.Contains("GitHub-flavored Markdown", systemPrompt);
        Assert.DoesNotContain('—', systemPrompt);
    }

    [Fact]
    public async Task GenerateArticleAsync_ShouldPersistDraftAndWorkflow()
    {
        var (db, factory) = await CreateDbAsync();
        var ollama = new FakeOllamaService { GenerateTextResult = "# Title\n\nGenerated body" };
        var service = CreateService(db, factory, ollama);

        var result = await service.GenerateArticleAsync(new ArticleGenerationRequest
        {
            Topic = "Clean Architecture in Blazor",
            TargetAudience = "Mid-level C# developers",
            PrimaryKeyword = "Blazor clean architecture",
            SecondaryKeywords = "ASP.NET Core, C#"
        });

        Assert.Contains("# Title", result.Markdown);
        Assert.Contains("{{CJ_AD_SLOT_1}}", result.Markdown);
        Assert.Contains("Generated body", result.RenderedMarkdown);
        Assert.Equal("clean-architecture-in-blazor", result.Slug);
        Assert.Equal("GWS Editorial", result.Author);

        var savedDraft = await db.SeoArticleDrafts.SingleAsync();
        Assert.Equal("PendingReview", savedDraft.Status);
        Assert.Equal(1, await db.SeoArticleWorkflowEvents.CountAsync());
        Assert.Equal("Generated", (await db.SeoArticleWorkflowEvents.SingleAsync()).EventType);
        Assert.Equal("sentinelgpt", ollama.LastRequestedModel);
    }

    [Fact]
    public async Task GenerateArticleStreamAsync_ShouldYieldFragmentsThenPersistTheSameResultAsNonStreaming()
    {
        var (db, factory) = await CreateDbAsync();
        var ollama = new FakeOllamaService { GenerateStreamFragments = ["# Title\n\n", "Generated ", "body"] };
        var service = CreateService(db, factory, ollama);

        var deltas = new List<string>();
        ArticleGenerationResult? completed = null;
        await foreach (var chunk in service.GenerateArticleStreamAsync(new ArticleGenerationRequest
        {
            Topic = "Clean Architecture in Blazor",
            TargetAudience = "Mid-level C# developers",
            PrimaryKeyword = "Blazor clean architecture",
            SecondaryKeywords = "ASP.NET Core, C#"
        }))
        {
            if (chunk.Delta is { } delta) deltas.Add(delta);
            if (chunk.CompletedDraft is { } draft) completed = draft;
        }

        Assert.Equal(["# Title\n\n", "Generated ", "body"], deltas);
        Assert.NotNull(completed);
        Assert.Contains("# Title", completed!.Markdown);
        Assert.Contains("Generated body", completed.RenderedMarkdown);
        Assert.Equal("clean-architecture-in-blazor", completed.Slug);

        var savedDraft = await db.SeoArticleDrafts.SingleAsync();
        Assert.Equal("PendingReview", savedDraft.Status);
        Assert.Equal(1, await db.SeoArticleWorkflowEvents.CountAsync());
    }

    [Fact]
    public async Task GenerateArticleAsync_ShouldSurfaceFlaggedVerifyClaims_InSourceNotes()
    {
        var (db, factory) = await CreateDbAsync();
        var ollama = new FakeOllamaService
        {
            GenerateTextResult = "# Title\n\nSome fact [VERIFY: exact benchmark number] and another " +
                "claim [VERIFY: API signature] plus more body text."
        };
        var service = CreateService(db, factory, ollama);

        await service.GenerateArticleAsync(new ArticleGenerationRequest { Topic = "Topic" });

        var savedDraft = await db.SeoArticleDrafts.SingleAsync();
        Assert.Contains("2 claim(s)", savedDraft.SourceNotesMarkdown);
        Assert.Contains("exact benchmark number", savedDraft.SourceNotesMarkdown);
        Assert.Contains("API signature", savedDraft.SourceNotesMarkdown);
    }

    [Fact]
    public async Task GenerateArticleAsync_ShouldNotFlagAnything_WhenNoVerifyMarkersArePresent()
    {
        var (db, factory) = await CreateDbAsync();
        var ollama = new FakeOllamaService { GenerateTextResult = "# Title\n\nA clean, fully-supported article." };
        var service = CreateService(db, factory, ollama);

        await service.GenerateArticleAsync(new ArticleGenerationRequest { Topic = "Topic" });

        var savedDraft = await db.SeoArticleDrafts.SingleAsync();
        Assert.DoesNotContain("flagged", savedDraft.SourceNotesMarkdown);
    }

    [Fact]
    public async Task GenerateArticleAsync_ShouldUseSiteSettingsModelOverride_WhenSet()
    {
        var (db, factory) = await CreateDbAsync();
        var ollama = new FakeOllamaService { GenerateTextResult = "# Title" };
        var service = CreateService(db, factory, ollama);

        await new SiteSettingsService(db).SaveSettingsAsync(
            new SiteSettingsView(10, null, null, "mistral", null, null, 8));

        await service.GenerateArticleAsync(new ArticleGenerationRequest
        {
            Topic = "Clean Architecture in Blazor",
            TargetAudience = "Mid-level C# developers",
            PrimaryKeyword = "Blazor clean architecture",
            SecondaryKeywords = "ASP.NET Core, C#"
        });

        // The site-configured override takes precedence over the appsettings.json
        // default ("sentinelgpt") baked into CreateService's ContentStudioOptions.
        Assert.Equal("mistral", ollama.LastRequestedModel);
    }

    [Fact]
    public async Task RequestRevisionAndApprove_ShouldPersistWorkflowTransitions()
    {
        var (db, factory) = await CreateDbAsync();
        var ollama = new FakeOllamaService { GenerateTextResult = "# Initial draft" };
        var service = CreateService(db, factory, ollama);

        var generated = await service.GenerateArticleAsync(new ArticleGenerationRequest
        {
            Topic = "Clean Architecture in Blazor",
            TargetAudience = "Mid-level C# developers",
            PrimaryKeyword = "Blazor clean architecture",
            SecondaryKeywords = "ASP.NET Core, C#"
        });

        ollama.GenerateTextResult = "# Revised draft";

        var revised = await service.RequestRevisionAsync(new DraftRevisionRequest
        {
            DraftId = generated.DraftId,
            RequestedModifications = "Make the C# sample more enterprise-oriented.",
            PerformedBy = "reviewer"
        });

        Assert.NotNull(revised);
        Assert.Equal(1, revised!.RevisionNumber);
        Assert.Equal("PendingReview", revised.Status);
        Assert.Contains("# Revised draft", revised.Markdown);

        var approved = await service.ApproveDraftAsync(new DraftDecisionRequest
        {
            DraftId = generated.DraftId,
            Notes = "Ready to publish.",
            PerformedBy = "editor"
        });

        Assert.NotNull(approved);
        Assert.Equal("Approved", approved!.Status);
        Assert.NotNull(approved.ApprovedAt);
        Assert.Equal(3, approved.WorkflowHistory.Count);
    }

    [Fact]
    public async Task PublishDraftToSiteAsync_ShouldPublishApprovedDraftLiveAndPersistArticle()
    {
        var (db, factory) = await CreateDbAsync();
        var ollama = new FakeOllamaService { GenerateTextResult = "# Initial draft" };
        var service = CreateService(db, factory, ollama);

        var generated = await service.GenerateArticleAsync(new ArticleGenerationRequest
        {
            Topic = "Clean Architecture in Blazor",
            TargetAudience = "Mid-level C# developers",
            PrimaryKeyword = "Blazor clean architecture",
            SecondaryKeywords = "ASP.NET Core, C#"
        });

        await service.ApproveDraftAsync(new DraftDecisionRequest
        {
            DraftId = generated.DraftId,
            Notes = "Ready to publish.",
            PerformedBy = "editor"
        });

        var published = await service.PublishDraftToSiteAsync(new DraftPublishRequest
        {
            DraftId = generated.DraftId,
            Notes = "Publish article live.",
            PerformedBy = "publisher"
        });

        Assert.NotNull(published);
        Assert.Equal("Approved", published!.Status);
        Assert.Contains(SeoArticleWorkflowEventTypes.PublishedToSite, published.WorkflowHistory.Select(x => x.EventType));

        var article = await db.Articles.SingleAsync();
        Assert.Equal(generated.Slug, article.Slug);
        Assert.Equal(ArticleStatuses.Published, article.Status);
        Assert.Equal(ArticleSource.OllamaGenerated, article.Source);
        Assert.Equal(generated.DraftId, article.SourceDraftId);
        Assert.Equal("Grant Watson", article.Author);
        Assert.NotNull(article.PublishedAt);
    }

    [Fact]
    public async Task PublishDraftToSiteAsync_ShouldCarryCategoryAndTagsThroughToTheArticle()
    {
        var (db, factory) = await CreateDbAsync();
        var ollama = new FakeOllamaService { GenerateTextResult = "# Initial draft" };
        var service = CreateService(db, factory, ollama);

        var category = new ArticleCategory { Name = "Dev Tools", Slug = "dev-tools" };
        db.ArticleCategories.Add(category);
        await db.SaveChangesAsync();

        var generated = await service.GenerateArticleAsync(new ArticleGenerationRequest
        {
            Topic = "Clean Architecture in Blazor",
            TargetAudience = "Mid-level C# developers",
            PrimaryKeyword = "Blazor clean architecture",
            SecondaryKeywords = "ASP.NET Core, C#"
        });

        // GenerateArticleAsync doesn't accept Category/Tags (they're set on the draft
        // afterward, e.g. via the admin UI) - mirror that by updating the draft row directly.
        var draft = await db.SeoArticleDrafts.SingleAsync();
        draft.CategoryId = category.Id;
        draft.Tags = "dotnet, blazor, tutorial";
        await db.SaveChangesAsync();

        await service.ApproveDraftAsync(new DraftDecisionRequest
        {
            DraftId = generated.DraftId,
            Notes = "Ready to publish.",
            PerformedBy = "editor"
        });

        await service.PublishDraftToSiteAsync(new DraftPublishRequest
        {
            DraftId = generated.DraftId,
            Notes = "Publish article live.",
            PerformedBy = "publisher"
        });

        var article = await db.Articles.SingleAsync();
        Assert.Equal(category.Id, article.CategoryId);
        Assert.Equal("dotnet, blazor, tutorial", article.Tags);

        // Republishing (update-existing-by-slug path) should carry the same fields too.
        draft.Status = SeoArticleDraftStatuses.PendingReview;
        await db.SaveChangesAsync();
        await service.ApproveDraftAsync(new DraftDecisionRequest
        {
            DraftId = generated.DraftId,
            Notes = "Re-approve.",
            PerformedBy = "editor"
        });
        draft.Tags = "dotnet, blazor, updated";
        await db.SaveChangesAsync();
        await service.PublishDraftToSiteAsync(new DraftPublishRequest
        {
            DraftId = generated.DraftId,
            Notes = "Republish.",
            PerformedBy = "publisher"
        });

        var republished = await db.Articles.SingleAsync();
        Assert.Equal(category.Id, republished.CategoryId);
        Assert.Equal("dotnet, blazor, updated", republished.Tags);
    }

    [Fact]
    public async Task DeletingAnArticleCategory_ShouldSetArticlesToUncategorizedRatherThanBlockOrCascade()
    {
        var (db, factory) = await CreateDbAsync();

        var category = new ArticleCategory { Name = "Dev Tools", Slug = "dev-tools" };
        db.ArticleCategories.Add(category);
        var article = new Article
        {
            Slug = "test-article",
            Title = "Test Article",
            CategoryId = category.Id,
            CreatedBy = "test"
        };
        db.Articles.Add(article);
        await db.SaveChangesAsync();

        db.ArticleCategories.Remove(category);
        await db.SaveChangesAsync();

        var reloaded = await db.Articles.SingleAsync();
        Assert.Null(reloaded.CategoryId);
    }

    [Fact]
    public async Task UpdateDraftMarkdownAsync_ShouldPersistEditedMarkdownWithoutCallingOllama()
    {
        var (db, factory) = await CreateDbAsync();
        var ollama = new FakeOllamaService { GenerateTextResult = "# Initial draft" };
        var service = CreateService(db, factory, ollama);

        var generated = await service.GenerateArticleAsync(new ArticleGenerationRequest
        {
            Topic = "Clean Architecture in Blazor",
            TargetAudience = "Mid-level C# developers",
            PrimaryKeyword = "Blazor clean architecture",
            SecondaryKeywords = "ASP.NET Core, C#"
        });

        ollama.GenerateTextResult = "# This should never be used";

        var updated = await service.UpdateDraftMarkdownAsync(new DraftMarkdownUpdateRequest
        {
            DraftId = generated.DraftId,
            Markdown = "# Hand-edited title\n\nHand-edited body.",
            PerformedBy = "editor"
        });

        Assert.NotNull(updated);
        Assert.Contains("Hand-edited body.", updated!.Markdown);
        Assert.DoesNotContain("This should never be used", updated.Markdown);
        Assert.Contains(SeoArticleWorkflowEventTypes.ManuallyEdited, updated.WorkflowHistory.Select(x => x.EventType));
    }

    [Fact]
    public async Task UpdateDraftMarkdownAsync_ShouldThrowOnEmptyMarkdown()
    {
        var (db, factory) = await CreateDbAsync();
        var ollama = new FakeOllamaService { GenerateTextResult = "# Initial draft" };
        var service = CreateService(db, factory, ollama);

        var generated = await service.GenerateArticleAsync(new ArticleGenerationRequest
        {
            Topic = "Clean Architecture in Blazor",
            TargetAudience = "Mid-level C# developers",
            PrimaryKeyword = "Blazor clean architecture",
            SecondaryKeywords = "ASP.NET Core, C#"
        });

        var action = () => service.UpdateDraftMarkdownAsync(new DraftMarkdownUpdateRequest
        {
            DraftId = generated.DraftId,
            Markdown = "   ",
            PerformedBy = "editor"
        });

        await Assert.ThrowsAsync<ArgumentException>(action);
    }

    [Fact]
    public async Task GenerateArticleAsync_ShouldThrowWhenOllamaReturnsEmptyDraft()
    {
        var (db, factory) = await CreateDbAsync();
        var ollama = new FakeOllamaService { GenerateTextResult = string.Empty };
        var service = CreateService(db, factory, ollama);

        var action = () => service.GenerateArticleAsync(new ArticleGenerationRequest
        {
            Topic = "Clean Architecture in Blazor",
            TargetAudience = "Mid-level C# developers",
            PrimaryKeyword = "Blazor clean architecture",
            SecondaryKeywords = "ASP.NET Core, C#"
        });

        await Assert.ThrowsAsync<InvalidOperationException>(action);
    }

    [Fact]
    public async Task GenerateHeroImageAsync_ShouldPersistImageAndLogWorkflowEvent_FallingBackToTitleWhenPromptBlank()
    {
        var (db, factory) = await CreateDbAsync();
        var ollama = new FakeOllamaService { GenerateTextResult = "# Title\n\nBody" };
        var service = CreateService(db, factory, ollama);

        var draft = await service.GenerateArticleAsync(new ArticleGenerationRequest
        {
            Topic = "Clean Architecture in Blazor",
            TargetAudience = "Mid-level C# developers",
            PrimaryKeyword = "Blazor clean architecture",
            SecondaryKeywords = "ASP.NET Core, C#"
        });

        await new SiteSettingsService(db).SaveSettingsAsync(
            new SiteSettingsView(10, null, null, null, null, "x/z-image-turbo", 8));

        ollama.GenerateImageResult = Convert.ToBase64String("fake-png-bytes"u8.ToArray());

        var updated = await service.GenerateHeroImageAsync(new DraftHeroImageGenerationRequest
        {
            DraftId = draft.DraftId,
            Prompt = string.Empty,
            PerformedBy = "grantwatson"
        });

        Assert.NotNull(updated);
        Assert.Equal($"data:image/png;base64,{ollama.GenerateImageResult}", updated!.HeroImage.DataUri);
        Assert.True(updated.HeroImage.IsGeneratedByOllama);
        Assert.Equal("x/z-image-turbo", updated.HeroImage.ConfiguredModel);
        // A blank prompt should fall back to the draft title.
        Assert.Equal(draft.Title, updated.HeroImage.Prompt);
        Assert.Equal("x/z-image-turbo", ollama.LastRequestedModel);
        Assert.Equal(draft.Title, ollama.LastImagePrompt);

        var events = await db.SeoArticleWorkflowEvents.Where(x => x.SeoArticleDraftId == draft.DraftId).ToListAsync();
        Assert.Contains(events, e => e.EventType == "HeroImageRegenerated");
    }

    [Fact]
    public async Task GenerateHeroImageAsync_ShouldThrow_WhenNoModelConfigured()
    {
        var (db, factory) = await CreateDbAsync();
        var ollama = new FakeOllamaService { GenerateTextResult = "# Title\n\nBody" };
        var service = CreateService(db, factory, ollama);

        var draft = await service.GenerateArticleAsync(new ArticleGenerationRequest
        {
            Topic = "Clean Architecture in Blazor",
            TargetAudience = "Mid-level C# developers",
            PrimaryKeyword = "Blazor clean architecture",
            SecondaryKeywords = "ASP.NET Core, C#"
        });

        var action = () => service.GenerateHeroImageAsync(new DraftHeroImageGenerationRequest
        {
            DraftId = draft.DraftId,
            Prompt = "a robot writing code"
        });

        await Assert.ThrowsAsync<InvalidOperationException>(action);
    }

    [Fact]
    public async Task UploadHeroImageAsync_ShouldClearGeneratedProvenanceAndLogWorkflowEvent()
    {
        var (db, factory) = await CreateDbAsync();
        var ollama = new FakeOllamaService
        {
            GenerateTextResult = "# Title\n\nBody",
            GenerateImageResult = Convert.ToBase64String("generated-image"u8.ToArray())
        };
        var service = CreateService(db, factory, ollama);

        var draft = await service.GenerateArticleAsync(new ArticleGenerationRequest
        {
            Topic = "Clean Architecture in Blazor",
            TargetAudience = "Mid-level C# developers",
            PrimaryKeyword = "Blazor clean architecture",
            SecondaryKeywords = "ASP.NET Core, C#"
        });

        await new SiteSettingsService(db).SaveSettingsAsync(
            new SiteSettingsView(10, null, null, null, null, "x/z-image-turbo", 8));

        await service.GenerateHeroImageAsync(new DraftHeroImageGenerationRequest
        {
            DraftId = draft.DraftId,
            Prompt = "A generated architecture diagram",
            PerformedBy = "generator"
        });

        const string uploadedDataUri = "data:image/webp;base64,dXBsb2FkZWQ=";
        var updated = await service.UploadHeroImageAsync(new DraftHeroImageUploadRequest
        {
            DraftId = draft.DraftId,
            DataUri = uploadedDataUri,
            PerformedBy = "uploader"
        });

        Assert.NotNull(updated);
        Assert.Equal(uploadedDataUri, updated!.HeroImage.DataUri);
        Assert.False(updated.HeroImage.IsGeneratedByOllama);
        Assert.Empty(updated.HeroImage.ConfiguredModel);
        Assert.Empty(updated.HeroImage.Prompt);

        var savedDraft = await db.SeoArticleDrafts.SingleAsync(x => x.Id == draft.DraftId);
        await db.Entry(savedDraft).ReloadAsync();
        Assert.Equal("ManualUpload", savedDraft.HeroImageProvider);
        Assert.False(savedDraft.IsHeroImageGeneratedByOllama);
        Assert.Equal("uploader", savedDraft.UpdatedBy);

        var uploadEvent = await db.SeoArticleWorkflowEvents
            .SingleAsync(x => x.SeoArticleDraftId == draft.DraftId &&
                              x.EventType == SeoArticleWorkflowEventTypes.HeroImageRegenerated &&
                              x.CreatedBy == "uploader");
        Assert.Equal("Hero image uploaded manually.", uploadEvent.Notes);
    }

    [Fact]
    public async Task UploadHeroImageAsync_ShouldRejectNonImageDataUri()
    {
        var (db, factory) = await CreateDbAsync();
        var service = CreateService(db, factory, new FakeOllamaService());

        var action = () => service.UploadHeroImageAsync(new DraftHeroImageUploadRequest
        {
            DraftId = Guid.NewGuid(),
            DataUri = "data:text/plain;base64,bm90IGFuIGltYWdl"
        });

        await Assert.ThrowsAsync<ArgumentException>(action);
    }

    [Fact]
    public async Task RevisionHistory_ShouldTrackDiffAndRestoreWithoutLosingCurrentContent()
    {
        var (db, factory) = await CreateDbAsync();
        var service = CreateService(
            db,
            factory,
            new FakeOllamaService { GenerateTextResult = "# Original title\n\nOriginal body" });

        var draft = await service.GenerateArticleAsync(new ArticleGenerationRequest
        {
            Topic = "Versioned Content Studio Drafts",
            TargetAudience = "Editors",
            PrimaryKeyword = "draft history"
        });

        var initialHistory = await service.GetRevisionHistoryAsync(draft.DraftId);
        var initialRevision = Assert.Single(initialHistory);
        Assert.Equal(0, initialRevision.VersionNumber);
        Assert.Equal(SeoArticleWorkflowEventTypes.Generated, initialRevision.ChangeType);

        const string editedMarkdown = "# Updated title\n\nUpdated body";
        await service.UpdateDraftMarkdownAsync(new DraftMarkdownUpdateRequest
        {
            DraftId = draft.DraftId,
            Markdown = editedMarkdown,
            PerformedBy = "editor"
        });

        var editedHistory = await service.GetRevisionHistoryAsync(draft.DraftId);
        Assert.Equal([1, 0], editedHistory.Select(x => x.VersionNumber));
        Assert.Equal(SeoArticleWorkflowEventTypes.ManuallyEdited, editedHistory[0].ChangeType);

        var diff = await service.GetRevisionDiffAsync(draft.DraftId, editedHistory[0].RevisionId);
        Assert.NotNull(diff);
        Assert.Equal(0, diff!.PreviousVersionNumber);
        Assert.Contains(diff.Lines, x => x.Kind == "removed" && x.Text == "# Original title");
        Assert.Contains(diff.Lines, x => x.Kind == "added" && x.Text == "# Updated title");

        var restored = await service.RestoreRevisionAsync(new DraftRevisionRestoreRequest
        {
            DraftId = draft.DraftId,
            RevisionId = initialRevision.RevisionId,
            PerformedBy = "reviewer"
        });

        Assert.NotNull(restored);
        Assert.Contains("# Original title", restored!.Markdown);
        Assert.Equal(SeoArticleDraftStatuses.PendingReview, restored.Status);

        var restoredHistory = await service.GetRevisionHistoryAsync(draft.DraftId);
        Assert.Equal([2, 1, 0], restoredHistory.Select(x => x.VersionNumber));
        Assert.Equal(SeoArticleWorkflowEventTypes.RevisionRestored, restoredHistory[0].ChangeType);

        var restoreEvent = await db.SeoArticleWorkflowEvents
            .SingleAsync(x => x.SeoArticleDraftId == draft.DraftId &&
                              x.EventType == SeoArticleWorkflowEventTypes.RevisionRestored);
        Assert.Equal("reviewer", restoreEvent.CreatedBy);
    }

    [Fact]
    public async Task FirstVersionedEdit_ShouldCaptureBaselineForExistingDraftWithoutHistory()
    {
        var (db, factory) = await CreateDbAsync();
        var service = CreateService(db, factory, new FakeOllamaService());
        var draft = new SeoArticleDraft
        {
            Topic = "Legacy draft",
            TargetAudience = "Editors",
            Title = "Legacy draft",
            ArticleMarkdown = "# Legacy content",
            Status = SeoArticleDraftStatuses.PendingReview,
            CreatedBy = "legacy-user"
        };
        db.SeoArticleDrafts.Add(draft);
        await db.SaveChangesAsync();

        await service.UpdateDraftMarkdownAsync(new DraftMarkdownUpdateRequest
        {
            DraftId = draft.Id,
            Markdown = "# First versioned edit",
            PerformedBy = "editor"
        });

        var history = await service.GetRevisionHistoryAsync(draft.Id);
        Assert.Equal([1, 0], history.Select(x => x.VersionNumber));
        Assert.Equal("Baseline", history[1].ChangeType);
        Assert.Equal("legacy-user", history[1].PerformedBy);
    }

    private static async Task<(ApplicationDbContext Db, IAppDbContextFactory Factory)> CreateDbAsync()
    {
        var connection = new SqliteConnection("Data Source=:memory:");
        await connection.OpenAsync();

        var options = new DbContextOptionsBuilder<ApplicationDbContext>()
            .UseSqlite(connection)
            .Options;

        var db = new ApplicationDbContext(options);
        await db.Database.EnsureCreatedAsync();

        // GenerateArticleAsync/RequestRevisionAsync persist through a freshly created
        // context (mirroring production's dbContextFactory pattern for long-running
        // Ollama calls), so the fake factory must reuse the same open connection rather
        // than creating an unrelated in-memory database.
        return (db, new FakeAppDbContextFactory(options));
    }

    [Fact]
    public async Task LightServerAiMode_ShouldRefuseServerSideGenerationAndRevision()
    {
        var (db, factory) = await CreateDbAsync();
        var serverOllama = new FakeOllamaService { GenerateTextResult = "# Server draft" };
        var service = CreateService(db, factory, serverOllama, ServerAiMode.Light);
        var request = new ArticleGenerationRequest { Topic = "Light Mode" };

        await Assert.ThrowsAsync<ServerAiUnavailableException>(() => service.GenerateArticleAsync(request));
        Assert.Throws<ServerAiUnavailableException>(() => service.GenerateArticleStreamAsync(request));
        await Assert.ThrowsAsync<ServerAiUnavailableException>(() => service.RequestRevisionAsync(new DraftRevisionRequest
        {
            DraftId = Guid.NewGuid(),
            RequestedModifications = "Anything",
            PerformedBy = "reviewer"
        }));

        Assert.Null(serverOllama.LastRequestedModel);
        Assert.Equal(0, await db.SeoArticleDrafts.CountAsync());
    }

    [Fact]
    public async Task LightServerAiMode_ShouldGenerateAndReviseWithTheCallerSuppliedRuntime()
    {
        var (db, factory) = await CreateDbAsync();
        var serverOllama = new FakeOllamaService { GenerateTextResult = "# Server draft" };
        var localOllama = new FakeOllamaService { GenerateStreamFragments = ["# Local ", "draft"] };
        var service = CreateService(db, factory, serverOllama, ServerAiMode.Light);

        ArticleGenerationResult? generated = null;
        await foreach (var chunk in service.GenerateArticleStreamAsync(new ArticleGenerationRequest
        {
            Topic = "Local Drafts",
            Model = "qwen-local:latest"
        }, localOllama))
        {
            generated = chunk.CompletedDraft ?? generated;
        }

        Assert.NotNull(generated);
        Assert.Contains("# Local draft", generated!.Markdown);
        Assert.Equal("qwen-local:latest", localOllama.LastRequestedModel);

        localOllama.GenerateTextResult = "# Local revision";
        var revised = await service.RequestRevisionAsync(new DraftRevisionRequest
        {
            DraftId = generated.DraftId,
            RequestedModifications = "Tighten the intro.",
            PerformedBy = "reviewer",
            Model = "gemma-local:latest"
        }, localOllama);

        Assert.Contains("# Local revision", revised!.Markdown);
        Assert.Equal(1, revised.RevisionNumber);
        Assert.Equal("gemma-local:latest", localOllama.LastRequestedModel);
        Assert.Null(serverOllama.LastRequestedModel);
    }

    private static ContentStudioService CreateService(
        ApplicationDbContext db,
        IAppDbContextFactory factory,
        IOllamaService ollama,
        ServerAiMode serverAiMode = ServerAiMode.Full)
    {
        var options = Options.Create(new ContentStudioOptions());

        return new ContentStudioService(
            db,
            factory,
            ollama,
            new FakeAffiliateOfferScoringService(),
            new AffiliateSuggestionService(db, ollama, options, NullLogger<AffiliateSuggestionService>.Instance),
            new SiteSettingsService(db),
            options,
            NullLogger<ContentStudioService>.Instance,
            Options.Create(new ServerAiOptions { Mode = serverAiMode }));
    }

    private sealed class FakeAppDbContextFactory(DbContextOptions<ApplicationDbContext> options) : IAppDbContextFactory
    {
        public Task<IAppDbContext> CreateDbContextAsync(CancellationToken cancellationToken = default)
            => Task.FromResult<IAppDbContext>(new ApplicationDbContext(options));
    }

    private sealed class FakeAffiliateOfferScoringService : IAffiliateOfferScoringService
    {
        public Task<IReadOnlyList<ScoredAffiliateOfferView>> ScoreOffersAsync(
            ArticleGenerationRequest request,
            int maxOffers,
            CancellationToken cancellationToken = default)
        {
            return Task.FromResult<IReadOnlyList<ScoredAffiliateOfferView>>(Array.Empty<ScoredAffiliateOfferView>());
        }
    }

    private sealed class FakeOllamaService : IOllamaService
    {
        public string GenerateTextResult { get; set; } = string.Empty;
        // When set, GenerateStreamAsync yields these fragments one at a time instead of
        // GenerateTextResult as a single chunk - lets streaming tests assert on individually
        // observed fragments, not just the final joined markdown.
        public IReadOnlyList<string>? GenerateStreamFragments { get; set; }
        public IReadOnlyCollection<string> Models { get; set; } = Array.Empty<string>();
        public string? LastRequestedModel { get; private set; }
        public string? LastUserPrompt { get; private set; }
        public string GenerateImageResult { get; set; } = string.Empty;
        public string? LastImagePrompt { get; private set; }

        public Task<string> GenerateAsync(string model, string systemPrompt, string userPrompt, CancellationToken ct = default)
        {
            LastRequestedModel = model;
            LastUserPrompt = userPrompt;
            return Task.FromResult(GenerateTextResult);
        }

        public async IAsyncEnumerable<string> GenerateStreamAsync(string model, string systemPrompt, string userPrompt, [System.Runtime.CompilerServices.EnumeratorCancellation] CancellationToken ct = default)
        {
            LastRequestedModel = model;
            foreach (var fragment in GenerateStreamFragments ?? [GenerateTextResult])
            {
                await Task.Yield();
                yield return fragment;
            }
        }

        public Task<IReadOnlyCollection<string>> ListModelsAsync(CancellationToken ct = default)
        {
            return Task.FromResult(Models);
        }

        public Task PullModelAsync(string model, CancellationToken ct = default) => Task.CompletedTask;

        public Task DeleteModelAsync(string model, CancellationToken ct = default) => Task.CompletedTask;

        public Task<string> GenerateImageAsync(string model, string prompt, CancellationToken ct = default)
        {
            LastRequestedModel = model;
            LastImagePrompt = prompt;
            return Task.FromResult(GenerateImageResult);
        }
    }
}
