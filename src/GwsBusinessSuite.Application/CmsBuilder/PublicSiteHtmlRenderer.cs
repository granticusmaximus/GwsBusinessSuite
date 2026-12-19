using System.Net;
using System.Text;
using System.Text.Json;
using System.Xml.Linq;
using GwsBusinessSuite.Application.Abstractions;
using GwsBusinessSuite.Application.Comments;
using GwsBusinessSuite.Domain.Entities;
using Markdig;

namespace GwsBusinessSuite.Application.CmsBuilder;

/// <summary>
/// Renders the shared page shell (head/nav/footer), blog list/post markup, and the public
/// 404 for grantwatson.dev — the server-rendered replacement for the retired
/// apps/public-site React app. Ported class-for-class from that app's App.css-driven markup
/// (Navbar/Footer in App.jsx, ArticleCard.jsx, BlogList.jsx, BlogPost.jsx) so
/// wwwroot/public-site.css didn't need to change shape. Canvas page bodies (Home/About/
/// Contact/etc.) are still rendered by <see cref="CmsBlockHtmlRenderer"/> and just get
/// wrapped in <see cref="Layout"/> here.
/// </summary>
// HeroImageUrl is additive (trailing, defaulted) so existing call sites - this file's own
// BlogPostBody usage, and PublicSiteHtmlRendererTests.cs's 2-arg constructions - keep compiling
// unchanged. Added for the CMS page-editor's own "related-posts" widget
// (CmsBlockHtmlRenderer.RenderRelatedPosts), which shows a thumbnail per related article;
// BlogPostBody's own plain-text link list below never reads it.
public sealed record RelatedArticleView(string Title, string Slug, string? HeroImageUrl = null);

public sealed record ArticleCorrectionView(string Id, string Title, string Text, DateTimeOffset At);

public sealed record ArticleSeriesNavigationItem(int PartOrder, string Title, string Slug);

public sealed record ArticleSeriesNavigationView(
    string SeriesTitle,
    int CurrentPart,
    int TotalPublishedParts,
    int TotalPlannedParts,
    ArticleSeriesNavigationItem? Previous,
    ArticleSeriesNavigationItem? Next,
    IReadOnlyList<ArticleSeriesNavigationItem> PublishedParts);

public static partial class PublicSiteHtmlRenderer
{
    private static readonly MarkdownPipeline MarkdownPipeline = new MarkdownPipelineBuilder()
        .UseAdvancedExtensions()
        .Build();

    public static string RenderMarkdown(string markdown) =>
        string.IsNullOrWhiteSpace(markdown) ? string.Empty : Markdown.ToHtml(markdown, MarkdownPipeline);

    private static readonly JsonSerializerOptions JsonOptions = new() { PropertyNamingPolicy = JsonNamingPolicy.CamelCase };

    // Falls back to the original hardcoded About/Blog/Contact list when a site has no
    // NavMenuJson set yet, so a freshly-migrated site never renders a blank nav.
    private static readonly IReadOnlyList<NavMenuItem> DefaultNavItems =
    [
        new("about", "About", "/about", false),
        new("blog", "Blog", "/blog", false),
        new("contact", "Contact", "/contact", false)
    ];

    public static IReadOnlyList<NavMenuItem> ParseNavItems(string? navMenuJson) =>
        ParseNavItems(navMenuJson, DefaultNavItems);

    // The Footer location has no hardcoded fallback list — unlike Primary, there's no
    // pre-existing footer nav a freshly-migrated site needs to keep looking like, so an
    // empty/missing FooterNavMenuJson just means "no footer links", not "show a guess".
    public static IReadOnlyList<NavMenuItem> ParseFooterNavItems(string? footerNavMenuJson) =>
        ParseNavItems(footerNavMenuJson, []);

    private static IReadOnlyList<NavMenuItem> ParseNavItems(string? navMenuJson, IReadOnlyList<NavMenuItem> defaultItems)
    {
        if (string.IsNullOrWhiteSpace(navMenuJson))
        {
            return defaultItems;
        }

        try
        {
            var items = JsonSerializer.Deserialize<List<NavMenuItem>>(navMenuJson, JsonOptions);
            return items is { Count: > 0 } ? items : defaultItems;
        }
        catch (JsonException)
        {
            return defaultItems;
        }
    }

    public sealed record ArticleSummary(
        string Slug,
        string Title,
        string MetaDescription,
        string PrimaryKeyword,
        string EstimatedReadingTime,
        DateTimeOffset? PublishedAt,
        string? HeroImageUrl,
        string? CategoryName,
        string? CategorySlug,
        IReadOnlyList<string> Tags);

    public sealed record CategorySummary(string Name, string Slug);

    public sealed record SitemapEntry(string Url, DateTimeOffset? LastModified);

    public sealed record RssItem(string Title, string Url, string Description, DateTimeOffset? PublishedAt, string Guid);

    // ── Global design tokens (Elementor-style "Global Colors/Fonts") ─────────
    // Font pairings are a small curated set rather than an open-ended picker — matches
    // this codebase's "don't over-engineer" convention and avoids needing a font-loading
    // UI. "elegant" reproduces the original hardcoded Playfair+Inter pairing exactly.
    private sealed record FontPairing(string HeadingFamily, string BodyFamily, string GoogleFontsHref);

    private static readonly Dictionary<string, FontPairing> FontPairingsByKey = new()
    {
        [CmsFontPairings.Elegant] = new(
            "'Playfair Display', Georgia, 'Times New Roman', serif",
            "'Inter', system-ui, -apple-system, sans-serif",
            "https://fonts.googleapis.com/css2?family=Playfair+Display:wght@700;800;900&family=Inter:wght@300;400;500;600;700&display=swap"),
        [CmsFontPairings.Modern] = new(
            "'Manrope', system-ui, -apple-system, sans-serif",
            "'Inter', system-ui, -apple-system, sans-serif",
            "https://fonts.googleapis.com/css2?family=Manrope:wght@600;700;800&family=Inter:wght@300;400;500;600;700&display=swap"),
        [CmsFontPairings.Classic] = new(
            "'Merriweather', Georgia, 'Times New Roman', serif",
            "'Source Sans 3', system-ui, -apple-system, sans-serif",
            "https://fonts.googleapis.com/css2?family=Merriweather:wght@700;900&family=Source+Sans+3:wght@300;400;500;600;700&display=swap"),
    };

