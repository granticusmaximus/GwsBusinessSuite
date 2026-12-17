using System.Text.Json;
using System.Text.RegularExpressions;
using FluentAssertions;
using GwsBusinessSuite.Application.Wiki;
using GwsBusinessSuite.Domain.Entities;
using Microsoft.Playwright;

namespace GwsBusinessSuite.Tests;

[Collection("Playwright")]
public sealed class WikiBlockEditorBrowserTests(PlaywrightBrowserFixture fixture)
{
    [Fact]
    public async Task PageWithOnlyChildLinks_ClickingBlankTail_ShouldCreateEditableParagraph()
    {
        await using var page = await fixture.Browser.NewPageAsync();
        await page.SetContentAsync("""<div id="editor" class="wiki-block-editor" style="min-height:300px"></div>""");
        var root = Path.GetFullPath(Path.Combine(AppContext.BaseDirectory,
            "../../../../../src/GwsBusinessSuite.Web/wwwroot"));
        var source = await File.ReadAllTextAsync(Path.Combine(root, "js/wiki-block-editor.js"));
        await page.AddScriptTagAsync(new()
        {
            Type = "module",
            Content = source.Replace("export function ", "function ", StringComparison.Ordinal)
                + "\nwindow.editor = { initialize, getBlocksJson };"
        });
        await page.WaitForFunctionAsync("() => Boolean(window.editor)");
        var linkedId = Guid.NewGuid();
        var json = WikiBlockJson.Serialize([
            WikiBlockJson.CreatePageLink(linkedId, "Child one"),
            WikiBlockJson.CreatePageLink(Guid.NewGuid(), "Child two")
        ]);
        await page.EvaluateAsync("""
            json => window.editor.initialize(document.querySelector('#editor'),
                { invokeMethodAsync: () => Promise.resolve([]) }, json)
            """, json);

        await page.Locator("#editor").ClickAsync(new() { Position = new() { X = 250, Y = 250 } });

        // Child-page cards carry .wiki-block-content too (wiki-page-link-card), so count only paragraphs.
        await Expect(page.Locator(".wiki-block[data-block-type='paragraph'] .wiki-block-content")).ToHaveCountAsync(1);
        (await page.EvaluateAsync<string>("() => document.activeElement?.className || ''"))
            .Should().Contain("wiki-block-content");
        WikiBlockJson.ParseBlocks(await page.EvaluateAsync<string>("() => window.editor.getBlocksJson(document.querySelector('#editor'))"))
            .Should().HaveCount(3);
    }

    [Fact]
    public async Task EmptyParagraphs_Enter_ShouldKeepHintOnlyAtCaretAndPersistNoText()
    {
        await using var page = await fixture.Browser.NewPageAsync();
        await page.RouteAsync("http://localhost/**", route => route.FulfillAsync(new()
        {
            Status = 200,
            ContentType = "text/html",
            Body = "<main class=\"sentinel-workspace\"><div id=\"editor\" class=\"wiki-block-editor\"></div></main>"
        }));
        await page.GotoAsync("http://localhost/editor");
        var root = Path.GetFullPath(Path.Combine(AppContext.BaseDirectory,
            "../../../../../src/GwsBusinessSuite.Web/wwwroot"));
        await page.AddStyleTagAsync(new() { Content = await File.ReadAllTextAsync(Path.Combine(root, "app.css")) });
        var source = await File.ReadAllTextAsync(Path.Combine(root, "js/wiki-block-editor.js"));
        await page.AddScriptTagAsync(new() { Type = "module", Content = source.Replace("export function ", "function ", StringComparison.Ordinal)
            + "\nwindow.editor = { initialize, getBlocksJson };" });
        await page.WaitForFunctionAsync("() => Boolean(window.editor)");
        await page.EvaluateAsync("""
            () => window.editor.initialize(document.querySelector('#editor'),
                { invokeMethodAsync: () => Promise.resolve([]) }, '[]')
            """);
        await page.Locator(".wiki-block-content").First.ClickAsync();
        await page.Keyboard.PressAsync("Enter");
        await page.Keyboard.PressAsync("Enter");
        await Expect(page.Locator(".wiki-block-content")).ToHaveCountAsync(3);
        var hints = await page.EvaluateAsync<string[]>("""
            () => [...document.querySelectorAll('.wiki-block-content')]
                .map(el => getComputedStyle(el, '::before').content)
            """);
        hints[0].Should().Be("none");
        hints[1].Should().Be("none");
        hints[2].Should().Contain("for commands");
        var json = await page.EvaluateAsync<string>("() => window.editor.getBlocksJson(document.querySelector('#editor'))");
        WikiBlockJson.ParseBlocks(json).Should().OnlyContain(block => block.RichText.Count == 0);
    }

    [Fact]
    public async Task ImportedRichText_ShouldRejectExecutableLinkSchemes()
    {
        await using var page = await fixture.Browser.NewPageAsync();
        await page.RouteAsync("http://localhost/**", route => route.FulfillAsync(new()
        {
            Status = 200,
            ContentType = "text/html",
            Body = """<main class="sentinel-workspace"><div id="editor" class="wiki-block-editor"></div></main>"""
        }));
        await page.GotoAsync("http://localhost/editor");

        var scriptPath = Path.GetFullPath(Path.Combine(
            AppContext.BaseDirectory,
            "../../../../../src/GwsBusinessSuite.Web/wwwroot/js/wiki-block-editor.js"));
        var moduleSource = await File.ReadAllTextAsync(scriptPath);
        moduleSource = moduleSource.Replace("export function ", "function ", StringComparison.Ordinal)
            + "\nwindow.sentinelBlockEditor = { initialize, getBlocksJson, dispose };";
        await page.AddScriptTagAsync(new PageAddScriptTagOptions
        {
            Type = "module",
            Content = moduleSource
        });
        await page.WaitForFunctionAsync("() => Boolean(window.sentinelBlockEditor)");
        var wikiLinksPath = Path.GetFullPath(Path.Combine(
            AppContext.BaseDirectory,
            "../../../../../src/GwsBusinessSuite.Web/wwwroot/js/wikiLinks.js"));
        await page.AddScriptTagAsync(new PageAddScriptTagOptions
        {
            Content = await File.ReadAllTextAsync(wikiLinksPath)
        });

        var linkedPageId = Guid.NewGuid();
        var blocksJson = WikiBlockJson.Serialize(
        [
            new WikiBlock(
                Guid.NewGuid(),
                WikiBlockTypes.Paragraph,
                0,
                [
                    new WikiRichTextSpan("Unsafe", Link: "javascript:alert(1)"),
                    new WikiRichTextSpan("Safe", Link: "https://example.com"),
                    new WikiRichTextSpan("Page", Link: $"wikilink:{linkedPageId}")
                ],
                new Dictionary<string, string>())
        ]);
        await page.EvaluateAsync(
            """
            json => window.sentinelBlockEditor.initialize(
                document.querySelector('#editor'),
                window.wikiDotNetRef = {
                    invokeMethodAsync: (...args) => {
                        window.wikiLinkCalls = [...(window.wikiLinkCalls || []), args];
                        return Promise.resolve([]);
                    }
                },
                json)
            """,
            blocksJson);
        await page.EvaluateAsync("() => window.gwsWikiLinks.init(window.wikiDotNetRef)");

        var contentHtml = await page.Locator(".wiki-block-content").InnerHTMLAsync();
        contentHtml.Should().Contain("<a");
        await Expect(page.Locator(".wiki-block-content a")).ToHaveCountAsync(2);
        await Expect(page.Locator(".wiki-block-content a").First).ToHaveAttributeAsync("href", "https://example.com");
        await page.Locator("""a[href^="wikilink:"]""").ClickAsync();
        // initialize() now also fires a GetSuggestedBlockTemplates call for the "+"//" menu's
        // Suggested group (see wiki-block-editor.js), so this mock's call log isn't exclusively
        // the click's own call anymore - wait for the specific navigate call rather than an
        // exact total count.
        await page.WaitForFunctionAsync(
            "() => (window.wikiLinkCalls || []).some(call => call[0] === 'NavigateToWikiPageId')");
        var linkCall = await page.EvaluateAsync<string>(
            "() => JSON.stringify((window.wikiLinkCalls || []).find(call => call[0] === 'NavigateToWikiPageId'))");
        linkCall.Should().Be($"[\"NavigateToWikiPageId\",\"{linkedPageId}\"]");
        await Expect(page.Locator(".wiki-block-content")).ToContainTextAsync("UnsafeSafePage");
    }

    [Fact]
    public async Task PlusButton_ShouldOpenTheFullPickerWithCreateAndSuggestedTemplateItems()
    {
        // Regression guard: the hover "+" button used to just silently insert a blank paragraph
        // with no way to pick a type from the button itself - Notion's "+" opens the same
        // searchable menu as typing "/", now also carrying "Page"/"Database" creation items and
        // a "Suggested" group sourced from the user's saved block templates.
        await using var page = await fixture.Browser.NewPageAsync();
        await page.RouteAsync("http://localhost/**", route => route.FulfillAsync(new()
        {
            Status = 200,
            ContentType = "text/html",
            Body = """<main class="sentinel-workspace"><div id="editor" class="wiki-block-editor"></div></main>"""
        }));
        await page.GotoAsync("http://localhost/editor");

        var scriptPath = Path.GetFullPath(Path.Combine(
            AppContext.BaseDirectory,
            "../../../../../src/GwsBusinessSuite.Web/wwwroot/js/wiki-block-editor.js"));
        var moduleSource = await File.ReadAllTextAsync(scriptPath);
        moduleSource = moduleSource.Replace("export function ", "function ", StringComparison.Ordinal)
            + "\nwindow.sentinelBlockEditor = { initialize, getBlocksJson, dispose };";
        await page.AddScriptTagAsync(new PageAddScriptTagOptions { Type = "module", Content = moduleSource });
        await page.WaitForFunctionAsync("() => Boolean(window.sentinelBlockEditor)");

        var blocksJson = WikiBlockJson.Serialize(
        [
            new WikiBlock(Guid.NewGuid(), WikiBlockTypes.Paragraph, 0, [], new Dictionary<string, string>())
        ]);
        await page.EvaluateAsync(
            """
            json => {
                window.calls = [];
                window.sentinelBlockEditor.initialize(
                    document.querySelector('#editor'),
                    {
                        invokeMethodAsync: (method, ...args) => {
                            window.calls.push([method, ...args]);
                            if (method === 'GetSuggestedBlockTemplates') {
                                return Promise.resolve([
                                    { id: '11111111-1111-1111-1111-111111111111', name: 'Meeting notes', blockCount: 3, preview: 'Agenda, notes, action items' }
                                ]);
                            }
                            if (method === 'CreateSyncedBlockSource') {
                                return Promise.resolve('33333333-3333-3333-3333-333333333333');
                            }
                            if (method === 'ListAllWikiLinkSuggestions') {
                                return Promise.resolve(Array.from({ length: 12 }, (_, index) => ({
                                    id: '22222222-2222-4222-8222-222222222222',
                                    title: `Page ${index + 1}`,
                                    icon: '📘'
                                })));
                            }
                            return Promise.resolve([]);
                        }
                    },
                    json);
            }
            """,
            blocksJson);
        // Suggested templates are fetched once on initialize - wait for that round trip before
        // opening the menu so the "Suggested" group is actually populated.
        await page.WaitForFunctionAsync(
            "() => (window.calls || []).some(call => call[0] === 'GetSuggestedBlockTemplates')");

        await page.Locator(".wiki-block-add").Last.ClickAsync(new LocatorClickOptions { Force = true });

        await Expect(page.Locator(".wiki-editor-menu-group")).ToHaveTextAsync(
            ["Suggested", "Basic blocks", "Media", "Database inline / full page", "Layout sections", "Advanced & inline blocks", "Live business"]);
        await Expect(page.Locator(".wiki-editor-menu-label:text-is(\"Meeting notes\")")).ToBeVisibleAsync();
        await Expect(page.Locator(".wiki-editor-menu-label:text-is(\"Page\")")).ToBeVisibleAsync();
        await Expect(page.Locator(".wiki-editor-menu-label:text-is(\"New database\")")).ToBeVisibleAsync();
        await Expect(page.Locator(".wiki-editor-menu-label:text-is(\"Link to page\")")).ToBeVisibleAsync();
        await Expect(page.Locator(".wiki-editor-menu-label:text-is(\"Mention a person\")")).ToBeVisibleAsync();

        // Picking "Page" must not touch the block's type - it calls the .NET side to create and
        // navigate to a new child page instead of converting the current (empty paragraph) block.
        await page.Locator(".wiki-editor-menu-item:has(.wiki-editor-menu-label:text-is(\"Page\"))")
            .ClickAsync(new LocatorClickOptions { Force = true });
        var lastCallJson = await page.EvaluateAsync<string>("() => JSON.stringify(window.calls[window.calls.length - 1])");
        lastCallJson.Should().Be("[\"CreateChildPageFromEditor\",\"\"]");
        await Expect(page.Locator(".wiki-block[data-block-type]").First).ToHaveAttributeAsync("data-block-type", "paragraph");

        // Re-open via "+" and pick "New database" this time.
        await page.Locator(".wiki-block-add").Last.ClickAsync(new LocatorClickOptions { Force = true });
        await page.Locator(".wiki-editor-menu-item:has(.wiki-editor-menu-label:text-is(\"New database\"))")
            .ClickAsync(new LocatorClickOptions { Force = true });
        var databaseCallJson = await page.EvaluateAsync<string>("() => JSON.stringify(window.calls[window.calls.length - 1])");
        databaseCallJson.Should().Be("[\"CreateChildDatabaseFromEditor\",\"\"]");

        // Re-open and pick the suggested template - it must call InsertBlockTemplateById with
        // the template's id, not touch the current block's type either.
        await page.Locator(".wiki-block-add").Last.ClickAsync(new LocatorClickOptions { Force = true });
        await page.Locator(".wiki-editor-menu-item:has(.wiki-editor-menu-label:text-is(\"Meeting notes\"))")
            .ClickAsync(new LocatorClickOptions { Force = true });
        var templateCallJson = await page.EvaluateAsync<string>("() => JSON.stringify(window.calls[window.calls.length - 1])");
        templateCallJson.Should().Be("[\"InsertBlockTemplateById\",\"11111111-1111-1111-1111-111111111111\"]");

        // "Link to page" asks for the complete page list (not the eight-result typeahead cap)
        // and turns the selected result into a durable visual page-link block.
        await page.Locator(".wiki-block-add").Last.ClickAsync(new LocatorClickOptions { Force = true });
        await page.Locator(".wiki-editor-menu-item:has(.wiki-editor-menu-label:text-is(\"Link to page\"))")
            .ClickAsync(new LocatorClickOptions { Force = true });
        var linkCallJson = await page.EvaluateAsync<string>("() => JSON.stringify(window.calls[window.calls.length - 1])");
        linkCallJson.Should().Be("[\"ListAllWikiLinkSuggestions\"]");
        var pageLinkMenu = page.GetByRole(AriaRole.Listbox, new() { Name = "Link to a Sentinel page" });
        await Expect(pageLinkMenu.GetByRole(AriaRole.Option)).ToHaveCountAsync(12);
        await pageLinkMenu.GetByRole(AriaRole.Option).Last.ClickAsync();
        var pageLinkBlocks = WikiBlockJson.ParseBlocks(await page.EvaluateAsync<string>(
            "() => window.sentinelBlockEditor.getBlocksJson(document.querySelector('#editor'))"));
        pageLinkBlocks.Should().ContainSingle(block => block.Type == WikiBlockTypes.PageLink)
            .Which.Props.Should().Contain(new KeyValuePair<string, string>("pageTitle", "Page 12"));

        // "Mention a person" opens a second search menu the same way, reusing SearchMentionSuggestions.
        await page.Locator(".wiki-block-add").Last.ClickAsync(new LocatorClickOptions { Force = true });
        await page.Locator(".wiki-editor-menu-item:has(.wiki-editor-menu-label:text-is(\"Mention a person\"))")
            .ClickAsync(new LocatorClickOptions { Force = true });
        var mentionCallJson = await page.EvaluateAsync<string>("() => JSON.stringify(window.calls[window.calls.length - 1])");
        mentionCallJson.Should().Be("[\"SearchMentionSuggestions\",\"\"]");

        // "Synced block" needs a real source id from the server before it can convert - unlike
        // every other conversion in BLOCK_TYPES, which is purely local/synchronous, it awaits
        // CreateSyncedBlockSource first and stashes the id it gets back onto the new block. The
        // debounced OnBlocksChanged notification that follows the conversion can land in
        // window.calls after it, so find the specific call rather than assuming it's last.
        await page.Locator(".wiki-block-add").Last.ClickAsync(new LocatorClickOptions { Force = true });
        await page.Locator(".wiki-editor-menu-item:has(.wiki-editor-menu-label:text-is(\"Synced block\"))")
            .ClickAsync(new LocatorClickOptions { Force = true });
        await page.WaitForFunctionAsync(
            "() => (window.calls || []).some(call => call[0] === 'CreateSyncedBlockSource')");
        await Expect(page.Locator(".wiki-block[data-block-type]").Last).ToHaveAttributeAsync("data-block-type", "synced_block");
        var syncedBlocksJson = await page.EvaluateAsync<string>("() => window.sentinelBlockEditor.getBlocksJson(document.querySelector('#editor'))");
        syncedBlocksJson.Should().Contain("\"sourceId\":\"33333333-3333-3333-3333-333333333333\"");

        // Phase 5.4: Video/Audio/File/PDF are now real, distinctly-typed menu entries (no
        // longer folded into the generic "Web bookmark" embed type) - picking one is a plain
        // synchronous conversion like Image/Code, not a server round trip like Synced block
        // above, so this just asserts the resulting block type and its URL-input placeholder.
        foreach (var (label, expectedType, expectedPlaceholder) in new[]
        {
            ("Video", "video", "Paste a video URL and press Enter"),
            ("Audio", "audio", "Paste an audio URL and press Enter"),
            ("PDF", "pdf", "Paste a PDF URL and press Enter"),
            ("File", "file", "Paste a file URL and press Enter")
        })
        {
            await page.Locator(".wiki-block-add").Last.ClickAsync(new LocatorClickOptions { Force = true });
            await page.Locator($".wiki-editor-menu-item:has(.wiki-editor-menu-label:text-is(\"{label}\"))")
                .ClickAsync(new LocatorClickOptions { Force = true });
            await Expect(page.Locator(".wiki-block[data-block-type]").Last).ToHaveAttributeAsync("data-block-type", expectedType);
            await Expect(page.Locator(".wiki-block").Last.Locator("input")).ToHaveAttributeAsync("placeholder", expectedPlaceholder);
        }
    }

