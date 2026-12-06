using FluentAssertions;
using GwsBusinessSuite.Application.Weather;

namespace GwsBusinessSuite.Tests;

public sealed class NwsCoverageTests
{
    [Theory]
    [InlineData(33.75, -84.39, true)]   // Atlanta
    [InlineData(61.2, -149.9, true)]    // Anchorage
    [InlineData(21.3, -157.86, true)]   // Honolulu
    [InlineData(18.47, -66.1, true)]    // San Juan
    [InlineData(13.44, 144.79, true)]   // Guam
    [InlineData(20, 0, false)]          // the Sahara (06-12-26: 746 warnings)
    [InlineData(51.5, -0.12, false)]    // London
    [InlineData(45.4, -75.7, true)]     // Ottawa sits inside the box; NWS answers 404, logged quietly
    public void OnlyUsPlaces_AreAskedOfNws(double latitude, double longitude, bool asked) =>
        NwsForecastService.InNwsCoverage(latitude, longitude).Should().Be(asked);
}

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

public sealed class KnownCausesTests
{
    [Fact]
    public void RecurringKnownWarnings_AreExplained()
    {
        GwsBusinessSuite.Application.Diagnostics.KnownCauses.Match(null, "x", "SentinelGPT's Mac stopped answering; the AI droplet takes over until it's back", null)
            .Should().Contain("asleep");
        GwsBusinessSuite.Application.Diagnostics.KnownCauses.Match(null, "x", "Google News Ghana: Response status code does not indicate success: 429 (Too Many Requests).", null)
            .Should().Contain("slow down");
        GwsBusinessSuite.Application.Diagnostics.KnownCauses.LikelyCause("System.Threading.Tasks.TaskCanceledException", "OllamaService", "Ollama generate request failed", null)
            .Should().Contain("AI droplet was too busy");
        GwsBusinessSuite.Application.Diagnostics.KnownCauses.LikelyCause(null, "x", "Failed to fetch feed", "The request was canceled due to the configured HttpClient.Timeout of 20 seconds elapsing.")
            .Should().Contain("outside site was slow");
        GwsBusinessSuite.Application.Diagnostics.KnownCauses.Match(null, "x", "Something new broke", null).Should().BeNull();
    }
}
