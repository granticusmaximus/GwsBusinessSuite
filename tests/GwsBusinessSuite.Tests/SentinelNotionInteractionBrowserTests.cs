using FluentAssertions;
using GwsBusinessSuite.Application.Wiki;
using Microsoft.Playwright;

namespace GwsBusinessSuite.Tests;

// Sentinel's editor behaves like Notion's (Unit H, 12-12-26): Enter and Backspace at a block's
// edges, Esc to pick out a block, Notion's shortcuts, right-click and "Turn into", and a block
// drag that leaves the page still until the drop. Each test drives the real editor script.
[Collection("Playwright")]
public sealed class SentinelNotionInteractionBrowserTests(PlaywrightBrowserFixture fixture)
{
    private static string WebRoot => Path.GetFullPath(Path.Combine(AppContext.BaseDirectory, "../../../../../src/GwsBusinessSuite.Web/wwwroot"));

    private async Task<IPage> OpenEditorAsync(params WikiBlock[] blocks)
    {
        var page = await fixture.Browser.NewPageAsync(new() { ViewportSize = new() { Width = 1100, Height = 800 } });
        await page.RouteAsync("http://localhost/**", route => route.FulfillAsync(new()
        {
            Status = 200, ContentType = "text/html",
            Body = """<div class="sentinel-workspace"><div id="editor" class="wiki-block-editor" style="margin:40px 80px"></div></div>"""
        }));
        await page.GotoAsync("http://localhost/editor");
        await page.AddStyleTagAsync(new() { Content = await File.ReadAllTextAsync(Path.Combine(WebRoot, "app.css")) });
        var source = (await File.ReadAllTextAsync(Path.Combine(WebRoot, "js", "wiki-block-editor.js")))
            .Replace("export function ", "function ", StringComparison.Ordinal)
            + "\nwindow.sentinelBlockEditor = { initialize, getBlocksJson };";
        await page.AddScriptTagAsync(new PageAddScriptTagOptions { Type = "module", Content = source });
        await page.WaitForFunctionAsync("() => Boolean(window.sentinelBlockEditor)");
        await page.EvaluateAsync("""
            json => {
                window.__changes = 0;
                const dotNet = { invokeMethodAsync: name => { if (name === 'OnBlocksChanged') window.__changes++; return Promise.resolve([]); } };
                window.sentinelBlockEditor.initialize(document.querySelector('#editor'), dotNet, json);
            }
            """, WikiBlockJson.Serialize(blocks));
        return page;
    }

    private static WikiBlock Block(string type, string text, int indent = 0) =>
        new(Guid.NewGuid(), type, indent, text.Length == 0 ? [] : [new WikiRichTextSpan(text)], new Dictionary<string, string>());

    private static WikiBlock Text(string text, int indent = 0) => Block(WikiBlockTypes.Paragraph, text, indent);

    private static async Task<IReadOnlyList<WikiBlock>> BlocksAsync(IPage page) =>
        WikiBlockJson.ParseBlocks(await page.EvaluateAsync<string>("() => window.sentinelBlockEditor.getBlocksJson(document.querySelector('#editor'))"));

    private static ILocator Content(IPage page, int index) => page.Locator("#editor > .wiki-block").Nth(index).Locator(".wiki-block-content");

    private static async Task CaretAtStartAsync(IPage page, int index)
    {
        await Content(page, index).ClickAsync();
        await page.Keyboard.PressAsync("Home");
    }

    private static ILocatorAssertions Expect(ILocator locator) => Assertions.Expect(locator);

