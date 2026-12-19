using FluentAssertions;
using GwsBusinessSuite.Application.Abstractions;
using GwsBusinessSuite.Application.Articles;
using GwsBusinessSuite.Application.CmsBuilder;
using GwsBusinessSuite.Application.ContentCalendar;
using GwsBusinessSuite.Application.Localization;
using GwsBusinessSuite.Application.Settings;
using GwsBusinessSuite.Domain.Entities;
using GwsBusinessSuite.Infrastructure.Data;
using GwsBusinessSuite.Infrastructure.Services;
using Microsoft.Data.Sqlite;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Logging.Abstractions;
using SkiaSharp;

namespace GwsBusinessSuite.Tests;

// Content & CMS 10x efficiency & visual upgrade tests (18-12-26).
public sealed class Cms10xUpgradeTests
{
    [Fact]
    public void LiveSeoEvaluator_ScoresArticleAndGeneratesSerpAndPrePublishChecks()
    {
        var body = """
            ## Why Blazor Architecture Scales

            Building reliable real-time web applications with Blazor Server and .NET 10 requires disciplined state management,
            split queries for EF Core, and predictable background job orchestration. In this comprehensive guide we walk through
            dependency boundaries, circuit memory sizing, and zero-downtime deployment patterns used in production systems today.

            ## Practical Benchmarks and Tradeoffs

            Read the [official ASP.NET Core docs](https://learn.microsoft.com/aspnet/core) for full details.
            ![Architecture diagram](/media/11111111-1111-1111-1111-111111111111)
            """ + string.Concat(Enumerable.Repeat(" Production engineering patterns keep latency predictable under sustained concurrency.", 25));

        var report = LiveSeoEvaluator.EvaluateArticle(
            title: "Production Blazor Architecture Guide for .NET 10",
            slug: "production-blazor-architecture-guide",
            metaDescription: "Learn production Blazor architecture patterns in .NET 10: circuit scaling, EF Core split queries, and zero-downtime deployment.",
            bodyMarkdown: body,
            primaryKeyword: "Blazor architecture",
            hasHeroImage: true,
            heroImageAlt: "Blazor server architecture diagram");

        report.Score.Should().BeGreaterThanOrEqualTo(90);
        report.WordCount.Should().BeGreaterThan(250);
        report.EstimatedReadingTime.Should().EndWith("min read");
        report.SerpPreview.DisplayUrl.Should().Contain("/blog/production-blazor-architecture-guide");
        report.SerpPreview.TitleTruncated.Should().BeFalse();
        report.PrePublishIssues.Should().BeEmpty();
        report.Categories.Should().HaveCount(4);
    }

    [Fact]
    public async Task ArticleWorkbench_SavesAndRestoresRevisions_AndSweepsScheduledArticles()
    {
        await using var conn = new SqliteConnection("Data Source=:memory:");
        await conn.OpenAsync();
        var options = new DbContextOptionsBuilder<ApplicationDbContext>().UseSqlite(conn).Options;
        await using (var db = new ApplicationDbContext(options))
        {
            await db.Database.EnsureCreatedAsync();
        }

        var now = new DateTimeOffset(2026, 12, 18, 12, 0, 0, TimeSpan.Zero);
        var clock = new MovableTime(now);
        var invalidator = new CountingInvalidator();
        var service = new ArticleWorkbenchService(
            new Factory(options),
            clock,
            invalidator,
            NullLogger<ArticleWorkbenchService>.Instance);

        Guid articleId;
        await using (var db = new ApplicationDbContext(options))
        {
            var article = new Article
            {
                Title = "Original Title",
                Slug = "original-title",
                BodyMarkdown = "## Intro\n\nOriginal body text.",
                MetaDescription = "Original meta description.",
                Status = ArticleStatuses.Draft,
                Source = ArticleSource.Manual
            };
            db.Articles.Add(article);
            await db.SaveChangesAsync();
            articleId = article.Id;
        }

        var rev1 = await service.SaveRevisionAsync(articleId, "grant", "First snapshot");
        rev1.RevisionNumber.Should().Be(1);

        await using (var db = new ApplicationDbContext(options))
        {
            var a = await db.Articles.FindAsync(articleId);
            a!.Title = "Updated Title";
            a.BodyMarkdown = "## Intro\n\nChanged body.";
            await db.SaveChangesAsync();
        }

        var restored = await service.RestoreRevisionAsync(rev1.Id, "grant");
        restored.Should().NotBeNull();
        restored!.Title.Should().Be("Original Title");
        (await service.ListRevisionsAsync(articleId)).Should().HaveCount(2, "restoring saves a safety backup of the overwritten version");

        // Schedule for +2 hours, verify sweep doesn't fire early, then advance clock and verify sweep fires.
        var scheduleAt = now.AddHours(2);
        var dist = await service.PublishAndDistributeAsync(new ArticlePublishDistributionRequest(
            articleId, scheduleAt, QueueArticleAlert: false, GenerateSocialDrafts: false,
            TranslationLanguages: [], RefreshAffiliateSuggestions: false, Actor: "grant"));
        dist.IsScheduled.Should().BeTrue();

        (await service.RunScheduledArticlePublishSweepAsync()).Should().Be(0);

        clock.UtcNow = now.AddHours(3);
        (await service.RunScheduledArticlePublishSweepAsync()).Should().Be(1);
        (await service.RunScheduledArticlePublishSweepAsync()).Should().Be(0, "pending trigger is cleared once processed");

        var heatmap = await service.GetSiteSeoHeatmapAsync();
        heatmap.Should().ContainSingle(r => r.ContentId == articleId);
    }

