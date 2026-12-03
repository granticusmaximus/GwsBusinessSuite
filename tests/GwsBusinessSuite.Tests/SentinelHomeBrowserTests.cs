using FluentAssertions;
using Microsoft.Playwright;

namespace GwsBusinessSuite.Tests;

// F-285 / F-625 Sentinel Home (03-12-26): the cards stack on a phone and sit side by side on a
// desktop, with nothing wider than the screen, using the real app.css.
[Collection("Playwright")]
public sealed class SentinelHomeBrowserTests(PlaywrightBrowserFixture fixture)
{
    private static string AppCss => string.Concat(new[] { "app.css", "css/gws-responsive.css" }.Select(file =>
        File.ReadAllText(Path.GetFullPath(Path.Combine(AppContext.BaseDirectory, "../../../../../src/GwsBusinessSuite.Web/wwwroot", file)))));

    private static string Card(string id) => $"""
        <section class="sentinel-home-card" id="{id}"><h2 class="h6">Card</h2><ul class="list-unstyled mb-0">
          <li><button type="button" class="sentinel-home-link"><span>📄</span><span class="text-truncate">A page whose title is long enough to need truncating somewhere</span><small class="text-nowrap">03-12-26 14:05 · grant</small></button></li>
        </ul></section>
        """;

    [Theory]
    [InlineData(390, 844, true)]
    [InlineData(1440, 900, false)]
    public async Task CardsShouldStackOnAPhone_AndShareARowOnADesktop(int width, int height, bool phone)
    {
        await using var context = await fixture.Browser.NewContextAsync(new() { ViewportSize = new() { Width = width, Height = height }, HasTouch = phone, IsMobile = phone });
        var page = await context.NewPageAsync();
        await page.SetContentAsync($"""
            <html><head><meta name="viewport" content="width=device-width, initial-scale=1"></head><body style="margin:0"><main class="sentinel-main"><section class="sentinel-home">
              <header class="sentinel-home-header"><div><h1 class="h4">Good morning, grant</h1></div><div class="d-flex gap-2 flex-wrap"><button class="btn btn-primary">New page</button><button class="btn btn-outline-secondary">Close Home</button></div></header>
              <dl class="sentinel-home-stats"><div><dt>Pages</dt><dd>12</dd></div><div><dt>Databases</dt><dd>3</dd></div><div><dt>Open to-dos</dt><dd>4</dd></div><div><dt>Changed this week</dt><dd>9</dd></div></dl>
              <div class="sentinel-home-grid">{Card("a")}{Card("b")}{Card("c")}</div>
            </section></main></body></html>
            """);
        await page.AddStyleTagAsync(new() { Content = AppCss });

        (await page.EvaluateAsync<int>("() => document.documentElement.scrollWidth - document.documentElement.clientWidth")).Should().Be(0, "nothing is wider than the screen");
        var a = (await page.Locator("#a").BoundingBoxAsync())!;
        var b = (await page.Locator("#b").BoundingBoxAsync())!;
        if (phone) b.Y.Should().BeGreaterThan(a.Y + a.Height - 1, $"cards stack on a phone (a={a.X},{a.Y},{a.Width}x{a.Height} b={b.X},{b.Y},{b.Width})");
        else b.Y.Should().BeApproximately(a.Y, 1, "cards share a row on a desktop");
        (await page.Locator(".sentinel-home-link").First.BoundingBoxAsync())!.Height.Should().BeGreaterThanOrEqualTo(phone ? 44 : 30);
    }
}
