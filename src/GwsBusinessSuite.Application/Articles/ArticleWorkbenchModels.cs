using System.Text;
using GwsBusinessSuite.Application.CmsBuilder;
using GwsBusinessSuite.Application.SeoAudit;
using GwsBusinessSuite.Domain.Entities;
using Markdig;
using Markdig.Syntax;
using Markdig.Syntax.Inlines;

namespace GwsBusinessSuite.Application.Articles;

public sealed record SeoCategoryScore(string Name, int Points, int MaxPoints)
{
    public int Percent => MaxPoints <= 0 ? 100 : (int)Math.Round(100.0 * Points / MaxPoints);
}

public sealed record SerpPreviewData(
    string DisplayTitle,
    string DisplayUrl,
    string DisplayDescription,
    bool TitleTruncated,
    bool DescriptionTruncated);

public sealed record LiveSeoReport(
    int Score,
    int WordCount,
    string EstimatedReadingTime,
    IReadOnlyList<SeoAuditFinding> Findings,
    IReadOnlyList<SeoCategoryScore> Categories,
    SerpPreviewData SerpPreview,
    IReadOnlyList<PrePublishIssue> PrePublishIssues);

public sealed record ArticleRevisionSummary(
    Guid Id,
    int RevisionNumber,
    string Title,
    string SavedBy,
    string Summary,
    DateTimeOffset CreatedAt,
    int WordCount);

public sealed record ArticleRevisionDetail(
    Guid Id,
    int RevisionNumber,
    string Title,
    string Slug,
    string MetaDescription,
    string BodyMarkdown,
    string SavedBy,
    string Summary,
    DateTimeOffset CreatedAt);

public sealed record ArticlePublishDistributionRequest(
    Guid ArticleId,
    DateTimeOffset? ScheduledAtUtc,
    bool QueueArticleAlert,
    bool GenerateSocialDrafts,
    IReadOnlyList<string> TranslationLanguages,
    bool RefreshAffiliateSuggestions,
    string Actor);

public sealed record ArticlePublishDistributionResult(
    bool Published,
    bool IsScheduled,
    int SocialDraftsCreated,
    int TranslationsCreated,
    int AffiliateSuggestionsFound,
    bool AlertSweepTriggered,
    IReadOnlyList<string> Notes);

public sealed record SiteSeoHeatmapRow(
    Guid ContentId,
    string ContentType,
    string Title,
    string Slug,
    string Status,
    int LiveScore,
    int? LastAuditScore,
    DateTimeOffset? LastAuditAt,
    int FailCount,
    int WarningCount,
    string EditHref);

public static class ArticleInlineAssistModes
{
    public const string Revise = "revise";
    public const string Tighten = "tighten";
    public const string Expand = "expand";
    public const string MetaDescription = "meta-description";
    public const string SeoOutline = "seo-outline";
    public const string CodeExample = "code-example";
    public const string FixHeadings = "fix-headings";
}

public static class ArticleBulkActions
{
    public const string Publish = "publish";
    public const string Unpublish = "unpublish";
    public const string Schedule = "schedule";
    public const string AssignCategory = "category";
    public const string Trash = "trash";
    public const string BatchSeoAudit = "seo-audit";
}

public interface IArticleWorkbenchService
{
    Task<ArticleRevisionSummary> SaveRevisionAsync(Guid articleId, string savedBy, string summary, CancellationToken ct = default);
    Task<IReadOnlyList<ArticleRevisionSummary>> ListRevisionsAsync(Guid articleId, CancellationToken ct = default);
    Task<ArticleRevisionDetail?> GetRevisionAsync(Guid revisionId, CancellationToken ct = default);
    Task<Article?> RestoreRevisionAsync(Guid revisionId, string actor, CancellationToken ct = default);

    Task<string> InlineAssistAsync(
        string mode,
        string title,
        string bodyMarkdown,
        string? primaryKeyword,
        string? instruction,
        CancellationToken ct = default);

    Task<ArticlePublishDistributionResult> PublishAndDistributeAsync(
        ArticlePublishDistributionRequest request,
        CancellationToken ct = default);

    Task<int> RunScheduledArticlePublishSweepAsync(CancellationToken ct = default);

    Task<IReadOnlyList<SiteSeoHeatmapRow>> GetSiteSeoHeatmapAsync(CancellationToken ct = default);

    Task<int> BulkUpdateArticlesAsync(
        IReadOnlyList<Guid> articleIds,
        string action,
        Guid? categoryId,
        DateTimeOffset? scheduleAtUtc,
        string actor,
        CancellationToken ct = default);
}

// Pure deterministic live SEO + SERP + Pre-Publish evaluator so the Article Editor, Site Desk,
// Articles list cards, and Site-Wide SEO Heatmap all stay synchronized with zero DB/AI overhead.
public static class LiveSeoEvaluator
{
    private static readonly MarkdownPipeline Pipeline = new MarkdownPipelineBuilder().UseAdvancedExtensions().Build();

