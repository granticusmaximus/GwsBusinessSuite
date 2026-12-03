using FluentAssertions;
using GwsBusinessSuite.Application.Wiki;
using Microsoft.Playwright;

namespace GwsBusinessSuite.Tests;

// F-224 emoji picker (03-12-26): one list of emoji with names and keywords, searched by the page
// icon picker and by ":name" in the editor.
[Collection("Playwright")]
public sealed class SentinelEmojiTests(PlaywrightBrowserFixture fixture)
{
    [Fact]
    public void Search_ShouldRankNamePrefixesFirst_AndFindByKeyword()
    {
        SentinelEmojis.All.Should().HaveCountGreaterThan(400);
        SentinelEmojis.All.Select(item => item.Emoji).Should().OnlyHaveUniqueItems();
        SentinelEmojis.Search("rock")[0].Emoji.Should().Be("🤘", "the exact name ranks first");
        SentinelEmojis.Search("rocke")[0].Emoji.Should().Be("🚀");
        SentinelEmojis.Search(":tada").Should().Contain(item => item.Emoji == "🎉", "a keyword finds it, and a leading colon is ignored");
        SentinelEmojis.Search("zzzzqq").Should().BeEmpty();
        SentinelEmojis.Search("").Should().HaveCount(40);
    }

    [Fact]
    public async Task TypingColonName_ShouldOfferEmoji_AndInsertTheChosenOne()
    {
        await using var page = await fixture.Browser.NewPageAsync();
        await page.RouteAsync("http://localhost/**", route => route.Request.Url.EndsWith("/admin/api/sentinel/emoji", StringComparison.Ordinal)
            ? route.FulfillAsync(new() { Status = 200, ContentType = "application/json",
                Body = System.Text.Json.JsonSerializer.Serialize(SentinelEmojis.All.Select(item => new { emoji = item.Emoji, name = item.Name, keywords = item.Keywords, category = item.Category })) })
            : route.FulfillAsync(new() { Status = 200, ContentType = "text/html", Body = "<!doctype html><main class=\"sentinel-workspace\"><div id=\"editor\" class=\"wiki-block-editor\"></div></main>" }));
        await page.GotoAsync("http://localhost/editor");
        var root = Path.GetFullPath(Path.Combine(AppContext.BaseDirectory, "../../../../../src/GwsBusinessSuite.Web/wwwroot"));
        var source = await File.ReadAllTextAsync(Path.Combine(root, "js/wiki-block-editor.js"));
        await page.AddScriptTagAsync(new() { Type = "module", Content = source.Replace("export function ", "function ", StringComparison.Ordinal)
            + "\nwindow.editor = { initialize, getBlocksJson };" });
        await page.WaitForFunctionAsync("() => Boolean(window.editor)");
        await page.EvaluateAsync("() => window.editor.initialize(document.querySelector('#editor'), { invokeMethodAsync: () => Promise.resolve([]) }, '[]')");

        await page.Locator(".wiki-block-content").First.ClickAsync();
        await page.Keyboard.TypeAsync("Launch :rocke");
        var first = page.Locator(".wiki-slash-menu .wiki-editor-menu-item").First;
        await Assertions.Expect(first).ToContainTextAsync("rocket");
        await page.Keyboard.PressAsync("Enter");

        var text = WikiBlockJson.ParseBlocks(await page.EvaluateAsync<string>("() => window.editor.getBlocksJson(document.querySelector('#editor'))"))[0].PlainText;
        text.Should().Be("Launch 🚀");
    }
}
