using System.Text.Json.Nodes;
using FluentAssertions;
using GwsBusinessSuite.Application.Wiki;
using GwsBusinessSuite.Domain.Entities;

namespace GwsBusinessSuite.Tests;

// F-424 hourly timeline (03-12-26): one day's items placed by time of day.
public sealed class WikiTimelineHourlyTests
{
    private static readonly WikiDatabaseProperty Start = new() { Id = Guid.NewGuid(), Name = "Start", Type = WikiDatabasePropertyTypes.Date, ConfigJson = "{}" };
    private static readonly WikiDatabaseProperty End = new() { Id = Guid.NewGuid(), Name = "End", Type = WikiDatabasePropertyTypes.Date, ConfigJson = "{}" };

    private static WikiDatabaseRow Row(string start, string? end = null)
    {
        var values = new JsonObject { [Start.Id.ToString()] = start };
        if (end is not null) values[End.Id.ToString()] = end;
        return new WikiDatabaseRow { Id = Guid.NewGuid(), WikiDatabaseId = Guid.Empty, CreatedBy = "grant", PropertyValuesJson = values.ToJsonString() };
    }

    [Fact]
    public void BuildHourlySchedule_ShouldPlaceTimedItems_AllDayItems_AndClipOvernightOnes()
    {
        var day = new DateOnly(2026, 12, 3);
        var standup = Row("2026-12-03T09:00:00+00:00", "2026-12-03T09:30:00+00:00");
        var noEnd = Row("2026-12-03T14:00:00+00:00");
        var allDay = Row("2026-12-03T00:00:00+00:00");
        var overnight = Row("2026-12-02T22:00:00+00:00", "2026-12-03T02:00:00+00:00");
        var otherDay = Row("2026-12-04T09:00:00+00:00");

        var items = WikiDatabaseViewLogic.BuildHourlySchedule([standup, noEnd, allDay, overnight, otherDay], Start, End, day, TimeZoneInfo.Utc);

        items.Select(item => item.Row.Id).Should().Equal(allDay.Id, overnight.Id, standup.Id, noEnd.Id);
        items[0].AllDay.Should().BeTrue();
        items.Single(item => item.Row.Id == standup.Id).Should().Match<WikiDatabaseHourlyItem>(item => item.StartMinute == 540 && item.EndMinute == 570);
        items.Single(item => item.Row.Id == noEnd.Id).EndMinute.Should().Be(15 * 60, "no end means an hour");
        items.Single(item => item.Row.Id == overnight.Id).Should().Match<WikiDatabaseHourlyItem>(item => item.StartMinute == 0 && item.EndMinute == 120);
    }
}