    [Fact]
    public async Task WorkspacePageDrag_ShouldInsertAVisibleLinkedPageBlock()
    {
        await using var page = await fixture.Browser.NewPageAsync();
        await page.RouteAsync("http://localhost/**", route => route.FulfillAsync(new()
        {
            Status = 200,
            ContentType = "text/html",
            Body = """
                <div class="wiki-tree-row"
                     draggable="true"
                     data-sentinel-page-id="44444444-4444-4444-8444-444444444444"
                     data-sentinel-page-title="Deployment Tutorial"
                     data-sentinel-page-icon="&#x1F4D8;">Deployment Tutorial</div>
                <main class="sentinel-workspace">
                    <div id="editor" class="wiki-block-editor"></div>
                </main>
                """
        }));
        await page.GotoAsync("http://localhost/editor");

        var scriptPath = Path.GetFullPath(Path.Combine(
            AppContext.BaseDirectory,
            "../../../../../src/GwsBusinessSuite.Web/wwwroot/js/wiki-block-editor.js"));
        var moduleSource = await File.ReadAllTextAsync(scriptPath);
        moduleSource = moduleSource.Replace("export function ", "function ", StringComparison.Ordinal)
            + "\nwindow.sentinelBlockEditor = { initialize, getBlocksJson, dispose };";
        await page.AddScriptTagAsync(new PageAddScriptTagOptions { Type = "module", Content = moduleSource });
        await page.WaitForFunctionAsync("() => Boolean(window.sentinelBlockEditor)");
        await page.EvaluateAsync(
            """
            () => window.sentinelBlockEditor.initialize(
                document.querySelector('#editor'),
                { invokeMethodAsync: () => Promise.resolve([]) },
                '[]')
            """);

        await page.Locator(".wiki-tree-row").DragToAsync(page.Locator(".wiki-block-content"));

        var linkedBlock = page.Locator(".wiki-block[data-block-type='page_link']");
        await Expect(linkedBlock).ToHaveCountAsync(1);
        await Expect(linkedBlock.Locator(".wiki-page-link-title")).ToHaveTextAsync("Deployment Tutorial");
        await Expect(linkedBlock.Locator("a")).ToHaveAttributeAsync(
            "href",
            "wikilink:44444444-4444-4444-8444-444444444444");

        var blocks = WikiBlockJson.ParseBlocks(await page.EvaluateAsync<string>(
            "() => window.sentinelBlockEditor.getBlocksJson(document.querySelector('#editor'))"));
        var pageLink = blocks.Should().ContainSingle().Which;
        pageLink.Type.Should().Be(WikiBlockTypes.PageLink);
        pageLink.Props["pageTitle"].Should().Be("Deployment Tutorial");
        pageLink.Props["pageIcon"].Should().Be("📘");
        pageLink.RichText.Should().ContainSingle(span =>
            span.Link == "wikilink:44444444-4444-4444-8444-444444444444");
    }

    [Fact]
    public async Task EquationBlock_ShouldShowARenderedPreviewWhenBlurredAndTheRawEditableWhenFocused()
    {
        // This harness never loads App.razor, so window.katex/window.hljs are undefined here -
        // that's exactly what exercises attachRichPreview's "library not loaded" fallback (plain
        // text), which is also what real users would see if the CDN script ever failed to load.
        await using var page = await fixture.Browser.NewPageAsync();
        await page.RouteAsync("http://localhost/**", route => route.FulfillAsync(new()
        {
            Status = 200,
            ContentType = "text/html",
            Body = """<main class="sentinel-workspace"><div id="editor" class="wiki-block-editor"></div><button id="elsewhere">Elsewhere</button></main>"""
        }));
        await page.GotoAsync("http://localhost/editor");

        var scriptPath = Path.GetFullPath(Path.Combine(
            AppContext.BaseDirectory,
            "../../../../../src/GwsBusinessSuite.Web/wwwroot/js/wiki-block-editor.js"));
        var moduleSource = await File.ReadAllTextAsync(scriptPath);
        moduleSource = moduleSource.Replace("export function ", "function ", StringComparison.Ordinal)
            + "\nwindow.sentinelBlockEditor = { initialize, getBlocksJson, dispose };";
        await page.AddScriptTagAsync(new PageAddScriptTagOptions { Type = "module", Content = moduleSource });
        await page.WaitForFunctionAsync("() => Boolean(window.sentinelBlockEditor)");

        var blocksJson = WikiBlockJson.Serialize(
        [
            new WikiBlock(Guid.NewGuid(), WikiBlockTypes.Equation, 0, [new WikiRichTextSpan("E=mc^2")], new Dictionary<string, string>())
        ]);
        await page.EvaluateAsync(
            """
            json => window.sentinelBlockEditor.initialize(
                document.querySelector('#editor'), { invokeMethodAsync: () => Promise.resolve([]) }, json)
            """,
            blocksJson);

        var body = page.Locator(".wiki-block-body").First;
        var preview = page.Locator(".wiki-equation-preview").First;
        var content = page.Locator(".wiki-block-content").First;

        // Blurred by default (nothing focused it yet) - the rendered preview (here, the plain-
        // text fallback since KaTeX isn't loaded in this harness) is what's visible.
        await Expect(body).Not.ToHaveClassAsync(new Regex("is-editing-rich"));
        await Expect(preview).ToHaveTextAsync("E=mc^2");

        await content.ClickAsync(new LocatorClickOptions { Force = true });
        await Expect(body).ToHaveClassAsync(new Regex("is-editing-rich"));

        await content.PressSequentiallyAsync(" + 1");
        await Expect(preview).ToHaveTextAsync("E=mc^2 + 1");

        await page.Locator("#elsewhere").ClickAsync();
        await Expect(body).Not.ToHaveClassAsync(new Regex("is-editing-rich"));
        await Expect(preview).ToHaveTextAsync("E=mc^2 + 1");
    }

    [Fact]
    public async Task ImportedNotionBlocks_ShouldRenderAndRoundTripWithoutLosingStructure()
    {
        await using var page = await fixture.Browser.NewPageAsync();
        await page.SetContentAsync("""
            <main class="sentinel-workspace">
                <div id="editor" class="wiki-block-editor"></div>
            </main>
            """);

        var scriptPath = Path.GetFullPath(Path.Combine(
            AppContext.BaseDirectory,
            "../../../../../src/GwsBusinessSuite.Web/wwwroot/js/wiki-block-editor.js"));
        var moduleSource = await File.ReadAllTextAsync(scriptPath);
        moduleSource = moduleSource.Replace("export function ", "function ", StringComparison.Ordinal)
            + "\nwindow.sentinelBlockEditor = { initialize, getBlocksJson, dispose };";
        await page.AddScriptTagAsync(new PageAddScriptTagOptions
        {
            Type = "module",
            Content = moduleSource
        });
        await page.WaitForFunctionAsync("() => Boolean(window.sentinelBlockEditor)");

        var blocks = NotionMarkdownBlockParser.Parse("""
            1. First
            2. Second

            <aside>
            💡 A **formatted** callout
            </aside>

            <details>
            <summary>More details</summary>
            Hidden body
            </details>

            | Name | Status |
            | --- | --- |
            | Sentinel | **Active** |

            ```csharp
            Console.WriteLine("ready");
            ```
            """);
        var blocksJson = WikiBlockJson.Serialize(blocks);
        await page.EvaluateAsync(
            """
            json => window.sentinelBlockEditor.initialize(
                document.querySelector('#editor'),
                { invokeMethodAsync: () => Promise.resolve([]) },
                json)
            """,
            blocksJson);

        (await page.Locator(".wiki-list-marker").AllTextContentsAsync())
            .Should().Equal("1.", "2.");
        await Expect(page.Locator(".wiki-callout-icon")).ToHaveTextAsync("💡");
        await Expect(page.Locator(".wiki-block[data-block-type=callout] b")).ToHaveTextAsync("formatted");
        await Expect(page.Locator(".wiki-native-table")).ToBeVisibleAsync();
        await Expect(page.Locator(".wiki-native-table td b")).ToHaveTextAsync("Active");
        await Expect(page.Locator(".wiki-code-language")).ToHaveTextAsync("csharp");

        var hiddenToggleChild = page.Locator(".wiki-block.is-toggle-hidden");
        await Expect(hiddenToggleChild).ToHaveCountAsync(1);
        await page.Locator(".wiki-toggle-button").ClickAsync();
        await Expect(hiddenToggleChild).ToHaveCountAsync(0);

        var roundTripJson = await page.EvaluateAsync<string>(
            "() => window.sentinelBlockEditor.getBlocksJson(document.querySelector('#editor'))");
        var roundTrip = WikiBlockJson.ParseBlocks(roundTripJson);
        roundTrip.Single(block => block.Type == WikiBlockTypes.Callout).Props["icon"].Should().Be("💡");
        roundTrip.Single(block => block.Type == WikiBlockTypes.Code).Props["language"].Should().Be("csharp");
        var table = roundTrip.Single(block => block.Type == WikiBlockTypes.Table);
        using var tableJson = JsonDocument.Parse(table.Props["tableJson"]);
        tableJson.RootElement[1][1][0].GetProperty("bold").GetBoolean().Should().BeTrue();
    }

    [Fact]
    public async Task InsertingTableViaSlashMenu_ShouldFocusFirstCellAndAllowContinuingAfterIt()
    {
        // Regression guard: a table block has no .wiki-block-content and no <input> (its cells
        // are plain <td>/<th>), so the shared focus helper used after every slash-menu insertion
        // found nothing to focus and silently left focus on <body>. A user's very next "/"
        // keystroke then had no contenteditable to land in and did nothing at all - reported as
        // "chaining another block insert right after a table is unreliable". Fixed by falling
        // back to the first cell. Continuing past the table is still the table block's own
        // hover "+" (matching Notion: you exit a table via its own controls, not by typing "/"
        // inside a cell - cells are plain text, not nested blocks, in both products).
        await using var page = await fixture.Browser.NewPageAsync();
        await page.RouteAsync("http://localhost/**", route => route.FulfillAsync(new()
        {
            Status = 200,
            ContentType = "text/html",
            Body = """<main class="sentinel-workspace"><div id="editor" class="wiki-block-editor"></div></main>"""
        }));
        await page.GotoAsync("http://localhost/editor");

        var scriptPath = Path.GetFullPath(Path.Combine(
            AppContext.BaseDirectory,
            "../../../../../src/GwsBusinessSuite.Web/wwwroot/js/wiki-block-editor.js"));
        var moduleSource = await File.ReadAllTextAsync(scriptPath);
        moduleSource = moduleSource.Replace("export function ", "function ", StringComparison.Ordinal)
            + "\nwindow.sentinelBlockEditor = { initialize, getBlocksJson, dispose };";
        await page.AddScriptTagAsync(new PageAddScriptTagOptions { Type = "module", Content = moduleSource });
        await page.WaitForFunctionAsync("() => Boolean(window.sentinelBlockEditor)");

        var blocksJson = WikiBlockJson.Serialize(
        [
            new WikiBlock(Guid.NewGuid(), WikiBlockTypes.Paragraph, 0, [], new Dictionary<string, string>())
        ]);
        await page.EvaluateAsync(
            """
            json => window.sentinelBlockEditor.initialize(
                document.querySelector('#editor'),
                { invokeMethodAsync: () => Promise.resolve([]) },
                json)
            """,
            blocksJson);

        await page.Locator(".wiki-block-content").First.ClickAsync();
        await page.Keyboard.TypeAsync("/");
        await page.Locator(".wiki-editor-menu-item:has(.wiki-editor-menu-label:text-is(\"Table\"))")
            .ClickAsync(new LocatorClickOptions { Force = true });

        // Focus must land in the table's first cell, not <body> - and typing must go straight
        // into it, matching Notion's own "table insert lands you in the first cell" behavior.
        var activeTag = await page.EvaluateAsync<string>("() => document.activeElement.tagName");
        activeTag.Should().BeOneOf("TD", "TH");
        await page.Keyboard.TypeAsync("Header A");
        await Expect(page.Locator(".wiki-native-table th, .wiki-native-table td").First).ToHaveTextAsync("Header A");

        // Continuing past the table via its own gutter "+" must still work, and must open the
        // same picker menu a fresh "/" would - this is the actual, supported way to chain
        // another block insert right after a table.
        await page.Locator(".wiki-block[data-block-type=table] .wiki-block-add")
            .ClickAsync(new LocatorClickOptions { Force = true });
        await Expect(page.Locator(".wiki-editor-suggestion-menu")).ToBeVisibleAsync();
        await page.Locator(".wiki-editor-menu-item:has(.wiki-editor-menu-label:text-is(\"Heading 1\"))")
            .ClickAsync(new LocatorClickOptions { Force = true });
        await page.Keyboard.TypeAsync("After the table");

        var blocks = await EditorBlocksAsync(page);
        blocks.Select(block => block.Type).Should().Equal(WikiBlockTypes.Table, WikiBlockTypes.Heading1);
        blocks[1].RichText.Single().Text.Should().Be("After the table");
    }