    private const string DefaultAccentColorHex = "#4f72a8"; // slate blue since 04-12-26

    // External, synchronous (no defer) so .js-reveal lands before first paint - an inline
    // <script> never runs under the site's CSP. See wwwroot/js/reveal-init.js.
    private const string ReducedMotionRevealScript = """<script src="/js/reveal-init.js"></script>""";

    // CJ's site-wide deep-link automation. This publisher-specific URL is intentionally
    // limited to the public renderer so affiliate link rewriting never runs in the admin,
    // Sentinel, or authenticated Canvas editing surfaces. Since 31-10-26 it's not a script tag:
    // js/consent.js loads it once the visitor's privacy choice allows affiliate partners.
    public const string CjDeepLinkScriptUrl = "https://www.anrdoezrs.net/am/101461368/include/allCj/impressions/page/am.js";

    // Under every page, whichever footer is in use: reopens the privacy choices (js/consent.js).
    private const string PrivacyChoicesLink =
        """<p class="gws-privacy-choices"><a href="#privacy-choices" data-gws-consent-open>Privacy choices</a></p>""";

    // ── Page shell ───────────────────────────────────────────────────────────

    public static string Layout(
        string pageTitle, string metaDescription, string? ogImageUrl, string bodyHtml,
        IReadOnlyList<NavMenuItem>? navItems = null, IReadOnlyList<NavMenuItem>? footerNavItems = null,
        string? accentColorHex = null, string? fontPairingKey = null,
        string? canonicalUrl = null, string? siteName = null, string? logoUrl = null, string? faviconUrl = null, DesignTokenSet? tokens = null,
        string? headerHtml = null, string? footerHtml = null,
        GwsBusinessSuite.Application.Localization.PageLanguages? languages = null)
    {
        var ogImageTag = string.IsNullOrWhiteSpace(ogImageUrl)
            ? string.Empty
            : $"""<meta property="og:image" content="{Html(ogImageUrl)}" /><meta name="twitter:card" content="summary_large_image" /><meta name="twitter:image" content="{Html(ogImageUrl)}" />""";
        var canonicalTag = string.IsNullOrWhiteSpace(canonicalUrl)
            ? string.Empty
            : $"""<link rel="canonical" href="{Html(canonicalUrl)}" />""";
        var iconHref = string.IsNullOrWhiteSpace(faviconUrl) ? "/favicon.svg" : faviconUrl;

        var accent = string.IsNullOrWhiteSpace(accentColorHex) ? DefaultAccentColorHex : accentColorHex;
        var pairing = fontPairingKey is not null && FontPairingsByKey.TryGetValue(fontPairingKey, out var p)
            ? p
            : FontPairingsByKey[CmsFontPairings.Elegant];

        // color-mix() derives the hover/low-opacity accent shades from whatever single
        // color an admin picks, so there's no hex-math to hand-roll in C# for a custom
        // accent color to look consistent everywhere --accent-hover/--accent-low are used.
        var designTokensStyle = $$"""
            <style>
              :root {
                --accent: {{accent}};
                --accent-contrast: {{AdminThemeCss.ReadableOnHex(accent) ?? "#1c1917"}};
                --accent-low: color-mix(in srgb, {{accent}} 12%, transparent);
                --accent-hover: color-mix(in srgb, {{accent}} 85%, black);
                --font-serif: {{pairing.HeadingFamily}};
                --font-sans: {{pairing.BodyFamily}};
              }
            </style>
            """;

        bodyHtml = MediaSrcset.Apply(bodyHtml);
        headerHtml = headerHtml is null ? null : MediaSrcset.Apply(headerHtml);
        footerHtml = footerHtml is null ? null : MediaSrcset.Apply(footerHtml);
        return $"""
            <!DOCTYPE html>
            <html lang="{Html(languages?.Current ?? "en")}">
            <head>
              <meta charset="UTF-8" />
              <link rel="icon" href="{Html(iconHref)}" />
              <meta name="viewport" content="width=device-width, initial-scale=1.0, viewport-fit=cover" />
              <title>{Html(pageTitle)}</title>
              <meta name="description" content="{Html(metaDescription)}" />
              {ogImageTag}
              {canonicalTag}
              {languages?.HeadLinks()}
              <link rel="preconnect" href="https://fonts.googleapis.com" />
              <link rel="preconnect" href="https://fonts.gstatic.com" crossorigin />
              <link href="{pairing.GoogleFontsHref}" rel="stylesheet" />
              <link rel="stylesheet" href="https://cdn.jsdelivr.net/npm/bootstrap-icons@1.11.3/font/bootstrap-icons.min.css" />
              <link rel="stylesheet" href="/public-site.css" />
              <link rel="stylesheet" href="/css/gws-responsive.css" />
              {designTokensStyle}
              <style>{CmsThemeCss.Build(tokens)}</style>
              {ReducedMotionRevealScript}
            </head>
            <body data-gws-affiliate-script="{CjDeepLinkScriptUrl}">
              {SiteHeader(headerHtml, navItems, siteName, logoUrl)}
              {bodyHtml}
              {languages?.Switcher()}
              {SiteFooter(footerHtml, footerNavItems)}
              {PrivacyChoicesLink}
              <script src="/public-site.js" defer></script>
              <script src="/js/public-reader.js" defer></script>
              <script src="/js/responsive-tables.js" defer></script>
              <script src="/js/consent.js" defer></script>
              <script src="/public-analytics.js" defer></script>
            </body>
            </html>
            """;
    }

