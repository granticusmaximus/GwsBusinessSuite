using System.Text.Json;
using FluentAssertions;
using GwsBusinessSuite.Application.Wiki;
using GwsBusinessSuite.Domain.Entities;
using Microsoft.Playwright;

namespace GwsBusinessSuite.Tests;

// F-518..F-523 filter controls (03-12-26): a control on an embedded database narrows its rows.
// Shared values are saved with the block; "Just for me" keeps the value in this browser; values
// can be filter formulas (> 3); Reset clears it.
[Collection("Playwright")]
public sealed class WikiDatabaseControlBrowserTests(PlaywrightBrowserFixture fixture)
{
    [Fact]
    public async Task AFilterControl_ShouldNarrowRows_SaveSharedValues_AndKeepPersonalOnesLocal()
    {
        await using var page = await fixture.Browser.NewPageAsync();
        await page.RouteAsync("http://localhost/**", route => route.FulfillAsync(new()
        {
            Status = 200, ContentType = "text/html", Body = "<!doctype html><main class=\"sentinel-workspace\"><div id=\"editor\" class=\"wiki-block-editor\"></div></main>"
        }));
        await page.GotoAsync("http://localhost/editor");
        var root = Path.GetFullPath(Path.Combine(AppContext.BaseDirectory, "../../../../../src/GwsBusinessSuite.Web/wwwroot"));
        await page.AddStyleTagAsync(new() { Content = await File.ReadAllTextAsync(Path.Combine(root, "app.css")) });
        var source = await File.ReadAllTextAsync(Path.Combine(root, "js/wiki-block-editor.js"));
        await page.AddScriptTagAsync(new() { Type = "module", Content = source.Replace("export function ", "function ", StringComparison.Ordinal)
            + "\nwindow.editor = { initialize, getBlocksJson };" });
        await page.WaitForFunctionAsync("() => Boolean(window.editor)");

        var databaseId = Guid.NewGuid();
        var title = Guid.NewGuid();
        var points = Guid.NewGuid();
        var block = new WikiBlock(Guid.NewGuid(), WikiBlockTypes.InlineDatabase, 0, [],
            new Dictionary<string, string> { ["databaseId"] = databaseId.ToString(), ["databaseTitle"] = "Tasks" });
        WikiInlineDatabaseRow Row(string name, string value) => new(Guid.NewGuid(), [new(title, name), new(points, value)]);
        var snapshot = new WikiInlineDatabaseSnapshot(databaseId, "Tasks", "▤",
            [new WikiInlineDatabaseProperty(title, "Name", WikiDatabasePropertyTypes.Title, false, []), new WikiInlineDatabaseProperty(points, "Points", WikiDatabasePropertyTypes.Number, false, [])],
            [Row("Write docs", "2"), Row("Ship app", "5"), Row("Fix bug", "8")])
        {
            Views = [new WikiInlineDatabaseView(Guid.NewGuid(), "Table", WikiDatabaseViewTypes.Table, null)]
        };
        var payload = JsonSerializer.Serialize(new { blockJson = WikiBlockJson.Serialize([block]), snapshot }, new JsonSerializerOptions { PropertyNamingPolicy = JsonNamingPolicy.CamelCase });
        await page.EvaluateAsync("""
            payloadJson => {
                const payload = JSON.parse(payloadJson);
                localStorage.clear();
                window.editor.initialize(document.querySelector('#editor'),
                    { invokeMethodAsync: method => Promise.resolve(method === 'GetInlineDatabase' ? payload.snapshot : null) }, payload.blockJson);
            }
            """, payload);

        var rows = page.Locator(".wiki-inline-database-table tbody tr");
        await Assertions.Expect(rows).ToHaveCountAsync(3);
        await page.Locator(".wiki-db-control-add").ClickAsync();
        await page.Locator(".wiki-db-control-bar select").SelectOptionAsync(points.ToString());
        await page.Locator(".wiki-db-control-bar input.form-control").FillAsync("> 3");
        await Assertions.Expect(rows).ToHaveCountAsync(2);

        var saved = WikiBlockJson.ParseBlocks(await page.EvaluateAsync<string>("() => window.editor.getBlocksJson(document.querySelector('#editor'))"))[0];
        saved.Props["control"].Should().Contain("> 3", "a shared control's value is saved with the page");

        await page.Locator(".wiki-db-control-personal input").CheckAsync();
        await page.Locator(".wiki-db-control-bar input.form-control").FillAsync("8");
        await Assertions.Expect(rows).ToHaveCountAsync(1);
        var personal = WikiBlockJson.ParseBlocks(await page.EvaluateAsync<string>("() => window.editor.getBlocksJson(document.querySelector('#editor'))"))[0];
        personal.Props["control"].Should().NotContain("\"value\":\"8\"", "a personal value stays in this browser");

        await page.Locator(".wiki-db-control-bar button", new() { HasText = "Reset" }).ClickAsync();
        await Assertions.Expect(rows).ToHaveCountAsync(3);
    }
}