    [Fact]
    public async Task EnterAndBackspace_AtABlocksEdge_ShouldEndListsAndTurnBlocksIntoText_AsNotionDoes()
    {
        await using var page = await OpenEditorAsync(
            Block(WikiBlockTypes.BulletedListItem, "Milk"),
            Block(WikiBlockTypes.Heading2, "Plans"),
            Text("Nested", 1));

        // Enter at the end of a list item makes another; Enter on that empty item ends the list.
        await Content(page, 0).ClickAsync();
        await page.Keyboard.PressAsync("End");
        await page.Keyboard.PressAsync("Enter");
        (await BlocksAsync(page)).Select(b => b.Type).Should().StartWith([WikiBlockTypes.BulletedListItem, WikiBlockTypes.BulletedListItem]);
        await page.Keyboard.PressAsync("Enter");
        var ended = await BlocksAsync(page);
        ended.Select(b => (b.Type, b.PlainText)).Should().StartWith([(WikiBlockTypes.BulletedListItem, "Milk"), (WikiBlockTypes.Paragraph, string.Empty)]);
        ended.Should().HaveCount(4);

        // An indented empty item moves out a level first, and stays a list item.
        await page.Keyboard.PressAsync("Backspace");
        await Content(page, 0).ClickAsync();
        await page.Keyboard.PressAsync("End");
        await page.Keyboard.PressAsync("Enter");
        await page.Keyboard.PressAsync("Tab");
        (await BlocksAsync(page))[1].IndentLevel.Should().Be(1);
        await page.Keyboard.PressAsync("Enter");
        var outdented = await BlocksAsync(page);
        (outdented[1].Type, outdented[1].IndentLevel).Should().Be((WikiBlockTypes.BulletedListItem, 0));
        await page.Keyboard.PressAsync("Backspace");
        (await BlocksAsync(page))[1].Type.Should().Be(WikiBlockTypes.Paragraph);
        await page.Keyboard.PressAsync("Backspace");
        (await BlocksAsync(page)).Select(b => b.PlainText).Should().Equal("Milk", "Plans", "Nested");

        // Backspace at the start of a heading keeps its words as plain text.
        await CaretAtStartAsync(page, 1);
        await page.Keyboard.PressAsync("Backspace");
        var heading = (await BlocksAsync(page))[1];
        (heading.Type, heading.PlainText).Should().Be((WikiBlockTypes.Paragraph, "Plans"));
        await page.Keyboard.TypeAsync("My ");
        (await BlocksAsync(page))[1].PlainText.Should().Be("My Plans");

        // At the start of indented text it moves out a level instead of joining the block above.
        await CaretAtStartAsync(page, 2);
        await page.Keyboard.PressAsync("Backspace");
        (await BlocksAsync(page)).Select(b => (b.PlainText, b.IndentLevel)).Should().Equal(("Milk", 0), ("My Plans", 0), ("Nested", 0));

        // Plain text at the left edge still joins the block above.
        await page.Keyboard.PressAsync("Backspace");
        (await BlocksAsync(page)).Select(b => b.PlainText).Should().Equal("Milk", "My PlansNested");
    }

    [Fact]
    public async Task Escape_ShouldPickOutTheBlock_ThenArrowsMoveIt_EnterEdits_AndModDDuplicates()
    {
        await using var page = await OpenEditorAsync(Text("One"), Text("Two"), Text("Three"));
        await Content(page, 0).ClickAsync();
        await page.Keyboard.PressAsync("Escape");
        await Expect(page.Locator("#editor > .wiki-block").Nth(0)).ToHaveClassAsync(new System.Text.RegularExpressions.Regex("wiki-block-selected"));

        await page.Keyboard.PressAsync("ArrowDown");
        await Expect(page.Locator("#editor > .wiki-block.wiki-block-selected")).ToHaveCountAsync(1);
        await Expect(page.Locator("#editor > .wiki-block").Nth(1)).ToHaveClassAsync(new System.Text.RegularExpressions.Regex("wiki-block-selected"));

        await page.Keyboard.PressAsync("Control+d");
        (await BlocksAsync(page)).Select(b => b.PlainText).Should().Equal("One", "Two", "Two", "Three");

        await Content(page, 3).ClickAsync();
        await page.Keyboard.PressAsync("Escape");
        await page.Keyboard.PressAsync("Enter");
        await Expect(page.Locator("#editor > .wiki-block.wiki-block-selected")).ToHaveCountAsync(0);
        await page.Keyboard.TypeAsync("!");
        (await BlocksAsync(page)).Last().PlainText.Should().Be("Three!");
    }