    [Fact]
    public async Task MediaLibrary_DamMetadata_FocalPoint_AndUsageGraph()
    {
        await using var conn = new SqliteConnection("Data Source=:memory:");
        await conn.OpenAsync();
        var options = new DbContextOptionsBuilder<ApplicationDbContext>().UseSqlite(conn).Options;
        await using var db = new ApplicationDbContext(options);
        await db.Database.EnsureCreatedAsync();

        var settings = new FakeSettings();
        var media = new MediaLibraryService(db, settings, fileStore: null, timeProvider: new MovableTime(DateTimeOffset.UtcNow));

        var pngBytes = CreateSamplePng(64, 48);
        var uploaded = await media.UploadAsync("hero-diagram.png", pngBytes, "Architecture diagram");
        uploaded.Width.Should().Be(64);
        uploaded.Height.Should().Be(48);

        var updated = await media.UpdateMetadataAsync(uploaded.Id, "Clean diagram", "Hero Images", "blazor, architecture", 0.25, 0.75);
        updated.Should().NotBeNull();
        updated!.Folder.Should().Be("Hero Images");
        updated.Tags.Should().Be("blazor, architecture");
        updated.FocalPointX.Should().Be(0.25);
        updated.FocalPointY.Should().Be(0.75);

        db.Articles.Add(new Article
        {
            Title = "Used Media Post",
            Slug = "used-media-post",
            HeroImageUrl = uploaded.Url,
            Status = ArticleStatuses.Published
        });
        await db.SaveChangesAsync();

        var usage = await media.GetUsageMapAsync();
        usage.Should().ContainKey(uploaded.Id);
        usage[uploaded.Id].Should().ContainSingle(u => u.Title == "Used Media Post" && u.Location == "Hero image");

        var suggestion = await media.SuggestMetadataWithAiAsync(uploaded.Id);
        suggestion.Should().NotBeNull();
        suggestion!.AltText.Should().NotBeNullOrWhiteSpace();
    }

    [Fact]
    public async Task ContentCalendar_ListsUnscheduledDrafts_SchedulesDraft_AndQuickCreates()
    {
        await using var conn = new SqliteConnection("Data Source=:memory:");
        await conn.OpenAsync();
        var options = new DbContextOptionsBuilder<ApplicationDbContext>().UseSqlite(conn).Options;
        var now = new DateTimeOffset(2026, 12, 18, 12, 0, 0, TimeSpan.Zero);

        Guid draftId;
        await using (var db = new ApplicationDbContext(options))
        {
            await db.Database.EnsureCreatedAsync();
            var article = new Article { Title = "Unscheduled Draft", Slug = "unscheduled-draft", Status = ArticleStatuses.Draft };
            db.Articles.Add(article);
            await db.SaveChangesAsync();
            draftId = article.Id;
        }

        var calendar = new ContentCalendarService(new Factory(options), new MovableTime(now));
        var drafts = await calendar.GetUnscheduledDraftsAsync();
        drafts.Should().ContainSingle(d => d.Id == draftId && d.Kind == ContentCalendarKinds.Post);

        var targetTime = now.AddDays(3);
        await calendar.ScheduleDraftAsync(ContentCalendarKinds.Post, draftId, targetTime, "grant");

        (await calendar.GetUnscheduledDraftsAsync()).Should().BeEmpty();
        var items = await calendar.GetItemsAsync(now, now.AddDays(7));
        items.Should().ContainSingle(i => i.Id == draftId && i.Status == "Scheduled");

        var (createdId, editHref) = await calendar.QuickCreateScheduledAsync(ContentCalendarKinds.Post, "Quick Calendar Post", now.AddDays(5), "grant");
        createdId.Should().NotBeEmpty();
        editHref.Should().Be($"/admin/article-editor/{createdId}");
    }