    [Fact]
    public async Task FormattingColorsAndUndo_ShouldRoundTripAndSurviveEditorReinitialization()
    {
        await using var page = await fixture.Browser.NewPageAsync();
        await page.RouteAsync("http://localhost/**", route => route.FulfillAsync(new()
        {
            Status = 200,
            ContentType = "text/html",
            Body = """<div id="editor" class="wiki-block-editor"></div>"""
        }));
        await page.GotoAsync("http://localhost/editor");
        var scriptPath = Path.GetFullPath(Path.Combine(
            AppContext.BaseDirectory,
            "../../../../../src/GwsBusinessSuite.Web/wwwroot/js/wiki-block-editor.js"));
        var moduleSource = await File.ReadAllTextAsync(scriptPath);
        moduleSource = moduleSource.Replace("export function ", "function ", StringComparison.Ordinal)
            + "\nwindow.sentinelBlockEditor = { initialize, getBlocksJson, dispose };";
        await page.AddScriptTagAsync(new PageAddScriptTagOptions { Type = "module", Content = moduleSource });
        await page.WaitForFunctionAsync("() => Boolean(window.sentinelBlockEditor)");

        var initialJson = WikiBlockJson.Serialize(
        [
            new WikiBlock(
                Guid.NewGuid(),
                WikiBlockTypes.Paragraph,
                0,
                [new WikiRichTextSpan("Alpha Beta Gamma")],
                new Dictionary<string, string>())
        ]);
        await page.EvaluateAsync(
            """
            json => window.sentinelBlockEditor.initialize(
                document.querySelector('#editor'),
                { invokeMethodAsync: () => Promise.resolve([]) },
                json,
                'formatting-test')
            """,
            initialJson);

        // Text/background color share one "A" dropdown with two labeled sections (Color/
        // Background) - matching Notion's own single-button color menu - rather than two
        // separate buttons each opening their own menu.
        await SelectWordAsync(page, "Alpha");
        await page.GetByRole(AriaRole.Button, new() { Name = "Color" }).ClickAsync();
        await page.GetByRole(AriaRole.Menuitem, new() { Name = "Color red" }).ClickAsync();
        await page.WaitForTimeoutAsync(350);

        await SelectWordAsync(page, "Beta");
        await page.GetByRole(AriaRole.Button, new() { Name = "Color" }).ClickAsync();
        await page.GetByRole(AriaRole.Menuitem, new() { Name = "Background yellow" }).ClickAsync();
        await page.WaitForTimeoutAsync(350);

        var formattedJson = await page.EvaluateAsync<string>(
            "() => window.sentinelBlockEditor.getBlocksJson(document.querySelector('#editor'))");
        var formatted = WikiBlockJson.ParseBlocks(formattedJson).Single();
        formatted.RichText.Single(span => span.Text == "Alpha").TextColor.Should().Be("red");
        formatted.RichText.Single(span => span.Text == "Beta").BackgroundColor.Should().Be("yellow");

        await page.EvaluateAsync(
            """
            json => {
                const editor = document.querySelector('#editor');
                window.sentinelBlockEditor.dispose(editor);
                window.sentinelBlockEditor.initialize(
                    editor,
                    { invokeMethodAsync: () => Promise.resolve([]) },
                    json,
                    'formatting-test');
            }
            """,
            formattedJson);
        await page.Locator(".wiki-block-content").FocusAsync();
        await page.Keyboard.PressAsync("Control+z");

        var undoneJson = await page.EvaluateAsync<string>(
            "() => window.sentinelBlockEditor.getBlocksJson(document.querySelector('#editor'))");
        var undone = WikiBlockJson.ParseBlocks(undoneJson).Single();
        undone.RichText.Should().Contain(span => span.Text == "Alpha" && span.TextColor == "red");
        undone.RichText.Should().NotContain(span => span.BackgroundColor == "yellow");

        await page.Keyboard.PressAsync("Control+Shift+z");
        var redoneJson = await page.EvaluateAsync<string>(
            "() => window.sentinelBlockEditor.getBlocksJson(document.querySelector('#editor'))");
        WikiBlockJson.ParseBlocks(redoneJson).Single().RichText
            .Should().Contain(span => span.Text == "Beta" && span.BackgroundColor == "yellow");
    }

    [Fact]
    public async Task LocalDraftAndSelectionComment_ShouldSurviveAFullEditorRestart()
    {
        await using var page = await fixture.Browser.NewPageAsync();
        await page.RouteAsync("http://localhost/**", route => route.FulfillAsync(new()
        {
            Status = 200,
            ContentType = "text/html",
            Body = """<div id="editor" class="wiki-block-editor"></div>"""
        }));
        await page.GotoAsync("http://localhost/editor");
        var scriptPath = Path.GetFullPath(Path.Combine(
            AppContext.BaseDirectory,
            "../../../../../src/GwsBusinessSuite.Web/wwwroot/js/wiki-block-editor.js"));
        var moduleSource = await File.ReadAllTextAsync(scriptPath);
        moduleSource = moduleSource.Replace("export function ", "function ", StringComparison.Ordinal)
            + "\nwindow.sentinelBlockEditor = { initialize, getBlocksJson, dispose };";
        await page.AddScriptTagAsync(new PageAddScriptTagOptions { Type = "module", Content = moduleSource });
        await page.WaitForFunctionAsync("() => Boolean(window.sentinelBlockEditor)");

        var blockId = Guid.NewGuid();
        var initialJson = WikiBlockJson.Serialize(
        [
            new WikiBlock(
                blockId,
                WikiBlockTypes.Paragraph,
                0,
                [new WikiRichTextSpan("Original text")],
                new Dictionary<string, string>())
        ]);
        await page.EvaluateAsync(
            """
            json => {
                window.editorInvocations = [];
                window.editorRef = {
                    invokeMethodAsync: (name, ...args) => {
                        window.editorInvocations.push({ name, args });
                        return Promise.resolve([]);
                    }
                };
                window.sentinelBlockEditor.initialize(
                    document.querySelector('#editor'), window.editorRef, json, 'durable-draft-test');
            }
            """,
            initialJson);

        await page.EvaluateAsync("() => window.dispatchEvent(new Event('offline'))");
        await Expect(page.Locator(".wiki-offline-banner")).ToContainTextAsync("edits are saved safely");
        await page.Locator(".wiki-block-content").FillAsync("Unsaved local draft");
        await page.WaitForTimeoutAsync(350);
        await page.EvaluateAsync("() => window.dispatchEvent(new Event('online'))");
        await Expect(page.Locator(".wiki-offline-banner")).ToHaveCountAsync(0);
        var draftJson = await page.EvaluateAsync<string>(
            "() => window.sentinelBlockEditor.getBlocksJson(document.querySelector('#editor'))");

        await page.EvaluateAsync(
            """
            json => {
                const editor = document.querySelector('#editor');
                window.sentinelBlockEditor.dispose(editor);
                sessionStorage.clear();
                window.sentinelBlockEditor.initialize(
                    editor, window.editorRef, json, 'durable-draft-test');
            }
            """,
            initialJson);

        await Expect(page.Locator(".wiki-block-content")).ToHaveTextAsync("Unsaved local draft");
        (await page.EvaluateAsync<int>(
            "() => window.editorInvocations.filter(item => item.name === 'OnDraftRecovered').length"))
            .Should().Be(1);

        await SelectWordAsync(page, "local");
        await page.GetByRole(AriaRole.Button, new() { Name = "Comment on selection" }).ClickAsync();
        var selectionInvocation = await page.EvaluateAsync<JsonElement>(
            "() => window.editorInvocations.find(item => item.name === 'OpenSelectionDiscussion')");
        selectionInvocation.GetProperty("args")[0].GetString().Should().Be(blockId.ToString());
        selectionInvocation.GetProperty("args")[1].GetString().Should().Be("local");
        selectionInvocation.GetProperty("args")[2].GetInt32().Should().Be(8);
        selectionInvocation.GetProperty("args")[3].GetInt32().Should().Be(13);

        await page.EvaluateAsync(
            """
            json => {
                const editor = document.querySelector('#editor');
                window.sentinelBlockEditor.dispose(editor);
                window.sentinelBlockEditor.initialize(
                    editor, window.editorRef, json, 'durable-draft-test');
            }
            """,
            draftJson);
        (await page.EvaluateAsync<string?>(
            "() => localStorage.getItem('sentinel:block-draft:v1:durable-draft-test')"))
            .Should().BeNull();
    }

    [Fact]
    public async Task Columns_ShouldAddRemoveAndMoveWithoutLosingContent()
    {
        await using var page = await fixture.Browser.NewPageAsync();
        await page.SetContentAsync("""<div id="editor" class="wiki-block-editor"></div>""");
        var scriptPath = Path.GetFullPath(Path.Combine(
            AppContext.BaseDirectory,
            "../../../../../src/GwsBusinessSuite.Web/wwwroot/js/wiki-block-editor.js"));
        var moduleSource = await File.ReadAllTextAsync(scriptPath);
        moduleSource = moduleSource.Replace("export function ", "function ", StringComparison.Ordinal)
            + "\nwindow.sentinelBlockEditor = { initialize, getBlocksJson, dispose };";
        await page.AddScriptTagAsync(new PageAddScriptTagOptions { Type = "module", Content = moduleSource });
        await page.WaitForFunctionAsync("() => Boolean(window.sentinelBlockEditor)");
        var initialJson = WikiBlockJson.Serialize(
        [
            new WikiBlock(
                Guid.NewGuid(),
                WikiBlockTypes.Columns,
                0,
                [new WikiRichTextSpan("First ||| Second")],
                new Dictionary<string, string>())
        ]);
        await page.EvaluateAsync(
            """
            json => window.sentinelBlockEditor.initialize(
                document.querySelector('#editor'),
                { invokeMethodAsync: () => Promise.resolve([]) },
                json)
            """,
            initialJson);

        var columns = page.Locator(".wiki-column-editor");
        await Expect(columns).ToHaveCountAsync(2);
        await columns.Nth(0).GetByRole(AriaRole.Button, new() { Name = "Move column right" }).ClickAsync();
        (await columns.Locator(".wiki-column-content").AllTextContentsAsync()).Should().Equal("Second", "First");

        await page.GetByRole(AriaRole.Button, new() { Name = "Add column" }).ClickAsync();
        await Expect(columns).ToHaveCountAsync(3);
        await columns.Nth(2).Locator(".wiki-column-content").FillAsync("Third");
        await columns.Nth(1).GetByRole(AriaRole.Button, new() { Name = "Remove column" }).ClickAsync();
        await Expect(columns).ToHaveCountAsync(2);

        var serialized = (await EditorBlocksAsync(page)).Single();
        serialized.PlainText.Should().Be("Second ||| Third");
    }

    [Fact]
    public async Task ColumnSectionPreset_ShouldCreateColumnsThatAcceptRealWidgets()
    {
        await using var page = await fixture.Browser.NewPageAsync();
        await page.SetContentAsync("""<div id="editor" class="wiki-block-editor"></div>""");
        var scriptPath = Path.GetFullPath(Path.Combine(
            AppContext.BaseDirectory,
            "../../../../../src/GwsBusinessSuite.Web/wwwroot/js/wiki-block-editor.js"));
        var moduleSource = await File.ReadAllTextAsync(scriptPath);
        moduleSource = moduleSource.Replace("export function ", "function ", StringComparison.Ordinal)
            + "\nwindow.sentinelBlockEditor = { initialize, getBlocksJson, dispose };";
        await page.AddScriptTagAsync(new PageAddScriptTagOptions { Type = "module", Content = moduleSource });
        await page.WaitForFunctionAsync("() => Boolean(window.sentinelBlockEditor)");
        await page.EvaluateAsync(
            """
            () => window.sentinelBlockEditor.initialize(
                document.querySelector('#editor'),
                { invokeMethodAsync: () => Promise.resolve([]) },
                '[]')
            """);

        await page.GetByRole(AriaRole.Button, new() { Name = "Add block below" }).ClickAsync();
        var picker = page.GetByRole(AriaRole.Listbox, new() { Name = "Insert a block" });
        await picker.GetByRole(AriaRole.Option, new() { Name = "3-column section" }).ClickAsync();
        await Expect(page.Locator(".wiki-column-editor")).ToHaveCountAsync(3);

        await page.Locator(".wiki-column-editor").Nth(0)
            .GetByRole(AriaRole.Button, new() { Name = "Add text or widget" }).ClickAsync();
        picker = page.GetByRole(AriaRole.Listbox, new() { Name = "Insert a block or widget" });
        await picker.GetByRole(AriaRole.Option, new() { Name = "Callout" }).ClickAsync();
        await page.Locator(".wiki-column-editor").Nth(0)
            .Locator(".wiki-block[data-block-type='callout'] .wiki-block-content").FillAsync("Important");

        var serialized = (await EditorBlocksAsync(page)).Last();
        serialized.Type.Should().Be(WikiBlockTypes.Columns);
        var nested = JsonSerializer.Deserialize<List<List<WikiBlock>>>(
            serialized.Props["columnBlocksJson"], WikiBlockJson.Options);
        nested.Should().HaveCount(3);
        nested![0].Should().Contain(block => block.Type == WikiBlockTypes.Callout && block.PlainText == "Important");

        await page.EvaluateAsync(
            "json => window.sentinelBlockEditor.initialize(document.querySelector('#editor'), { invokeMethodAsync: () => Promise.resolve([]) }, json)",
            WikiBlockJson.Serialize([serialized]));
        await Expect(page.Locator(".wiki-column-editor")).ToHaveCountAsync(3);
        await Expect(page.Locator(".wiki-column-editor").Nth(0)
            .Locator(".wiki-block[data-block-type='callout']")).ToContainTextAsync("Important");
    }