    [Fact]
    public async Task NotionShortcuts_ShouldTurnMoveTickAndFormat()
    {
        await using var page = await OpenEditorAsync(Text("Alpha"), Text("Beta"), Block(WikiBlockTypes.ToDo, "Call"));

        // Cmd/Ctrl+Option/Alt+1 makes a Heading 1, keeping the words and the caret.
        await Content(page, 1).ClickAsync();
        await page.Keyboard.PressAsync("End");
        await page.Keyboard.PressAsync("Control+Alt+1");
        await page.Keyboard.TypeAsync("!");
        var turned = (await BlocksAsync(page))[1];
        (turned.Type, turned.PlainText).Should().Be((WikiBlockTypes.Heading1, "Beta!"));
        await page.Keyboard.PressAsync("Control+Alt+0");
        (await BlocksAsync(page))[1].Type.Should().Be(WikiBlockTypes.Paragraph);

        // Cmd/Ctrl+Shift+Up moves the block up.
        await page.Keyboard.PressAsync("Control+Shift+ArrowUp");
        (await BlocksAsync(page)).Select(b => b.PlainText).Should().Equal("Beta!", "Alpha", "Call");

        // Cmd/Ctrl+Enter ticks a to-do.
        await Content(page, 2).ClickAsync();
        await page.Keyboard.PressAsync("Control+Enter");
        (await BlocksAsync(page))[2].Props["checked"].Should().Be("true");

        // Cmd/Ctrl+E makes selected words inline code; Cmd/Ctrl+Shift+S strikes them through.
        await Content(page, 1).EvaluateAsync("""
            content => {
                content.focus();
                const range = document.createRange();
                range.selectNodeContents(content);
                const selection = window.getSelection();
                selection.removeAllRanges();
                selection.addRange(range);
            }
            """);
        await page.Keyboard.PressAsync("Control+e");
        (await BlocksAsync(page))[1].RichText.Should().ContainSingle(span => span.Code && span.Text == "Alpha");
        await page.Keyboard.PressAsync("Control+Shift+s");
        (await BlocksAsync(page))[1].RichText.Should().Contain(span => span.Strikethrough);
    }

    [Fact]
    public async Task RightClick_ShouldOpenTheBlockMenuAtThePointer_WithSearchAndTurnInto()
    {
        await using var page = await OpenEditorAsync(Text("Agenda"), Text("Notes"));
        var box = (await Content(page, 1).BoundingBoxAsync())!;
        await page.Mouse.ClickAsync(box.X + 20, box.Y + (box.Height / 2), new() { Button = MouseButton.Right });

        var menu = page.GetByRole(AriaRole.Menu, new() { Name = "Block actions" });
        await Expect(menu).ToBeVisibleAsync();
        var menuBox = (await menu.BoundingBoxAsync())!;
        menuBox.X.Should().BeApproximately(box.X + 20, 2);
        await Expect(page.Locator("#editor > .wiki-block").Nth(1)).ToHaveClassAsync(new System.Text.RegularExpressions.Regex("wiki-block-menu-target"));

        // The search is focused: typing finds "Turn into" choices, and Enter applies the first.
        await page.Keyboard.TypeAsync("heading 2");
        await Expect(menu.GetByRole(AriaRole.Menuitem)).ToHaveCountAsync(1);
        await page.Keyboard.PressAsync("Enter");
        await Expect(menu).ToHaveCountAsync(0);
        (await BlocksAsync(page))[1].Type.Should().Be(WikiBlockTypes.Heading2);
        (await BlocksAsync(page))[1].PlainText.Should().Be("Notes");

        // Hovering "Turn into" opens the list of types, ticking the current one.
        await page.Mouse.ClickAsync(box.X + 20, (await Content(page, 0).BoundingBoxAsync())!.Y + 8, new() { Button = MouseButton.Right });
        await menu.GetByRole(AriaRole.Menuitem, new() { Name = "Turn into", Exact = true }).HoverAsync();
        var submenu = page.GetByRole(AriaRole.Menu, new() { Name = "Turn into" });
        await Expect(submenu).ToBeVisibleAsync();
        await Expect(submenu.Locator("[aria-checked='true']")).ToContainTextAsync("Text");
        await submenu.GetByRole(AriaRole.Menuitemradio, new() { Name = "To-do list" }).ClickAsync();
        (await BlocksAsync(page))[0].Type.Should().Be(WikiBlockTypes.ToDo);

        // Esc out of the menu leaves the block picked out.
        await page.Mouse.ClickAsync(box.X + 40, (await Content(page, 0).BoundingBoxAsync())!.Y + 8, new() { Button = MouseButton.Right });
        await page.Keyboard.PressAsync("Escape");
        await Expect(menu).ToHaveCountAsync(0);
        await Expect(page.Locator("#editor > .wiki-block").Nth(0)).ToHaveClassAsync(new System.Text.RegularExpressions.Regex("wiki-block-selected"));

        // Text selected before the right-click keeps the browser's own menu (Copy, Look Up).
        await Content(page, 1).EvaluateAsync("""
            content => {
                content.focus();
                const range = document.createRange();
                range.selectNodeContents(content);
                window.getSelection().removeAllRanges();
                window.getSelection().addRange(range);
            }
            """);
        var notes = (await Content(page, 1).BoundingBoxAsync())!;
        // The listener goes in before the click: started unawaited, a click that won the race left a
        // promise that never settled, and the whole CI run hung on it (12-12-26, twice).
        await page.EvaluateAsync("() => { window.__gwsMenuPrevented = undefined; document.addEventListener('contextmenu', e => setTimeout(() => { window.__gwsMenuPrevented = e.defaultPrevented; }), { once: true }); }");
        await page.Mouse.ClickAsync(notes.X + 10, notes.Y + (notes.Height / 2), new() { Button = MouseButton.Right });
        await page.WaitForFunctionAsync("() => window.__gwsMenuPrevented !== undefined", null, new() { Timeout = 10_000 });
        (await page.EvaluateAsync<bool>("() => window.__gwsMenuPrevented")).Should().BeFalse();
        await Expect(menu).ToHaveCountAsync(0);
    }

