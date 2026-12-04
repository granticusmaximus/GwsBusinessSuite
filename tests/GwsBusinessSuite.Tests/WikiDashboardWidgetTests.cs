using System.Text.Json.Nodes;
using FluentAssertions;
using GwsBusinessSuite.Application.Wiki;
using GwsBusinessSuite.Domain.Entities;

namespace GwsBusinessSuite.Tests;

// F-275 / F-276 dashboard widgets and F-104 milestones (03-12-26).
public sealed class WikiDashboardWidgetTests
{
    [Fact]
    public void Widgets_ShouldDuplicateWithANewId_AndCountOnlyMatchingRows()
    {
        var stage = new WikiDatabaseProperty { Id = Guid.NewGuid(), Name = "Stage", Type = WikiDatabasePropertyTypes.Select, ConfigJson = "{}" };
        var milestone = new WikiDatabaseProperty { Id = Guid.NewGuid(), Name = " milestone ", Type = WikiDatabasePropertyTypes.Checkbox, ConfigJson = "{}" };
        WikiDatabaseRow Row(string option, bool isMilestone) => new()
        {
            WikiDatabaseId = Guid.Empty, CreatedBy = "grant",
            PropertyValuesJson = new JsonObject { [stage.Id.ToString()] = option, [milestone.Id.ToString()] = isMilestone }.ToJsonString()
        };
        var rows = new[] { Row("won", false), Row("lost", true), Row("won", false) };
        var widget = new WikiDashboardWidget("w1", WikiDashboardWidgets.Count, "Won", WherePropertyId: stage.Id.ToString(), WhereValue: "won");

        WikiDashboardWidgets.Rows(widget, rows).Should().HaveCount(2);
        WikiDashboardWidgets.Rows(widget with { WherePropertyId = null }, rows).Should().HaveCount(3);
        var copy = WikiDashboardWidgets.Duplicate(widget);
        copy.Id.Should().NotBe(widget.Id);
        copy.Title.Should().Be("Won (copy)");
        copy.WhereValue.Should().Be("won");

        WikiDatabaseViewLogic.IsMilestone(rows[1], [stage, milestone]).Should().BeTrue();
        WikiDatabaseViewLogic.IsMilestone(rows[0], [stage, milestone]).Should().BeFalse();
        var back = WikiDatabaseViewConfigJson.Parse(WikiDatabaseViewConfigJson.Serialize(WikiDatabaseViewConfig.Empty with { DashboardWidgets = [widget, copy] }));
        back.DashboardWidgets!.Select(w => w.Title).Should().Equal("Won", "Won (copy)");
    }
}