    [Fact]
    public async Task Columns_ShouldAcceptDraggedLinkedPage_MoveBetweenColumns_AndStayThemedInDarkMode()
    {
        await using var page = await fixture.Browser.NewPageAsync();
        await page.SetViewportSizeAsync(1200, 900);
        await page.SetContentAsync("""
            <div class="sentinel-workspace" style="padding: 2rem; width: 900px;">
                <div id="editor" class="wiki-block-editor"></div>
            </div>
            """);
        var cssPath = Path.GetFullPath(Path.Combine(
            AppContext.BaseDirectory,
            "../../../../../src/GwsBusinessSuite.Web/wwwroot/app.css"));
        await page.AddStyleTagAsync(new PageAddStyleTagOptions { Content = await File.ReadAllTextAsync(cssPath) });

        var scriptPath = Path.GetFullPath(Path.Combine(
            AppContext.BaseDirectory,
            "../../../../../src/GwsBusinessSuite.Web/wwwroot/js/wiki-block-editor.js"));
        var moduleSource = await File.ReadAllTextAsync(scriptPath);
        moduleSource = moduleSource.Replace("export function ", "function ", StringComparison.Ordinal)
            + "\nwindow.sentinelBlockEditor = { initialize, getBlocksJson, dispose };";
        await page.AddScriptTagAsync(new PageAddScriptTagOptions { Type = "module", Content = moduleSource });
        await page.WaitForFunctionAsync("() => Boolean(window.sentinelBlockEditor)");

        var linkedPageId = Guid.NewGuid();
        var initialJson = WikiBlockJson.Serialize(
        [
            new WikiBlock(
                Guid.NewGuid(),
                WikiBlockTypes.Columns,
                0,
                [],
                new Dictionary<string, string>
                {
                    ["columnLayout"] = "equal",
                    ["columnBlocksJson"] = JsonSerializer.Serialize(new List<List<WikiBlock>>
                    {
                        new() { new WikiBlock(Guid.NewGuid(), WikiBlockTypes.Paragraph, 0, [], new Dictionary<string, string>()) },
                        new() { new WikiBlock(Guid.NewGuid(), WikiBlockTypes.Paragraph, 0, [], new Dictionary<string, string>()) }
                    }, WikiBlockJson.Options)
                }),
            new WikiBlock(
                Guid.NewGuid(),
                WikiBlockTypes.PageLink,
                0,
                [new WikiRichTextSpan("Science of Karma?", Link: $"wikilink:{linkedPageId:D}")],
                new Dictionary<string, string>
                {
                    ["pageId"] = linkedPageId.ToString("D"),
                    ["pageTitle"] = "Science of Karma?",
                    ["pageIcon"] = "📄"
                })
        ]);

        await page.EvaluateAsync(
            """
            json => {
                window.__navigatedPageIds = [];
                window.sentinelBlockEditor.initialize(
                    document.querySelector('#editor'),
                    {
                        invokeMethodAsync: (method, arg) => {
                            if (method === 'NavigateToWikiPageId') window.__navigatedPageIds.push(arg);
                            return Promise.resolve([]);
                        }
                    },
                    json);
            }
            """,
            initialJson);

        var columns = page.Locator(".wiki-column-editor");
        await Expect(columns).ToHaveCountAsync(2);

        // Dark-mode CSS: columns must not render with the legacy light-mode rgba(255,255,255,.55) slab,
        // and the two columns must share the full row width with "+ Add column" below them.
        var colBg = await columns.Nth(0).EvaluateAsync<string>("el => getComputedStyle(el).backgroundColor");
        colBg.Should().NotBe("rgba(255, 255, 255, 0.55)");

        var col0Box = (await columns.Nth(0).BoundingBoxAsync())!;
        var col1Box = (await columns.Nth(1).BoundingBoxAsync())!;
        var addColBox = (await page.Locator(".wiki-column-add").BoundingBoxAsync())!;
        var editorBox = (await page.Locator("#editor").BoundingBoxAsync())!;
        Math.Abs(col0Box.Width - col1Box.Width).Should().BeLessThan(2);
        (col0Box.Width + col1Box.Width).Should().BeGreaterThan(editorBox.Width * 0.85f);
        addColBox.Y.Should().BeGreaterThanOrEqualTo(col0Box.Y + col0Box.Height - 1);

        // 1) Drag the linked page card directly into Column 1.
        var cardBox = (await page.Locator(".wiki-page-link-card").BoundingBoxAsync())!;
        await page.Mouse.MoveAsync(cardBox.X + cardBox.Width / 2, cardBox.Y + cardBox.Height / 2);
        await page.Mouse.DownAsync();
        await page.Mouse.MoveAsync(col0Box.X + col0Box.Width / 2, col0Box.Y + col0Box.Height / 2, new() { Steps = 12 });
        await page.Mouse.UpAsync();

        await Expect(columns.Nth(0).Locator(".wiki-block[data-block-type='page_link']")).ToContainTextAsync("Science of Karma?");
        (await page.EvaluateAsync<string[]>("() => window.__navigatedPageIds")).Should().BeEmpty();

        var afterDropIntoCol1 = await EditorBlocksAsync(page);
        afterDropIntoCol1.Should().ContainSingle(b => b.Type == WikiBlockTypes.Columns);
        var col1Nested = JsonSerializer.Deserialize<List<List<WikiBlock>>>(
            afterDropIntoCol1[0].Props["columnBlocksJson"], WikiBlockJson.Options)!;
        col1Nested[0].Should().ContainSingle(b => b.Type == WikiBlockTypes.PageLink && b.Props["pageTitle"] == "Science of Karma?");

        // 2) Drag from Column 1 into Column 2; Column 1 must keep an editable paragraph.
        var inCol1Box = (await columns.Nth(0).Locator(".wiki-page-link-card").BoundingBoxAsync())!;
        col1Box = (await columns.Nth(1).BoundingBoxAsync())!;
        await page.Mouse.MoveAsync(inCol1Box.X + inCol1Box.Width / 2, inCol1Box.Y + inCol1Box.Height / 2);
        await page.Mouse.DownAsync();
        await page.Mouse.MoveAsync(col1Box.X + col1Box.Width / 2, col1Box.Y + col1Box.Height / 2, new() { Steps = 12 });
        await page.Mouse.UpAsync();

        await Expect(columns.Nth(0).Locator(".wiki-block[data-block-type='paragraph']")).ToHaveCountAsync(1);
        await Expect(columns.Nth(1).Locator(".wiki-block[data-block-type='page_link']")).ToContainTextAsync("Science of Karma?");

        // 3) Plain click inside Column 2 still navigates to the linked page.
        await columns.Nth(1).Locator(".wiki-page-link-card a").ClickAsync();
        (await page.EvaluateAsync<string[]>("() => window.__navigatedPageIds"))
            .Should().ContainSingle().Which.Should().Be(linkedPageId.ToString("D"));

        // 4) Drag from Column 2 back out below the columns block.
        var inCol2Box = (await columns.Nth(1).Locator(".wiki-page-link-card").BoundingBoxAsync())!;
        var columnsBlockBox = (await page.Locator(".wiki-block[data-block-type='columns']").BoundingBoxAsync())!;
        await page.Mouse.MoveAsync(inCol2Box.X + inCol2Box.Width / 2, inCol2Box.Y + inCol2Box.Height / 2);
        await page.Mouse.DownAsync();
        await page.Mouse.MoveAsync(columnsBlockBox.X + columnsBlockBox.Width / 2, columnsBlockBox.Y + columnsBlockBox.Height + 24, new() { Steps = 12 });
        await page.Mouse.UpAsync();

        await Expect(columns.Nth(1).Locator(".wiki-block[data-block-type='paragraph']")).ToHaveCountAsync(1);
        var afterDragOut = await EditorBlocksAsync(page);
        afterDragOut.Select(b => b.Type).Should().Equal(WikiBlockTypes.Columns, WikiBlockTypes.PageLink);
    }

    [Fact]
    public async Task Columns_ShouldAcceptSidebarPageDropDirectlyIntoHoveredColumn()
    {
        await using var page = await fixture.Browser.NewPageAsync();
        await page.SetViewportSizeAsync(1200, 900);
        var droppedId = Guid.NewGuid();
        var html = $$"""
            <div class="sentinel-workspace" style="display: flex; gap: 1rem; padding: 2rem; width: 1100px;">
                <aside style="width: 180px;">
                    <div class="wiki-tree-row" draggable="true"
                         data-sentinel-page-id="{{droppedId:D}}"
                         data-sentinel-page-title="Religious Karma"
                         data-sentinel-page-icon="📄"
                         style="padding: 8px; border: 1px solid #444;">Religious Karma</div>
                </aside>
                <div id="editor" class="wiki-block-editor" style="flex: 1;"></div>
            </div>
            """;
        await page.RouteAsync("http://localhost/**", route => route.FulfillAsync(new()
        {
            Status = 200,
            ContentType = "text/html",
            Body = html
        }));
        await page.GotoAsync("http://localhost/editor");
        var cssPath = Path.GetFullPath(Path.Combine(
            AppContext.BaseDirectory,
            "../../../../../src/GwsBusinessSuite.Web/wwwroot/app.css"));
        await page.AddStyleTagAsync(new PageAddStyleTagOptions { Content = await File.ReadAllTextAsync(cssPath) });

        var scriptPath = Path.GetFullPath(Path.Combine(
            AppContext.BaseDirectory,
            "../../../../../src/GwsBusinessSuite.Web/wwwroot/js/wiki-block-editor.js"));
        var moduleSource = await File.ReadAllTextAsync(scriptPath);
        moduleSource = moduleSource.Replace("export function ", "function ", StringComparison.Ordinal)
            + "\nwindow.sentinelBlockEditor = { initialize, getBlocksJson, dispose };";
        await page.AddScriptTagAsync(new PageAddScriptTagOptions { Type = "module", Content = moduleSource });
        await page.WaitForFunctionAsync("() => Boolean(window.sentinelBlockEditor)");

        var initialJson = WikiBlockJson.Serialize(
        [
            new WikiBlock(
                Guid.NewGuid(),
                WikiBlockTypes.Columns,
                0,
                [],
                new Dictionary<string, string>
                {
                    ["columnLayout"] = "equal",
                    ["columnBlocksJson"] = JsonSerializer.Serialize(new List<List<WikiBlock>>
                    {
                        new() { new WikiBlock(Guid.NewGuid(), WikiBlockTypes.Paragraph, 0, [], new Dictionary<string, string>()) },
                        new() { new WikiBlock(Guid.NewGuid(), WikiBlockTypes.Paragraph, 0, [], new Dictionary<string, string>()) }
                    }, WikiBlockJson.Options)
                })
        ]);

        await page.EvaluateAsync(
            """
            json => window.sentinelBlockEditor.initialize(
                document.querySelector('#editor'),
                { invokeMethodAsync: () => Promise.resolve([]) },
                json)
            """,
            initialJson);

        await page.Locator(".wiki-tree-row").DragToAsync(page.Locator(".wiki-column-editor").Nth(1));

        await Expect(page.Locator(".wiki-column-editor").Nth(1)
            .Locator(".wiki-block[data-block-type='page_link']")).ToContainTextAsync("Religious Karma");

        var blocks = await EditorBlocksAsync(page);
        blocks.Should().ContainSingle(b => b.Type == WikiBlockTypes.Columns);
        var nested = JsonSerializer.Deserialize<List<List<WikiBlock>>>(
            blocks[0].Props["columnBlocksJson"], WikiBlockJson.Options)!;
        nested[1].Should().ContainSingle(b => b.Type == WikiBlockTypes.PageLink && b.Props["pageTitle"] == "Religious Karma");
    }

    [Fact]
    public async Task Tabs_ShouldSwitchRenameAddRemoveAndMoveWithoutLosingContent()
    {
        await using var page = await fixture.Browser.NewPageAsync();
        await page.SetContentAsync("""<div id="editor" class="wiki-block-editor"></div>""");
        var scriptPath = Path.GetFullPath(Path.Combine(
            AppContext.BaseDirectory,
            "../../../../../src/GwsBusinessSuite.Web/wwwroot/js/wiki-block-editor.js"));
        var moduleSource = await File.ReadAllTextAsync(scriptPath);
        moduleSource = moduleSource.Replace("export function ", "function ", StringComparison.Ordinal)
            + "\nwindow.sentinelBlockEditor = { initialize, getBlocksJson, dispose };";
        await page.AddScriptTagAsync(new PageAddScriptTagOptions { Type = "module", Content = moduleSource });
        await page.WaitForFunctionAsync("() => Boolean(window.sentinelBlockEditor)");

        var initialTabs = new[]
        {
            new WikiTab("Overview", [new WikiRichTextSpan("Summary")]),
            new WikiTab("Details", [new WikiRichTextSpan("Evidence")])
        };
        var initialJson = WikiBlockJson.Serialize(
        [
            new WikiBlock(
                Guid.NewGuid(),
                WikiBlockTypes.Tab,
                0,
                [],
                new Dictionary<string, string>
                {
                    ["tabsJson"] = JsonSerializer.Serialize(initialTabs, WikiBlockJson.Options)
                })
        ]);
        await page.EvaluateAsync(
            """
            json => window.sentinelBlockEditor.initialize(
                document.querySelector('#editor'),
                { invokeMethodAsync: () => Promise.resolve([]) },
                json)
            """,
            initialJson);

        await Expect(page.GetByRole(AriaRole.Tab)).ToHaveCountAsync(2);
        await Expect(page.GetByRole(AriaRole.Tab, new() { Name = "Overview" }))
            .ToHaveAttributeAsync("aria-selected", "true");
        await Expect(page.Locator(".wiki-tab-editor-panel:not([hidden]) .wiki-tab-content"))
            .ToHaveTextAsync("Summary");

        await page.GetByRole(AriaRole.Tab, new() { Name = "Details" }).ClickAsync();
        var activePanel = page.Locator(".wiki-tab-editor-panel:not([hidden])");
        await Expect(activePanel.Locator(".wiki-tab-content")).ToHaveTextAsync("Evidence");
        await activePanel.GetByRole(AriaRole.Textbox, new() { Name = "Tab name" }).FillAsync("Evidence");
        await activePanel.Locator(".wiki-tab-content").FillAsync("Updated evidence");
        await activePanel.GetByRole(AriaRole.Button, new() { Name = "Move tab left" }).ClickAsync();
        (await page.GetByRole(AriaRole.Tab).AllTextContentsAsync()).Should().Equal("Evidence", "Overview");

        await page.GetByRole(AriaRole.Button, new() { Name = "Add tab" }).ClickAsync();
        activePanel = page.Locator(".wiki-tab-editor-panel:not([hidden])");
        await activePanel.GetByRole(AriaRole.Textbox, new() { Name = "Tab name" }).FillAsync("Timeline");
        await activePanel.Locator(".wiki-tab-content").FillAsync("Third pane");
        await page.GetByRole(AriaRole.Tab, new() { Name = "Overview" }).ClickAsync();
        await page.Locator(".wiki-tab-editor-panel:not([hidden])")
            .GetByRole(AriaRole.Button, new() { Name = "Remove tab" })
            .ClickAsync();

        await Expect(page.GetByRole(AriaRole.Tab)).ToHaveCountAsync(2);
        var serialized = (await EditorBlocksAsync(page)).Single();
        serialized.Type.Should().Be(WikiBlockTypes.Tab);
        var tabs = JsonSerializer.Deserialize<List<WikiTab>>(
            serialized.Props["tabsJson"],
            WikiBlockJson.Options);
        tabs.Should().NotBeNull();
        tabs!.Select(tab => tab.Title).Should().Equal("Evidence", "Timeline");
        tabs[0].RichText.Should().ContainSingle(span => span.Text == "Updated evidence");
        tabs[1].RichText.Should().ContainSingle(span => span.Text == "Third pane");
    }