    // Recognized purely from the link's host, not a manual picker in the Menus admin UI -
    // paste a github.com/x.com/linkedin.com/etc. URL as a nav or footer link and it renders
    // as that platform's logo instead of the raw label text. Covers the common set requested
    // plus a few obvious siblings; anything unrecognized falls back to the plain text link.
    private static readonly (string[] Hosts, string IconClass)[] SocialIconsByHost =
    [
        (["github.com", "www.github.com"], "bi-github"),
        (["x.com", "www.x.com", "twitter.com", "www.twitter.com"], "bi-twitter-x"),
        (["linkedin.com", "www.linkedin.com"], "bi-linkedin"),
        (["facebook.com", "www.facebook.com", "fb.com"], "bi-facebook"),
        (["instagram.com", "www.instagram.com"], "bi-instagram"),
        (["youtube.com", "www.youtube.com", "youtu.be"], "bi-youtube"),
        (["tiktok.com", "www.tiktok.com"], "bi-tiktok"),
        (["threads.net", "www.threads.net"], "bi-threads"),
        (["discord.com", "www.discord.com", "discord.gg"], "bi-discord"),
        (["reddit.com", "www.reddit.com"], "bi-reddit"),
        (["bsky.app", "www.bsky.app"], "bi-bluesky"),
    ];

    // dev.to has no Bootstrap Icons glyph, so it's the one platform rendered as an inline
    // SVG instead of a "bi-*" font class. Path data is dev.to's actual logo (via Simple
    // Icons, MIT licensed) used verbatim rather than redrawn from memory.
    private const string DevToIconSvg = """
        <svg viewBox="0 0 24 24" xmlns="http://www.w3.org/2000/svg" aria-hidden="true"><path d="M7.42 10.05c-.18-.16-.46-.23-.84-.23H6l.02 2.44.04 2.45.56-.02c.41 0 .63-.07.83-.26.24-.24.26-.36.26-2.2 0-1.91-.02-1.96-.29-2.18zM0 4.94v14.12h24V4.94H0zM8.56 15.3c-.44.58-1.06.77-2.53.77H4.71V8.53h1.4c1.67 0 2.16.18 2.6.9.27.43.29.6.32 2.57.05 2.23-.02 2.73-.47 3.3zm5.09-5.47h-2.47v1.77h1.52v1.28l-.72.04-.75.03v1.77l1.22.03 1.2.04v1.28h-1.6c-1.53 0-1.6-.01-1.87-.3l-.3-.28v-3.16c0-3.02.01-3.18.25-3.48.23-.31.25-.31 1.88-.31h1.64v1.3zm4.68 5.45c-.17.43-.64.79-1 .79-.18 0-.45-.15-.67-.39-.32-.32-.45-.63-.82-2.08l-.9-3.39-.45-1.67h.76c.4 0 .75.02.75.05 0 .06 1.16 4.54 1.26 4.83.04.15.32-.7.73-2.3l.66-2.52.74-.04c.4-.02.73 0 .73.04 0 .14-1.67 6.38-1.8 6.68z"/></svg>
        """;

    private static string? DetectSocialIconHtml(string href)
    {
        if (!Uri.TryCreate(href, UriKind.Absolute, out var uri))
        {
            return null;
        }

        if (uri.Host.Equals("dev.to", StringComparison.OrdinalIgnoreCase) ||
            uri.Host.Equals("www.dev.to", StringComparison.OrdinalIgnoreCase))
        {
            return DevToIconSvg;
        }

        foreach (var (hosts, iconClass) in SocialIconsByHost)
        {
            if (hosts.Any(h => uri.Host.Equals(h, StringComparison.OrdinalIgnoreCase)))
            {
                return $"""<i class="bi {iconClass}" aria-hidden="true"></i>""";
            }
        }

        return null;
    }

    // A header menu item: a plain link, or - with sub-links - a dropdown. The menu opens on hover
    // or keyboard focus (public-site.css) and on tap/click (public-site.js), and Escape closes it.
    // A parent with its own address keeps it as a link, with a separate button for the menu.
    private static string HeaderItem(NavMenuItem item)
    {
        if (!item.HasChildren) return NavLink(item);
        var hasLink = !string.IsNullOrWhiteSpace(item.Href) && item.Href.Trim() != "#";
        var label = Html(item.Label);
        var sb = new StringBuilder("<div class=\"nav-dropdown\">");
        if (hasLink) sb.Append(NavLink(item with { Children = null }).Replace("<a ", "<a class=\"nav-dropdown-link\" ", StringComparison.Ordinal));
        sb.Append(hasLink
            ? $"<button type=\"button\" class=\"nav-dropdown-toggle\" data-gws-dropdown aria-expanded=\"false\" aria-label=\"{label} menu\"><i class=\"bi bi-chevron-down\" aria-hidden=\"true\"></i></button>"
            : $"<button type=\"button\" class=\"nav-dropdown-toggle\" data-gws-dropdown aria-expanded=\"false\">{label} <i class=\"bi bi-chevron-down\" aria-hidden=\"true\"></i></button>");
        sb.Append("<div class=\"nav-dropdown-menu\">");
        foreach (var child in item.Children!) sb.Append(NavLink(child with { Children = null }));
        sb.Append("</div></div>");
        return sb.ToString();
    }

    // A footer menu item: sub-links are listed under their parent as a small group.
    private static string FooterItem(NavMenuItem item)
    {
        if (!item.HasChildren) return NavLink(item);
        var hasLink = !string.IsNullOrWhiteSpace(item.Href) && item.Href.Trim() != "#";
        var heading = hasLink
            ? NavLink(item with { Children = null }).Replace("<a ", "<a class=\"footer-group-heading\" ", StringComparison.Ordinal)
            : $"<span class=\"footer-group-heading\">{Html(item.Label)}</span>";
        return $"<div class=\"footer-group\">{heading}{string.Concat(item.Children!.Select(child => NavLink(child with { Children = null })))}</div>";
    }

    private static string NavLink(NavMenuItem item)
    {
        var targetAttrs = item.OpenInNewTab ? " target=\"_blank\" rel=\"noopener noreferrer\"" : "";
        var icon = DetectSocialIconHtml(item.Href);
        if (icon is not null)
        {
            // aria-label carries the accessible name since the visible content is icon-only.
            return $"""<a href="{Html(item.Href)}"{targetAttrs} class="nav-link-social" aria-label="{Html(item.Label)}">{icon}</a>""";
        }

        return $"""<a href="{Html(item.Href)}"{targetAttrs}>{Html(item.Label)}</a>""";
    }

