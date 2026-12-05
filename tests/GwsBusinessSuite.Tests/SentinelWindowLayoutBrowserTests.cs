using Microsoft.Playwright;
using static Microsoft.Playwright.Assertions;

namespace GwsBusinessSuite.Tests;

[Collection("Playwright")]
public sealed class SentinelWindowLayoutBrowserTests(PlaywrightBrowserFixture fixture)
{
    private static readonly string WebRoot = Path.GetFullPath(Path.Combine(AppContext.BaseDirectory,
        "../../../../../src/GwsBusinessSuite.Web/wwwroot"));

    [Theory]
    [InlineData(1024, 736)]
    [InlineData(760, 480)]
    [InlineData(1440, 900)]
    [InlineData(1920, 600)]
    public async Task DetachedPanes_FillTheWindowAndScrollWithoutMovingTheWorkspaceHeader(int width, int height)
    {
        await using var page = await OpenAsync(width, height);
        var toolbar = page.Locator(".sentinel-document-toolbar");
        var start = await toolbar.BoundingBoxAsync();
        Assert.NotNull(start);
        Assert.True(start.Y > 0);
        foreach (var selector in new[] { ".sentinel-local-sidebar", ".sentinel-main", ".sentinel-context-sidebar" })
        {
            var box = await page.Locator(selector).BoundingBoxAsync();
            Assert.NotNull(box);
            Assert.InRange(box.Y + box.Height, height - 1, height + 1);
        }

        await page.Locator(".sentinel-main").EvaluateAsync("pane => pane.scrollTop = 700");
        Assert.True(await page.Locator(".sentinel-main").EvaluateAsync<double>("pane => pane.scrollTop") > 0);
        var scrolled = await toolbar.BoundingBoxAsync();
        Assert.NotNull(scrolled);
        Assert.InRange(scrolled.Y, start.Y - 1, start.Y + 1);
        Assert.Equal(0, await page.Locator(".gws-content-sentinel-window").EvaluateAsync<double>("pane => pane.scrollTop"));
    }

    [Theory]
    [InlineData(390, 844)]
    [InlineData(480, 480)]
    public async Task NarrowDetachedWindow_UsesOneColumnAndKeepsTheEndOfTheDocumentReachable(int width, int height)
    {
        await using var page = await OpenAsync(width, height);
        await Expect(page.Locator(".sentinel-mobile-nav-toggle")).ToBeVisibleAsync();
        await Expect(page.Locator(".sentinel-local-sidebar")).ToBeHiddenAsync();
        await page.Locator(".sentinel-mobile-nav-toggle").ClickAsync();
        await Expect(page.Locator(".sentinel-local-sidebar")).ToBeVisibleAsync();
        Assert.True(await page.Locator(".gws-content-sentinel-window").EvaluateAsync<bool>(
            "pane => pane.scrollWidth <= pane.clientWidth + 1"));
        await page.Locator("#document-end").ScrollIntoViewIfNeededAsync();
        await Expect(page.Locator("#document-end")).ToBeInViewportAsync();
    }

    private async Task<IPage> OpenAsync(int width, int height)
    {
        var page = await fixture.Browser.NewPageAsync(new() { ViewportSize = new() { Width = width, Height = height } });
        await page.SetContentAsync("""
            <!doctype html>
            <html data-gws-standalone="sentinel">
            <body>
                <div class="gws-layout gws-builder-mode">
                    <div class="gws-layout-body">
                        <div class="gws-body">
                            <main class="gws-content gws-content-builder gws-content-sentinel-window">
                                <div class="sentinel-workspace">
                                    <div class="sentinel-workspace-header">
                                        <button class="sentinel-mobile-nav-toggle" onclick="document.querySelector('aside').classList.toggle('is-mobile-open')">Pages</button>
                                        <span>Sentinel</span>
                                    </div>
                                    <div class="sentinel-layout has-context-sidebar is-context-collapsed">
                                        <aside class="sentinel-local-sidebar">
                                            <div class="sentinel-nav-panel">
                                                <div class="sentinel-nav-toolbar">Workspace tools</div>
                                                <div class="sentinel-tree-scroll"><div style="height: 1200px">Pages</div></div>
                                            </div>
                                        </aside>
                                        <section class="sentinel-main">
                                            <article class="sentinel-document">
                                                <div class="sentinel-document-toolbar">Document actions</div>
                                                <div class="sentinel-document-canvas">
                                                    <div style="height: 1300px">Document text</div>
                                                    <p id="document-end">End of document</p>
                                                </div>
                                            </article>
                                        </section>
                                        <aside class="sentinel-context-sidebar is-collapsed">Info</aside>
                                    </div>
                                </div>
                            </main>
                        </div>
                    </div>
                </div>
            </body>
            </html>
            """);
        await page.AddStyleTagAsync(new() { Path = Path.Combine(WebRoot, "lib/bootstrap/dist/css/bootstrap.min.css") });
        await page.AddStyleTagAsync(new() { Path = Path.Combine(WebRoot, "app.css") });
        await page.AddStyleTagAsync(new() { Path = Path.Combine(WebRoot, "css/gws-responsive.css") });
        return page;
    }
}
