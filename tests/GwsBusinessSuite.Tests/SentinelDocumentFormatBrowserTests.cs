using System.Text.Json;
using FluentAssertions;
using GwsBusinessSuite.Application.Wiki;
using Microsoft.Playwright;

namespace GwsBusinessSuite.Tests;

[Collection("Playwright")]
public sealed class SentinelDocumentFormatBrowserTests(PlaywrightBrowserFixture fixture)
{
    private static string WebRoot => Path.GetFullPath(Path.Combine(AppContext.BaseDirectory, "../../../../../src/GwsBusinessSuite.Web/wwwroot"));

    private async Task<IPage> OpenEditorAsync(params WikiBlock[] blocks)
    {
        var page = await fixture.Browser.NewPageAsync(new() { ViewportSize = new() { Width = 1100, Height = 800 } });
        await page.RouteAsync("http://localhost/**", route => route.FulfillAsync(new()
        {
            Status = 200,
            ContentType = "text/html",
            Body = """<div class="sentinel-workspace"><div id="editor" class="wiki-block-editor" style="margin:80px"></div></div>"""
        }));
        await page.GotoAsync("http://localhost/editor");
        await page.AddStyleTagAsync(new() { Content = await File.ReadAllTextAsync(Path.Combine(WebRoot, "app.css")) });
        var source = (await File.ReadAllTextAsync(Path.Combine(WebRoot, "js", "wiki-block-editor.js")))
            .Replace("export function ", "function ", StringComparison.Ordinal)
            + "\nwindow.sentinelBlockEditor = { initialize, getBlocksJson };";
        await page.AddScriptTagAsync(new PageAddScriptTagOptions { Type = "module", Content = source });
        await page.WaitForFunctionAsync("() => Boolean(window.sentinelBlockEditor)");

        await page.ExposeFunctionAsync<string, string?, string>("__formatText", (rawText, formatKey) =>
        {
            var result = SentinelDocumentFormatter.Format(rawText, formatKey);
            return JsonSerializer.Serialize(new
            {
                formatKey = result.FormatKey,
                formatLabel = result.FormatLabel,
                blocksJson = WikiBlockJson.Serialize(result.Blocks),
                summary = result.Summary
            });
        });

        await page.ExposeFunctionAsync<string>("__getFormats", () =>
            JsonSerializer.Serialize(SentinelDocumentFormats.All.Select(f => new
            {
                key = f.Key,
                label = f.Label,
                description = f.Description
            })));

        await page.EvaluateAsync("""
            json => {
                window.__changes = 0;
                const dotNet = {
                    invokeMethodAsync: async (name, ...args) => {
                        if (name === 'OnBlocksChanged') { window.__changes++; return null; }
                        if (name === 'GetDocumentFormats') return JSON.parse(await window.__getFormats());
                        if (name === 'FormatTextToSentinelBlocks') return JSON.parse(await window.__formatText(args[0], args[1] ?? null));
                        if (name === 'GetWritingActions') return [];
                        return [];
                    }
                };
                window.sentinelBlockEditor.initialize(document.querySelector('#editor'), dotNet, json);
            }
            """, WikiBlockJson.Serialize(blocks));

        return page;
    }

    private static WikiBlock Text(string text) =>
        new(Guid.NewGuid(), WikiBlockTypes.Paragraph, 0, text.Length == 0 ? [] : [new WikiRichTextSpan(text)], new Dictionary<string, string>());

    private static async Task<IReadOnlyList<WikiBlock>> BlocksAsync(IPage page) =>
        WikiBlockJson.ParseBlocks(await page.EvaluateAsync<string>("() => window.sentinelBlockEditor.getBlocksJson(document.querySelector('#editor'))"));

    private static ILocator Content(IPage page, int index) => page.Locator("#editor > .wiki-block").Nth(index).Locator(".wiki-block-content");

    private static ILocatorAssertions Expect(ILocator locator) => Assertions.Expect(locator);

