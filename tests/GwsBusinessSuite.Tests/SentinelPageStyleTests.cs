using System.Text.Json;
using FluentAssertions;
using GwsBusinessSuite.Application.Wiki;
using GwsBusinessSuite.Infrastructure.Data;
using GwsBusinessSuite.Infrastructure.Services;
using Microsoft.Data.Sqlite;
using Microsoft.EntityFrameworkCore;
using Microsoft.Playwright;

namespace GwsBusinessSuite.Tests;

// F-232 small text, F-235 hidden comment buttons, F-236 outline (03-12-26): page style settings
// that only the style menu changes - every other save leaves them alone. F-030: "Copy link to
// block" copies a link that brings the block into view.
[Collection("Playwright")]
public sealed class SentinelPageStyleTests(PlaywrightBrowserFixture fixture)
{
    [Fact]
    public async Task StyleSettings_ShouldPersist_AndSurviveSavesThatDontMentionThem()
    {
        await using var connection = new SqliteConnection("Data Source=:memory:");
        await connection.OpenAsync();
        await using var db = new ApplicationDbContext(new DbContextOptionsBuilder<ApplicationDbContext>().UseSqlite(connection).Options);
        await db.Database.EnsureCreatedAsync();
        var wiki = new WikiService(db);
        var page = await wiki.SavePageAsync(new WikiPageEditorModel { Title = "Notes", IsSmallText = true, ShowOutline = true, HideDiscussions = true }, "grant");
        page.IsSmallText.Should().BeTrue();

        // A save built from the page by another feature (no style values) keeps them.
        var saved = await wiki.SavePageAsync(new WikiPageEditorModel { WikiPageId = page.Id, Title = "Notes 2", Slug = page.Slug, ExpectedContentVersion = page.ContentVersion }, "grant");
        saved.IsSmallText.Should().BeTrue();
        saved.ShowOutline.Should().BeTrue();
        saved.HideDiscussions.Should().BeTrue();

        var off = await wiki.SavePageAsync(new WikiPageEditorModel { WikiPageId = page.Id, Title = "Notes 2", Slug = page.Slug, ExpectedContentVersion = saved.ContentVersion, ShowOutline = false }, "grant");
        off.ShowOutline.Should().BeFalse();
        off.IsSmallText.Should().BeTrue();
    }

    [Fact]
    public async Task CopyLinkToBlock_ShouldCopyTheBlocksLink_AndScrollToBlockShouldFlashIt()
    {
        await using var context = await fixture.Browser.NewContextAsync();
        await context.GrantPermissionsAsync(["clipboard-read", "clipboard-write"], new() { Origin = "http://localhost" });
        var page = await context.NewPageAsync();
        await page.RouteAsync("http://localhost/**", route => route.FulfillAsync(new()
        {
            Status = 200, ContentType = "text/html", Body = "<!doctype html><div id=\"editor\" class=\"wiki-block-editor\" style=\"margin-left:80px\"></div>"
        }));
        await page.GotoAsync("http://localhost/editor");
        var root = Path.GetFullPath(Path.Combine(AppContext.BaseDirectory, "../../../../../src/GwsBusinessSuite.Web/wwwroot"));
        var source = await File.ReadAllTextAsync(Path.Combine(root, "js/wiki-block-editor.js"));
        await page.AddScriptTagAsync(new() { Type = "module", Content = source.Replace("export function ", "function ", StringComparison.Ordinal)
            + "\nwindow.editor = { initialize, getBlocksJson, scrollToBlock };" });
        await page.WaitForFunctionAsync("() => Boolean(window.editor)");
        var block = new WikiBlock(Guid.NewGuid(), WikiBlockTypes.Paragraph, 0, [new WikiRichTextSpan("Decision")], new Dictionary<string, string>());
        await page.EvaluateAsync("""
            json => window.editor.initialize(document.querySelector('#editor'), {
                invokeMethodAsync: (name, id) => Promise.resolve(name === 'BlockLink' ? `http://localhost/admin/sentinel?page=p&block=${id}` : [])
            }, json)
            """, WikiBlockJson.Serialize([block]));

        var el = page.Locator(".wiki-block").First;
        await el.HoverAsync();
        await el.Locator(".wiki-block-handle").ClickAsync();
        await page.GetByRole(AriaRole.Menuitem, new() { Name = "Copy link to block" }).DispatchEventAsync("mousedown");
        await page.WaitForFunctionAsync("async () => (await navigator.clipboard.readText()).includes('block=')");
        (await page.EvaluateAsync<string>("() => navigator.clipboard.readText()")).Should().EndWith($"block={block.Id}");

        (await page.EvaluateAsync<bool>($"() => window.editor.scrollToBlock(document.querySelector('#editor'), '{block.Id}')")).Should().BeTrue();
        await Assertions.Expect(el).ToHaveClassAsync(new System.Text.RegularExpressions.Regex("wiki-block-flash"));
        (await page.EvaluateAsync<bool>("() => window.editor.scrollToBlock(document.querySelector('#editor'), 'nope')")).Should().BeFalse();
    }

    [Theory]
    [InlineData(390, 844, true)]
    [InlineData(1440, 900, false)]
    public async Task TheOutline_ShouldFloatBesideThePageOnADesktop_AndSitAboveItOnAPhone(int width, int height, bool phone)
    {
        await using var context = await fixture.Browser.NewContextAsync(new() { ViewportSize = new() { Width = width, Height = height }, HasTouch = phone, IsMobile = phone });
        var page = await context.NewPageAsync();
        var css = string.Concat(new[] { "app.css", "css/gws-responsive.css" }.Select(file =>
            File.ReadAllText(Path.Combine(AppContext.BaseDirectory, "../../../../../src/GwsBusinessSuite.Web/wwwroot", file))));
        await page.SetContentAsync("""
            <!doctype html><html><head><meta name="viewport" content="width=device-width, initial-scale=1"><style>*,*::before,*::after{box-sizing:border-box}</style></head><body style="margin:0">
            <div class="gws-main" style="container-type:inline-size;container-name:gws-main"><div class="sentinel-document-canvas is-small-text">
              <nav class="sentinel-outline"><div class="sentinel-outline-title">Outline</div>
                <button type="button" class="sentinel-outline-item level-1">Introduction to the plan</button>
                <button type="button" class="sentinel-outline-item level-2">A rather long second level heading that needs to truncate</button></nav>
              <div class="wiki-block-editor"><p id="text">Body text that flows beside the outline on a wide screen.</p></div>
            </div></div></body></html>
            """);
        await page.AddStyleTagAsync(new() { Content = css });
        var wide = await page.EvaluateAsync<string>("() => [...document.querySelectorAll('body *')].filter(el => el.getBoundingClientRect().right > document.documentElement.clientWidth + 1).map(el => el.className + ':' + Math.round(el.getBoundingClientRect().right)).join(', ')");
        (await page.EvaluateAsync<int>("() => document.documentElement.scrollWidth - document.documentElement.clientWidth")).Should().Be(0, wide);
        var outline = (await page.Locator(".sentinel-outline").BoundingBoxAsync())!;
        if (phone) outline.Width.Should().BeGreaterThan(width * 0.9f, "full width above the text on a phone");
        else outline.Width.Should().BeLessThan(260, "a narrow column beside the text on a desktop");
        (await page.Locator(".sentinel-outline-item").First.BoundingBoxAsync())!.Height.Should().BeGreaterThanOrEqualTo(phone ? 44 : 26);
    }
}
