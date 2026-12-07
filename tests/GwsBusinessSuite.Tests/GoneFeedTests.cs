using FluentAssertions;

namespace GwsBusinessSuite.Tests;

public sealed class GoneFeedTests
{
    private static readonly DateTimeOffset Now = new(2026, 12, 6, 12, 0, 0, TimeSpan.Zero);

    [Fact]
    public void AFeedNotFoundForThreeDays_IsGone_ButAShortOutageOrOtherErrorIsNot()
    {
        var gone = new GwsBusinessSuite.WorldNewsKit.FeedHealth("https://x/feed", LastStatus: 404, LastSuccess: Now.AddDays(-4), Failures: 30);
        GwsBusinessSuite.WorldNewsKit.FeedSchedule.IsGone(gone, Now).Should().BeTrue();
        GwsBusinessSuite.WorldNewsKit.FeedSchedule.IsGone(gone with { LastSuccess = Now.AddDays(-1) }, Now).Should().BeFalse("a day's 404 can be a site moving");
        GwsBusinessSuite.WorldNewsKit.FeedSchedule.IsGone(gone with { LastStatus = 500 }, Now).Should().BeFalse("a server error isn't 'gone'");
        GwsBusinessSuite.WorldNewsKit.FeedSchedule.IsGone(gone with { LastSuccess = null, Failures = 10 }, Now).Should().BeFalse();
        GwsBusinessSuite.WorldNewsKit.FeedSchedule.IsGone(gone with { LastSuccess = null, Failures = 80 }, Now).Should().BeTrue();
    }
}