    [Fact]
    public async Task ImportedInlineBoard_ShouldRenderGroupedCardsAndRemainNavigable()
    {
        await using var page = await fixture.Browser.NewPageAsync();
        await page.SetContentAsync(
            """<main class="sentinel-workspace"><div id="editor" class="wiki-block-editor"></div></main>""");
        var stylesPath = Path.GetFullPath(Path.Combine(
            AppContext.BaseDirectory,
            "../../../../../src/GwsBusinessSuite.Web/wwwroot/app.css"));
        await page.AddStyleTagAsync(new PageAddStyleTagOptions { Content = await File.ReadAllTextAsync(stylesPath) });
        var scriptPath = Path.GetFullPath(Path.Combine(
            AppContext.BaseDirectory,
            "../../../../../src/GwsBusinessSuite.Web/wwwroot/js/wiki-block-editor.js"));
        var moduleSource = await File.ReadAllTextAsync(scriptPath);
        moduleSource = moduleSource.Replace("export function ", "function ", StringComparison.Ordinal)
            + "\nwindow.sentinelBlockEditor = { initialize, getBlocksJson, dispose };";
        await page.AddScriptTagAsync(new PageAddScriptTagOptions { Type = "module", Content = moduleSource });
        await page.WaitForFunctionAsync("() => Boolean(window.sentinelBlockEditor)");

        var databaseId = Guid.NewGuid();
        var titlePropertyId = Guid.NewGuid();
        var statusPropertyId = Guid.NewGuid();
        var rowId = Guid.NewGuid();
        var blockJson = WikiBlockJson.Serialize(
        [
            new WikiBlock(
                Guid.NewGuid(),
                WikiBlockTypes.InlineDatabase,
                0,
                [],
                new Dictionary<string, string>
                {
                    ["databaseId"] = databaseId.ToString(),
                    ["databaseTitle"] = "Work Items"
                })
        ]);
        var snapshot = new WikiInlineDatabaseSnapshot(
            databaseId,
            "Work Items",
            "▦",
            [
                new WikiInlineDatabaseProperty(titlePropertyId, "Name", WikiDatabasePropertyTypes.Title, false, []),
                new WikiInlineDatabaseProperty(
                    statusPropertyId,
                    "Status",
                    WikiDatabasePropertyTypes.Select,
                    false,
                    [
                        new WikiDatabasePropertyOption("todo", "Not started", "gray"),
                        new WikiDatabasePropertyOption("doing", "In progress", "blue"),
                        new WikiDatabasePropertyOption("done", "Done", "green")
                    ])
            ],
            [
                new WikiInlineDatabaseRow(
                    rowId,
                    [
                        new WikiInlineDatabaseCell(titlePropertyId, "Review workflow"),
                        new WikiInlineDatabaseCell(statusPropertyId, "doing")
                    ])
            ])
        {
            Views =
            [
                new WikiInlineDatabaseView(Guid.NewGuid(), "Work Items", WikiDatabaseViewTypes.Board, null)
            ]
        };
        var payload = JsonSerializer.Serialize(
            new { blockJson, snapshot },
            new JsonSerializerOptions { PropertyNamingPolicy = JsonNamingPolicy.CamelCase });

        await page.EvaluateAsync(
            """
            payloadJson => {
                const payload = JSON.parse(payloadJson);
                window.editorCalls = [];
                window.sentinelBlockEditor.initialize(
                    document.querySelector('#editor'),
                    {
                        invokeMethodAsync: (method, ...args) => {
                            window.editorCalls.push({ method, args });
                            return Promise.resolve(
                                ['GetInlineDatabase', 'MoveInlineDatabaseRow', 'AddInlineBoardTask'].includes(method)
                                    ? payload.snapshot
                                    : null);
                        }
                    },
                    payload.blockJson);
            }
            """,
            payload);

        await Expect(page.Locator(".wiki-inline-database-board")).ToBeVisibleAsync();
        await Expect(page.Locator(".wiki-inline-board-column")).ToHaveCountAsync(3);
        await Expect(page.Locator(".wiki-inline-board-status").Nth(1)).ToHaveAttributeAsync("data-color", "blue");
        await Expect(page.Locator(".wiki-inline-board-card")).ToHaveTextAsync("Review workflow");
        await page.Locator(".wiki-inline-board-card").ClickAsync();
        var openRowCall = await page.EvaluateAsync<string>(
            "() => JSON.stringify(window.editorCalls.at(-1))");
        openRowCall.Should().Contain("OpenLinkedDatabaseRow")
            .And.Contain(databaseId.ToString())
            .And.Contain(rowId.ToString());

        var columns = page.Locator(".wiki-inline-board-column");
        var emptyColumnBox = await columns.Nth(0).BoundingBoxAsync();
        var taskColumnBox = await columns.Nth(1).BoundingBoxAsync();
        emptyColumnBox.Should().NotBeNull();
        taskColumnBox.Should().NotBeNull();
        taskColumnBox!.Height.Should().BeGreaterThan(emptyColumnBox!.Height,
            "each board column should end beneath its own lowest task instead of stretching to the tallest column");

        await page.Locator(".wiki-inline-board-card")
            .DragToAsync(columns.Nth(2).Locator(".wiki-inline-board-cards"));
        await page.WaitForFunctionAsync(
            "() => window.editorCalls.some(call => call.method === 'MoveInlineDatabaseRow')");
        var moveCall = await page.EvaluateAsync<string>(
            "() => JSON.stringify(window.editorCalls.find(call => call.method === 'MoveInlineDatabaseRow'))");
        moveCall.Should().Contain(databaseId.ToString()).And.Contain(statusPropertyId.ToString()).And.Contain("done");

        await Expect(page.GetByRole(AriaRole.Button, new() { Name = "New task" })).ToHaveCountAsync(3);
        await page.GetByRole(AriaRole.Button, new() { Name = "New task" }).Nth(1).ClickAsync();
        var taskName = page.GetByRole(AriaRole.Textbox, new() { Name = "New task in In progress" });
        await Expect(taskName).ToBeFocusedAsync();
        await taskName.FillAsync("Write launch notes");
        await page.GetByRole(AriaRole.Button, new() { Name = "Add task" }).ClickAsync();
        await page.WaitForFunctionAsync(
            "() => window.editorCalls.some(call => call.method === 'AddInlineBoardTask')");
        var addCall = await page.EvaluateAsync<string>(
            "() => JSON.stringify(window.editorCalls.find(call => call.method === 'AddInlineBoardTask'))");
        addCall.Should().Contain(databaseId.ToString())
            .And.Contain(statusPropertyId.ToString())
            .And.Contain("doing")
            .And.Contain("Write launch notes");
    }

    [Fact]
    public async Task ImportedInlineTable_ShouldOpenRowFromNonBoardView()
    {
        // Regression guard: the row-open affordance was originally wired up only for the
        // Board view (createInlineBoard's card click). Every other view type (List, Gallery,
        // Calendar, Timeline, ...) renders through the shared generic table fallback in
        // renderInlineDatabaseSnapshot, which had no way to open a row at all - only inline
        // cell editing. This exercises that fallback (view type "list") and asserts the
        // dedicated open-row button reaches the same OpenLinkedDatabaseRow JS-invokable call
        // the board card uses.
        await using var page = await fixture.Browser.NewPageAsync();
        await page.SetContentAsync(
            """<main class="sentinel-workspace"><div id="editor" class="wiki-block-editor"></div></main>""");
        var stylesPath = Path.GetFullPath(Path.Combine(
            AppContext.BaseDirectory,
            "../../../../../src/GwsBusinessSuite.Web/wwwroot/app.css"));
        await page.AddStyleTagAsync(new PageAddStyleTagOptions { Content = await File.ReadAllTextAsync(stylesPath) });
        var scriptPath = Path.GetFullPath(Path.Combine(
            AppContext.BaseDirectory,
            "../../../../../src/GwsBusinessSuite.Web/wwwroot/js/wiki-block-editor.js"));
        var moduleSource = await File.ReadAllTextAsync(scriptPath);
        moduleSource = moduleSource.Replace("export function ", "function ", StringComparison.Ordinal)
            + "\nwindow.sentinelBlockEditor = { initialize, getBlocksJson, dispose };";
        await page.AddScriptTagAsync(new PageAddScriptTagOptions { Type = "module", Content = moduleSource });
        await page.WaitForFunctionAsync("() => Boolean(window.sentinelBlockEditor)");

        var databaseId = Guid.NewGuid();
        var titlePropertyId = Guid.NewGuid();
        var rowId = Guid.NewGuid();
        var blockJson = WikiBlockJson.Serialize(
        [
            new WikiBlock(
                Guid.NewGuid(),
                WikiBlockTypes.InlineDatabase,
                0,
                [],
                new Dictionary<string, string>
                {
                    ["databaseId"] = databaseId.ToString(),
                    ["databaseTitle"] = "Reading List"
                })
        ]);
        var snapshot = new WikiInlineDatabaseSnapshot(
            databaseId,
            "Reading List",
            "▤",
            [new WikiInlineDatabaseProperty(titlePropertyId, "Name", WikiDatabasePropertyTypes.Title, false, [])],
            [
                new WikiInlineDatabaseRow(
                    rowId,
                    [new WikiInlineDatabaseCell(titlePropertyId, "Deep work")])
            ])
        {
            Views = [new WikiInlineDatabaseView(Guid.NewGuid(), "List", WikiDatabaseViewTypes.List, null)]
        };
        var payload = JsonSerializer.Serialize(
            new { blockJson, snapshot },
            new JsonSerializerOptions { PropertyNamingPolicy = JsonNamingPolicy.CamelCase });

        await page.EvaluateAsync(
            """
            payloadJson => {
                const payload = JSON.parse(payloadJson);
                window.editorCalls = [];
                window.sentinelBlockEditor.initialize(
                    document.querySelector('#editor'),
                    {
                        invokeMethodAsync: (method, ...args) => {
                            window.editorCalls.push({ method, args });
                            return Promise.resolve(method === 'GetInlineDatabase' ? payload.snapshot : null);
                        }
                    },
                    payload.blockJson);
            }
            """,
            payload);

        await Expect(page.Locator(".wiki-inline-database-table")).ToBeVisibleAsync();
        await Expect(page.Locator(".wiki-inline-database-board")).Not.ToBeVisibleAsync();
        await page.Locator(".wiki-inline-database-open-row").ClickAsync();
        var openRowCall = await page.EvaluateAsync<string>(
            "() => JSON.stringify(window.editorCalls.at(-1))");
        openRowCall.Should().Contain("OpenLinkedDatabaseRow")
            .And.Contain(databaseId.ToString())
            .And.Contain(rowId.ToString());
    }

    [Fact]
    public async Task LinkedDatabase_ShouldChoosePersistAndRefreshACanonicalFilteredView()
    {
        await using var page = await fixture.Browser.NewPageAsync();
        await page.SetContentAsync(
            """<main class="sentinel-workspace"><div id="editor" class="wiki-block-editor"></div></main>""");
        var stylesPath = Path.GetFullPath(Path.Combine(
            AppContext.BaseDirectory,
            "../../../../../src/GwsBusinessSuite.Web/wwwroot/app.css"));
        await page.AddStyleTagAsync(new PageAddStyleTagOptions { Content = await File.ReadAllTextAsync(stylesPath) });
        var scriptPath = Path.GetFullPath(Path.Combine(
            AppContext.BaseDirectory,
            "../../../../../src/GwsBusinessSuite.Web/wwwroot/js/wiki-block-editor.js"));
        var moduleSource = await File.ReadAllTextAsync(scriptPath);
        moduleSource = moduleSource.Replace("export function ", "function ", StringComparison.Ordinal)
            + "\nwindow.sentinelBlockEditor = { initialize, getBlocksJson, dispose };";
        await page.AddScriptTagAsync(new PageAddScriptTagOptions { Type = "module", Content = moduleSource });
        await page.WaitForFunctionAsync("() => Boolean(window.sentinelBlockEditor)");

        var databaseId = Guid.NewGuid();
        var viewId = Guid.NewGuid();
        var titlePropertyId = Guid.NewGuid();
        var rowId = Guid.NewGuid();
        var blockJson = WikiBlockJson.Serialize(
        [
            new WikiBlock(
                Guid.NewGuid(),
                WikiBlockTypes.LinkedDatabase,
                0,
                [],
                new Dictionary<string, string>
                {
                    ["databaseId"] = databaseId.ToString(),
                    ["databaseTitle"] = "Tasks",
                    ["databaseIcon"] = "▦"
                })
        ]);
        var sourceSnapshot = new WikiInlineDatabaseSnapshot(databaseId, "Tasks", "▦", [], [])
        {
            Views = [new WikiInlineDatabaseView(viewId, "Open work", WikiDatabaseViewTypes.Table, null)]
        };
        var linkedSnapshot = new WikiInlineDatabaseSnapshot(
            databaseId,
            "Tasks",
            "▦",
            [new WikiInlineDatabaseProperty(titlePropertyId, "Name", WikiDatabasePropertyTypes.Title, false, [])],
            [new WikiInlineDatabaseRow(rowId, [new WikiInlineDatabaseCell(titlePropertyId, "Ship Sentinel")])])
        {
            Views = [new WikiInlineDatabaseView(viewId, "Open work", WikiDatabaseViewTypes.Table, null)],
            CanEdit = true
        };
        var payload = JsonSerializer.Serialize(
            new { blockJson, sourceSnapshot, linkedSnapshot },
            new JsonSerializerOptions { PropertyNamingPolicy = JsonNamingPolicy.CamelCase });

        await page.EvaluateAsync(
            """
            payloadJson => {
                const payload = JSON.parse(payloadJson);
                window.editorCalls = [];
                window.sentinelBlockEditor.initialize(
                    document.querySelector('#editor'),
                    {
                        invokeMethodAsync: (method, ...args) => {
                            window.editorCalls.push({ method, args });
                            if (method === 'GetInlineDatabase') return Promise.resolve(payload.sourceSnapshot);
                            if (method === 'GetLinkedDatabase' || method === 'SaveInlineDatabaseCell') {
                                return Promise.resolve(payload.linkedSnapshot);
                            }
                            return Promise.resolve(null);
                        }
                    },
                    payload.blockJson);
            }
            """,
            payload);

        await Expect(page.GetByRole(AriaRole.Button, new() { Name = "Open work" })).ToBeVisibleAsync();
        await page.GetByRole(AriaRole.Button, new() { Name = "Open work" }).ClickAsync();
        await Expect(page.Locator(".wiki-linked-view-badge")).ToHaveTextAsync("Open work");
        await Expect(page.Locator(".wiki-inline-database-table tbody tr")).ToHaveCountAsync(1);
        await Expect(page.GetByRole(AriaRole.Button, new() { Name = "New row" })).ToHaveCountAsync(0);

        var titleInput = page.Locator(".wiki-inline-database-table tbody input");
        await titleInput.FillAsync("Ship linked views");
        await titleInput.PressAsync("Tab");
        await page.WaitForFunctionAsync(
            "() => window.editorCalls.some(call => call.method === 'SaveInlineDatabaseCell')"
            + " && window.editorCalls.filter(call => call.method === 'GetLinkedDatabase').length >= 2");

        var calls = await page.EvaluateAsync<string>("() => JSON.stringify(window.editorCalls)");
        calls.Should().Contain("SaveInlineDatabaseCell")
            .And.Contain("GetLinkedDatabase")
            .And.Contain(viewId.ToString());
        var serialized = (await EditorBlocksAsync(page)).Single();
        serialized.Props["databaseViewId"].Should().Be(viewId.ToString());
        serialized.Props["databaseViewName"].Should().Be("Open work");
    }

    [Fact]
    public async Task LinkedDatabase_ShouldRenderViewOnlySourcesWithoutMutationControls()
    {
        await using var page = await fixture.Browser.NewPageAsync();
        await page.SetContentAsync(
            """<main class="sentinel-workspace"><div id="editor" class="wiki-block-editor"></div></main>""");
        var scriptPath = Path.GetFullPath(Path.Combine(
            AppContext.BaseDirectory,
            "../../../../../src/GwsBusinessSuite.Web/wwwroot/js/wiki-block-editor.js"));
        var moduleSource = await File.ReadAllTextAsync(scriptPath);
        moduleSource = moduleSource.Replace("export function ", "function ", StringComparison.Ordinal)
            + "\nwindow.sentinelBlockEditor = { initialize, getBlocksJson, dispose };";
        await page.AddScriptTagAsync(new PageAddScriptTagOptions { Type = "module", Content = moduleSource });
        await page.WaitForFunctionAsync("() => Boolean(window.sentinelBlockEditor)");

        var databaseId = Guid.NewGuid();
        var viewId = Guid.NewGuid();
        var propertyId = Guid.NewGuid();
        var blockJson = WikiBlockJson.Serialize(
        [
            new WikiBlock(
                Guid.NewGuid(),
                WikiBlockTypes.LinkedDatabase,
                0,
                [],
                new Dictionary<string, string>
                {
                    ["databaseId"] = databaseId.ToString(),
                    ["databaseTitle"] = "Tasks",
                    ["databaseViewId"] = viewId.ToString(),
                    ["databaseViewName"] = "Shared"
                })
        ]);
        var snapshot = new WikiInlineDatabaseSnapshot(
            databaseId,
            "Tasks",
            "▦",
            [new WikiInlineDatabaseProperty(propertyId, "Name", WikiDatabasePropertyTypes.Title, false, [])],
            [new WikiInlineDatabaseRow(Guid.NewGuid(), [new WikiInlineDatabaseCell(propertyId, "Read only")])])
        {
            Views = [new WikiInlineDatabaseView(viewId, "Shared", WikiDatabaseViewTypes.Table, null)],
            CanEdit = false
        };
        var payload = JsonSerializer.Serialize(
            new { blockJson, snapshot },
            new JsonSerializerOptions { PropertyNamingPolicy = JsonNamingPolicy.CamelCase });

        await page.EvaluateAsync(
            """
            payloadJson => {
                const payload = JSON.parse(payloadJson);
                window.editorCalls = [];
                window.sentinelBlockEditor.initialize(
                    document.querySelector('#editor'),
                    {
                        invokeMethodAsync: (method, ...args) => {
                            window.editorCalls.push({ method, args });
                            return Promise.resolve(method === 'GetLinkedDatabase' ? payload.snapshot : null);
                        }
                    },
                    payload.blockJson);
            }
            """,
            payload);

        await Expect(page.Locator(".wiki-inline-cell-readonly")).ToHaveTextAsync("Read only");
        await Expect(page.Locator(".wiki-inline-database-table input, .wiki-inline-database-table select")).ToHaveCountAsync(0);
        await Expect(page.GetByRole(AriaRole.Button, new() { Name = "New row" })).ToHaveCountAsync(0);
        var calls = await page.EvaluateAsync<string>("() => JSON.stringify(window.editorCalls)");
        calls.Should().NotContain("SaveInlineDatabaseCell");
    }

