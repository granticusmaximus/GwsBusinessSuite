using System.Text.Json;
using FluentAssertions;
using Microsoft.Playwright;
using static Microsoft.Playwright.Assertions;

namespace GwsBusinessSuite.Tests;

// Drives the real mind map (wwwroot/js/sentinel-mindmap.js over jsMind 0.4.6) in Chromium (28-11-26).
[Collection("Playwright")]
public sealed class SentinelMindMapBrowserTests(PlaywrightBrowserFixture fixture)
{
    private static string WebRoot => Path.GetFullPath(Path.Combine(AppContext.BaseDirectory, "../../../../../src/GwsBusinessSuite.Web/wwwroot"));

    // jsMind comes from the jsMind.Blazor package's static assets (App.razor loads it the same way).
    private static string JsMindFile(string name)
    {
        var packages = Environment.GetEnvironmentVariable("NUGET_PACKAGES")
            ?? Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.UserProfile), ".nuget", "packages");
        return Directory.EnumerateFiles(Path.Combine(packages, "jsmind.blazor"), name, SearchOption.AllDirectories).OrderByDescending(path => path).First();
    }

    private async Task<IPage> OpenAsync(string doc)
    {
        var page = await fixture.Browser.NewPageAsync(new() { ViewportSize = new() { Width = 1200, Height = 800 } });
        await page.RouteAsync("http://localhost/js/sentinel-mindmap.js**", route =>
            route.FulfillAsync(new() { Status = 200, ContentType = "application/javascript", Path = Path.Combine(WebRoot, "js", "sentinel-mindmap.js") }));
        await page.RouteAsync("http://localhost/jsmind.min.js", route =>
            route.FulfillAsync(new() { Status = 200, ContentType = "application/javascript", Path = JsMindFile("jsmind.min.js") }));
        await page.RouteAsync("http://localhost/jsmind.min.css", route =>
            route.FulfillAsync(new() { Status = 200, ContentType = "text/css", Path = JsMindFile("jsmind.min.css") }));
        await page.RouteAsync("http://localhost/app.css", route =>
            route.FulfillAsync(new() { Status = 200, ContentType = "text/css", Path = Path.Combine(WebRoot, "app.css") }));
        await page.RouteAsync("http://localhost/harness", route => route.FulfillAsync(new()
        {
            Status = 200, ContentType = "text/html",
            Body = """<!DOCTYPE html><html><head><link rel="stylesheet" href="/jsmind.min.css"><link rel="stylesheet" href="/app.css"><script src="/jsmind.min.js"></script></head><body><div id="editor"><div id="map" class="wiki-mindmap-host" style="width:1100px;height:600px"></div></div></body></html>"""
        }));
        await page.GotoAsync("http://localhost/harness");
        await page.EvaluateAsync("""
            async (doc) => {
              window.outerKeys = [];
              document.getElementById('editor').addEventListener('keydown', event => window.outerKeys.push(event.key));
              const module = await import('/js/sentinel-mindmap.js');
              window.changes = [];
              window.map = module.mountMindMap(document.getElementById('map'), {
                doc, onChange: (json, text) => window.changes.push({ tree: JSON.parse(json), text: text.map(span => span.text).join('') })
              });
            }
            """, doc);
        return page;
    }

    private static async Task<JsonElement> LastTreeAsync(IPage page) =>
        JsonDocument.Parse(await page.EvaluateAsync<string>("() => JSON.stringify(window.changes.at(-1).tree)")).RootElement;

    [Fact]
    public async Task Map_ShouldAddAndRenameTopics_ReportEachChange_AndKeepItsKeysToItself()
    {
        await using var page = await OpenAsync("""{"id":"root","topic":"Launch","children":[{"id":"a","topic":"Plan","children":[]}]}""");
        var errors = new List<string>();
        page.PageError += (_, error) => errors.Add(error);
        (await page.Locator("jmnode[nodeid]").AllInnerTextsAsync()).Should().Equal("Launch", "Plan");

        // Under Plan: select it, add a topic from the toolbar, name it, Enter to finish.
        await page.Locator("jmnode[nodeid]", new() { HasText = "Plan" }).ClickAsync();
        await page.ClickAsync(".wiki-mindmap-button[title^='Add a topic under']");
        await page.Keyboard.TypeAsync("Budget");
        await page.Keyboard.PressAsync("Enter");
        // jsMind reports its edits a moment later (setTimeout), so wait for this one.
        await page.WaitForFunctionAsync("() => window.changes.some(change => JSON.stringify(change.tree).includes('Budget'))");

        var tree = await LastTreeAsync(page);
        var plan = tree.GetProperty("children")[0];
        plan.GetProperty("topic").GetString().Should().Be("Plan");
        plan.GetProperty("children")[0].GetProperty("topic").GetString().Should().Be("Budget");
        (await page.EvaluateAsync<string>("() => window.changes.at(-1).text")).Should().Be("Launch\nPlan\nBudget");
        (await page.EvaluateAsync<string[]>("() => window.outerKeys")).Should().BeEmpty("keys typed in the map never reach the page editor");

        // Delete from the toolbar removes the selected topic; the central idea can't be deleted.
        await page.Locator("jmnode[nodeid]", new() { HasText = "Budget" }).ClickAsync();
        await page.ClickAsync(".wiki-mindmap-button[title^='Delete']");
        await page.WaitForFunctionAsync("() => !JSON.stringify(window.changes.at(-1).tree).includes('Budget')");
        (await LastTreeAsync(page)).GetProperty("children")[0].GetProperty("children").GetArrayLength().Should().Be(0);
        await page.Locator("jmnode.root").ClickAsync();
        await Expect(page.Locator(".wiki-mindmap-button[title^='Delete']")).ToBeDisabledAsync();
        errors.Should().BeEmpty();
    }

    [Fact]
    public async Task Topics_ShouldShowAsText_NeverAsHtml()
    {
        await using var page = await OpenAsync("""{"id":"root","topic":"<img src=x onerror=\"window.pwned=1\">","children":[]}""");
        await page.WaitForTimeoutAsync(300);
        (await page.Locator("jmnode.root").InnerTextAsync()).Should().Be("<img src=x onerror=\"window.pwned=1\">");
        (await page.Locator("#map img").CountAsync()).Should().Be(0);
        (await page.EvaluateAsync<bool>("() => window.pwned === 1")).Should().BeFalse();
    }
}
