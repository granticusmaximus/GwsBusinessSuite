using FluentAssertions;
using Microsoft.Playwright;

namespace GwsBusinessSuite.Tests;

// F-422 Gantt PDF export (03-12-26): "Print / PDF" on a timeline prints only the timeline (save as
// PDF from the print dialog); the rest of the page and the timeline's own controls don't print.
[Collection("Playwright")]
public sealed class SentinelTimelinePrintBrowserTests(PlaywrightBrowserFixture fixture)
{
    [Fact]
    public async Task PrintingTheTimeline_ShouldHideEverythingElse()
    {
        await using var context = await fixture.Browser.NewContextAsync();
        var page = await context.NewPageAsync();
        var css = await File.ReadAllTextAsync(Path.Combine(AppContext.BaseDirectory, "../../../../../src/GwsBusinessSuite.Web/wwwroot/app.css"));
        await page.SetContentAsync("""
            <!doctype html><body data-print-scope="timeline">
              <nav id="chrome">Sidebar and toolbar</nav>
              <div class="sentinel-db-timeline"><header><strong>Timeline</strong>
                <button class="sentinel-db-timeline-print" data-gws-print="timeline">Print / PDF</button></header>
                <div class="sentinel-db-timeline-track"><button class="sentinel-db-timeline-bar" id="bar">Design</button></div></div>
            </body>
            """);
        await page.AddStyleTagAsync(new() { Content = css });
        await page.EmulateMediaAsync(new() { Media = Media.Print });

        (await page.EvaluateAsync<string>("getComputedStyle(document.getElementById('chrome')).visibility")).Should().Be("hidden");
        (await page.EvaluateAsync<string>("getComputedStyle(document.getElementById('bar')).visibility")).Should().Be("visible");
        (await page.EvaluateAsync<string>("getComputedStyle(document.querySelector('.sentinel-db-timeline-print')).display")).Should().Be("none");

        await page.EvaluateAsync("() => { delete document.body.dataset.printScope; }");
        (await page.EvaluateAsync<string>("getComputedStyle(document.getElementById('chrome')).visibility")).Should().Be("visible", "an ordinary print shows the page");
    }
}