    [Theory]
    [InlineData(WikiDatabasePropertyTypes.Relation)]
    [InlineData(WikiDatabasePropertyTypes.Person)]
    [InlineData(WikiDatabasePropertyTypes.Files)]
    public async Task ImportedInlineTable_ShouldRenderRelationPersonAndFilesAsReadOnly(string propertyType)
    {
        // Regression guard for a real finding: this cell editor only ever special-cased
        // checkbox/select and fell through to a plain text <input> for everything else,
        // including Relation/Person/Files - array-shaped properties where a scalar string save
        // silently corrupted the row (every reader, including dependent rollups and reciprocal
        // relation sync, then read the property back as empty). Until the real array-shaped
        // pickers exist, these three render read-only (matching property.isReadOnly) instead
        // of offering a control that quietly loses data.
        await using var page = await fixture.Browser.NewPageAsync();
        await page.SetContentAsync(
            """<main class="sentinel-workspace"><div id="editor" class="wiki-block-editor"></div></main>""");
        var stylesPath = Path.GetFullPath(Path.Combine(
            AppContext.BaseDirectory,
            "../../../../../src/GwsBusinessSuite.Web/wwwroot/app.css"));
        await page.AddStyleTagAsync(new PageAddStyleTagOptions { Content = await File.ReadAllTextAsync(stylesPath) });
        var scriptPath = Path.GetFullPath(Path.Combine(
            AppContext.BaseDirectory,
            "../../../../../src/GwsBusinessSuite.Web/wwwroot/js/wiki-block-editor.js"));
        var moduleSource = await File.ReadAllTextAsync(scriptPath);
        moduleSource = moduleSource.Replace("export function ", "function ", StringComparison.Ordinal)
            + "\nwindow.sentinelBlockEditor = { initialize, getBlocksJson, dispose };";
        await page.AddScriptTagAsync(new PageAddScriptTagOptions { Type = "module", Content = moduleSource });
        await page.WaitForFunctionAsync("() => Boolean(window.sentinelBlockEditor)");

        var databaseId = Guid.NewGuid();
        var titlePropertyId = Guid.NewGuid();
        var linkedPropertyId = Guid.NewGuid();
        var rowId = Guid.NewGuid();
        var blockJson = WikiBlockJson.Serialize(
        [
            new WikiBlock(
                Guid.NewGuid(),
                WikiBlockTypes.InlineDatabase,
                0,
                [],
                new Dictionary<string, string>
                {
                    ["databaseId"] = databaseId.ToString(),
                    ["databaseTitle"] = "Projects"
                })
        ]);
        var snapshot = new WikiInlineDatabaseSnapshot(
            databaseId,
            "Projects",
            "▤",
            [
                new WikiInlineDatabaseProperty(titlePropertyId, "Name", WikiDatabasePropertyTypes.Title, false, []),
                new WikiInlineDatabaseProperty(linkedPropertyId, "Linked", propertyType, false, [])
            ],
            [
                new WikiInlineDatabaseRow(
                    rowId,
                    [
                        new WikiInlineDatabaseCell(titlePropertyId, "Q1 Launch"),
                        new WikiInlineDatabaseCell(linkedPropertyId, "raw-value")
                    ])
            ])
        {
            Views = [new WikiInlineDatabaseView(Guid.NewGuid(), "List", WikiDatabaseViewTypes.List, null)]
        };
        var payload = JsonSerializer.Serialize(
            new { blockJson, snapshot },
            new JsonSerializerOptions { PropertyNamingPolicy = JsonNamingPolicy.CamelCase });

        await page.EvaluateAsync(
            """
            payloadJson => {
                const payload = JSON.parse(payloadJson);
                window.editorCalls = [];
                window.sentinelBlockEditor.initialize(
                    document.querySelector('#editor'),
                    {
                        invokeMethodAsync: (method, ...args) => {
                            window.editorCalls.push({ method, args });
                            return Promise.resolve(method === 'GetInlineDatabase' ? payload.snapshot : null);
                        }
                    },
                    payload.blockJson);
            }
            """,
            payload);

        var linkedCell = page.Locator(".wiki-inline-database-table tbody tr td").Nth(2);
        await Expect(linkedCell.Locator(".wiki-inline-cell-readonly")).ToBeVisibleAsync();
        await Expect(linkedCell.Locator("input, select")).Not.ToBeVisibleAsync();
        var calls = await page.EvaluateAsync<string>("() => JSON.stringify(window.editorCalls)");
        calls.Should().NotContain("SaveInlineDatabaseCell");
    }

    [Fact]
    public async Task GutterControls_ShouldWorkLikeNotions()
    {
        await using var page = await fixture.Browser.NewPageAsync();
        var pageErrors = new List<string>();
        page.PageError += (_, error) => pageErrors.Add(error);
        await page.RouteAsync("http://localhost/**", route => route.FulfillAsync(new()
        {
            Status = 200,
            ContentType = "text/html",
            Body = """<div id="editor" class="wiki-block-editor" style="margin-left:80px"></div>"""
        }));
        await page.GotoAsync("http://localhost/editor");
        var scriptPath = Path.GetFullPath(Path.Combine(
            AppContext.BaseDirectory,
            "../../../../../src/GwsBusinessSuite.Web/wwwroot/js/wiki-block-editor.js"));
        var moduleSource = (await File.ReadAllTextAsync(scriptPath)).Replace("export function ", "function ", StringComparison.Ordinal)
            + "\nwindow.sentinelBlockEditor = { initialize, getBlocksJson, dispose, setDiscussionCounts };";
        await page.AddScriptTagAsync(new PageAddScriptTagOptions { Type = "module", Content = moduleSource });
        await page.WaitForFunctionAsync("() => Boolean(window.sentinelBlockEditor)");
        await page.EvaluateAsync(
            """
            json => {
                window.__calls = [];
                window.sentinelBlockEditor.initialize(document.querySelector('#editor'),
                    { invokeMethodAsync: (name, ...args) => { window.__calls.push([name, ...args]); return Promise.resolve([]); } },
                    json);
            }
            """,
            WikiBlockJson.Serialize([TextBlock("A", 0), TextBlock("B", 0)]));
        var blocks = page.Locator("#editor > .wiki-block");

        // Only the "+" and the six-dot handle sit in the gutter.
        (await blocks.Nth(0).Locator(".wiki-block-gutter > *").CountAsync()).Should().Be(2);

        // Option/Alt-click on "+" adds the new block above instead of below.
        await blocks.Nth(1).Locator(".wiki-block-add").ClickAsync(new() { Modifiers = [KeyboardModifier.Alt] });
        await page.Keyboard.PressAsync("Escape");
        (await EditorBlocksAsync(page)).Select(block => block.PlainText).Should().Equal("A", string.Empty, "B");

        // Hovering shows Notion's two-line tooltip.
        await blocks.Nth(0).Locator(".wiki-block-handle").HoverAsync();
        var tip = page.Locator(".wiki-gutter-tip.is-visible");
        await Expect(tip).ToHaveTextAsync("Drag to moveClick to open menu", new() { Timeout = 3000 });
        await blocks.Nth(0).Locator(".wiki-block-add").HoverAsync();
        await Expect(tip).ToContainTextAsync("Click to add below");
        await Expect(tip).ToContainTextAsync("-click to add a block above");

        // A plain click on the handle opens the block menu; without discussions there's no Comment.
        await blocks.Nth(0).GetByRole(AriaRole.Button, new() { Name = "Block actions" }).ClickAsync();
        var menu = page.GetByRole(AriaRole.Menu, new() { Name = "Block actions" });
        await Expect(menu).ToBeVisibleAsync();
        await Expect(page.Locator(".wiki-gutter-tip.is-visible")).ToHaveCountAsync(0);
        await Expect(menu.GetByRole(AriaRole.Menuitem, new() { Name = "Comment" })).ToHaveCountAsync(0);
        await page.Keyboard.PressAsync("Escape");
        await page.Mouse.ClickAsync(5, 5);

        // Once the page reports discussions, the count shows in the margin and Comment appears.
        var firstId = await blocks.Nth(0).GetAttributeAsync("data-block-id");
        await page.EvaluateAsync("id => window.sentinelBlockEditor.setDiscussionCounts(document.querySelector('#editor'), { [id]: 2 })", firstId);
        await Expect(blocks.Nth(0).Locator(".wiki-block-discussion.has-discussions")).ToHaveTextAsync("2");
        (await blocks.Nth(1).Locator(".wiki-block-discussion.has-discussions").CountAsync()).Should().Be(0);
        await blocks.Nth(0).GetByRole(AriaRole.Button, new() { Name = "Block actions" }).ClickAsync();
        await page.GetByRole(AriaRole.Menuitem, new() { Name = "Comment" }).ClickAsync();
        (await page.EvaluateAsync<string[]>("() => window.__calls.find(c => c[0] === 'OpenBlockDiscussion')"))
            .Should().Equal("OpenBlockDiscussion", firstId);
        pageErrors.Should().BeEmpty();
    }

    [Fact]
    public async Task NestedBlockActions_ShouldPreserveEntireBranches()
    {
        await using var page = await fixture.Browser.NewPageAsync();
        var pageErrors = new List<string>();
        page.PageError += (_, error) => pageErrors.Add(error);
        await page.RouteAsync("http://localhost/**", route => route.FulfillAsync(new()
        {
            Status = 200,
            ContentType = "text/html",
            Body = """<div id="editor" class="wiki-block-editor"></div>"""
        }));
        await page.GotoAsync("http://localhost/editor");
        var scriptPath = Path.GetFullPath(Path.Combine(
            AppContext.BaseDirectory,
            "../../../../../src/GwsBusinessSuite.Web/wwwroot/js/wiki-block-editor.js"));
        var moduleSource = await File.ReadAllTextAsync(scriptPath);
        moduleSource = moduleSource.Replace("export function ", "function ", StringComparison.Ordinal)
            + "\nwindow.sentinelBlockEditor = { initialize, getBlocksJson, dispose };";
        await page.AddScriptTagAsync(new PageAddScriptTagOptions { Type = "module", Content = moduleSource });
        await page.WaitForFunctionAsync("() => Boolean(window.sentinelBlockEditor)");

        var initialJson = WikiBlockJson.Serialize(
        [
            TextBlock("A", 0),
            TextBlock("A child", 1),
            TextBlock("A grandchild", 2),
            TextBlock("B", 0),
            TextBlock("B child", 1),
            TextBlock("C", 0)
        ]);
        await page.EvaluateAsync(
            """
            json => window.sentinelBlockEditor.initialize(
                document.querySelector('#editor'),
                { invokeMethodAsync: () => Promise.resolve([]) },
                json)
            """,
            initialJson);

        var blocks = page.Locator(".wiki-block");

        // Splitting a parent inserts its new sibling after the existing descendants.
        await page.EvaluateAsync(
            """
            () => {
                const content = document.querySelector('.wiki-block-content');
                content.focus();
                const range = document.createRange();
                range.selectNodeContents(content);
                range.collapse(false);
                const selection = window.getSelection();
                selection.removeAllRanges();
                selection.addRange(range);
                content.dispatchEvent(new KeyboardEvent(
                    'keydown',
                    { key: 'Enter', bubbles: true, cancelable: true }));
            }
            """);
        pageErrors.Should().BeEmpty();
        var split = await EditorBlocksAsync(page);
        split.Select(block => (block.PlainText, block.IndentLevel)).Should().Equal(
            ("A", 0), ("A child", 1), ("A grandchild", 2), (string.Empty, 0),
            ("B", 0), ("B child", 1), ("C", 0));
        await page.Keyboard.PressAsync("Alt+Shift+Backspace");

        // Indent and outdent apply the same delta to the selected block's descendants.
        await OpenBlockActionAsync(blocks.Nth(3), page, "Indent");
        var indented = await EditorBlocksAsync(page);
        indented.Single(block => block.PlainText == "B").IndentLevel.Should().Be(1);
        indented.Single(block => block.PlainText == "B child").IndentLevel.Should().Be(2);
        await OpenBlockActionAsync(blocks.Nth(3), page, "Outdent");

        // Duplicate creates a complete branch with fresh IDs.
        await OpenBlockActionAsync(blocks.Nth(0), page, "Duplicate");
        var duplicated = await EditorBlocksAsync(page);
        duplicated.Select(block => block.PlainText).Should().Equal(
            "A", "A child", "A grandchild",
            "A", "A child", "A grandchild",
            "B", "B child", "C");
        duplicated.Select(block => block.Id).Should().OnlyHaveUniqueItems();

        // Moving a peer carries its descendants across the preceding branch.
        await blocks.Nth(6).Locator(".wiki-block-content").FocusAsync();
        await page.Keyboard.PressAsync("Alt+ArrowUp");
        var moved = await EditorBlocksAsync(page);
        moved.Select(block => (block.PlainText, block.IndentLevel)).Should().Equal(
            ("A", 0), ("A child", 1), ("A grandchild", 2),
            ("B", 0), ("B child", 1),
            ("A", 0), ("A child", 1), ("A grandchild", 2),
            ("C", 0));

        // One undo restores the whole move, and deleting a parent removes its whole branch.
        await page.Keyboard.PressAsync("Control+z");
        (await EditorBlocksAsync(page)).Select(block => block.PlainText).Should().Equal(
            "A", "A child", "A grandchild",
            "A", "A child", "A grandchild",
            "B", "B child", "C");
        await OpenBlockActionAsync(blocks.Nth(0), page, "Delete");
        var deleted = await EditorBlocksAsync(page);
        deleted.Select(block => (block.PlainText, block.IndentLevel)).Should().Equal(
            ("A", 0), ("A child", 1), ("A grandchild", 2),
            ("B", 0), ("B child", 1), ("C", 0));

        // Pointer reorder also resolves a descendant drop target to its peer-root branch.
        var handleBox = await blocks.Nth(0).Locator(".wiki-block-handle").BoundingBoxAsync();
        var targetBox = await blocks.Nth(4).BoundingBoxAsync();
        handleBox.Should().NotBeNull();
        targetBox.Should().NotBeNull();
        await page.Mouse.MoveAsync(handleBox!.X + (handleBox.Width / 2), handleBox.Y + (handleBox.Height / 2));
        await page.Mouse.DownAsync();
        await page.Mouse.MoveAsync(targetBox!.X + (targetBox.Width / 2), targetBox.Y + targetBox.Height - 1);
        await page.Mouse.UpAsync();
        (await EditorBlocksAsync(page)).Select(block => (block.PlainText, block.IndentLevel)).Should().Equal(
            ("B", 0), ("B child", 1),
            ("A", 0), ("A child", 1), ("A grandchild", 2),
            ("C", 0));

        await blocks.Nth(0).Locator(".wiki-block-add").ClickAsync();
        (await EditorBlocksAsync(page)).Select(block => (block.PlainText, block.IndentLevel)).Should().Equal(
            ("B", 0), ("B child", 1), (string.Empty, 0),
            ("A", 0), ("A child", 1), ("A grandchild", 2),
            ("C", 0));
        pageErrors.Should().BeEmpty();
    }