    [Fact]
    public async Task PastePlainText_SelectAll_FormatAndUndo_ShouldUpgradeToNearestSentinelDocumentFormat()
    {
        await using var page = await OpenEditorAsync(Text(string.Empty));
        await Content(page, 0).ClickAsync();

        const string copiedMeetingNotes = """
            Weekly Engineering Sync
            Date: 15-12-26
            Attendees: Grant, Alex

            AGENDA:
            • Review deployment pipeline
            • Check backup logs

            ACTION ITEMS:
            • Finalize release notes
            • Verify health endpoints
            """;

        // Paste plain text into the single paragraph block (does not match strict markdown paste).
        await page.EvaluateAsync("""
            text => {
                const content = document.querySelector('#editor > .wiki-block .wiki-block-content');
                content.focus();
                document.execCommand('insertText', false, text);
            }
            """, copiedMeetingNotes);

        // First Select All selects all text in the block and immediately surfaces the inline toolbar with Format.
        await page.Keyboard.PressAsync("Control+a");
        var formatButton = page.Locator(".wiki-inline-toolbar .wiki-format-btn");
        await Expect(formatButton).ToBeVisibleAsync();

        await formatButton.ClickAsync();

        var formatted = await BlocksAsync(page);
        formatted.Should().Contain(b => b.Type == WikiBlockTypes.Heading1 && b.PlainText == "Weekly Engineering Sync");
        formatted.Should().Contain(b => b.Type == WikiBlockTypes.Callout && b.PlainText.Contains("Date:") && b.PlainText.Contains("Attendees:"));
        formatted.Should().Contain(b => b.Type == WikiBlockTypes.Heading2 && b.PlainText == "Agenda");
        formatted.Should().Contain(b => b.Type == WikiBlockTypes.BulletedListItem && b.PlainText == "Review deployment pipeline");
        formatted.Should().Contain(b => b.Type == WikiBlockTypes.Heading2 && b.PlainText == "Action items");
        formatted.Should().Contain(b => b.Type == WikiBlockTypes.ToDo && b.PlainText == "Finalize release notes");

        var notice = page.Locator(".wiki-format-notice");
        await Expect(notice).ToBeVisibleAsync();
        await Expect(notice).ToContainTextAsync("Meeting notes");

        // Clicking Undo on the format notice restores the pre-format content in one step.
        await notice.GetByRole(AriaRole.Button, new() { Name = "Undo" }).ClickAsync();
        var restored = await BlocksAsync(page);
        restored.Should().HaveCount(1);
        restored[0].Type.Should().Be(WikiBlockTypes.Paragraph);
    }

    [Fact]
    public async Task TwoStageSelectAll_ShouldSelectAllBlocksAndAllowExplicitSentinelFormatChoice()
    {
        await using var page = await OpenEditorAsync(
            Text("Launch Tasks"),
            Text("• Run release gate"),
            Text("• Update docs"),
            Text("• Tag release"));

        await Content(page, 0).ClickAsync();
        // First Ctrl+A selects the first block's text; second Ctrl+A selects all blocks on the page.
        await page.Keyboard.PressAsync("Control+a");
        await page.Keyboard.PressAsync("Control+a");

        await Expect(page.Locator("#editor > .wiki-block.wiki-block-selected")).ToHaveCountAsync(4);
        var blockToolbar = page.Locator(".wiki-block-selection-toolbar");
        await Expect(blockToolbar).ToBeVisibleAsync();
        await Expect(blockToolbar).ToContainTextAsync("All 4 blocks");

        // Open the format menu and explicitly choose To-do list.
        await blockToolbar.Locator(".wiki-format-caret").ClickAsync();
        var menu = blockToolbar.Locator(".wiki-format-menu");
        await Expect(menu).ToBeVisibleAsync();
        await menu.GetByRole(AriaRole.Menuitem, new() { Name = "To-do list" }).ClickAsync();

        var formatted = await BlocksAsync(page);
        formatted.Should().Contain(b => b.Type == WikiBlockTypes.Heading1 && b.PlainText == "Launch Tasks");
        formatted.Count(b => b.Type == WikiBlockTypes.ToDo).Should().Be(3);
        await Expect(page.Locator(".wiki-format-notice")).ToContainTextAsync("To-do list");
    }
}