    [Fact]
    public async Task DraggingABlock_ShouldLeaveThePageStill_ShowACopyAndALine_AndMoveOnlyOnDrop()
    {
        await using var page = await OpenEditorAsync(Text("A"), Text("B"), Text("C"));
        var blocks = page.Locator("#editor > .wiki-block");
        await blocks.Nth(0).HoverAsync();
        var handle = (await blocks.Nth(0).Locator(".wiki-block-handle").BoundingBoxAsync())!;
        var target = (await blocks.Nth(2).BoundingBoxAsync())!;

        await page.Mouse.MoveAsync(handle.X + (handle.Width / 2), handle.Y + (handle.Height / 2));
        await page.Mouse.DownAsync();
        await page.Mouse.MoveAsync(handle.X + 40, target.Y + target.Height - 2, new() { Steps = 6 });

        // Mid-drag nothing has moved: a faint copy follows the pointer and a line marks the drop.
        (await BlocksAsync(page)).Select(b => b.PlainText).Should().Equal("A", "B", "C");
        await Expect(page.Locator(".wiki-drag-ghost")).ToHaveCountAsync(1);
        var line = page.Locator(".wiki-drop-indicator");
        await Expect(line).ToBeVisibleAsync();
        ((await line.BoundingBoxAsync())!.Y + 2).Should().BeApproximately(target.Y + target.Height, 3);

        // Esc cancels the drag and leaves everything where it was.
        await page.Keyboard.PressAsync("Escape");
        await page.Mouse.UpAsync();
        await Expect(page.Locator(".wiki-drag-ghost, .wiki-drop-indicator")).ToHaveCountAsync(0);
        (await BlocksAsync(page)).Select(b => b.PlainText).Should().Equal("A", "B", "C");

        // A real drop moves the block.
        await blocks.Nth(0).HoverAsync();
        await page.Mouse.MoveAsync(handle.X + (handle.Width / 2), handle.Y + (handle.Height / 2));
        await page.Mouse.DownAsync();
        await page.Mouse.MoveAsync(handle.X + 40, target.Y + target.Height - 2, new() { Steps = 6 });
        await page.Mouse.UpAsync();
        (await BlocksAsync(page)).Select(b => b.PlainText).Should().Equal("B", "C", "A");
        await Expect(page.Locator(".wiki-drag-ghost, .wiki-drop-indicator")).ToHaveCountAsync(0);
    }

    [Fact]
    public async Task ToggleArrow_ShouldTurnIn200Ms_AndMenusFadeIn()
    {
        await using var page = await OpenEditorAsync(Block(WikiBlockTypes.Toggle, "Details"), Text("Inside", 1));
        var arrow = page.Locator(".wiki-toggle-button");
        (await arrow.InnerTextAsync()).Should().Be("▸");
        (await arrow.EvaluateAsync<string>("e => getComputedStyle(e).transitionDuration")).Should().StartWith("0.2s");
        await arrow.ClickAsync();
        await Expect(arrow).ToHaveAttributeAsync("aria-expanded", "true");
        (await arrow.InnerTextAsync()).Should().Be("▸");
        await page.WaitForTimeoutAsync(350);
        (await arrow.EvaluateAsync<string>("e => getComputedStyle(e).transform")).Should().MatchRegex(@"^matrix\([^,]+, 1, -1, ");

        await page.Locator("#editor > .wiki-block").Nth(0).HoverAsync();
        await page.Locator("#editor > .wiki-block").Nth(0).GetByRole(AriaRole.Button, new() { Name = "Block actions" }).ClickAsync();
        var menu = page.GetByRole(AriaRole.Menu, new() { Name = "Block actions" });
        (await menu.EvaluateAsync<string>("e => getComputedStyle(e).animationName")).Should().Be("wiki-menu-in");
    }
}
