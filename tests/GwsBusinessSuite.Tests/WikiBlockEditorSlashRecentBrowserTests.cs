using FluentAssertions;
using Microsoft.Playwright;

namespace GwsBusinessSuite.Tests;

// F-228 (03-12-26): the slash menu lists the blocks this person used last under "Recent", first,
// and drops those copies while a filter is typed.
[Collection("Playwright")]
public sealed class WikiBlockEditorSlashRecentBrowserTests(PlaywrightBrowserFixture fixture)
{
    [Fact]
    public async Task SlashMenu_ShouldOfferRecentlyUsedBlocksFirst()
    {
        await using var page = await fixture.Browser.NewPageAsync();
        await page.RouteAsync("http://localhost/**", route => route.FulfillAsync(new()
        {
            Status = 200, ContentType = "text/html",
            Body = "<main class=\"sentinel-workspace\"><div id=\"editor\" class=\"wiki-block-editor\"></div></main>"
        }));
        await page.GotoAsync("http://localhost/editor");
        var root = Path.GetFullPath(Path.Combine(AppContext.BaseDirectory, "../../../../../src/GwsBusinessSuite.Web/wwwroot"));
        var source = await File.ReadAllTextAsync(Path.Combine(root, "js/wiki-block-editor.js"));
        await page.AddScriptTagAsync(new() { Type = "module", Content = source.Replace("export function ", "function ", StringComparison.Ordinal)
            + "\nwindow.editor = { initialize, getBlocksJson };" });
        await page.WaitForFunctionAsync("() => Boolean(window.editor)");
        await page.EvaluateAsync("() => { localStorage.clear(); window.editor.initialize(document.querySelector('#editor'), { invokeMethodAsync: () => Promise.resolve([]) }, '[]'); }");

        await page.Locator(".wiki-block-content").First.ClickAsync();
        await page.Keyboard.TypeAsync("/quote");
        await page.Locator(".wiki-editor-menu-item:has(.wiki-editor-menu-label:text-is(\"Quote\"))").ClickAsync(new() { Force = true });
        await page.Keyboard.PressAsync("End");
        await page.Keyboard.TypeAsync("Said once");
        await page.Keyboard.PressAsync("Enter");

        await page.Keyboard.TypeAsync("/");
        var labels = await page.Locator(".wiki-editor-menu-item .wiki-editor-menu-label").AllInnerTextsAsync();
        labels[0].Should().Be("Quote", "the last block used comes first");
        (await page.Locator(".wiki-slash-menu .wiki-editor-menu-group").First.InnerTextAsync()).Should().Be("Recent");

        await page.Keyboard.TypeAsync("quo");
        (await page.Locator(".wiki-editor-menu-item .wiki-editor-menu-label:text-is(\"Quote\")").CountAsync()).Should().Be(1, "no Recent copy while filtering");
    }
}
