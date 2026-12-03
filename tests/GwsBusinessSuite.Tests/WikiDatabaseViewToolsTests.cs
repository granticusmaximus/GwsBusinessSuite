using System.Text.Json.Nodes;
using FluentAssertions;
using GwsBusinessSuite.Application.Wiki;
using GwsBusinessSuite.Domain.Entities;
using GwsBusinessSuite.Infrastructure.Data;
using GwsBusinessSuite.Infrastructure.Services;
using Microsoft.Data.Sqlite;
using Microsoft.EntityFrameworkCore;

namespace GwsBusinessSuite.Tests;

// F-268 quick filters, F-434 Me mode, F-543/F-544 bulk trash and duplicate, F-270/F-081 table
// options (03-12-26).
public sealed class WikiDatabaseViewToolsTests
{
    private static WikiDatabaseProperty Prop(string type, string name = "P") => new() { Id = Guid.NewGuid(), Name = name, Type = type, ConfigJson = "{}" };

    [Fact]
    public void QuickFilters_ShouldNarrowBySelectionsAndMe_WithoutTouchingTheView()
    {
        var stage = Prop(WikiDatabasePropertyTypes.Select);
        var owner = Prop(WikiDatabasePropertyTypes.Person);
        var done = Prop(WikiDatabasePropertyTypes.Checkbox);
        WikiDatabaseRow Row(string stageOption, string[] people, bool isDone, string createdBy = "grant") => new()
        {
            WikiDatabaseId = Guid.NewGuid(), CreatedBy = createdBy,
            PropertyValuesJson = new JsonObject
            {
                [stage.Id.ToString()] = stageOption,
                [owner.Id.ToString()] = new JsonArray(people.Select(p => (JsonNode?)p).ToArray()),
                [done.Id.ToString()] = isDone
            }.ToJsonString()
        };
        var rows = new[] { Row("a", ["Ann"], false), Row("b", ["bea", "ann"], true), Row("a", ["bea"], true) };
        var properties = new[] { stage, owner, done };

        WikiDatabaseViewLogic.ApplyQuickFilters(rows, properties, new Dictionary<Guid, string> { [stage.Id] = "a" }, null).Should().HaveCount(2);
        WikiDatabaseViewLogic.ApplyQuickFilters(rows, properties, new Dictionary<Guid, string> { [done.Id] = "true" }, "ANN").Should().ContainSingle()
            .Which.Should().BeSameAs(rows[1], "Me matches any Person property, ignoring case");
        WikiDatabaseViewLogic.ApplyQuickFilters(rows, properties, new Dictionary<Guid, string> { [owner.Id] = "bea", [stage.Id] = "" }, null).Should().HaveCount(2);

        // With no Person property, Me means the rows I made.
        var plain = new[] { Row("a", [], false, "grant"), Row("a", [], false, "ann") };
        WikiDatabaseViewLogic.ApplyQuickFilters(plain, [stage], new Dictionary<Guid, string>(), "grant").Should().ContainSingle()
            .Which.CreatedBy.Should().Be("grant");
        WikiDatabaseViewLogic.IsQuickFilterable(Prop(WikiDatabasePropertyTypes.Text)).Should().BeFalse();
    }

    [Fact]
    public void TableOptions_ShouldRoundTrip()
    {
        var back = WikiDatabaseViewConfigJson.Parse(WikiDatabaseViewConfigJson.Serialize(WikiDatabaseViewConfig.Empty with { WrapCells = true, FreezeFirstColumn = true }));
        back.WrapCells.Should().BeTrue();
        back.FreezeFirstColumn.Should().BeTrue();
    }

    [Fact]
    public async Task DuplicateRows_ShouldCopyValuesAndBody_ButLetAutomaticValuesStartFresh()
    {
        await using var connection = new SqliteConnection("Data Source=:memory:");
        await connection.OpenAsync();
        await using var db = new ApplicationDbContext(new DbContextOptionsBuilder<ApplicationDbContext>().UseSqlite(connection).Options);
        await db.Database.EnsureCreatedAsync();
        var service = new WikiDatabaseService(db);
        var database = await service.CreateDatabaseAsync("Tasks", null, "grant");
        var title = (await service.GetDatabaseAsync(database.Id))!.Properties.Single(p => p.Type == WikiDatabasePropertyTypes.Title);
        var points = await service.SavePropertyAsync(database.Id, new WikiDatabasePropertyEditor { Name = "Points", Type = WikiDatabasePropertyTypes.Number }, "grant");
        var id = await service.SavePropertyAsync(database.Id, new WikiDatabasePropertyEditor { Name = "ID", Type = WikiDatabasePropertyTypes.UniqueId }, "grant");
        var row = await service.SaveRowAsync(database.Id, new WikiDatabaseRowEditor
        {
            BlocksJson = "[]", Icon = "⭐",
            Values = new Dictionary<string, JsonNode?> { [title.Id.ToString()] = "Write docs", [points.Id.ToString()] = 3m }
        }, "grant");

        (await service.DuplicateRowsAsync(database.Id, [row.Id], "ann")).Should().Be(1);

        var rows = (await service.GetDatabaseAsync(database.Id))!.Rows.Where(r => r.TrashedAt == null).ToList();
        rows.Should().HaveCount(2);
        var copy = rows.Single(r => r.Id != row.Id);
        var values = WikiPropertyValues.ParseObject(copy.PropertyValuesJson);
        WikiPropertyValues.GetText(values, title.Id).Should().Be("Write docs");
        WikiPropertyValues.GetNumber(values, points.Id).Should().Be(3m);
        copy.Icon.Should().Be("⭐");
        copy.CreatedBy.Should().Be("ann");
        WikiPropertyValues.GetNumber(values, id.Id).Should().NotBe(WikiPropertyValues.GetNumber(WikiPropertyValues.ParseObject(row.PropertyValuesJson), id.Id),
            "a unique ID is never copied");
        (await service.DuplicateRowsAsync(database.Id, [], "ann")).Should().Be(0);
    }
}
