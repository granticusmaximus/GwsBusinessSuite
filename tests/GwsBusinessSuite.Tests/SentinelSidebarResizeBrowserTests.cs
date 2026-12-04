using FluentAssertions;
using Microsoft.Playwright;

namespace GwsBusinessSuite.Tests;

// DS Layout (03-12-26): dragging or arrow-keying the edge of Sentinel's sidebar resizes it within
// 200-480 px, and the width is remembered in the browser.
[Collection("Playwright")]
public sealed class SentinelSidebarResizeBrowserTests(PlaywrightBrowserFixture fixture)
{
    [Fact]
    public async Task TheSidebar_ShouldResizeByDragAndKeys_AndRememberIt()
    {
        await using var context = await fixture.Browser.NewContextAsync(new() { ViewportSize = new() { Width = 1400, Height = 900 } });
        var page = await context.NewPageAsync();
        await page.RouteAsync("http://localhost/**", route => route.FulfillAsync(new()
        {
            Status = 200, ContentType = "text/html",
            Body = """
                <!doctype html><html><head><meta charset="utf-8"></head><body>
                <main class="gws-main" style="container-type:inline-size;container-name:gws-main;width:1300px">
                  <div class="sentinel-layout">
                    <div class="sentinel-sidebar-resizer" role="separator" tabindex="0" data-gws-resize-sidebar></div>
                    <aside class="sentinel-local-sidebar">Pages</aside><section>Page</section>
                  </div>
                </main></body></html>
                """
        }));
        await page.GotoAsync("http://localhost/sentinel");
        var root = Path.GetFullPath(Path.Combine(AppContext.BaseDirectory, "../../../../../src/GwsBusinessSuite.Web/wwwroot"));
        await page.AddStyleTagAsync(new() { Content = await File.ReadAllTextAsync(Path.Combine(root, "app.css")) });
        await page.AddScriptTagAsync(new() { Content = await File.ReadAllTextAsync(Path.Combine(root, "app.js")) });

        var handle = page.Locator("[data-gws-resize-sidebar]");
        var box = (await handle.BoundingBoxAsync())!;
        var layoutLeft = (await page.Locator(".sentinel-layout").BoundingBoxAsync())!.X;
        await page.Mouse.MoveAsync(box.X + 2, box.Y + 20);
        await page.Mouse.DownAsync();
        await page.Mouse.MoveAsync(layoutLeft + 400, box.Y + 20, new() { Steps = 5 });
        await page.Mouse.UpAsync();
        (await page.Locator(".sentinel-local-sidebar").BoundingBoxAsync())!.Width.Should().BeApproximately(400, 3);
        (await page.EvaluateAsync<string>("() => localStorage.getItem('gwsSentinelSidebarWidth')")).Should().Be("400");

        await handle.FocusAsync();
        await page.Keyboard.PressAsync("ArrowLeft");
        (await page.Locator(".sentinel-local-sidebar").BoundingBoxAsync())!.Width.Should().BeApproximately(384, 3);

        await page.Mouse.MoveAsync(layoutLeft + 383, box.Y + 20);
        await page.Mouse.DownAsync();
        await page.Mouse.MoveAsync(layoutLeft + 50, box.Y + 20, new() { Steps = 3 });
        await page.Mouse.UpAsync();
        (await page.Locator(".sentinel-local-sidebar").BoundingBoxAsync())!.Width.Should().BeApproximately(200, 3, "never narrower than 200 px");
    }
}
