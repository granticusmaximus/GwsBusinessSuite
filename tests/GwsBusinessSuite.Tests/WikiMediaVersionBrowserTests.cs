using FluentAssertions;
using GwsBusinessSuite.Application.Wiki;
using Microsoft.Playwright;

namespace GwsBusinessSuite.Tests;

// F-657 attachment versions (03-12-26): replacing a file block's file keeps the old one to open or restore.
[Collection("Playwright")]
public sealed class WikiMediaVersionBrowserTests(PlaywrightBrowserFixture fixture)
{
    [Fact]
    public async Task ReplacingAFile_ShouldKeepTheEarlierOne_AndRestoreShouldSwapThemBack()
    {
        await using var page = await fixture.Browser.NewPageAsync();
        await page.RouteAsync("http://localhost/**", route => route.FulfillAsync(new()
        {
            Status = 200, ContentType = "text/html", Body = "<!doctype html><main class=\"sentinel-workspace\"><div id=\"editor\" class=\"wiki-block-editor\"></div></main>"
        }));
        await page.GotoAsync("http://localhost/editor");
        var root = Path.GetFullPath(Path.Combine(AppContext.BaseDirectory, "../../../../../src/GwsBusinessSuite.Web/wwwroot"));
        var source = await File.ReadAllTextAsync(Path.Combine(root, "js/wiki-block-editor.js"));
        await page.AddScriptTagAsync(new() { Type = "module", Content = source.Replace("export function ", "function ", StringComparison.Ordinal)
            + "\nwindow.editor = { initialize, getBlocksJson };" });
        await page.WaitForFunctionAsync("() => Boolean(window.editor)");
        var block = new WikiBlock(Guid.NewGuid(), WikiBlockTypes.File, 0, [], new Dictionary<string, string> { ["url"] = "https://example.com/v1.pdf" });
        await page.EvaluateAsync("json => window.editor.initialize(document.querySelector('#editor'), { invokeMethodAsync: () => Promise.resolve([]) }, json)", WikiBlockJson.Serialize([block]));

        var input = page.Locator(".wiki-media-block input");
        await input.FillAsync("https://example.com/v2.pdf");
        await input.PressAsync("Enter");
        await Assertions.Expect(page.Locator(".wiki-media-versions summary")).ToHaveTextAsync("Earlier versions (1)");

        string Saved(string key) => WikiBlockJson.ParseBlocks(page.EvaluateAsync<string>("() => window.editor.getBlocksJson(document.querySelector('#editor'))").GetAwaiter().GetResult())[0].Props[key];
        Saved("url").Should().Be("https://example.com/v2.pdf");
        Saved("versionsJson").Should().Contain("v1.pdf");

        await page.Locator(".wiki-media-versions summary").ClickAsync();
        await page.Locator(".wiki-media-version button", new() { HasText = "Restore" }).ClickAsync();
        Saved("url").Should().Be("https://example.com/v1.pdf");
        Saved("versionsJson").Should().Contain("v2.pdf").And.NotContain("v1.pdf");
    }
}