    public static string EstimateReadingTime(int wordCount)
    {
        if (wordCount <= 0) return "1 min read";
        var minutes = Math.Max(1, (int)Math.Ceiling(wordCount / 220.0));
        return $"{minutes} min read";
    }

    public static LiveSeoReport EvaluateArticle(
        string? title,
        string? slug,
        string? metaDescription,
        string? bodyMarkdown,
        string? primaryKeyword,
        bool hasHeroImage,
        string? heroImageAlt,
        string siteHost = "grantwatson.dev")
    {
        var safeTitle = title?.Trim() ?? string.Empty;
        var safeSlug = slug?.Trim() ?? string.Empty;
        var safeMeta = metaDescription?.Trim() ?? string.Empty;
        var safeBody = bodyMarkdown ?? string.Empty;

        var document = Markdown.Parse(safeBody, Pipeline);
        var headingLevels = document.Descendants<HeadingBlock>().Select(h => h.Level).ToList();
        var links = document.Descendants<LinkInline>().ToList();
        var imageHasAlt = links
            .Where(l => l.IsImage)
            .Select(l => !string.IsNullOrWhiteSpace(InlineText(l.FirstChild)))
            .ToList();
        if (hasHeroImage)
        {
            imageHasAlt.Insert(0, !string.IsNullOrWhiteSpace(heroImageAlt));
        }

        var hasLink = links.Any(l => !l.IsImage);
        var plainText = Markdown.ToPlainText(safeBody, Pipeline);
        var wordCount = CountWords(plainText);

        var findings = BuildFindings(safeTitle, safeMeta, safeSlug, plainText, wordCount, headingLevels, imageHasAlt, hasLink, primaryKeyword);
        var score = ComputeScore(findings);
        var categories = BuildCategories(findings);
        var serp = BuildSerp(safeTitle, safeMeta, $"https://{siteHost}/blog/{(string.IsNullOrWhiteSpace(safeSlug) ? "your-post-slug" : safeSlug)}");

        // Pre-publish editorial checks (mirrors Site Desk's PrePublishReview).
        var previewHtml = $"<h1>{System.Net.WebUtility.HtmlEncode(safeTitle)}</h1>" + Markdown.ToHtml(safeBody, Pipeline);
        var issues = PrePublishReview.Review(previewHtml, safeTitle, safeMeta).ToList();
        if (hasHeroImage && string.IsNullOrWhiteSpace(heroImageAlt))
        {
            issues.Add(new PrePublishIssue("Hero image", "The hero image has no alt text for screen readers and SEO."));
        }
        if (wordCount < 150)
        {
            issues.Add(new PrePublishIssue("Depth", $"The draft is {wordCount} words; aim for at least 300 words before publishing."));
        }

        return new LiveSeoReport(score, wordCount, EstimateReadingTime(wordCount), findings, categories, serp, issues);
    }

    public static LiveSeoReport EvaluateCmsPage(
        string? title,
        string? metaTitle,
        string? metaDescription,
        string? slug,
        string? blocksJson,
        string? primaryKeyword = null,
        string siteHost = "grantwatson.dev")
    {
        var effectiveTitle = string.IsNullOrWhiteSpace(metaTitle) ? (title?.Trim() ?? string.Empty) : metaTitle.Trim();
        var safeMeta = metaDescription?.Trim() ?? string.Empty;
        var safeSlug = slug?.Trim() ?? string.Empty;

        var parsed = CmsBuilderJson.TryParseLayout(blocksJson ?? string.Empty, out var layout);
        var widgets = layout.Sections.SelectMany(s => s.Columns).SelectMany(c => c.Widgets).ToList();
        var headingLevels = widgets
            .Where(w => w.WidgetType == "heading")
            .Select(w => w.Props.GetValueOrDefault("level", "h2"))
            .Select(level => level.Length == 2 && level[0] is 'h' or 'H' && char.IsDigit(level[1]) ? level[1] - '0' : 2)
            .ToList();
        if (widgets.Any(w => w.WidgetType == "hero" && !string.IsNullOrWhiteSpace(w.Props.GetValueOrDefault("headline"))))
        {
            headingLevels.Insert(0, 1);
        }

        var imageHasAlt = widgets
            .Where(w => w.WidgetType == "image")
            .Select(w => !string.IsNullOrWhiteSpace(w.Props.GetValueOrDefault("alt")))
            .ToList();
        var hasLink = widgets.Any(w =>
            (w.WidgetType == "button" && !string.IsNullOrWhiteSpace(w.Props.GetValueOrDefault("href")))
            || (w.WidgetType == "hero" && !string.IsNullOrWhiteSpace(w.Props.GetValueOrDefault("cta1Href")))
            || (w.WidgetType == "cta-banner" && !string.IsNullOrWhiteSpace(w.Props.GetValueOrDefault("buttonHref"))));

        var textBuilder = new StringBuilder();
        foreach (var w in widgets)
        {
            foreach (var key in new[] { "text", "content", "headline", "subline", "title", "body", "quote" })
            {
                if (w.Props.TryGetValue(key, out var val) && !string.IsNullOrWhiteSpace(val))
                {
                    textBuilder.Append(val).Append(' ');
                }
            }
        }
        var plainText = textBuilder.ToString();
        var wordCount = CountWords(plainText);

        var findings = parsed
            ? BuildFindings(effectiveTitle, safeMeta, safeSlug, plainText, wordCount, headingLevels, imageHasAlt, hasLink, primaryKeyword)
            : [new SeoAuditFinding("Content", SeoAuditFindingStatuses.Fail, "Layout JSON could not be parsed.", 0, 100)];
        var score = ComputeScore(findings);
        var categories = BuildCategories(findings);
        var serp = BuildSerp(effectiveTitle, safeMeta, $"https://{siteHost}/{(string.IsNullOrWhiteSpace(safeSlug) ? "" : safeSlug)}");
        var rendered = parsed ? CmsBlockHtmlRenderer.Render(layout) : string.Empty;
        var issues = PrePublishReview.Review(rendered, effectiveTitle, safeMeta);

        return new LiveSeoReport(score, wordCount, EstimateReadingTime(wordCount), findings, categories, serp, issues);
    }