    [Fact]
    public async Task SuggestionMenus_ShouldSupportKeyboardSelectionAndIgnoreStaleResults()
    {
        await using var page = await fixture.Browser.NewPageAsync();
        await page.RouteAsync("http://localhost/**", route => route.FulfillAsync(new()
        {
            Status = 200,
            ContentType = "text/html",
            Body = """<div id="editor" class="wiki-block-editor"></div>"""
        }));
        await page.GotoAsync("http://localhost/editor");
        var scriptPath = Path.GetFullPath(Path.Combine(
            AppContext.BaseDirectory,
            "../../../../../src/GwsBusinessSuite.Web/wwwroot/js/wiki-block-editor.js"));
        var moduleSource = await File.ReadAllTextAsync(scriptPath);
        moduleSource = moduleSource.Replace("export function ", "function ", StringComparison.Ordinal)
            + "\nwindow.sentinelBlockEditor = { initialize, getBlocksJson, dispose };";
        await page.AddScriptTagAsync(new PageAddScriptTagOptions { Type = "module", Content = moduleSource });
        await page.WaitForFunctionAsync("() => Boolean(window.sentinelBlockEditor)");

        var pageId = Guid.NewGuid();
        var stalePageId = Guid.NewGuid();
        await page.EvaluateAsync(
            """
            ids => window.sentinelBlockEditor.initialize(
                document.querySelector('#editor'),
                {
                    invokeMethodAsync: (method, query) => {
                        if (method === 'SearchWikiLinkSuggestions') {
                            if (query === 'a') {
                                return new Promise(resolve => setTimeout(
                                    () => resolve([{ id: ids.stale, title: 'Stale page' }]), 100));
                            }
                            if (query === 'ab') {
                                return Promise.resolve([{ id: ids.page, title: 'Current page' }]);
                            }
                            return Promise.resolve([]);
                        }
                        if (method === 'SearchMentionSuggestions') {
                            return Promise.resolve([
                                { kind: 'user', value: 'Grant', label: '@Grant', description: 'Person' },
                                { kind: 'row', value: 'db:row', label: 'Grant project', description: 'Row in Projects' }
                            ]);
                        }
                        return Promise.resolve([]);
                    }
                },
                '[]')
            """,
            new { page = pageId, stale = stalePageId });

        var content = page.Locator(".wiki-block-content");
        await content.FillAsync("/heading");
        var slashMenu = page.GetByRole(AriaRole.Listbox, new() { Name = "Insert a block" });
        await Expect(slashMenu).ToBeVisibleAsync();
        await Expect(slashMenu.GetByRole(AriaRole.Option).Nth(0)).ToHaveAttributeAsync("aria-selected", "true");
        await content.PressAsync("ArrowDown");
        await Expect(slashMenu.GetByRole(AriaRole.Option).Nth(1)).ToHaveAttributeAsync("aria-selected", "true");
        await content.PressAsync("Enter");
        await Expect(page.Locator(".wiki-block")).ToHaveAttributeAsync("data-block-type", WikiBlockTypes.Heading2);

        content = page.Locator(".wiki-block-content");
        await content.FillAsync("[[a");
        await content.PressAsync("b");
        var linkMenu = page.GetByRole(AriaRole.Listbox, new() { Name = "Link to a Sentinel page" });
        await Expect(linkMenu.GetByRole(AriaRole.Option)).ToHaveCountAsync(1);
        await Expect(linkMenu.GetByRole(AriaRole.Option)).ToContainTextAsync("Current page");
        await page.WaitForTimeoutAsync(150);
        await Expect(linkMenu.GetByRole(AriaRole.Option)).ToContainTextAsync("Current page");
        await content.PressAsync("Enter");
        var linked = (await EditorBlocksAsync(page)).Single();
        linked.RichText.Should().ContainSingle(span =>
            span.Text == "Current page" && span.Link == $"wikilink:{pageId}");

        content = page.Locator(".wiki-block-content");
        await content.FillAsync("@gr");
        var mentionMenu = page.GetByRole(
            AriaRole.Listbox,
            new() { Name = "Mention a person, date, or database row" });
        await Expect(mentionMenu.GetByRole(AriaRole.Option)).ToHaveCountAsync(2);
        await Expect(mentionMenu).ToContainTextAsync("People");
        await Expect(mentionMenu).ToContainTextAsync("Database rows");
        await content.PressAsync("Tab");
        var mentioned = (await EditorBlocksAsync(page)).Single();
        mentioned.RichText.Should().ContainSingle(span =>
            span.Text == "@Grant" && span.Link == "usermention:Grant");
        await Expect(content).Not.ToHaveAttributeAsync("aria-expanded", "true");

        await content.FillAsync("/");
        await Expect(page.GetByRole(AriaRole.Listbox, new() { Name = "Insert a block" })).ToBeVisibleAsync();
        await content.PressAsync("Escape");
        await Expect(page.GetByRole(AriaRole.Listbox, new() { Name = "Insert a block" })).ToHaveCountAsync(0);
        await Expect(content).ToHaveTextAsync("/");
    }

    // Sentinel item 15 (page aliases): a [[name]] typed out in full links to the page it names
    // (ResolveWikiLinkText), reading as typed; an alias match in the menu says so and links with
    // the alias; an unknown name stays as plain text.
    [Fact]
    public async Task WikiLinks_ShouldResolveTypedNamesAndAliases()
    {
        await using var page = await fixture.Browser.NewPageAsync();
        await page.RouteAsync("http://localhost/**", route => route.FulfillAsync(new()
        {
            Status = 200,
            ContentType = "text/html",
            Body = """<div id="editor" class="wiki-block-editor"></div>"""
        }));
        await page.GotoAsync("http://localhost/editor");
        var scriptPath = Path.GetFullPath(Path.Combine(
            AppContext.BaseDirectory,
            "../../../../../src/GwsBusinessSuite.Web/wwwroot/js/wiki-block-editor.js"));
        var moduleSource = await File.ReadAllTextAsync(scriptPath);
        moduleSource = moduleSource.Replace("export function ", "function ", StringComparison.Ordinal)
            + "\nwindow.sentinelBlockEditor = { initialize, getBlocksJson, dispose };";
        await page.AddScriptTagAsync(new PageAddScriptTagOptions { Type = "module", Content = moduleSource });
        await page.WaitForFunctionAsync("() => Boolean(window.sentinelBlockEditor)");

        var grantId = Guid.NewGuid();
        await page.EvaluateAsync(
            """
            id => window.sentinelBlockEditor.initialize(
                document.querySelector('#editor'),
                {
                    invokeMethodAsync: (method, text) => {
                        if (method === 'ResolveWikiLinkText') {
                            return Promise.resolve(text.toLowerCase() === 'gw' ? { id, title: 'Grant Watson' } : null);
                        }
                        if (method === 'SearchWikiLinkSuggestions') {
                            return Promise.resolve(text.toLowerCase().startsWith('g') ? [{ id, title: 'Grant Watson', alias: 'GW' }] : []);
                        }
                        return Promise.resolve([]);
                    }
                },
                '[]')
            """,
            grantId.ToString());

        var content = page.Locator(".wiki-block-content");
        await content.ClickAsync();
        await content.PressSequentiallyAsync("Ask [[GW]]");
        await Expect(content.Locator($"a[href='wikilink:{grantId}']")).ToHaveTextAsync("GW");
        var typed = (await EditorBlocksAsync(page)).Single();
        typed.RichText.Should().Contain(span => span.Text == "GW" && span.Link == $"wikilink:{grantId}");
        typed.PlainText.Should().NotContain("[[");

        await content.FillAsync("[[gr");
        var linkMenu = page.GetByRole(AriaRole.Listbox, new() { Name = "Link to a Sentinel page" });
        await Expect(linkMenu.GetByRole(AriaRole.Option)).ToContainTextAsync("Also known as GW");
        await content.PressAsync("Enter");
        (await EditorBlocksAsync(page)).Single().RichText.Should().ContainSingle(span => span.Text == "GW" && span.Link == $"wikilink:{grantId}");

        await content.FillAsync("See [[Nobody]]");
        await page.WaitForTimeoutAsync(200);
        await Expect(content.Locator("a")).ToHaveCountAsync(0);
        await Expect(content).ToHaveTextAsync("See [[Nobody]]");
    }

    [Theory]
    [InlineData("# ", WikiBlockTypes.Heading1)]
    [InlineData("## ", WikiBlockTypes.Heading2)]
    [InlineData("### ", WikiBlockTypes.Heading3)]
    [InlineData("- ", WikiBlockTypes.BulletedListItem)]
    [InlineData("* ", WikiBlockTypes.BulletedListItem)]
    [InlineData("1. ", WikiBlockTypes.NumberedListItem)]
    [InlineData("> ", WikiBlockTypes.Quote)]
    [InlineData("---", WikiBlockTypes.Divider)]
    [InlineData("```", WikiBlockTypes.Code)]
    [InlineData("[] ", WikiBlockTypes.ToDo)]
    public async Task MarkdownShortcut_ShouldConvertTheBlockAsYouType(string typed, string expectedType)
    {
        await using var page = await fixture.Browser.NewPageAsync();
        await page.RouteAsync("http://localhost/**", route => route.FulfillAsync(new()
        {
            Status = 200,
            ContentType = "text/html",
            Body = """<div id="editor" class="wiki-block-editor"></div>"""
        }));
        await page.GotoAsync("http://localhost/editor");
        var scriptPath = Path.GetFullPath(Path.Combine(
            AppContext.BaseDirectory,
            "../../../../../src/GwsBusinessSuite.Web/wwwroot/js/wiki-block-editor.js"));
        var moduleSource = await File.ReadAllTextAsync(scriptPath);
        moduleSource = moduleSource.Replace("export function ", "function ", StringComparison.Ordinal)
            + "\nwindow.sentinelBlockEditor = { initialize, getBlocksJson, dispose };";
        await page.AddScriptTagAsync(new PageAddScriptTagOptions { Type = "module", Content = moduleSource });
        await page.WaitForFunctionAsync("() => Boolean(window.sentinelBlockEditor)");
        await page.EvaluateAsync(
            """
            () => window.sentinelBlockEditor.initialize(
                document.querySelector('#editor'), { invokeMethodAsync: () => Promise.resolve([]) }, '[]')
            """);

        await page.Locator(".wiki-block-content").FillAsync(typed);

        await Expect(page.Locator(".wiki-block")).ToHaveAttributeAsync("data-block-type", expectedType);
        if (expectedType != WikiBlockTypes.Divider)
        {
            // The trigger text itself is consumed by the conversion, not left behind as content.
            // Divider has no .wiki-block-content at all (it's a textless type - just an <hr />).
            await Expect(page.Locator(".wiki-block-content")).ToHaveTextAsync(string.Empty);
        }
    }

    [Fact]
    public async Task MarkdownShortcut_ForACheckedToDo_ShouldConvertAndLeaveTheCheckboxChecked()
    {
        await using var page = await fixture.Browser.NewPageAsync();
        await page.RouteAsync("http://localhost/**", route => route.FulfillAsync(new()
        {
            Status = 200,
            ContentType = "text/html",
            Body = """<div id="editor" class="wiki-block-editor"></div>"""
        }));
        await page.GotoAsync("http://localhost/editor");
        var scriptPath = Path.GetFullPath(Path.Combine(
            AppContext.BaseDirectory,
            "../../../../../src/GwsBusinessSuite.Web/wwwroot/js/wiki-block-editor.js"));
        var moduleSource = await File.ReadAllTextAsync(scriptPath);
        moduleSource = moduleSource.Replace("export function ", "function ", StringComparison.Ordinal)
            + "\nwindow.sentinelBlockEditor = { initialize, getBlocksJson, dispose };";
        await page.AddScriptTagAsync(new PageAddScriptTagOptions { Type = "module", Content = moduleSource });
        await page.WaitForFunctionAsync("() => Boolean(window.sentinelBlockEditor)");
        await page.EvaluateAsync(
            """
            () => window.sentinelBlockEditor.initialize(
                document.querySelector('#editor'), { invokeMethodAsync: () => Promise.resolve([]) }, '[]')
            """);

        await page.Locator(".wiki-block-content").FillAsync("[x] ");

        await Expect(page.Locator(".wiki-block")).ToHaveAttributeAsync("data-block-type", WikiBlockTypes.ToDo);
        await Expect(page.Locator(".wiki-todo-checkbox")).ToBeCheckedAsync();
        (await EditorBlocksAsync(page)).Single().Props["checked"].Should().Be("true");
    }

    [Fact]
    public async Task PastingMarkdown_IntoAnEmptyBlock_ShouldReplaceItWithTheParsedBlocks()
    {
        // Bypasses the real ParseMarkdownToBlocksJson (a plain, server-side, no-side-effect
        // parse - see WikiBlockJson.FromMarkdown/NotionMarkdownBlockParser) and asserts purely
        // on the client-side splicing: does the paste handler recognize markdown, call the
        // JSInvokable, and insert whatever comes back at the right spot.
        await using var page = await fixture.Browser.NewPageAsync();
        await page.RouteAsync("http://localhost/**", route => route.FulfillAsync(new()
        {
            Status = 200,
            ContentType = "text/html",
            Body = """<div id="editor" class="wiki-block-editor"></div>"""
        }));
        await page.GotoAsync("http://localhost/editor");
        var scriptPath = Path.GetFullPath(Path.Combine(
            AppContext.BaseDirectory,
            "../../../../../src/GwsBusinessSuite.Web/wwwroot/js/wiki-block-editor.js"));
        var moduleSource = await File.ReadAllTextAsync(scriptPath);
        moduleSource = moduleSource.Replace("export function ", "function ", StringComparison.Ordinal)
            + "\nwindow.sentinelBlockEditor = { initialize, getBlocksJson, dispose };";
        await page.AddScriptTagAsync(new PageAddScriptTagOptions { Type = "module", Content = moduleSource });
        await page.WaitForFunctionAsync("() => Boolean(window.sentinelBlockEditor)");
        await page.EvaluateAsync(
            """
            () => {
                window.calls = [];
                window.sentinelBlockEditor.initialize(
                    document.querySelector('#editor'),
                    {
                        invokeMethodAsync: (method, markdown) => {
                            window.calls.push([method, markdown]);
                            if (method === 'ParseMarkdownToBlocksJson') {
                                return Promise.resolve(JSON.stringify([
                                    { id: crypto.randomUUID(), type: 'heading_1', indentLevel: 0, richText: [{ text: 'Title' }], props: {} },
                                    { id: crypto.randomUUID(), type: 'bulleted_list_item', indentLevel: 0, richText: [{ text: 'Item one' }], props: {} }
                                ]));
                            }
                            return Promise.resolve([]);
                        }
                    },
                    '[]');
            }
            """);

        await page.EvaluateAsync(
            """
            () => {
                const content = document.querySelector('.wiki-block-content');
                const dataTransfer = new DataTransfer();
                dataTransfer.setData('text/plain', '# Title\n- Item one');
                content.dispatchEvent(new ClipboardEvent('paste', { clipboardData: dataTransfer, bubbles: true, cancelable: true }));
            }
            """);

        await Expect(page.Locator(".wiki-block")).ToHaveCountAsync(2);
        // The debounced OnBlocksChanged notification that follows the splice can land in
        // window.calls after it, so find the specific call rather than assuming it's last.
        var parseCallJson = await page.EvaluateAsync<string>(
            "() => JSON.stringify((window.calls || []).find(call => call[0] === 'ParseMarkdownToBlocksJson'))");
        parseCallJson.Should().Be("[\"ParseMarkdownToBlocksJson\",\"# Title\\n- Item one\"]");

        var blocks = await EditorBlocksAsync(page);
        blocks.Select(block => block.Type).Should().Equal(WikiBlockTypes.Heading1, WikiBlockTypes.BulletedListItem);
        blocks[0].PlainText.Should().Be("Title");
        blocks[1].PlainText.Should().Be("Item one");
    }