    [Fact]
    public void CmsLocalizationFieldExtractor_ExtractsAndAppliesFlatAndNestedAccordionAndFormFields()
    {
        var faq = CmsSectionTemplates.Find("faq")!.Build();
        var form = CmsSectionTemplates.Find("quote-request-form")!.Build();
        var layout = new PageLayout { Sections = [faq, form] };
        var json = CmsBuilderJson.Serialize(layout);

        var fields = CmsLocalizationFieldExtractor.ExtractFields(json);
        fields.Should().Contain(f => f.WidgetType == "accordion" && f.SourceText == "What is included?");
        fields.Should().Contain(f => f.WidgetType == "form" && f.FieldLabel.Contains("Label"));

        var translations = fields.ToDictionary(f => f.Key, f => f.SourceText == "What is included?" ? "¿Qué está incluido?" : f.SourceText);
        var appliedJson = CmsLocalizationFieldExtractor.ApplyFields(json, translations);
        var roundTripped = CmsLocalizationFieldExtractor.ExtractFields(json, appliedJson);
        roundTripped.Should().Contain(f => f.WidgetType == "accordion" && f.TranslatedText == "¿Qué está incluido?");
    }

    [Fact]
    public void PublicOgCardGenerator_RendersValid1200x630Png_AndNewSectionTemplatesAndCalloutsWork()
    {
        var png = PublicOgCardGenerator.RenderPng(new PublicOgCardGenerator.OgCardInput(
            Title: "Zero-Allocation Pipelines in .NET 10 for High-Throughput Systems",
            Subtitle: "Practical memory profiling, Span<T> buffers, and benchmarked production patterns.",
            Category: ".NET Architecture",
            Author: "Grant Watson",
            ReadingTime: "8 min read",
            SiteName: "grantwatson.dev"));

        png.Length.Should().BeGreaterThan(2000);
        using var bmp = SKBitmap.Decode(png);
        bmp.Should().NotBeNull();
        bmp!.Width.Should().Be(PublicOgCardGenerator.CardWidth);
        bmp.Height.Should().Be(PublicOgCardGenerator.CardHeight);

        foreach (var key in new[] { "bento-grid", "split-hero-metrics", "case-study-showcase", "logo-strip", "comparison-matrix", "sticky-newsletter" })
        {
            var tpl = CmsSectionTemplates.Find(key);
            tpl.Should().NotBeNull();
            var built = tpl!.Build();
            CmsBlockHtmlRenderer.Render(new PageLayout { Sections = [built] }).Should().NotBeNullOrWhiteSpace();
        }

        var transformed = PublicSiteHtmlRenderer.TransformCalloutBlocks("<blockquote><p>[!TIP]\nUse split queries for wide includes.</p></blockquote>");
        transformed.Should().Contain("gws-callout-tip").And.Contain("Use split queries");

        var parsedSection = CmsSectionAiCopilotService.ParseSection("""
            {"label":"AI Bento","backgroundStyle":"dark","columnLayout":"halves","paddingY":"lg","summary":"Added bento","columns":[{"span":6,"widgets":[{"widgetType":"heading","props":{"text":"Fast"}}]},{"span":6,"widgets":[{"widgetType":"paragraph","props":{"text":"Local AI"}}]}]}
            """, out var summary);
        summary.Should().Be("Added bento");
        parsedSection.Columns.Should().HaveCount(2);
    }

    private static byte[] CreateSamplePng(int width, int height)
    {
        using var surface = SKSurface.Create(new SKImageInfo(width, height));
        surface.Canvas.Clear(SKColors.SteelBlue);
        using var img = surface.Snapshot();
        using var data = img.Encode(SKEncodedImageFormat.Png, 90);
        return data.ToArray();
    }

    private sealed class Factory(DbContextOptions<ApplicationDbContext> options) : IAppDbContextFactory
    {
        public Task<IAppDbContext> CreateDbContextAsync(CancellationToken cancellationToken = default) =>
            Task.FromResult<IAppDbContext>(new ApplicationDbContext(options));
    }

    private sealed class MovableTime(DateTimeOffset utcNow) : TimeProvider
    {
        public DateTimeOffset UtcNow { get; set; } = utcNow;
        public override DateTimeOffset GetUtcNow() => UtcNow;
    }

    private sealed class CountingInvalidator : IPublicContentCacheInvalidator
    {
        public int Calls { get; private set; }
        public ValueTask InvalidateAsync(CancellationToken cancellationToken = default)
        {
            Calls++;
            return ValueTask.CompletedTask;
        }
    }

    private sealed class FakeSettings : ISiteSettingsService
    {
        public Task<SiteSettingsView> GetSettingsAsync(CancellationToken cancellationToken = default) =>
            Task.FromResult(new SiteSettingsView(10, null, null, null, null, null, 8, null, null));

        public Task SaveSettingsAsync(SiteSettingsView model, CancellationToken cancellationToken = default) =>
            Task.CompletedTask;
    }
}
