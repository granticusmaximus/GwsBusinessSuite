using FluentAssertions;
using Microsoft.Playwright;

namespace GwsBusinessSuite.Tests;

// The profile's connection graph (people search unit E): a node drags under the pointer with its
// lines following, the drag isn't also a click, and the next real click still opens the person.
// The real gws-graph-drag.js runs against a two-node graph.
[Collection("Playwright")]
public sealed class ProfileGraphDragBrowserTests(PlaywrightBrowserFixture fixture)
{
    private static readonly string Script = Path.GetFullPath(Path.Combine(AppContext.BaseDirectory,
        "../../../../../src/GwsBusinessSuite.Web/wwwroot/js/gws-graph-drag.js"));

    private const string Shell = """
        <!doctype html><html><body style="margin:0">
        <svg id="graph" viewBox="0 0 800 640" width="800" height="640" style="touch-action:none">
          <line data-from="a" data-to="b" x1="100" y1="100" x2="400" y2="300" stroke="black" />
          <g data-node="a" id="a"><circle cx="100" cy="100" r="30" /></g>
          <g data-node="b" id="b"><rect x="370" y="280" width="60" height="40" /></g>
        </svg>
        <script src="/drag.js"></script>
        <script>
          window.__clicks = [];
          document.querySelectorAll('[data-node]').forEach(n => n.addEventListener('click', () => window.__clicks.push(n.id)));
          gwsGraphDrag.attach(document.getElementById('graph'));
        </script>
        </body></html>
        """;

    [Fact]
    public async Task Node_ShouldDragWithItsLines_AndOnlyAPlainClickOpensIt()
    {
        var page = await fixture.Browser.NewPageAsync(new() { ViewportSize = new() { Width = 900, Height = 700 } });
        await page.RouteAsync("http://localhost/**", async route =>
        {
            var script = route.Request.Url.EndsWith("/drag.js", StringComparison.Ordinal);
            await route.FulfillAsync(new()
            {
                Status = 200, ContentType = script ? "application/javascript" : "text/html",
                Body = script ? await File.ReadAllTextAsync(Script) : Shell
            });
        });
        await page.GotoAsync("http://localhost/graph");

        await page.Mouse.MoveAsync(400, 300);
        await page.Mouse.DownAsync();
        await page.Mouse.MoveAsync(500, 350, new() { Steps = 5 });
        await page.Mouse.UpAsync();

        (await page.Locator("#b").GetAttributeAsync("transform")).Should().Be("translate(100 50)");
        (await page.Locator("line").GetAttributeAsync("x2")).Should().Be("500");
        (await page.Locator("line").GetAttributeAsync("y2")).Should().Be("350");
        (await page.EvaluateAsync<string[]>("() => window.__clicks")).Should().BeEmpty("a drag isn't a click");

        await page.WaitForTimeoutAsync(50);
        await page.Mouse.ClickAsync(500, 350);
        await page.Mouse.ClickAsync(100, 100);
        (await page.EvaluateAsync<string[]>("() => window.__clicks")).Should().Equal("b", "a");
        await page.CloseAsync();
    }
}
