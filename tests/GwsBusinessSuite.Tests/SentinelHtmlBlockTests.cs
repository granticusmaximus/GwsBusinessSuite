using FluentAssertions;
using GwsBusinessSuite.Application.Wiki;
using Microsoft.Playwright;

namespace GwsBusinessSuite.Tests;

// F-205 custom HTML blocks (03-12-26): the author's markup never runs in Sentinel's own pages. It
// is served as its own document under a sandboxing CSP (opaque origin, no network), and left out
// of exports and public shares.
[Collection("Playwright")]
public sealed class SentinelHtmlBlockTests(PlaywrightBrowserFixture fixture)
{
    private static WikiBlock HtmlBlock(string html) =>
        new(Guid.NewGuid(), WikiBlockTypes.Html, 0, [], new Dictionary<string, string> { ["html"] = html });

    [Fact]
    public void ThePolicy_ShouldSandboxTheDocument_WithoutSameOriginOrNetwork()
    {
        var policy = SentinelHtmlBlocks.ContentSecurityPolicy;
        policy.Should().StartWith("sandbox allow-scripts").And.NotContain("allow-same-origin").And.NotContain("allow-top-navigation");
        policy.Should().Contain("connect-src 'none'").And.Contain("form-action 'none'").And.Contain("frame-ancestors 'self'");
    }

    [Fact]
    public void Find_ShouldReturnOnlyAnHtmlBlocksMarkup_AndExportsShouldLeaveItOut()
    {
        var block = HtmlBlock("<b id=x>Hi</b><script>alert(1)</script>");
        var text = new WikiBlock(Guid.NewGuid(), WikiBlockTypes.Paragraph, 0, [new WikiRichTextSpan("plain")], new Dictionary<string, string>());
        SentinelHtmlBlocks.Find([text, block], block.Id).Should().Contain("<script>");
        SentinelHtmlBlocks.Find([text, block], text.Id).Should().BeNull("only an HTML block serves markup");
        SentinelHtmlBlocks.Find([text], Guid.NewGuid()).Should().BeNull();
        SentinelHtmlBlocks.Url(Guid.Empty, block.Id, "a").Should().NotBe(SentinelHtmlBlocks.Url(Guid.Empty, block.Id, "b"), "an edit changes the URL");
        SentinelHtmlBlocks.Document(new string('x', 60_000)).Length.Should().BeLessThan(51_000);

        WikiBlockHtmlRenderer.RenderPage([block]).Should().NotContain("<script>").And.NotContain("Hi</b>");
        WikiMarkdownExporter.ExportPage("Page", [block]).Should().NotContain("<script>").And.Contain("Custom HTML");
    }

    [Fact]
    public async Task TheFramedDocument_ShouldRunItsScript_ButNotReachTheParentOrItsCookies()
    {
        await using var context = await fixture.Browser.NewContextAsync();
        var page = await context.NewPageAsync();
        const string frameUrl = "http://localhost/admin/sentinel/html-block/a/b";
        var html = """
            <div id="out">waiting</div>
            <script>
              const out = [];
              out.push('ran');
              try { out.push('parent:' + parent.document.title); } catch { out.push('parent:blocked'); }
              try { out.push('cookie:' + document.cookie); } catch { out.push('cookie:blocked'); }
              try { localStorage.setItem('x', '1'); out.push('storage:open'); } catch { out.push('storage:blocked'); }
              document.getElementById('out').textContent = out.join('|');
            </script>
            """;
        await page.RouteAsync("http://localhost/**", async route =>
        {
            if (route.Request.Url.StartsWith(frameUrl, StringComparison.Ordinal))
            {
                await route.FulfillAsync(new()
                {
                    Status = 200, ContentType = "text/html; charset=utf-8", Body = SentinelHtmlBlocks.Document(html),
                    Headers = new Dictionary<string, string> { ["Content-Security-Policy"] = SentinelHtmlBlocks.ContentSecurityPolicy }
                });
                return;
            }
            await route.FulfillAsync(new() { Status = 200, ContentType = "text/html", Body = $"<!doctype html><title>Secret page</title><iframe id=f sandbox=\"allow-scripts allow-popups\" src=\"{frameUrl}\"></iframe>" });
        });
        await page.GotoAsync("http://localhost/admin/sentinel");
        await page.EvaluateAsync("() => { document.cookie = 'session=secret; path=/'; }");
        await page.ReloadAsync();

        var frame = page.FrameByUrl(url => url.StartsWith(frameUrl, StringComparison.Ordinal))!;
        await frame.WaitForFunctionAsync("() => document.getElementById('out').textContent !== 'waiting'");
        var result = await frame.Locator("#out").InnerTextAsync();
        result.Should().StartWith("ran", "the author's own script runs");
        result.Should().Contain("parent:blocked").And.Contain("cookie:blocked").And.Contain("storage:blocked");
        result.Should().NotContain("secret").And.NotContain("Secret page");
    }

