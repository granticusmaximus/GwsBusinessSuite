using System.Text.Json;
using FluentAssertions;
using GwsBusinessSuite.Application.Wiki;
using Microsoft.Playwright;

namespace GwsBusinessSuite.Tests;

// F-198 inline equations (03-12-26): typing $$x^2$$ inside text makes an inline equation, saved as
// one rich-text span marked equation (its text the LaTeX), drawn again after a reload, and
// exported as \( \) in HTML and $ $ in Markdown.
[Collection("Playwright")]
public sealed class WikiInlineEquationTests(PlaywrightBrowserFixture fixture)
{
    [Fact]
    public void Exports_ShouldKeepTheLatex()
    {
        var spans = new List<WikiRichTextSpan> { new("Area is "), new("\\pi r^2", Equation: true) };
        WikiBlockHtmlRenderer.RenderRichText(spans).Should().Contain("<span class=\"wiki-inline-equation\">\\(\\pi r^2\\)</span>");
        var block = new WikiBlock(Guid.NewGuid(), WikiBlockTypes.Paragraph, 0, spans, new Dictionary<string, string>());
        WikiBlockJson.ParseBlocks(WikiBlockJson.Serialize([block]))[0].RichText[1].Equation.Should().BeTrue();
    }

    [Fact]
    public async Task TypingDollarDollar_ShouldMakeAnInlineEquation_ThatSurvivesAReload()
    {
        await using var page = await fixture.Browser.NewPageAsync();
        await page.RouteAsync("http://localhost/**", route => route.FulfillAsync(new()
        {
            Status = 200, ContentType = "text/html",
            Body = "<!doctype html><main class=\"sentinel-workspace\"><div id=\"editor\" class=\"wiki-block-editor\"></div></main>"
        }));
        await page.GotoAsync("http://localhost/editor");
        var root = Path.GetFullPath(Path.Combine(AppContext.BaseDirectory, "../../../../../src/GwsBusinessSuite.Web/wwwroot"));
        await page.AddScriptTagAsync(new() { Content = await File.ReadAllTextAsync(Path.Combine(root, "lib/katex/katex.min.js")) });
        var source = await File.ReadAllTextAsync(Path.Combine(root, "js/wiki-block-editor.js"));
        await page.AddScriptTagAsync(new() { Type = "module", Content = source.Replace("export function ", "function ", StringComparison.Ordinal)
            + "\nwindow.editor = { initialize, getBlocksJson, setBlocks };" });
        await page.WaitForFunctionAsync("() => Boolean(window.editor)");
        await page.EvaluateAsync("() => window.editor.initialize(document.querySelector('#editor'), { invokeMethodAsync: () => Promise.resolve([]) }, '[]')");

        await page.Locator(".wiki-block-content").First.ClickAsync();
        await page.Keyboard.TypeAsync("Area is $$\\pi r^2$$");
        await Expect(page.Locator(".wiki-inline-equation .katex")).ToHaveCountAsync(1);

        var json = await page.EvaluateAsync<string>("() => window.editor.getBlocksJson(document.querySelector('#editor'))");
        var spans = WikiBlockJson.ParseBlocks(json)[0].RichText;
        spans.Should().Contain(span => span.Equation && span.Text == "\\pi r^2");
        spans.Should().NotContain(span => span.Text.Contains("$$"));

        await page.EvaluateAsync("json => window.editor.setBlocks(document.querySelector('#editor'), json)", json);
        await Expect(page.Locator(".wiki-inline-equation .katex")).ToHaveCountAsync(1);
        WikiBlockJson.ParseBlocks(await page.EvaluateAsync<string>("() => window.editor.getBlocksJson(document.querySelector('#editor'))"))[0]
            .RichText.Count(span => span.Equation).Should().Be(1, "a round trip keeps one equation");
    }

    private static ILocatorAssertions Expect(ILocator locator) => Assertions.Expect(locator);
}
