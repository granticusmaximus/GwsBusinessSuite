using FluentAssertions;
using Microsoft.Playwright;

namespace GwsBusinessSuite.Tests;

// F-012 tabs (03-12-26): many tabs stay on one row and scroll sideways, on a phone and a desktop,
// with real app.css; tabs keep 44px touch targets on a phone.
[Collection("Playwright")]
public sealed class SentinelTabsBrowserTests(PlaywrightBrowserFixture fixture)
{
    private static string AppCss => string.Concat(new[] { "app.css", "css/gws-responsive.css" }.Select(file =>
        File.ReadAllText(Path.GetFullPath(Path.Combine(AppContext.BaseDirectory, "../../../../../src/GwsBusinessSuite.Web/wwwroot", file)))));

    private static string Markup()
    {
        var tabs = string.Concat(Enumerable.Range(0, 10).Select(i => $"""
            <div class="sentinel-tab {(i == 2 ? "is-active" : "")}">
              <button type="button" role="tab" class="sentinel-tab-open" aria-selected="{(i == 2 ? "true" : "false")}"><span>📄</span><span class="text-truncate">A page with a long title number {i}</span></button>
              <button type="button" class="sentinel-tab-close" aria-label="Close tab {i}">×</button>
            </div>
            """));
        return $"""<main class="sentinel-main" style="width:100%"><div class="sentinel-tabs" role="tablist">{tabs}<div class="dropdown sentinel-tab-layouts"><button type="button" class="sentinel-tab-open">▤</button></div></div></main>""";
    }

    [Theory]
    [InlineData(390, 844, true)]
    [InlineData(1440, 900, false)]
    public async Task TabsShouldStayOnOneRow_AndScrollSideways(int width, int height, bool phone)
    {
        await using var context = await fixture.Browser.NewContextAsync(new() { ViewportSize = new() { Width = width, Height = height }, HasTouch = phone, IsMobile = phone });
        var page = await context.NewPageAsync();
        await page.SetContentAsync($"<html><head><meta name='viewport' content='width=device-width, initial-scale=1'></head><body style='margin:0'>{Markup()}</body></html>");
        await page.AddStyleTagAsync(new() { Content = AppCss });

        var tops = await page.EvaluateAsync<double[]>("() => [...document.querySelectorAll('.sentinel-tab')].map(t => Math.round(t.getBoundingClientRect().top))");
        tops.Distinct().Should().ContainSingle("tabs never wrap onto a second row");
        (await page.EvaluateAsync<bool>("() => { const s = document.querySelector('.sentinel-tabs'); return s.scrollWidth > s.clientWidth; }")).Should().BeTrue("ten tabs overflow and scroll");
        (await page.EvaluateAsync<int>("() => document.documentElement.scrollWidth - document.documentElement.clientWidth")).Should().Be(0, "the page itself doesn't scroll sideways");
        var close = (await page.Locator(".sentinel-tab-close").First.BoundingBoxAsync())!;
        close.Height.Should().BeGreaterThanOrEqualTo(phone ? 44 : 28);
    }
}