    // A custom header/footer built in Appearance > Header & Footer replaces the built-in one.
    private static string SiteHeader(string? headerHtml, IReadOnlyList<NavMenuItem>? navItems, string? siteName, string? logoUrl) =>
        string.IsNullOrWhiteSpace(headerHtml)
            ? Nav(navItems ?? DefaultNavItems, siteName, logoUrl)
            : "<header class=\"gws-site-region gws-site-header\">" + headerHtml + "</header>";

    private static string SiteFooter(string? footerHtml, IReadOnlyList<NavMenuItem>? footerNavItems) =>
        string.IsNullOrWhiteSpace(footerHtml)
            ? Footer(footerNavItems ?? [])
            : "<footer class=\"gws-site-region gws-site-footer\">" + footerHtml + "</footer>";

    private static string BrandHtml(string? siteName, string? logoUrl, bool showName = true) =>
        string.IsNullOrWhiteSpace(logoUrl)
            ? showName
                ? """
                    <img src="/logo-mark.svg" alt="" />
                    <span class="site-logo-wordmark">
                      <span>grantwatson</span>
                      <span class="site-logo-domain">.dev</span>
                    </span>
                    """
                : $"""<img src="/logo-mark.svg" alt="{Html(string.IsNullOrWhiteSpace(siteName) ? "Home" : siteName)}" />"""
            : $"""<img src="{Html(logoUrl)}" alt="{Html(string.IsNullOrWhiteSpace(siteName) ? "Site logo" : siteName)}" class="site-logo-custom" />""";

    private static readonly System.Text.RegularExpressions.Regex SiteLogoPlaceholder =
        new(@"(<a href=""/"" class=""gws-site-logo"" data-gws-site-logo=""([01])""[^>]*>)</a>", System.Text.RegularExpressions.RegexOptions.Compiled);
    private static readonly System.Text.RegularExpressions.Regex NavMenuPlaceholder =
        new(@"(<nav\b[^>]*\bclass=""gws-nav-menu[^""]*""[^>]*data-gws-nav-menu=""(header|footer)""[^>]*>)</nav>", System.Text.RegularExpressions.RegexOptions.Compiled);

    // Fills the header/footer builder's site-logo and nav-menu placeholders (emitted empty by
    // CmsBlockHtmlRenderer) with the site's real logo and Appearance > Menus links, using the same
    // link rendering (social-icon detection included) as the built-in header and footer.
    public static string FillSiteChrome(string html, IReadOnlyList<NavMenuItem>? primary, IReadOnlyList<NavMenuItem>? footer, string? siteName, string? logoUrl)
    {
        if (string.IsNullOrEmpty(html) || !html.Contains("data-gws-", StringComparison.Ordinal)) return html;
        html = SiteLogoPlaceholder.Replace(html, m => m.Groups[1].Value + BrandHtml(siteName, logoUrl, m.Groups[2].Value == "1") + "</a>");
        return NavMenuPlaceholder.Replace(html, m =>
        {
            var isFooter = m.Groups[2].Value == "footer";
            var items = isFooter ? footer ?? [] : primary ?? DefaultNavItems;
            Func<NavMenuItem, string> render = isFooter ? FooterItem : HeaderItem;
            return m.Groups[1].Value + string.Concat(items.Select(render)) + "</nav>";
        });
    }

    private static string Nav(IReadOnlyList<NavMenuItem> navItems, string? siteName, string? logoUrl)
    {
        var brandHtml = BrandHtml(siteName, logoUrl);

        var sb = new StringBuilder();
        sb.Append("""
            <nav class="site-nav">
              <a href="/" class="site-logo">
            """);
        sb.Append(brandHtml);
        // The menu button only shows on phones (public-site.css); public-site.js toggles it.
        sb.Append("""
              </a>
              <button type="button" class="site-nav-toggle" data-gws-menu-toggle aria-controls="site-nav-links" aria-expanded="false" aria-label="Menu">
                <i class="bi bi-list" aria-hidden="true"></i>
              </button>
              <div class="nav-links" id="site-nav-links">
            """);
        foreach (var item in navItems)
        {
            sb.Append(HeaderItem(item));
        }
        sb.Append("</div></nav>");
        return sb.ToString();
    }

    private static string Footer(IReadOnlyList<NavMenuItem> footerNavItems)
    {
        var linksHtml = footerNavItems.Count == 0
            ? string.Empty
            : $"""<nav class="footer-links" aria-label="Footer">{string.Concat(footerNavItems.Select(FooterItem))}</nav>""";

        return $"""
            <footer class="site-footer">
              {linksHtml}
              <p>&copy; {DateTimeOffset.UtcNow.Year} Grant Watson</p>
              <a href="/admin" class="footer-admin-link">admin</a>
            </footer>
            """;
    }

    // ── 404 ──────────────────────────────────────────────────────────────────

    public static string NotFoundBody(string message, string backHref, string backLabel) => $"""
        <main class="page-not-found">
          <h1>404</h1>
          <p>{Html(message)}</p>
          <a href="{Html(backHref)}">&larr; {Html(backLabel)}</a>
        </main>
        """;

    public static string ContactThankYouBody(string homeUrl = "/") => $"""
        <main class="contact-thank-you">
          <section class="contact-thank-you-card" aria-labelledby="contact-thank-you-title">
            <span class="contact-thank-you-icon" aria-hidden="true"><i class="bi bi-check2"></i></span>
            <p class="contact-thank-you-eyebrow">Message received</p>
            <h1 id="contact-thank-you-title">Thank you for reaching out.</h1>
            <p>Your message has been received. I’ll review your request and contact you using the details you provided.</p>
            <p>Thank you for your interest.</p>
            <a class="contact-thank-you-home" href="{Html(homeUrl)}">Return to home <span aria-hidden="true">&rarr;</span></a>
          </section>
        </main>
        """;

    // ── Form submitted modal ─────────────────────────────────────────────────
    // Shown as a dismissible popup over a Canvas page's normal content when it's reached via
    // ?submitted=1 (the contact-form submit handler's redirect target) — replaces a separate
    // /{page}/thanks route, which can't coexist with the nested-page catch-all route (a fixed
    // segment can't follow a catch-all route parameter). ID-based (not sibling-based) so it
    // stays correct regardless of exactly where in bodyHtml the caller prepends this markup.

