using System.Text.Json;
using FluentAssertions;
using GwsBusinessSuite.Application.Wiki;
using GwsBusinessSuite.Domain.Entities;
using GwsBusinessSuite.Infrastructure.Data;
using GwsBusinessSuite.Infrastructure.Services;
using Microsoft.Data.Sqlite;
using Microsoft.EntityFrameworkCore;
using Microsoft.Playwright;

namespace GwsBusinessSuite.Tests;

// F-556 convert blocks into a database (03-12-26): a run of list items or to-dos becomes a database
// under the page, one row per line; to-dos keep their done state in a Done checkbox.
[Collection("Playwright")]
public sealed class SentinelBlocksToDatabaseTests(PlaywrightBrowserFixture fixture)
{
    [Fact]
    public async Task Convert_ShouldMakeOneRowPerLine_UnderThePage_KeepingDoneStates()
    {
        await using var connection = new SqliteConnection("Data Source=:memory:");
        await connection.OpenAsync();
        await using var db = new ApplicationDbContext(new DbContextOptionsBuilder<ApplicationDbContext>().UseSqlite(connection).Options);
        await db.Database.EnsureCreatedAsync();
        var page = await new WikiService(db).SavePageAsync(new WikiPageEditorModel { Title = "Launch" }, "grant");
        var databases = new WikiDatabaseService(db);

        var database = await SentinelBlocksToDatabase.ConvertAsync(databases, page.Id, "Checklist",
            [new("Book venue", true), new("  ", false), new("Send invites", false)], "grant");

        database.ParentWikiPageId.Should().Be(page.Id);
        database.Title.Should().Be("Checklist");
        var loaded = (await databases.GetDatabaseAsync(database.Id))!;
        var title = loaded.Properties.Single(property => property.Type == WikiDatabasePropertyTypes.Title).Id.ToString();
        var done = loaded.Properties.Single(property => property.Name == "Done").Id.ToString();
        var rows = loaded.Rows.Select(row => JsonDocument.Parse(row.PropertyValuesJson).RootElement).ToList();
        rows.Select(row => row.GetProperty(title).GetString()).Should().BeEquivalentTo("Book venue", "Send invites");
        rows.Single(row => row.GetProperty(title).GetString() == "Book venue").GetProperty(done).GetBoolean().Should().BeTrue();

        await FluentActions.Invoking(() => SentinelBlocksToDatabase.ConvertAsync(databases, page.Id, null, [new(" ", null)], "grant"))
            .Should().ThrowAsync<ArgumentException>();
    }

    [Fact]
    public async Task TheBlockMenu_ShouldTurnAListIntoADatabaseBlock()
    {
        await using var page = await fixture.Browser.NewPageAsync();
        await page.RouteAsync("http://localhost/**", route => route.FulfillAsync(new()
        {
            Status = 200, ContentType = "text/html",
            Body = "<!doctype html><div id=\"editor\" class=\"wiki-block-editor\" style=\"margin-left:80px\"></div>"
        }));
        await page.GotoAsync("http://localhost/editor");
        var root = Path.GetFullPath(Path.Combine(AppContext.BaseDirectory, "../../../../../src/GwsBusinessSuite.Web/wwwroot"));
        var source = await File.ReadAllTextAsync(Path.Combine(root, "js/wiki-block-editor.js"));
        await page.AddScriptTagAsync(new() { Type = "module", Content = source.Replace("export function ", "function ", StringComparison.Ordinal)
            + "\nwindow.editor = { initialize, getBlocksJson };" });
        await page.WaitForFunctionAsync("() => Boolean(window.editor)");
        var heading = new WikiBlock(Guid.NewGuid(), WikiBlockTypes.Heading2, 0, [new WikiRichTextSpan("Tasks")], new Dictionary<string, string>());
        WikiBlock Todo(string text, bool done) => new(Guid.NewGuid(), WikiBlockTypes.ToDo, 0, [new WikiRichTextSpan(text)], new Dictionary<string, string> { ["checked"] = done ? "true" : "false" });
        var json = WikiBlockJson.Serialize([heading, Todo("Book venue", true), Todo("Send invites", false)]);
        await page.EvaluateAsync("""
            json => {
                window.calls = [];
                window.editor.initialize(document.querySelector('#editor'), { invokeMethodAsync: (name, ...args) => {
                    window.calls.push([name, ...args]);
                    return Promise.resolve(name === 'ConvertBlocksToDatabase' ? { id: '55555555-5555-4555-8555-555555555555', title: 'Tasks', icon: '' } : []);
                } }, json);
            }
            """, json);

        var second = page.Locator(".wiki-block").Nth(2);
        await second.HoverAsync();
        await second.Locator(".wiki-block-handle").ClickAsync();
        await page.GetByRole(AriaRole.Menuitem, new() { Name = "Turn into database" }).DispatchEventAsync("mousedown");
        await page.WaitForFunctionAsync("() => window.calls.some(call => call[0] === 'ConvertBlocksToDatabase')");

        var call = await page.EvaluateAsync<JsonElement>("() => window.calls.find(call => call[0] === 'ConvertBlocksToDatabase')");
        call[1].GetString().Should().Be("Tasks", "the heading above names the database");
        call[2].GetArrayLength().Should().Be(2, "the whole run of to-dos, not just the clicked one");
        call[2][0].GetProperty("done").GetBoolean().Should().BeTrue();
        await page.WaitForFunctionAsync("() => !!document.querySelector('.wiki-block[data-block-type=\"inline_database\"]')");
        var blocks = WikiBlockJson.ParseBlocks(await page.EvaluateAsync<string>("() => window.editor.getBlocksJson(document.querySelector('#editor'))"));
        blocks.Select(block => block.Type).Should().Equal(WikiBlockTypes.Heading2, WikiBlockTypes.InlineDatabase);
        blocks[1].Props["databaseId"].Should().Be("55555555-5555-4555-8555-555555555555");
    }
}