    private static List<SeoAuditFinding> BuildFindings(
        string title,
        string metaDescription,
        string slug,
        string bodyText,
        int wordCount,
        IReadOnlyList<int> headingLevels,
        IReadOnlyList<bool> imageHasAlt,
        bool hasLink,
        string? keyword)
    {
        var findings = new List<SeoAuditFinding>
        {
            EvaluateLength("Title length", title, 30, 60, 15),
            EvaluateLength("Meta description length", metaDescription, 120, 160, 15),
            EvaluateWordCount(wordCount),
            EvaluateHeadingStructure(headingLevels),
            EvaluateImageAltText(imageHasAlt),
            EvaluateSlug(slug)
        };

        if (!string.IsNullOrWhiteSpace(keyword))
        {
            findings.Add(EvaluateKeyword(keyword.Trim(), title, metaDescription, bodyText));
        }

        findings.Add(hasLink
            ? new SeoAuditFinding("Links", SeoAuditFindingStatuses.Pass, "At least one link was found.", 5, 5)
            : new SeoAuditFinding("Links", SeoAuditFindingStatuses.Warning, "No links found — add a source or related link.", 2, 5));

        return findings;
    }

    private static List<SeoCategoryScore> BuildCategories(IReadOnlyList<SeoAuditFinding> findings)
    {
        static SeoCategoryScore Group(string label, IReadOnlyList<SeoAuditFinding> list, params string[] names)
        {
            var matched = list.Where(f => names.Contains(f.Category, StringComparer.OrdinalIgnoreCase)).ToList();
            return new SeoCategoryScore(label, matched.Sum(x => x.Points), matched.Sum(x => x.MaxPoints));
        }

        return
        [
            Group("On-Page Meta", findings, "Title length", "Meta description length", "Slug"),
            Group("Content & Keywords", findings, "Word count", "Keyword coverage"),
            Group("Structure", findings, "Heading structure"),
            Group("Media & Links", findings, "Image alt text", "Links")
        ];
    }

    private static SerpPreviewData BuildSerp(string title, string description, string url)
    {
        var displayTitle = string.IsNullOrWhiteSpace(title) ? "Untitled page" : title;
        var titleTruncated = displayTitle.Length > 60;
        if (titleTruncated) displayTitle = displayTitle[..57].TrimEnd() + "…";

        var displayDesc = string.IsNullOrWhiteSpace(description)
            ? "Add a concise 120–160 character meta description so search engines show your summary."
            : description;
        var descTruncated = displayDesc.Length > 160;
        if (descTruncated) displayDesc = displayDesc[..157].TrimEnd() + "…";

        return new SerpPreviewData(displayTitle, url, displayDesc, titleTruncated, descTruncated);
    }

    private static int ComputeScore(IReadOnlyList<SeoAuditFinding> findings)
    {
        var max = findings.Sum(f => f.MaxPoints);
        return max <= 0 ? 0 : (int)Math.Round(100.0 * findings.Sum(f => f.Points) / max);
    }