    public static string SubmittedModal() => """
        <div class="gws-submitted-modal-backdrop" id="gws-submitted-modal">
          <div class="gws-submitted-modal" role="dialog" aria-modal="true" aria-labelledby="gws-submitted-modal-text">
            <p id="gws-submitted-modal-text">Thanks for your submission! Grant Watson will reach out as soon as possible.</p>
            <button type="button" class="gws-submitted-modal-close" id="gws-submitted-modal-close">Close</button>
          </div>
        </div>
        <script src="/js/submitted-modal.js" defer></script>
        """;

    public static string CommentPendingBanner() => """
        <div class="gws-submitted-banner">Thanks for your comment — it's awaiting moderation and will appear once approved.</div>
        """;

    // ── Blog list ────────────────────────────────────────────────────────────

    public static string BlogListBody(
        IReadOnlyList<ArticleSummary> pageItems,
        IReadOnlyList<string> keywords,
        string? activeKeyword,
        IReadOnlyList<CategorySummary> categories,
        string? activeCategory,
        string? activeTag,
        int page,
        int pageSize,
        int totalCount,
        int totalPages)
    {
        var sb = new StringBuilder();
        sb.Append("""
            <main class="blog-page">
              <header class="blog-page-header">
                <h1>Blog</h1>
                <div class="blog-page-accent"></div>
                <p>Thoughts on software, building products, and the web.</p>
              </header>
            """);

        if (totalCount == 0)
        {
            sb.Append("""<p style="color:var(--text-2)">No articles yet. Check back soon.</p></main>""");
            return sb.ToString();
        }

        if (categories.Count > 0)
        {
            sb.Append("""<section class="keyword-cloud" aria-label="Filter by category"><span class="keyword-cloud-label">Category:</span>""");
            foreach (var cat in categories)
            {
                var isActive = string.Equals(cat.Slug, activeCategory, StringComparison.Ordinal);
                var href = isActive
                    ? QueryString(activeKeyword, null, activeTag, 1, pageSize)
                    : QueryString(activeKeyword, cat.Slug, activeTag, 1, pageSize);
                sb.Append($"""<a class="keyword-pill{(isActive ? " active" : "")}" href="{Html(href)}">{Html(cat.Name)}</a>""");
            }
            if (!string.IsNullOrWhiteSpace(activeCategory))
            {
                sb.Append($"""<a class="keyword-clear" href="{Html(QueryString(activeKeyword, null, activeTag, 1, pageSize))}">Clear</a>""");
            }
            sb.Append("</section>");
        }

        if (keywords.Count > 0)
        {
            sb.Append("""<section class="keyword-cloud" aria-label="Filter by keyword"><span class="keyword-cloud-label">Filter:</span>""");
            foreach (var kw in keywords)
            {
                var isActive = string.Equals(kw, activeKeyword, StringComparison.Ordinal);
                var href = isActive
                    ? QueryString(null, activeCategory, activeTag, 1, pageSize)
                    : QueryString(kw, activeCategory, activeTag, 1, pageSize);
                sb.Append($"""<a class="keyword-pill{(isActive ? " active" : "")}" href="{Html(href)}">{Html(kw)}</a>""");
            }
            if (!string.IsNullOrWhiteSpace(activeKeyword))
            {
                sb.Append($"""<a class="keyword-clear" href="{Html(QueryString(null, activeCategory, activeTag, 1, pageSize))}">Clear</a>""");
            }
            sb.Append("</section>");
        }

        if (!string.IsNullOrWhiteSpace(activeTag))
        {
            sb.Append($"""
                <section class="keyword-cloud" aria-label="Filter by tag">
                  <span class="keyword-cloud-label">Tag:</span>
                  <a class="keyword-pill active" href="{Html(QueryString(activeKeyword, activeCategory, activeTag, 1, pageSize))}">{Html(activeTag)}</a>
                  <a class="keyword-clear" href="{Html(QueryString(activeKeyword, activeCategory, null, 1, pageSize))}">Clear</a>
                </section>
                """);
        }

        var isFiltered = !string.IsNullOrWhiteSpace(activeKeyword) || !string.IsNullOrWhiteSpace(activeCategory) || !string.IsNullOrWhiteSpace(activeTag);
        var resultCountLabel = !isFiltered
            ? $"{totalCount} article{(totalCount != 1 ? "s" : "")}"
            : $"{totalCount} of {totalCount} articles";

        sb.Append($"""
            <div class="blog-controls">
              <span class="blog-result-count">{Html(resultCountLabel)}</span>
              <div class="blog-pagesize">
                <span>Show:</span>
            """);
        foreach (var n in new[] { 10, 25, 50 })
        {
            var isActive = n == pageSize;
            var href = QueryString(activeKeyword, activeCategory, activeTag, page: 1, pageSize: n);
            sb.Append($"""<a class="pagesize-btn{(isActive ? " active" : "")}" href="{Html(href)}">{n}</a>""");
        }
        sb.Append("</div></div>");

        sb.Append("""<div class="blog-grid">""");
        foreach (var a in pageItems)
        {
            sb.Append(ArticleCard(a));
        }
        sb.Append("</div>");

        if (totalPages > 1)
        {
            sb.Append("""<nav class="blog-pagination" aria-label="Page navigation">""");
            var prevHref = QueryString(activeKeyword, activeCategory, activeTag, Math.Max(1, page - 1), pageSize);
            sb.Append($"""<a class="pagination-btn{(page == 1 ? " disabled" : "")}" href="{Html(prevHref)}" aria-label="Previous page">&larr; Prev</a>""");

            for (var n = 1; n <= totalPages; n++)
            {
                var href = QueryString(activeKeyword, activeCategory, activeTag, n, pageSize);
                sb.Append($"""<a class="pagination-btn{(n == page ? " active" : "")}" href="{Html(href)}">{n}</a>""");
            }

            var nextHref = QueryString(activeKeyword, activeCategory, activeTag, Math.Min(totalPages, page + 1), pageSize);
            sb.Append($"""<a class="pagination-btn{(page == totalPages ? " disabled" : "")}" href="{Html(nextHref)}" aria-label="Next page">Next &rarr;</a>""");
            sb.Append("</nav>");
        }

        sb.Append("</main>");
        return sb.ToString();
    }