    [Fact]
    public async Task PastingPlainText_ShouldNotBeReinterpretedAsMarkdown()
    {
        await using var page = await fixture.Browser.NewPageAsync();
        await page.RouteAsync("http://localhost/**", route => route.FulfillAsync(new()
        {
            Status = 200,
            ContentType = "text/html",
            Body = """<div id="editor" class="wiki-block-editor"></div>"""
        }));
        await page.GotoAsync("http://localhost/editor");
        var scriptPath = Path.GetFullPath(Path.Combine(
            AppContext.BaseDirectory,
            "../../../../../src/GwsBusinessSuite.Web/wwwroot/js/wiki-block-editor.js"));
        var moduleSource = await File.ReadAllTextAsync(scriptPath);
        moduleSource = moduleSource.Replace("export function ", "function ", StringComparison.Ordinal)
            + "\nwindow.sentinelBlockEditor = { initialize, getBlocksJson, dispose };";
        await page.AddScriptTagAsync(new PageAddScriptTagOptions { Type = "module", Content = moduleSource });
        await page.WaitForFunctionAsync("() => Boolean(window.sentinelBlockEditor)");
        await page.EvaluateAsync(
            """
            () => {
                window.calls = [];
                window.sentinelBlockEditor.initialize(
                    document.querySelector('#editor'),
                    { invokeMethodAsync: (method, arg) => { window.calls.push([method, arg]); return Promise.resolve([]); } },
                    '[]');
            }
            """);

        await page.EvaluateAsync(
            """
            () => {
                const content = document.querySelector('.wiki-block-content');
                const dataTransfer = new DataTransfer();
                dataTransfer.setData('text/plain', 'Fix bug #123 in the release-2024 branch');
                content.dispatchEvent(new ClipboardEvent('paste', { clipboardData: dataTransfer, bubbles: true, cancelable: true }));
            }
            """);

        // document.execCommand('insertText', ...) - the plain-paste fallback this exercises -
        // only actually inserts text for a browser-trusted paste event, which a script-dispatched
        // ClipboardEvent in a test harness isn't; real user-initiated pastes don't have this
        // limitation. What's meaningfully testable (and the actual point of this test) is that
        // looksLikeMarkdown correctly declined to treat this as markdown: no block-splicing, no
        // ParseMarkdownToBlocksJson call, still a single plain paragraph.
        await Expect(page.Locator(".wiki-block")).ToHaveCountAsync(1);
        await Expect(page.Locator(".wiki-block")).ToHaveAttributeAsync("data-block-type", WikiBlockTypes.Paragraph);
        var callsJson = await page.EvaluateAsync<string>("() => JSON.stringify(window.calls)");
        callsJson.Should().NotContain("ParseMarkdownToBlocksJson");
    }

    private static WikiBlock TextBlock(string text, int indentLevel) =>
        new(
            Guid.NewGuid(),
            WikiBlockTypes.Paragraph,
            indentLevel,
            [new WikiRichTextSpan(text)],
            new Dictionary<string, string>());

    private static async Task<IReadOnlyList<WikiBlock>> EditorBlocksAsync(IPage page)
    {
        var json = await page.EvaluateAsync<string>(
            "() => window.sentinelBlockEditor.getBlocksJson(document.querySelector('#editor'))");
        return WikiBlockJson.ParseBlocks(json);
    }

    private static async Task OpenBlockActionAsync(ILocator block, IPage page, string action)
    {
        await block.GetByRole(AriaRole.Button, new() { Name = "Block actions" }).ClickAsync();
        await page.GetByRole(AriaRole.Menuitem, new() { Name = action }).ClickAsync();
    }

    private static async Task SelectWordAsync(IPage page, string word)
    {
        await page.EvaluateAsync(
            """
            word => {
                const content = document.querySelector('.wiki-block-content');
                const walker = document.createTreeWalker(content, NodeFilter.SHOW_TEXT);
                let node;
                while ((node = walker.nextNode())) {
                    const offset = node.textContent.indexOf(word);
                    if (offset < 0) continue;
                    const range = document.createRange();
                    range.setStart(node, offset);
                    range.setEnd(node, offset + word.length);
                    const selection = window.getSelection();
                    selection.removeAllRanges();
                    selection.addRange(range);
                    content.dispatchEvent(new MouseEvent('mouseup', { bubbles: true }));
                    return;
                }
                throw new Error(`Unable to select ${word}`);
            }
            """,
            word);
    }

    [Fact]
    public async Task SlashPage_ShouldReplaceTypedCommandWithLinkToNewChild_ThenOpenIt()
    {
        await using var page = await fixture.Browser.NewPageAsync();
        await page.RouteAsync("http://localhost/**", route => route.FulfillAsync(new()
        {
            Status = 200,
            ContentType = "text/html",
            Body = "<main class=\"sentinel-workspace\"><div id=\"editor\" class=\"wiki-block-editor\"></div></main>"
        }));
        await page.GotoAsync("http://localhost/editor");
        var root = Path.GetFullPath(Path.Combine(AppContext.BaseDirectory,
            "../../../../../src/GwsBusinessSuite.Web/wwwroot"));
        var source = await File.ReadAllTextAsync(Path.Combine(root, "js/wiki-block-editor.js"));
        await page.AddScriptTagAsync(new() { Type = "module", Content = source.Replace("export function ", "function ", StringComparison.Ordinal)
            + "\nwindow.editor = { initialize, getBlocksJson };" });
        await page.WaitForFunctionAsync("() => Boolean(window.editor)");
        await page.EvaluateAsync("""
            () => {
                window.calls = [];
                window.editor.initialize(document.querySelector('#editor'), {
                    invokeMethodAsync: (method, ...args) => {
                        window.calls.push([method, ...args]);
                        if (method === 'CreateChildPageFromEditor') {
                            return Promise.resolve({ id: '44444444-4444-4444-8444-444444444444', title: '', icon: '' });
                        }
                        return Promise.resolve([]);
                    }
                }, '[]');
            }
            """);

        await page.Locator(".wiki-block-content").First.ClickAsync();
        await page.Keyboard.TypeAsync("/pag");
        await page.Locator(".wiki-editor-menu-item:has(.wiki-editor-menu-label:text-is(\"Page\"))")
            .ClickAsync(new LocatorClickOptions { Force = true });
        await page.WaitForFunctionAsync("() => window.calls.some(call => call[0] === 'OpenCreatedChildFromEditor')");

        var openCall = await page.EvaluateAsync<JsonElement>(
            "() => window.calls.find(call => call[0] === 'OpenCreatedChildFromEditor')");
        openCall[1].GetString().Should().Be("44444444-4444-4444-8444-444444444444");
        openCall[2].GetBoolean().Should().BeFalse();
        var parentBlocks = WikiBlockJson.ParseBlocks(openCall[3].GetString()!);
        parentBlocks.Should().ContainSingle(block => block.Type == WikiBlockTypes.PageLink)
            .Which.Props.Should().Contain(new KeyValuePair<string, string>("pageId", "44444444-4444-4444-8444-444444444444"));
        parentBlocks.Should().NotContain(block => block.PlainText.Contains("/pag"));
    }

    [Fact]
    public async Task ButtonBlock_ShouldRunAChosenWorkflowAfterConfirming_AndRefuseUnsafeLinks()
    {
        await using var page = await fixture.Browser.NewPageAsync();
        await page.RouteAsync("http://localhost/**", route => route.FulfillAsync(new()
        {
            Status = 200,
            ContentType = "text/html",
            Body = """<main class="sentinel-workspace"><div id="editor" class="wiki-block-editor"></div></main>"""
        }));
        await page.GotoAsync("http://localhost/editor");
        var scriptPath = Path.GetFullPath(Path.Combine(
            AppContext.BaseDirectory,
            "../../../../../src/GwsBusinessSuite.Web/wwwroot/js/wiki-block-editor.js"));
        var moduleSource = (await File.ReadAllTextAsync(scriptPath)).Replace("export function ", "function ", StringComparison.Ordinal)
            + "\nwindow.sentinelBlockEditor = { initialize, getBlocksJson, dispose };";
        await page.AddScriptTagAsync(new PageAddScriptTagOptions { Type = "module", Content = moduleSource });
        await page.WaitForFunctionAsync("() => Boolean(window.sentinelBlockEditor)");

        var blocksJson = WikiBlockJson.Serialize(
        [
            new WikiBlock(Guid.NewGuid(), WikiBlockTypes.Button, 0, [new WikiRichTextSpan("Send welcome")], new Dictionary<string, string>())
        ]);
        await page.EvaluateAsync(
            """
            json => {
                window.calls = [];
                window.opened = [];
                window.gwsPrompt = { confirm: () => Promise.resolve(true), ask: () => Promise.resolve(null) };
                window.open = url => { window.opened.push(url); return null; };
                window.sentinelBlockEditor.initialize(document.querySelector('#editor'), {
                    invokeMethodAsync: (method, ...args) => {
                        window.calls.push([method, ...args]);
                        if (method === 'ListButtonWorkflows') return Promise.resolve([{ id: 'wf-1', name: 'Welcome email' }]);
                        if (method === 'RunButtonWorkflow') return Promise.resolve('Done.');
                        return Promise.resolve([]);
                    }
                }, json);
            }
            """,
            blocksJson);

        var settings = page.Locator(".wiki-button-settings");
        // Link mode refuses a javascript: URL instead of opening it.
        await settings.Locator("input").FillAsync("javascript:alert(1)");
        await settings.Locator("button").ClickAsync();
        await Expect(settings.Locator(".wiki-button-status")).ToContainTextAsync("Enter a web address");
        (await page.EvaluateAsync<int>("() => window.opened.length")).Should().Be(0);

        await settings.Locator("select").First.SelectOptionAsync("workflow");
        var workflowSelect = settings.Locator("select").Nth(1);
        await workflowSelect.FocusAsync();
        await Expect(workflowSelect.Locator("option[value='wf-1']")).ToHaveCountAsync(1);
        await workflowSelect.SelectOptionAsync("wf-1");
        await settings.Locator("button").ClickAsync();
        await Expect(settings.Locator(".wiki-button-status")).ToHaveTextAsync("Done.");

        var run = await page.EvaluateAsync<JsonElement>("() => window.calls.find(call => call[0] === 'RunButtonWorkflow')");
        run[2].GetString().Should().Be("wf-1");
        var saved = WikiBlockJson.ParseBlocks(await page.EvaluateAsync<string>(
            "() => window.sentinelBlockEditor.getBlocksJson(document.querySelector('#editor'))")).Single();
        saved.Props.Should().Contain(new KeyValuePair<string, string>("action", "workflow"))
            .And.Contain(new KeyValuePair<string, string>("workflowId", "wf-1"))
            .And.Contain(new KeyValuePair<string, string>("workflowName", "Welcome email"));
    }

    [Fact]
    public async Task DateMention_ShouldSaveTheAbsoluteDate_ShowRelativeTextOnlyVisually_AndSetAReminder()
    {
        await using var page = await fixture.Browser.NewPageAsync();
        await page.RouteAsync("http://localhost/**", route => route.FulfillAsync(new()
        {
            Status = 200,
            ContentType = "text/html",
            Body = """<main class="sentinel-workspace"><div id="editor" class="wiki-block-editor"></div></main>"""
        }));
        await page.GotoAsync("http://localhost/editor");
        var root = Path.GetFullPath(Path.Combine(AppContext.BaseDirectory, "../../../../../src/GwsBusinessSuite.Web/wwwroot"));
        await page.AddStyleTagAsync(new() { Content = await File.ReadAllTextAsync(Path.Combine(root, "app.css")) });
        var moduleSource = (await File.ReadAllTextAsync(Path.Combine(root, "js/wiki-block-editor.js")))
            .Replace("export function ", "function ", StringComparison.Ordinal)
            + "\nwindow.sentinelBlockEditor = { initialize, getBlocksJson, dispose, revealBlock };";
        await page.AddScriptTagAsync(new PageAddScriptTagOptions { Type = "module", Content = moduleSource });
        await page.WaitForFunctionAsync("() => Boolean(window.sentinelBlockEditor)");

        // "Tomorrow" in the browser's own time zone, the way the server would offer it.
        var tomorrowValue = await page.EvaluateAsync<string>("""
            () => { const d = new Date(); d.setDate(d.getDate() + 1);
                    return `${d.getFullYear()}-${String(d.getMonth() + 1).padStart(2, '0')}-${String(d.getDate()).padStart(2, '0')}`; }
            """);
        var label = DateOnly.Parse(tomorrowValue).ToString("dd-MM-yy");
        await page.EvaluateAsync(
            """
            args => {
                window.calls = [];
                window.sentinelBlockEditor.initialize(document.querySelector('#editor'), {
                    invokeMethodAsync: (method, ...rest) => {
                        window.calls.push([method, ...rest]);
                        if (method === 'SearchMentionSuggestions') {
                            return Promise.resolve(rest[0].startsWith('tom')
                                ? [{ kind: 'date', value: args.value, label: args.label, description: 'Tomorrow' }]
                                : []);
                        }
                        if (method === 'GetDateReminder') return Promise.resolve({ state: 'none', message: 'Get a reminder at 09:00.', canRemind: true });
                        if (method === 'SetDateReminder') return Promise.resolve({ state: 'scheduled', message: 'Reminder set.', canRemind: false, reminderId: 'r1' });
                        return Promise.resolve([]);
                    }
                }, '[]');
            }
            """,
            new { value = tomorrowValue, label });

        var content = page.Locator(".wiki-block-content");
        await content.FillAsync("Ship it @tom");
        var mentionMenu = page.GetByRole(AriaRole.Listbox, new() { Name = "Mention a person, date, or database row" });
        await Expect(mentionMenu).ToContainTextAsync("Dates");
        await content.PressAsync("Enter");

        var chip = page.Locator("a.wiki-date-chip");
        await Expect(chip).ToHaveTextAsync(label);
        await Expect(chip).ToHaveAttributeAsync("data-relative", "tomorrow");
        var after = await chip.EvaluateAsync<string>("el => getComputedStyle(el, '::after').content");
        after.Should().Contain("tomorrow");

        // Saved: the absolute date and its value only - never "tomorrow" or the "@tom" query.
        var saved = (await EditorBlocksAsync(page)).Single();
        saved.RichText.Should().Contain(span => span.Text == label && span.Link == $"datemention:{tomorrowValue}");
        string.Concat(saved.RichText.Select(span => span.Text)).Should().NotContain("tomorrow").And.NotContain("@tom");

        // The chip opens the reminder panel; "Remind me" sends this block, value and label.
        await chip.ClickAsync();
        var panel = page.GetByRole(AriaRole.Dialog, new() { Name = "Date reminder" });
        await Expect(panel).ToContainTextAsync("Get a reminder at 09:00.");
        await panel.GetByRole(AriaRole.Button, new() { Name = "Remind me" }).ClickAsync();
        await Expect(panel).ToContainTextAsync("Reminder set.");
        await Expect(panel.GetByRole(AriaRole.Button, new() { Name = "Cancel reminder" })).ToBeVisibleAsync();
        var set = await page.EvaluateAsync<JsonElement>("() => window.calls.find(call => call[0] === 'SetDateReminder')");
        set[1].GetString().Should().Be(saved.Id.ToString());
        set[2].GetString().Should().Be(tomorrowValue);
        set[3].GetString().Should().Be(label);
        await page.Keyboard.PressAsync("Escape");
        await Expect(panel).ToHaveCountAsync(0);

        // Reloading the saved blocks brings the chip back with its relative text.
        var json = await page.EvaluateAsync<string>("() => window.sentinelBlockEditor.getBlocksJson(document.querySelector('#editor'))");
        await page.EvaluateAsync("json => window.sentinelBlockEditor.initialize(document.querySelector('#editor'), { invokeMethodAsync: () => Promise.resolve([]) }, json)", json);
        await Expect(page.Locator("a.wiki-date-chip")).ToHaveAttributeAsync("data-relative", "tomorrow");
        (await page.EvaluateAsync<bool>($"() => window.sentinelBlockEditor.revealBlock(document.querySelector('#editor'), '{saved.Id}')")).Should().BeTrue();
    }

    private static ILocatorAssertions Expect(ILocator locator) =>
        Assertions.Expect(locator);
}