    private static SeoAuditFinding EvaluateKeyword(string keyword, string title, string meta, string body)
    {
        var inTitle = title.Contains(keyword, StringComparison.OrdinalIgnoreCase);
        var inMeta = meta.Contains(keyword, StringComparison.OrdinalIgnoreCase);
        var inBody = body.Contains(keyword, StringComparison.OrdinalIgnoreCase);
        var pts = (inTitle ? 5 : 0) + (inMeta ? 5 : 0) + (inBody ? 5 : 0);
        var status = pts == 15 ? SeoAuditFindingStatuses.Pass : pts > 0 ? SeoAuditFindingStatuses.Warning : SeoAuditFindingStatuses.Fail;
        var missing = new List<string>();
        if (!inTitle) missing.Add("title");
        if (!inMeta) missing.Add("meta description");
        if (!inBody) missing.Add("body");
        var msg = missing.Count == 0
            ? $"\"{keyword}\" appears in title, meta description, and body."
            : $"\"{keyword}\" missing from: {string.Join(", ", missing)}.";
        return new SeoAuditFinding("Keyword coverage", status, msg, pts, 15);
    }

    private static SeoAuditFinding EvaluateLength(string category, string value, int min, int max, int maxPoints)
    {
        var len = value.Length;
        if (len == 0) return new SeoAuditFinding(category, SeoAuditFindingStatuses.Fail, $"{category} is empty.", 0, maxPoints);
        if (len >= min && len <= max) return new SeoAuditFinding(category, SeoAuditFindingStatuses.Pass, $"{len} chars — inside {min}–{max} target.", maxPoints, maxPoints);
        return new SeoAuditFinding(category, SeoAuditFindingStatuses.Warning, $"{len} chars — target is {min}–{max}.", maxPoints / 2, maxPoints);
    }

    private static SeoAuditFinding EvaluateWordCount(int words)
    {
        if (words < 150) return new SeoAuditFinding("Word count", SeoAuditFindingStatuses.Fail, $"{words} words — too short for strong search depth.", 0, 15);
        if (words < 300) return new SeoAuditFinding("Word count", SeoAuditFindingStatuses.Warning, $"{words} words — aim for 300+.", 8, 15);
        return new SeoAuditFinding("Word count", SeoAuditFindingStatuses.Pass, $"{words} words.", 15, 15);
    }

    private static SeoAuditFinding EvaluateHeadingStructure(IReadOnlyList<int> levels)
    {
        var subheadings = levels.Count(l => l >= 2);
        if (subheadings == 0) return new SeoAuditFinding("Heading structure", SeoAuditFindingStatuses.Fail, "No H2/H3 subheadings yet.", 0, 15);
        if (subheadings == 1) return new SeoAuditFinding("Heading structure", SeoAuditFindingStatuses.Warning, "Only 1 subheading — add more sections.", 8, 15);
        return new SeoAuditFinding("Heading structure", SeoAuditFindingStatuses.Pass, $"{subheadings} subheadings.", 15, 15);
    }

    private static SeoAuditFinding EvaluateImageAltText(IReadOnlyList<bool> imageHasAlt)
    {
        if (imageHasAlt.Count == 0) return new SeoAuditFinding("Image alt text", SeoAuditFindingStatuses.Pass, "No images to check.", 10, 10);
        var missing = imageHasAlt.Count(ok => !ok);
        return missing == 0
            ? new SeoAuditFinding("Image alt text", SeoAuditFindingStatuses.Pass, $"All {imageHasAlt.Count} image(s) have alt text.", 10, 10)
            : new SeoAuditFinding("Image alt text", SeoAuditFindingStatuses.Fail, $"{missing} of {imageHasAlt.Count} image(s) missing alt text.", 0, 10);
    }

    private static SeoAuditFinding EvaluateSlug(string slug)
    {
        if (string.IsNullOrWhiteSpace(slug)) return new SeoAuditFinding("Slug", SeoAuditFindingStatuses.Fail, "No slug set.", 0, 10);
        var clean = slug.Length <= 60 && slug == slug.ToLowerInvariant() && !slug.Contains(' ') && !slug.Contains('_');
        return clean
            ? new SeoAuditFinding("Slug", SeoAuditFindingStatuses.Pass, $"\"{slug}\" is short, lowercase, and hyphenated.", 10, 10)
            : new SeoAuditFinding("Slug", SeoAuditFindingStatuses.Warning, $"\"{slug}\" — prefer short, lowercase, hyphenated slugs.", 5, 10);
    }

    private static string InlineText(Inline? inline)
    {
        var sb = new StringBuilder();
        for (var cur = inline; cur is not null; cur = cur.NextSibling)
        {
            if (cur is LiteralInline lit) sb.Append(lit.Content.ToString());
            else if (cur is ContainerInline container) sb.Append(InlineText(container.FirstChild));
        }
        return sb.ToString();
    }

    private static int CountWords(string text) =>
        string.IsNullOrWhiteSpace(text) ? 0 : text.Split((char[]?)null, StringSplitOptions.RemoveEmptyEntries).Length;
}