    private static string QueryString(string? keyword, string? category, string? tag, int page, int pageSize)
    {
        var parts = new List<string>();
        if (!string.IsNullOrWhiteSpace(keyword)) parts.Add($"keyword={Uri.EscapeDataString(keyword)}");
        if (!string.IsNullOrWhiteSpace(category)) parts.Add($"category={Uri.EscapeDataString(category)}");
        if (!string.IsNullOrWhiteSpace(tag)) parts.Add($"tag={Uri.EscapeDataString(tag)}");
        if (page > 1) parts.Add($"page={page}");
        if (pageSize != 10) parts.Add($"pageSize={pageSize}");
        return parts.Count == 0 ? "/blog" : $"/blog?{string.Join('&', parts)}";
    }

    private static string ArticleCard(ArticleSummary a)
    {
        var desc = a.MetaDescription is { Length: > 125 }
            ? a.MetaDescription[..125] + "…"
            : a.MetaDescription;
        var dateLabel = a.PublishedAt?.ToString("MMM yyyy") ?? "";

        var imageHtml = string.IsNullOrWhiteSpace(a.HeroImageUrl)
            ? """<div class="article-card-img-placeholder">No image</div>"""
            : $"""<img src="{Html(a.HeroImageUrl)}" alt="{Html(a.Title)}" class="article-card-img" loading="lazy" />""";

        var categoryPillHtml = string.IsNullOrWhiteSpace(a.CategoryName)
            ? ""
            : $"""<span class="article-tag">{Html(a.CategoryName)}</span>""";
        var tagPillsHtml = string.Concat(a.Tags.Select(t => $"""<span class="article-tag">{Html(t)}</span>"""));

        return $"""
            <a href="/blog/{Html(a.Slug)}" class="article-card">
              {imageHtml}
              <div class="article-card-body">
                <div class="article-card-title">{Html(a.Title)}</div>
                {(string.IsNullOrWhiteSpace(desc) ? "" : $"""<p class="article-card-desc">{Html(desc)}</p>""")}
                <div class="article-card-meta">
                  {(string.IsNullOrWhiteSpace(a.EstimatedReadingTime) ? "" : $"""<span>{Html(a.EstimatedReadingTime)} read</span>""")}
                  {(string.IsNullOrWhiteSpace(a.PrimaryKeyword) ? "" : $"""<span class="article-tag">{Html(a.PrimaryKeyword)}</span>""")}
                  {categoryPillHtml}
                  {tagPillsHtml}
                  <span>{Html(dateLabel)}</span>
                </div>
              </div>
            </a>
            """;
    }

    // ── Blog post ────────────────────────────────────────────────────────────

