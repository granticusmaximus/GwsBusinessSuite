using FluentAssertions;
using GwsBusinessSuite.Application.Wiki;
using Microsoft.Playwright;

namespace GwsBusinessSuite.Tests;

// F-655 template instructions and F-649 blog posts (03-12-26): guidance lines in a starter
// template are marked as instructions; clicking one selects it, so typing replaces it and the
// block becomes ordinary text.
[Collection("Playwright")]
public sealed class SentinelTemplateInstructionTests(PlaywrightBrowserFixture fixture)
{
    [Fact]
    public void TheBlogPostTemplate_ShouldCarryInstructionLines()
    {
        var blog = SentinelStarterTemplates.Find("blog-post")!;
        blog.Name.Should().Be("Blog post");
        blog.Blocks.Should().Contain(block => block.Props.GetValueOrDefault(SentinelStarterTemplates.InstructionProp) == "true");
        blog.Blocks.Should().Contain(block => block.Type == WikiBlockTypes.Heading2 && !block.Props.ContainsKey(SentinelStarterTemplates.InstructionProp),
            "headings are real structure, not guidance");
    }

    [Fact]
    public async Task TypingIntoAnInstruction_ShouldReplaceIt_AndMakeItOrdinaryText()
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
        await page.EvaluateAsync("json => window.editor.initialize(document.querySelector('#editor'), { invokeMethodAsync: () => Promise.resolve([]) }, json)",
            WikiBlockJson.Serialize(SentinelStarterTemplates.Find("blog-post")!.Blocks));

        var first = page.Locator(".wiki-block").First;
        await Assertions.Expect(first).ToHaveAttributeAsync("data-instruction", "true");
        await first.Locator(".wiki-block-content").ClickAsync();
        await page.WaitForFunctionAsync("() => window.getSelection().toString().length > 0");
        await page.Keyboard.TypeAsync("By Grant · 03-12-26");

        var blocks = WikiBlockJson.ParseBlocks(await page.EvaluateAsync<string>("() => window.editor.getBlocksJson(document.querySelector('#editor'))"));
        blocks[0].PlainText.Should().Be("By Grant · 03-12-26", "the guidance was replaced, not appended to");
        blocks[0].Props.Should().NotContainKey(SentinelStarterTemplates.InstructionProp);
        blocks[1].Props.Should().ContainKey(SentinelStarterTemplates.InstructionProp, "untouched guidance stays guidance");
    }
}
