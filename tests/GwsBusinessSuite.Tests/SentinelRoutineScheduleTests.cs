using FluentAssertions;
using GwsBusinessSuite.Application.SentinelAgent;

namespace GwsBusinessSuite.Tests;

// When a SentinelGPT routine runs (29-11-26): its days, from its time, once, and not hours late.
public sealed class SentinelRoutineScheduleTests
{
    private static readonly TimeSpan Eastern = TimeSpan.FromHours(-5);
    // Monday 30-11-26.
    private static DateTimeOffset Monday(int hour, int minute) => new(2026, 11, 30, hour, minute, 0, Eastern);

    [Fact]
    public void Due_ShouldStartAtItsTime_OnItsDays_AndRunOncePerDay()
    {
        const int seven = 7 * 60;
        SentinelRoutineSchedule.Due(SentinelRoutineSchedule.Weekdays, seven, null, Monday(6, 59)).Should().BeFalse();
        SentinelRoutineSchedule.Due(SentinelRoutineSchedule.Weekdays, seven, null, Monday(7, 0)).Should().BeTrue();
        SentinelRoutineSchedule.Due(SentinelRoutineSchedule.Weekdays, seven, Monday(7, 0).ToUniversalTime(), Monday(7, 5)).Should().BeFalse("it ran this morning");
        SentinelRoutineSchedule.Due(SentinelRoutineSchedule.Weekdays, seven, Monday(7, 0).AddDays(-3), Monday(7, 5)).Should().BeTrue("Friday's run was before today's time");
        SentinelRoutineSchedule.Due(SentinelRoutineSchedule.Weekends, seven, null, Monday(7, 0)).Should().BeFalse("not one of its days");
        SentinelRoutineSchedule.Due(SentinelRoutineSchedule.Monday, seven, null, Monday(9, 59)).Should().BeTrue("a missed run still happens up to three hours late");
        SentinelRoutineSchedule.Due(SentinelRoutineSchedule.Monday, seven, null, Monday(10, 1)).Should().BeFalse("but not later than that");
    }

    [Fact]
    public void Describe_ShouldNameTheDaysAndA24HourTime()
    {
        SentinelRoutineSchedule.Describe(SentinelRoutineSchedule.Weekdays, 7 * 60).Should().Be("Weekdays at 07:00");
        SentinelRoutineSchedule.Describe(SentinelRoutineSchedule.EveryDay, 18 * 60 + 5).Should().Be("Every day at 18:05");
        SentinelRoutineSchedule.Describe(SentinelRoutineSchedule.Monday | SentinelRoutineSchedule.Friday, 16 * 60 + 30).Should().Be("Mon, Fri at 16:30");
    }
}