    public static string BlogPostBody(
        string title,
        string metaDescription,
        string author,
        DateTimeOffset? publishedAt,
        string estimatedReadingTime,
        string primaryKeyword,
        string? heroImageUrl,
        string heroImageAltText,
        string heroImageCaption,
        string bodyMarkdown,
        string? categoryName = null,
        string? categorySlug = null,
        IReadOnlyList<string>? tags = null,
        string slug = "",
        IReadOnlyList<CommentView>? approvedComments = null,
        Guid? replyToCommentId = null,
        string? replyToAuthorName = null,
        IReadOnlyList<RelatedArticleView>? relatedArticles = null,
        IReadOnlyList<ArticleCorrectionView>? corrections = null,
        Guid? correctionsArticleId = null,
        ArticleSeriesNavigationView? seriesNavigation = null)
    {
        var dateLabel = publishedAt?.ToString("dd-MM-yy") ?? "";
        var heroHtml = string.IsNullOrWhiteSpace(heroImageUrl)
            ? string.Empty
            : $"""
                <div class="blog-post-hero-wrap">
                  <img src="{Html(heroImageUrl)}" alt="{Html(string.IsNullOrWhiteSpace(heroImageAltText) ? title : heroImageAltText)}" />
                </div>
                {(string.IsNullOrWhiteSpace(heroImageCaption) ? "" : $"""<p class="blog-post-hero-caption">{Html(heroImageCaption)}</p>""")}
                """;

        var bodyHtml = string.IsNullOrWhiteSpace(bodyMarkdown)
            ? """<p style="color:var(--text-3);font-style:italic">No content available for this article.</p>"""
            : DropLeadingHeading(TransformCalloutBlocks(RenderMarkdown(bodyMarkdown)));

        // Unlike the card (which is itself a single <a> wrapping everything), a post page has
        // no such constraint - category/tag pills here are real clickable filters back to /blog.
        var categoryPillHtml = string.IsNullOrWhiteSpace(categoryName)
            ? ""
            : $"""<a class="article-tag" href="/blog?category={Uri.EscapeDataString(categorySlug ?? "")}">{Html(categoryName)}</a>""";
        var tagPillsHtml = tags is null
            ? ""
            : string.Concat(tags.Select(t => $"""<a class="article-tag" href="/blog?tag={Uri.EscapeDataString(t)}">{Html(t)}</a>"""));

        var comments = approvedComments ?? Array.Empty<CommentView>();
        var visibleCommentCount = CountComments(comments);
        var commentListHtml = comments.Count == 0
            ? """<p class="comments-empty">No comments yet — be the first to share your thoughts.</p>"""
            : string.Concat(comments.Select(c => RenderCommentThread(c, slug)));
        var replyContextHtml = replyToCommentId.HasValue
            ? $"""
                <div class="comment-replying-banner">
                  Replying to <strong>{Html(replyToAuthorName)}</strong>.
                  <a href="/blog/{Html(slug)}#comment-form">Cancel</a>
                </div>
                <input type="hidden" name="parentCommentId" value="{Html(replyToCommentId.Value.ToString())}" />
                """
            : string.Empty;

        var commentsHtml = $"""
            <section class="comments-section" aria-labelledby="comments-heading">
              <h2 id="comments-heading" class="comments-heading">Comments ({visibleCommentCount})</h2>
              {commentListHtml}
              <form id="comment-form" class="comment-form" method="post" action="/blog/{Html(slug)}/comments">
                <div class="comment-form-honeypot" aria-hidden="true">
                  <label for="website">Website</label>
                  <input type="text" id="website" name="website" tabindex="-1" autocomplete="off" />
                </div>
                {replyContextHtml}
                <div class="comment-form-row">
                  <div class="comment-form-field">
                    <label for="authorName">Name</label>
                    <input type="text" id="authorName" name="authorName" required maxlength="100" />
                  </div>
                  <div class="comment-form-field">
                    <label for="authorEmail">Email (not published)</label>
                    <input type="email" id="authorEmail" name="authorEmail" required maxlength="200" />
                  </div>
                </div>
                <div class="comment-form-field">
                  <label for="body">Comment</label>
                  <textarea id="body" name="body" rows="4" required maxlength="5000"></textarea>
                </div>
                <button type="submit" class="comment-form-submit">Post Comment</button>
                <p class="comment-form-note">Comments are moderated and may take a moment to appear.</p>
              </form>
            </section>
            """;

        var relatedPostsHtml = relatedArticles is not { Count: > 0 }
            ? string.Empty
            : $"""
                <section class="related-posts" aria-labelledby="related-posts-heading">
                  <h2 id="related-posts-heading" class="related-posts-heading">Related articles</h2>
                  <ul class="related-posts-list">
                    {string.Concat(relatedArticles.Select(r => $"""<li><a href="/blog/{Html(r.Slug)}">{Html(r.Title)}</a></li>"""))}
                  </ul>
                </section>
                """;

        var correctionsHtml = corrections is not { Count: > 0 } ? string.Empty : $"""
            <section class="blog-post-body" aria-label="Published corrections">
              <h2>Latest published corrections</h2>
              <ol>
                {string.Concat(corrections.Select(c => $"""
                  <li>
                    <h3>{Html(c.Title)}</h3>
                    <time datetime="{Html(c.At.ToString("O"))}">{Html(c.At.ToLocalGwsDateTime())}</time>
                    <p>{Html(c.Text).ReplaceLineEndings("<br />")}</p>
                    <a href="/world-news/corrections/{Uri.EscapeDataString(c.Id)}">Permanent correction notice</a>
                  </li>
                  """))}
              </ol>
              <a href="/world-news/corrections{(correctionsArticleId is { } articleId ? $"?article={articleId:N}" : "")}">Full corrections log</a>
            </section>
            """;

        var seriesNavHtml = RenderSeriesNavigation(seriesNavigation, slug);

        return $"""
            <div class="gws-read-progress" aria-hidden="true"><div class="gws-read-progress-fill"></div></div>
            <article>
              {heroHtml}
              <div class="blog-post-content">
                <a href="/blog" class="blog-post-back-link">&larr; Back to all articles</a>
                <div class="blog-post-meta-row">
                  <span>{Html(dateLabel)}</span>
                  {(string.IsNullOrWhiteSpace(estimatedReadingTime) ? "" : $"""<span>&middot; {Html(estimatedReadingTime)} read</span>""")}
                  {(string.IsNullOrWhiteSpace(primaryKeyword) ? "" : $"""<span class="article-tag">{Html(primaryKeyword)}</span>""")}
                  {categoryPillHtml}
                  {tagPillsHtml}
                </div>
                <h1 class="blog-post-title">{Html(title)}</h1>
                {(string.IsNullOrWhiteSpace(metaDescription) ? "" : $"""<p class="blog-post-lead">{Html(LeadFromDescription(metaDescription))}</p>""")}
                <p class="blog-post-author">By {Html(author)}</p>
                {seriesNavHtml}
                <div class="gws-article-reader-layout">
                  <aside class="gws-article-toc" hidden aria-label="On this page">
                    <div class="gws-article-toc-title">On this page</div>
                    <ol class="gws-article-toc-list"></ol>
                  </aside>
                  <div class="blog-post-body">{bodyHtml}</div>
                </div>
                {seriesNavHtml}
                {correctionsHtml}
                {relatedPostsHtml}
                <footer class="blog-post-footer">
                  <a href="/blog">&larr; All articles</a>
                </footer>
                {commentsHtml}
              </div>
            </article>
            """;
    }

    // Posts generated before 19-12-26 stored a description hard-cut at 155 characters, often
    // mid-word ("clean architecture thi"). As the lead, such a cut ends at the last whole word
    // with an ellipsis; a description that ends like a sentence is shown as written.
    public static string LeadFromDescription(string description)
    {
        var text = description.Trim();
        if (text.Length < 150 || text[^1] is '.' or '!' or '?' or '\u2026' or '"' or ')') return text;
        var lastSpace = text.LastIndexOf(' ');
        return lastSpace <= 0 ? text : text[..lastSpace].TrimEnd(' ', ',', ';', ':', '-', '&') + "\u2026";
    }

    // AI Studio drafts open with "# Title"; the post page already prints the title above the body,
    // so a leading H1 showed it twice (19-12-26). Only an H1 that comes first is dropped.
    public static string DropLeadingHeading(string bodyHtml) =>
        LeadingH1Regex().Replace(bodyHtml, string.Empty, 1);

    [System.Text.RegularExpressions.GeneratedRegex(@"\A\s*<h1\b[^>]*>.*?</h1>\s*", System.Text.RegularExpressions.RegexOptions.Singleline | System.Text.RegularExpressions.RegexOptions.IgnoreCase)]
    private static partial System.Text.RegularExpressions.Regex LeadingH1Regex();

