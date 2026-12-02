using FluentAssertions;
using GwsBusinessSuite.Application.CmsBuilder;
using Microsoft.Playwright;

namespace GwsBusinessSuite.Tests;

[Collection("Playwright")]
public sealed class CmsThemePreviewBrowserTests(PlaywrightBrowserFixture fixture)
{
    [Fact]
    public async Task AccentControls_RemainReadableForAmberAndCustomThemes()
    {
        await using var page = await fixture.Browser.NewPageAsync();
        await page.RouteAsync("https://**/*", route => route.AbortAsync());
        var stylesheet = await File.ReadAllTextAsync(Path.GetFullPath(Path.Combine(AppContext.BaseDirectory,
            "../../../../../src/GwsBusinessSuite.Web/wwwroot/public-site.css")));
        const string body = """
            <a class="btn btn-primary">Action</a><a class="keyword-pill active">Keyword</a>
            <a class="pagesize-btn active">10</a><a class="pagination-btn active">1</a>
            <button class="comment-form-submit">Comment</button><span class="gws-process-step-number">1</span>
            <button class="gws-pricing-toggle-btn is-active">Monthly</button>
            <button class="gws-portfolio-filter is-active">All</button>
            """;
        foreach (var width in new[] { 1280, 360 })
        {
            await page.SetViewportSizeAsync(width, 800);
            foreach (var (accent, tokens) in new (string, DesignTokenSet?)[]
            {
                ("#f59e0b", null),
                ("#0c4a6e", null),
                ("#fff", null),
                ("#777777", null),
                ("#0c4a6e", new DesignTokenSet([new DesignToken("Accent", "#f59e0b")], [], []))
            })
            {
                var html = PublicSiteHtmlRenderer.Layout("Preview", "", null, body, accentColorHex: accent, tokens: tokens)
                    .Replace("<link rel=\"stylesheet\" href=\"/public-site.css\" />", $"<style>{stylesheet}</style>");
                await page.SetContentAsync(html);
                var colors = await page.Locator(".btn-primary, .keyword-pill, .pagesize-btn, .pagination-btn, .comment-form-submit, .gws-process-step-number, .gws-pricing-toggle-btn, .gws-portfolio-filter")
                    .EvaluateAllAsync<string[][]>("""
                        elements => elements.map(el => {
                            const style = getComputedStyle(el);
                            const hex = color => '#' + color.match(/\d+/g).slice(0, 3).map(n => (+n).toString(16).padStart(2, '0')).join('');
                            return [hex(style.color), hex(style.backgroundColor)];
                        })
                        """);
                foreach (var pair in colors)
                    AdminThemeCss.Contrast(pair[0], pair[1]).Should().BeGreaterThanOrEqualTo(4.5, $"{accent}: {pair[0]} on {pair[1]}");
            }
        }
    }

    [Fact]
    public async Task ThemeChanges_KeepContent_AndUpdateComputedColorsAtBothWidths()
    {
        await using var page = await fixture.Browser.NewPageAsync();
        await page.RouteAsync("https://**/*", route => route.AbortAsync());
        var stylesheet = await File.ReadAllTextAsync(Path.GetFullPath(Path.Combine(AppContext.BaseDirectory,
            "../../../../../src/GwsBusinessSuite.Web/wwwroot/public-site.css")));
        foreach (var width in new[] { 1280, 390 })
        {
            await page.SetViewportSizeAsync(width, 800);
            var colors = new List<string>();
            foreach (var preset in CmsThemePresets.All)
            {
                await page.SetContentAsync(PublicSiteHtmlRenderer.Layout("Preview", "", null, "<h1>My existing website</h1>", tokens: preset.Tokens).Replace("<link rel=\"stylesheet\" href=\"/public-site.css\" />", $"<style>{stylesheet}</style>"));
                (await page.Locator("h1").InnerTextAsync()).Should().Be("My existing website");
                var actual = await page.Locator("body").EvaluateAsync<string>("el => getComputedStyle(el).backgroundColor");
                var expected = await page.EvaluateAsync<string>("color => { const el = document.createElement('div'); el.style.backgroundColor = color; document.body.append(el); const result = getComputedStyle(el).backgroundColor; el.remove(); return result; }", preset.Tokens.Colors.First(c => c.Name == "Surface").Hex);
                actual.Should().Be(expected);
                colors.Add(actual);
            }
            colors.Distinct().Count().Should().BeGreaterThan(1);
        }
    }

    [Fact]
    public async Task CustomSurface_AlsoThemesRaisedCards()
    {
        await using var page = await fixture.Browser.NewPageAsync();
        await page.RouteAsync("https://**/*", route => route.AbortAsync());
        var stylesheet = await File.ReadAllTextAsync(Path.GetFullPath(Path.Combine(AppContext.BaseDirectory,
            "../../../../../src/GwsBusinessSuite.Web/wwwroot/public-site.css")));
        foreach (var surface in new[] { "#f4eee5", "#203040" })
        {
            var tokens = new DesignTokenSet([new DesignToken("Surface", surface)], [], []);
            var html = PublicSiteHtmlRenderer.Layout("Preview", "", null, "<div class='gws-card'>Content</div>", tokens: tokens)
                .Replace("<link rel=\"stylesheet\" href=\"/public-site.css\" />", $"<style>{stylesheet}</style>");
            await page.SetContentAsync(html);
            var actual = await page.Locator(".gws-card").EvaluateAsync<string>(
                "el => getComputedStyle(el).getPropertyValue('--neu-raised').trim()");
            actual.Should().Be(surface);
        }
    }

    [Fact]
    public async Task Preview_PreventsLinkNavigationAndFormSubmission()
    {
        await using var page = await fixture.Browser.NewPageAsync();
        await page.SetContentAsync("<a href='https://example.com/'>Navigate</a><form action='https://example.com/'><button>Submit</button></form>");
        var scriptPath = Path.GetFullPath(Path.Combine(AppContext.BaseDirectory,
            "../../../../../src/GwsBusinessSuite.Web/wwwroot/js/cms-theme-preview.js"));
        await page.AddScriptTagAsync(new() { Content = await File.ReadAllTextAsync(scriptPath) });
        await page.GetByText("Navigate").ClickAsync();
        await page.GetByText("Submit", new() { Exact = true }).ClickAsync();
        page.Url.Should().Be("about:blank");
        (await page.Locator("form").EvaluateAsync<bool>("el => el.dispatchEvent(new Event('submit', { bubbles: true, cancelable: true }))")).Should().BeFalse();
    }
}
