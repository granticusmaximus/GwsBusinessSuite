using System.Text.Json.Nodes;
using FluentAssertions;
using GwsBusinessSuite.Application.Wiki;
using GwsBusinessSuite.Domain.Entities;

namespace GwsBusinessSuite.Tests;

// F-426 mind map view and F-427..F-429 / F-084 workload view (03-12-26).
public sealed class WikiDatabaseMindMapAndWorkloadTests
{
    private static readonly WikiDatabaseProperty Title = new() { Id = Guid.NewGuid(), Name = "Name", Type = WikiDatabasePropertyTypes.Title, ConfigJson = "{}" };
    private static readonly WikiDatabaseProperty Stage = new()
    {
        Id = Guid.NewGuid(), Name = "Stage", Type = WikiDatabasePropertyTypes.Select,
        ConfigJson = WikiDatabasePropertyConfig.Serialize([new WikiDatabasePropertyOption("now", "Now", "#2563eb"), new WikiDatabasePropertyOption("later", "Later", "#78716c")])
    };
    private static readonly WikiDatabaseProperty Who = new() { Id = Guid.NewGuid(), Name = "Owner", Type = WikiDatabasePropertyTypes.Person, ConfigJson = "{}" };
    private static readonly WikiDatabaseProperty When = new() { Id = Guid.NewGuid(), Name = "When", Type = WikiDatabasePropertyTypes.Date, ConfigJson = "{}" };
    private static readonly WikiDatabaseProperty Until = new() { Id = Guid.NewGuid(), Name = "Until", Type = WikiDatabasePropertyTypes.Date, ConfigJson = "{}" };
    private static readonly WikiDatabaseProperty Points = new() { Id = Guid.NewGuid(), Name = "Estimate", Type = WikiDatabasePropertyTypes.Number, ConfigJson = "{}" };

    private static WikiDatabaseRow Row(string title, string? stage = null, Guid? parent = null, string[]? who = null, string? when = null, string? until = null, decimal? points = null)
    {
        var values = new JsonObject { [Title.Id.ToString()] = title };
        if (stage is not null) values[Stage.Id.ToString()] = stage;
        if (who is not null) values[Who.Id.ToString()] = new JsonArray(who.Select(w => (JsonNode?)w).ToArray());
        if (when is not null) values[When.Id.ToString()] = when;
        if (until is not null) values[Until.Id.ToString()] = until;
        if (points is not null) values[Points.Id.ToString()] = points;
        return new WikiDatabaseRow { Id = Guid.NewGuid(), WikiDatabaseId = Guid.Empty, CreatedBy = "grant", ParentRowId = parent, PropertyValuesJson = values.ToJsonString() };
    }

    [Fact]
    public void MindMap_ShouldBranchByTheGroupProperty_AndNestSubItems()
    {
        var launch = Row("Launch", "now");
        var docs = Row("Docs", parent: launch.Id);
        var later = Row("Mobile app", "later");
        var loose = Row("Idea");

        var tree = WikiDatabaseViewLogic.BuildMindMap("Roadmap", [launch, docs, later, loose], Title, Stage);

        tree.Label.Should().Be("Roadmap");
        tree.Children.Select(branch => branch.Label).Should().Equal("Now", "Later", "No Stage");
        tree.Children[0].Children.Single().Children.Single().Label.Should().Be("Docs");
        WikiDatabaseViewLogic.BuildMindMap("Roadmap", [launch, docs], Title, null).Children.Single().RowId.Should().Be(launch.Id);
    }

    [Fact]
    public void Workload_ShouldSpreadEstimatesAcrossDays_AndFlagOverCapacity()
    {
        var from = new DateOnly(2026, 12, 7);
        var rows = new[]
        {
            Row("Big job", who: ["ann"], when: "2026-12-07", until: "2026-12-08", points: 8),
            Row("Small job", who: ["ann", "bea"], when: "2026-12-07", points: 3),
            Row("Nobody's", when: "2026-12-07"),
            Row("Undated", who: ["ann"])
        };

        var load = WikiDatabaseViewLogic.BuildWorkload(rows, Who, When, Until, Points, from, 7, 5);

        load.Days.Should().HaveCount(7);
        load.UnassignedItems.Should().Be(1);
        var ann = load.People.Single(person => person.Username == "ann");
        ann.Days[0].Should().Match<WikiDatabaseWorkloadCell>(cell => cell.Count == 2 && cell.Points == 7 && cell.OverCapacity);
        ann.Days[1].Should().Match<WikiDatabaseWorkloadCell>(cell => cell.Count == 1 && cell.Points == 4 && !cell.OverCapacity);
        load.People.Single(person => person.Username == "bea").Days[0].Points.Should().Be(3);
        WikiDatabaseViewLogic.BuildWorkload(rows, Who, When, null, null, from, 7, null).People.Single(p => p.Username == "ann").Days[0].Points.Should().Be(2, "without an estimate each item counts one");
    }
}
