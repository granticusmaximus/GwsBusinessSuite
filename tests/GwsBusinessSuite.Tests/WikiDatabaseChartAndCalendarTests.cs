using System.Text.Json.Nodes;
using FluentAssertions;
using GwsBusinessSuite.Application.Wiki;
using GwsBusinessSuite.Domain.Entities;

namespace GwsBusinessSuite.Tests;

// F-074 KPI, F-278/F-279 stacked and grouped charts, F-280 palettes, F-574..F-577 calendar spans,
// F-146 database search (03-12-26).
public sealed class WikiDatabaseChartAndCalendarTests
{
    private static readonly WikiDatabaseProperty Title = new() { Id = Guid.NewGuid(), Name = "Name", Type = WikiDatabasePropertyTypes.Title, ConfigJson = "{}" };
    private static readonly WikiDatabaseProperty Stage = new()
    {
        Id = Guid.NewGuid(), Name = "Stage", Type = WikiDatabasePropertyTypes.Select,
        ConfigJson = WikiDatabasePropertyConfig.Serialize([new WikiDatabasePropertyOption("a", "Doing", "#000"), new WikiDatabasePropertyOption("b", "Done", "#000")])
    };
    private static readonly WikiDatabaseProperty Team = new()
    {
        Id = Guid.NewGuid(), Name = "Team", Type = WikiDatabasePropertyTypes.Select,
        ConfigJson = WikiDatabasePropertyConfig.Serialize([new WikiDatabasePropertyOption("x", "Web", "#000"), new WikiDatabasePropertyOption("y", "Mobile", "#000")])
    };
    private static readonly WikiDatabaseProperty Points = new() { Id = Guid.NewGuid(), Name = "Points", Type = WikiDatabasePropertyTypes.Number, ConfigJson = "{}" };
    private static readonly WikiDatabaseProperty When = new() { Id = Guid.NewGuid(), Name = "When", Type = WikiDatabasePropertyTypes.Date, ConfigJson = "{}" };

    private static WikiDatabaseRow Row(string title, string stage, string team, decimal points, string? when = null)
    {
        var values = new JsonObject { [Title.Id.ToString()] = title, [Stage.Id.ToString()] = stage, [Team.Id.ToString()] = team, [Points.Id.ToString()] = points };
        if (when is not null) values[When.Id.ToString()] = when;
        return new WikiDatabaseRow { Id = Guid.NewGuid(), WikiDatabaseId = Guid.Empty, CreatedBy = "grant", PropertyValuesJson = values.ToJsonString() };
    }

    private static readonly WikiDatabaseRow[] Rows =
    [
        Row("Login page", "a", "x", 3, "2026-12-07T00:00:00+00:00"), Row("Push alerts", "a", "y", 5, "2026-12-08T00:00:00+00:00"),
        Row("Search", "b", "x", 2, "2026-12-15T00:00:00+00:00"), Row("Settings", "a", "x", 1)
    ];

    [Fact]
    public void ChartMatrix_ShouldCountEachCategoryBySeries()
    {
        var matrix = WikiDatabaseViewLogic.BuildChartMatrix(Rows, Stage, Team);
        matrix.Categories.Should().Equal("Doing", "Done");
        matrix.Series.Should().Equal("Web", "Mobile");
        matrix.Counts[0].Should().Equal(2, 1);
        matrix.Counts[1].Should().Equal(1, 0);
        matrix.Maximum(stacked: true).Should().Be(3);
        matrix.Maximum(stacked: false).Should().Be(2);
        WikiDatabaseViewLogic.BuildChartMatrix(Rows, Stage, Team, sortByLabel: true).Categories.Should().Equal("Doing", "Done");
    }

    [Fact]
    public void Kpi_ShouldCountRows_OrTotalANumber_AndPalettesShouldFallBack()
    {
        WikiDatabaseViewLogic.ChartTotal(Rows, null).Should().Be(4);
        WikiDatabaseViewLogic.ChartTotal(Rows, Points).Should().Be(11);
        WikiDatabaseChartPalettes.Get("nope").Should().BeSameAs(WikiDatabaseChartPalettes.Get("default"));
        WikiDatabaseChartPalettes.Get("accessible")[0].Should().Be("#e69f00");
    }

    [Fact]
    public void CalendarRange_ShouldStartWeeksOnSunday_AndShowThreeOrOneDay()
    {
        var wednesday = new DateOnly(2026, 12, 9);
        WikiDatabaseViewLogic.CalendarRangeStart(wednesday, WikiDatabaseCalendarModes.Week).Should().Be(new DateOnly(2026, 12, 6));
        var week = WikiDatabaseViewLogic.BuildCalendarRange(Rows, When, new DateOnly(2026, 12, 6), 7);
        week.Should().HaveCount(7);
        week.Sum(day => day.Rows.Count).Should().Be(2);
        WikiDatabaseViewLogic.BuildCalendarRange(Rows, When, new DateOnly(2026, 12, 7), WikiDatabaseCalendarModes.Days(WikiDatabaseCalendarModes.ThreeDays)).Should().HaveCount(3);
        WikiDatabaseCalendarModes.Days(WikiDatabaseCalendarModes.Day).Should().Be(1);
    }

    [Fact]
    public void Search_ShouldMatchEveryWord_InShownValues()
    {
        WikiDatabaseViewLogic.ApplySearch(Rows, [Title, Stage, Team, Points], "web doing").Select(row => WikiPropertyValues.GetText(WikiPropertyValues.ParseObject(row.PropertyValuesJson), Title.Id))
            .Should().BeEquivalentTo("Login page", "Settings");
        WikiDatabaseViewLogic.ApplySearch(Rows, [Title, Stage, Team, Points], "  ").Should().HaveCount(4);
        WikiDatabaseViewLogic.ApplySearch(Rows, [Title, Stage, Team, Points], "push").Should().ContainSingle();
    }
}
