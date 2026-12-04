using System.Text.Json;
using FluentAssertions;
using GwsBusinessSuite.Application.Wiki;
using Microsoft.Playwright;

namespace GwsBusinessSuite.Tests;

// F-310 template buttons (03-12-26), and gwsPrompt.confirm replacing window.confirm (which crashes
// the Mac app's web view).
[Collection("Playwright")]
public sealed class WikiTemplateButtonBrowserTests(PlaywrightBrowserFixture fixture)
{
    [Fact]
    public async Task ATemplateButton_ShouldInsertItsTemplate()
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
        var templateId = Guid.NewGuid();
        var button = new WikiBlock(Guid.NewGuid(), WikiBlockTypes.Button, 0, [new WikiRichTextSpan("Add standup notes")],
            new Dictionary<string, string> { ["action"] = "template", ["templateId"] = templateId.ToString(), ["templateName"] = "Standup" });
        await page.EvaluateAsync("""
            json => {
                window.calls = [];
                window.editor.initialize(document.querySelector('#editor'), { invokeMethodAsync: (name, ...args) => {
                    window.calls.push([name, ...args]);
                    return Promise.resolve(name === 'ListButtonTemplates' ? [] : null);
                } }, json);
            }
            """, WikiBlockJson.Serialize([button]));

        await page.Locator(".wiki-button-settings button", new() { HasText = "Insert" }).ClickAsync();
        await page.WaitForFunctionAsync("() => window.calls.some(call => call[0] === 'InsertBlockTemplateById')");
        (await page.EvaluateAsync<JsonElement>("() => window.calls.find(call => call[0] === 'InsertBlockTemplateById')"))[1].GetString().Should().Be(templateId.ToString());
    }

    [Fact]
    public async Task GwsPromptConfirm_ShouldResolveTrueOnOk_AndFalseOnCancel()
    {
        await using var page = await fixture.Browser.NewPageAsync();
        await page.SetContentAsync("<!doctype html><body></body>");
        var root = Path.GetFullPath(Path.Combine(AppContext.BaseDirectory, "../../../../../src/GwsBusinessSuite.Web/wwwroot"));
        await page.AddScriptTagAsync(new() { Content = await File.ReadAllTextAsync(Path.Combine(root, "js/gws-prompt.js")) });
        await page.EvaluateAsync("() => { window.answer = window.gwsPrompt.confirm('Run it?'); }");
        (await page.Locator(".gws-prompt-input").IsVisibleAsync()).Should().BeFalse("a confirm has no text box");
        await page.Locator(".gws-prompt-ok").ClickAsync();
        (await page.EvaluateAsync<bool>("() => window.answer")).Should().BeTrue();
        await page.EvaluateAsync("() => { window.answer = window.gwsPrompt.confirm('Run it?'); }");
        await page.Locator(".gws-prompt-cancel").ClickAsync();
        (await page.EvaluateAsync<bool>("() => window.answer")).Should().BeFalse();
    }
}
