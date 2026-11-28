using FluentAssertions;
using GwsBusinessSuite.Application.Growth;

namespace GwsBusinessSuite.Tests;

// 28-11-26 phone audit: one date label per bar overlapped under a phone's narrow bars.
public sealed class GrowthTrendAxisTests
{
    private static List<AnalyticsPoint> Days(int count, DateOnly last) =>
        Enumerable.Range(0, count).Select(i => new AnalyticsPoint(last.AddDays(i - count + 1), 0, 0)).ToList();

    [Fact]
    public void AWeek_ShouldLabelEveryDay()
    {
        var trend = Days(7, new DateOnly(2026, 11, 28));
        Enumerable.Range(0, 7).Select(i => GrowthTrendAxis.Label(trend, i)).Should().AllSatisfy(l => l.Should().NotBeEmpty());
        GrowthTrendAxis.Label(trend, 6).Should().Be("28-11");
    }

    [Fact]
    public void ThirtyDays_ShouldLabelEveryFifthDay_EndingOnTheLatest()
    {
        var trend = Days(30, new DateOnly(2026, 11, 28));
        var labels = Enumerable.Range(0, 30).Select(i => GrowthTrendAxis.Label(trend, i)).ToList();
        labels.Count(l => l.Length > 0).Should().Be(6);
        labels[29].Should().Be("28-11");
        labels[24].Should().Be("23-11");
        labels[28].Should().BeEmpty();
    }

    [Fact]
    public void NinetyDays_ShouldLabelTheFirstOfEachMonth()
    {
        var trend = Days(90, new DateOnly(2026, 11, 28));
        var labels = Enumerable.Range(0, 90).Select(i => GrowthTrendAxis.Label(trend, i)).Where(l => l.Length > 0).ToList();
        labels.Should().Equal("Sep", "Oct", "Nov");
    }
}