    [Fact]
    public async Task TheEditor_ShouldSaveTheSource_AndFrameTheServersDocument()
    {
        await using var page = await fixture.Browser.NewPageAsync();
        await page.RouteAsync("http://localhost/**", route => route.FulfillAsync(new()
        {
            Status = 200, ContentType = "text/html",
            Body = route.Request.Url.Contains("/html-block/") ? "<!doctype html><p id=framed>framed</p>"
                : "<!doctype html><main class=\"sentinel-workspace\"><div id=\"editor\" class=\"wiki-block-editor\"></div></main>"
        }));
        await page.GotoAsync("http://localhost/editor");
        var root = Path.GetFullPath(Path.Combine(AppContext.BaseDirectory, "../../../../../src/GwsBusinessSuite.Web/wwwroot"));
        var source = await File.ReadAllTextAsync(Path.Combine(root, "js/wiki-block-editor.js"));
        await page.AddScriptTagAsync(new() { Type = "module", Content = source.Replace("export function ", "function ", StringComparison.Ordinal)
            + "\nwindow.editor = { initialize, getBlocksJson };" });
        await page.WaitForFunctionAsync("() => Boolean(window.editor)");
        await page.EvaluateAsync("""
            () => window.editor.initialize(document.querySelector('#editor'), {
                invokeMethodAsync: (method, blockId, html) => Promise.resolve(method === 'HtmlBlockFrameUrl'
                    ? `http://localhost/admin/sentinel/html-block/p/${blockId}?v=${html.length}` : [])
            }, '[]')
            """);

        await page.Locator(".wiki-block-content").First.ClickAsync();
        await page.Keyboard.TypeAsync("/custom");
        await page.Locator(".wiki-editor-menu-item:has(.wiki-editor-menu-label:text-is(\"Custom HTML\"))").ClickAsync(new() { Force = true });
        var textarea = page.Locator(".wiki-html-block-source");
        await textarea.FillAsync("<b>Hello</b>");
        await page.Locator(".wiki-html-block-bar button", new() { HasText = "Done" }).ClickAsync();

        var frame = page.Locator(".wiki-html-block-frame");
        await Assertions.Expect(frame).ToHaveAttributeAsync("sandbox", "allow-scripts allow-popups");
        await Assertions.Expect(frame).ToHaveAttributeAsync("src", new System.Text.RegularExpressions.Regex("/admin/sentinel/html-block/p/.+\\?v=12$"));
        var blocks = WikiBlockJson.ParseBlocks(await page.EvaluateAsync<string>("() => window.editor.getBlocksJson(document.querySelector('#editor'))"));
        blocks.Should().ContainSingle(block => block.Type == WikiBlockTypes.Html).Which.Props["html"].Should().Be("<b>Hello</b>");
        (await page.Locator("#editor b").CountAsync()).Should().Be(0, "the markup never becomes part of Sentinel's own page");
    }
}
