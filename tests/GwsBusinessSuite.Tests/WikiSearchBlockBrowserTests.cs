using System.Text.Json;
using FluentAssertions;
using GwsBusinessSuite.Application.Wiki;
using Microsoft.Playwright;

namespace GwsBusinessSuite.Tests;

// F-662 search block (03-12-26): the query is saved with the block and its live results open pages.
[Collection("Playwright")]
public sealed class WikiSearchBlockBrowserTests(PlaywrightBrowserFixture fixture)
{
    [Fact]
    public async Task ASearchBlock_ShouldSaveItsQuery_AndListResults()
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
        var pageId = Guid.NewGuid();
        await page.EvaluateAsync("""
            id => {
                window.calls = [];
                window.editor.initialize(document.querySelector('#editor'), { invokeMethodAsync: (name, ...args) => {
                    window.calls.push([name, ...args]);
                    return Promise.resolve(name === 'SearchForBlock' ? [{ id, isDatabase: false, title: 'Launch plan', icon: '🚀' }] : []);
                } }, '[]');
            }
            """, pageId.ToString());

        await page.Locator(".wiki-block-content").First.ClickAsync();
        await page.Keyboard.TypeAsync("/search");
        await page.Locator(".wiki-editor-menu-item:has(.wiki-editor-menu-label:text-is(\"Search results\"))").ClickAsync(new() { Force = true });
        await page.Locator(".wiki-search-block input").FillAsync("launch");
        var result = page.Locator(".wiki-search-block-results button");
        await Assertions.Expect(result).ToHaveTextAsync("🚀 Launch plan");
        await result.ClickAsync();
        (await page.EvaluateAsync<JsonElement>("() => window.calls.find(call => call[0] === 'OpenWikiPageFromSearchBlock')"))[1].GetString().Should().Be(pageId.ToString());

        var blocks = WikiBlockJson.ParseBlocks(await page.EvaluateAsync<string>("() => window.editor.getBlocksJson(document.querySelector('#editor'))"));
        blocks.Should().ContainSingle(block => block.Type == WikiBlockTypes.Search).Which.Props["query"].Should().Be("launch");
        WikiBlockHtmlRenderer.RenderPage(blocks).Should().Contain("Search: launch");
    }
}