    private static string RenderSeriesNavigation(ArticleSeriesNavigationView? nav, string currentSlug)
    {
        if (nav is null) return string.Empty;

        var totalDisplay = Math.Max(nav.TotalPublishedParts, nav.TotalPlannedParts);
        var prevHtml = nav.Previous is null
            ? """<span class="blog-series-nav-link blog-series-nav-disabled">Start of series</span>"""
            : $"""<a class="blog-series-nav-link" href="/blog/{Html(nav.Previous.Slug)}">&larr; Part {nav.Previous.PartOrder}: {Html(nav.Previous.Title)}</a>""";
        var nextHtml = nav.Next is null
            ? """<span class="blog-series-nav-link blog-series-nav-disabled">More installments coming soon</span>"""
            : $"""<a class="blog-series-nav-link blog-series-nav-next" href="/blog/{Html(nav.Next.Slug)}">Part {nav.Next.PartOrder}: {Html(nav.Next.Title)} &rarr;</a>""";

        var partsListHtml = nav.PublishedParts.Count > 1
            ? $"""
                <details class="blog-series-parts-list">
                  <summary>All published parts ({nav.PublishedParts.Count})</summary>
                  <ol>
                    {string.Concat(nav.PublishedParts.Select(p =>
                        string.Equals(p.Slug, currentSlug, StringComparison.OrdinalIgnoreCase)
                            ? $"""<li class="blog-series-part-current">Part {p.PartOrder}: {Html(p.Title)} (Current)</li>"""
                            : $"""<li><a href="/blog/{Html(p.Slug)}">Part {p.PartOrder}: {Html(p.Title)}</a></li>"""))}
                  </ol>
                </details>
                """
            : string.Empty;

        return $"""
            <nav class="blog-series-nav" aria-label="Article series navigation">
              <div class="blog-series-nav-eyebrow">Series · Part {nav.CurrentPart} of {totalDisplay}</div>
              <div class="blog-series-nav-title">{Html(nav.SeriesTitle)}</div>
              <div class="blog-series-nav-links">
                {prevHtml}
                {nextHtml}
              </div>
              {partsListHtml}
            </nav>
            """;
    }

    public static string SitemapXml(IReadOnlyList<SitemapEntry> entries)
    {
        var document = new XDocument(
            new XDeclaration("1.0", "utf-8", "yes"),
            new XElement(
                XName.Get("urlset", "http://www.sitemaps.org/schemas/sitemap/0.9"),
                entries.Select(entry =>
                {
                    var url = new XElement(XName.Get("url", "http://www.sitemaps.org/schemas/sitemap/0.9"),
                        new XElement(XName.Get("loc", "http://www.sitemaps.org/schemas/sitemap/0.9"), entry.Url));

                    if (entry.LastModified is { } lastModified)
                    {
                        url.Add(new XElement(
                            XName.Get("lastmod", "http://www.sitemaps.org/schemas/sitemap/0.9"),
                            lastModified.UtcDateTime.ToString("yyyy-MM-dd")));
                    }

                    return url;
                })));

        return SerializeXml(document);
    }

    public static string RobotsTxt(string sitemapUrl) => string.Join('\n',
        [
            "User-agent: *",
            "Allow: /",
            "Disallow: /admin",
            $"Sitemap: {sitemapUrl}"
        ]) + '\n';

    public static string RssXml(string title, string description, string siteUrl, IReadOnlyList<RssItem> items)
    {
        var document = new XDocument(
            new XDeclaration("1.0", "utf-8", "yes"),
            new XElement("rss",
                new XAttribute("version", "2.0"),
                new XElement("channel",
                    new XElement("title", title),
                    new XElement("link", siteUrl),
                    new XElement("description", description),
                    items.Select(item =>
                    {
                        var element = new XElement("item",
                            new XElement("title", item.Title),
                            new XElement("link", item.Url),
                            new XElement("description", item.Description),
                            new XElement("guid",
                                new XAttribute("isPermaLink", "true"),
                                item.Guid));

                        if (item.PublishedAt is { } publishedAt)
                        {
                            element.Add(new XElement("pubDate", publishedAt.UtcDateTime.ToString("r")));
                        }

                        return element;
                    }))));

        return SerializeXml(document);
    }

    private static string RenderCommentThread(CommentView comment, string slug)
    {
        var repliesHtml = comment.Replies.Count == 0
            ? string.Empty
            : $"""<div class="comment-item-replies">{string.Concat(comment.Replies.Select(reply => RenderCommentThread(reply, slug)))}</div>""";

        return $"""
            <div class="comment-item">
              <div class="comment-item-meta">
                <span class="comment-item-author">{Html(comment.AuthorName)}</span>
                <span class="comment-item-date">{Html(comment.CreatedAt.ToString("dd-MM-yy"))}</span>
              </div>
              <p class="comment-item-body">{Html(comment.Body)}</p>
              <a class="comment-reply-link" href="/blog/{Html(slug)}?replyTo={Html(comment.Id.ToString())}#comment-form">Reply</a>
              {repliesHtml}
            </div>
            """;
    }

    private static int CountComments(IEnumerable<CommentView> comments) =>
        comments.Sum(comment => 1 + CountComments(comment.Replies));

    private static string SerializeXml(XDocument document)
    {
        using var writer = new StringWriter();
        document.Save(writer);
        return writer.ToString();
    }

    private static string Html(string? value) => WebUtility.HtmlEncode(value ?? string.Empty);

    // Converts GitHub-style Markdown alert blockquotes (> [!TIP], > [!NOTE], > [!WARNING], > [!IMPORTANT])
    // into styled editorial callout cards without allowing raw HTML passthrough.
    public static string TransformCalloutBlocks(string html)
    {
        if (string.IsNullOrWhiteSpace(html) || !html.Contains("[!", StringComparison.Ordinal)) return html;
        return System.Text.RegularExpressions.Regex.Replace(
            html,
            @"<blockquote>\s*<p>\s*\[!(NOTE|TIP|IMPORTANT|WARNING|CAUTION)\]\s*(?:<br\s*/?>|\r?\n)?\s*([\s\S]*?)</blockquote>",
            match =>
            {
                var kind = match.Groups[1].Value.ToUpperInvariant();
                var inner = match.Groups[2].Value;
                var label = kind switch
                {
                    "TIP" => "Tip",
                    "IMPORTANT" => "Architecture Note",
                    "WARNING" => "Warning",
                    "CAUTION" => "Caution",
                    _ => "Note"
                };
                return $"<aside class=\"gws-callout gws-callout-{kind.ToLowerInvariant()}\"><div class=\"gws-callout-title\">{label}</div><p>{inner}</aside>";
            },
            System.Text.RegularExpressions.RegexOptions.IgnoreCase);
    }
}
