using System.Text.Json.Nodes;
using FluentAssertions;
using GwsBusinessSuite.Application.Wiki;
using GwsBusinessSuite.Domain.Entities;
using GwsBusinessSuite.Infrastructure.Data;
using GwsBusinessSuite.Infrastructure.Services;
using Microsoft.Data.Sqlite;
using Microsoft.EntityFrameworkCore;

namespace GwsBusinessSuite.Tests;

// F-435..F-440 public views (03-12-26): a shared database shows in the layout of the chosen view,
// with that view's filters, and never shows trashed rows.
public sealed class SentinelPublicDatabaseViewTests
{
    [Fact]
    public async Task Build_ShouldLayOutBoardAndTimelineViews_WithTheirFilters()
    {
        await using var connection = new SqliteConnection("Data Source=:memory:");
        await connection.OpenAsync();
        await using var db = new ApplicationDbContext(new DbContextOptionsBuilder<ApplicationDbContext>().UseSqlite(connection).Options);
        await db.Database.EnsureCreatedAsync();
        var service = new WikiDatabaseService(db);
        var database = await service.CreateDatabaseAsync("Roadmap", null, "grant");
        var title = (await service.GetDatabaseAsync(database.Id))!.Properties.Single(p => p.Type == WikiDatabasePropertyTypes.Title);
        var todo = new WikiDatabasePropertyOption("todo", "To do", "#2563eb");
        var done = new WikiDatabasePropertyOption("done", "Done", "#15803d");
        var status = await service.SavePropertyAsync(database.Id, new WikiDatabasePropertyEditor { Name = "Status", Type = WikiDatabasePropertyTypes.Select, Options = [todo, done] }, "grant");
        var when = await service.SavePropertyAsync(database.Id, new WikiDatabasePropertyEditor { Name = "When", Type = WikiDatabasePropertyTypes.Date }, "grant");
        async Task<WikiDatabaseRow> Row(string name, string option, string date) => await service.SaveRowAsync(database.Id, new WikiDatabaseRowEditor
        {
            Values = new Dictionary<string, JsonNode?> { [title.Id.ToString()] = name, [status.Id.ToString()] = option, [when.Id.ToString()] = date }
        }, "grant");
        await Row("Design", "done", "2026-12-01");
        await Row("Build", "todo", "2026-12-10");
        var gone = await Row("Dropped", "todo", "2026-12-05");
        await service.TrashRowAsync(database.Id, gone.Id, "grant");

        var board = await service.SaveViewAsync(database.Id, null, "Board", WikiDatabaseViewTypes.Board,
            WikiDatabaseViewConfig.Empty with { GroupByPropertyId = status.Id.ToString() }, "grant");
        var timeline = await service.SaveViewAsync(database.Id, null, "Plan", WikiDatabaseViewTypes.Timeline,
            WikiDatabaseViewConfig.Empty with { GroupByPropertyId = when.Id.ToString(), Filters = [new WikiDatabaseFilter(status.Id.ToString(), "equals", "todo")] }, "grant");
        var loaded = (await service.GetDatabaseAsync(database.Id))!;

        var boardModel = SentinelPublicDatabaseView.Build(loaded, board.Id);
        boardModel.Layout.Should().Be(SentinelPublicDatabaseView.Board);
        boardModel.Groups.Select(group => (group.Label, group.Cards.Count)).Should().Equal(("To do", 1), ("Done", 1));
        boardModel.Cards.Should().NotContain(card => card.Title == "Dropped");

        var plan = SentinelPublicDatabaseView.Build(loaded, timeline.Id);
        plan.Layout.Should().Be(SentinelPublicDatabaseView.Timeline);
        plan.Cards.Select(card => card.Title).Should().Equal("Build");
        SentinelPublicDatabaseView.Build(loaded, Guid.NewGuid()).Active.Should().NotBeNull("an unknown view falls back to the first");

        var bar = SentinelPublicDatabaseView.Bar(new SentinelPublicDatabaseView.Card(Guid.Empty, "x", [], new DateTimeOffset(2026, 12, 6, 0, 0, 0, TimeSpan.Zero), new DateTimeOffset(2026, 12, 10, 0, 0, 0, TimeSpan.Zero)),
            new DateTimeOffset(2026, 12, 1, 0, 0, 0, TimeSpan.Zero), new DateTimeOffset(2026, 12, 10, 0, 0, 0, TimeSpan.Zero));
        bar.Left.Should().BeApproximately(50, 0.1);
        bar.Width.Should().BeApproximately(50, 0.1);
    }
}
