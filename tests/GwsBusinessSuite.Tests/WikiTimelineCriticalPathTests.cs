using FluentAssertions;
using GwsBusinessSuite.Application.Wiki;
using GwsBusinessSuite.Domain.Entities;

namespace GwsBusinessSuite.Tests;

// F-420 critical path and F-421 slack (03-12-26), computed from a timeline's own dates and
// dependencies.
public sealed class WikiTimelineCriticalPathTests
{
    private static WikiDatabaseTimelineItem Item(string day, string end, params Guid[] after) =>
        new(new WikiDatabaseRow { Id = Guid.NewGuid(), WikiDatabaseId = Guid.Empty, CreatedBy = "grant", PropertyValuesJson = "{}" },
            DateOnly.Parse(day), after, DateOnly.Parse(end));

    [Fact]
    public void TimelineFloat_ShouldMarkTheChainThatSetsTheEnd_AndGiveOthersTheirSlack()
    {
        var a = Item("2026-12-01", "2026-12-03");
        var b = Item("2026-12-04", "2026-12-06", a.Row.Id);
        var c = Item("2026-12-01", "2026-12-02");
        var d = Item("2026-12-07", "2026-12-09", b.Row.Id, c.Row.Id);
        var e = Item("2026-12-01", "2026-12-01");
        var schedule = new WikiDatabaseTimelineSchedule(DateOnly.Parse("2026-12-01"), DateOnly.Parse("2026-12-09"), [a, b, c, d, e], []);

        var result = WikiDatabaseViewLogic.TimelineFloat(schedule);

        result[a.Row.Id].IsCritical.Should().BeTrue();
        result[b.Row.Id].IsCritical.Should().BeTrue();
        result[d.Row.Id].IsCritical.Should().BeTrue();
        result[c.Row.Id].SlackDays.Should().Be(4, "C can finish as late as the 6th before D would start late");
        result[e.Row.Id].SlackDays.Should().Be(8, "an unlinked item can slip to the end of the plan");
    }

    [Fact]
    public void TimelineFloat_ShouldBeEmpty_WithoutDependencies() =>
        WikiDatabaseViewLogic.TimelineFloat(new WikiDatabaseTimelineSchedule(null, null, [Item("2026-12-01", "2026-12-02")], [])).Should().BeEmpty();
}
