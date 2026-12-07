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

public sealed class WorldNewsCompactionTests
{
    private static readonly DateTimeOffset Now = new(2026, 12, 6, 12, 0, 0, TimeSpan.Zero);

    [Fact]
    public void TheDatabase_IsCompactedWeekly_EvenWhenLittleWasReleased()
    {
        GwsBusinessSuite.Infrastructure.Services.WorldNewsService.CompactDue(600, null, Now).Should().BeTrue("never compacted yet");
        GwsBusinessSuite.Infrastructure.Services.WorldNewsService.CompactDue(600, Now.AddDays(-2), Now).Should().BeFalse();
        GwsBusinessSuite.Infrastructure.Services.WorldNewsService.CompactDue(600, Now.AddDays(-8), Now).Should().BeTrue("a week has passed");
        GwsBusinessSuite.Infrastructure.Services.WorldNewsService.CompactDue(20_000, Now.AddDays(-1), Now).Should().BeTrue("a big release compacts at once");
    }
}

public sealed class VolcanoReportTests
{
    [Fact]
    public void TheSmithsonianWeeklyReport_GivesAVolcanoPerItem()
    {
        var rss = System.Xml.Linq.XDocument.Parse("""
            <rss version="2.0" xmlns:georss="http://www.georss.org/georss"><channel>
              <item><title>Pelorus Reef (Tonga) - Report for 26 November-2 December 2026 - New Eruptive Activity</title>
                <guid isPermaLink="true">https://volcano.si.edu/reports_weekly.cfm#vn_243018</guid>
                <pubDate>Wed, 02 Dec 2026 04:08:07 -0400</pubDate><georss:point>-22.8460 -176.4300</georss:point></item>
              <item><title>Etna (Italy) - Report for 26 November-2 December 2026 - Continuing Eruptive Activity</title>
                <georss:point>37.748 14.999</georss:point></item>
              <item><title>No point</title></item>
            </channel></rss>
            """);

        var volcanoes = GwsBusinessSuite.Application.Hazards.HazardLayerService.ParseGvp(rss);

        volcanoes.Should().HaveCount(2);
        volcanoes[0].Should().Match<GwsBusinessSuite.Application.Hazards.HazardFeature>(v =>
            v.Title == "Pelorus Reef (Tonga)" && v.Severity == "moderate" && v.Kind == "volcano"
            && v.Url == "https://volcano.si.edu/reports_weekly.cfm#vn_243018" && v.Latitude == -22.846);
        volcanoes[1].Severity.Should().Be("minor", "continuing activity is less urgent than a new eruption");
    }
}

public sealed class SslBlacklistTests
{
    [Fact]
    public async Task TheSslBlacklist_IsRead()
    {
        const string csv = "# abuse.ch SSLBL\n# Listingdate,SHA1,Listingreason\n2026-12-02 10:33:06,50651A66977ae38a8f2c99440d2d80d11f691eb4,PureRAT C&C\nbad,line\n";
        var certificates = await GwsBusinessSuite.Infrastructure.Services.MalwareFeedService.ParseSslBlacklistAsync(
            new MemoryStream(System.Text.Encoding.UTF8.GetBytes(csv)), CancellationToken.None);
        certificates.Should().ContainSingle().Which.Should().Match<GwsBusinessSuite.Infrastructure.Services.MalwareFeedService.BlacklistedCertificate>(c =>
            c.Sha1 == "50651a66977ae38a8f2c99440d2d80d11f691eb4" && c.Reason == "PureRAT C&C" && c.ListedAt != null);
    }
}

public sealed class FederalAwardsTests
{
    [Fact]
    public void UsaSpendingRecipients_AreRead()
    {
        const string json = """{"results":[{"id":"b97d19b0-833c-8d8f-3a2c-157d04ea55ef-P","uei":"ZFN2JJXBLZT3","name":"LOCKHEED MARTIN CORP","recipient_level":"P","amount":48766013789.55},{"id":"../x","name":"Bad"}]}""";
        var recipients = GwsBusinessSuite.Infrastructure.Services.FederalAwardsService.Parse(json);
        recipients.Should().ContainSingle().Which.Should().Match<GwsBusinessSuite.Application.ThreatIntel.FederalRecipient>(r =>
            r.Name == "LOCKHEED MARTIN CORP" && r.Level == "P" && r.Amount == 48766013789.55m
            && r.Url == "https://www.usaspending.gov/recipient/b97d19b0-833c-8d8f-3a2c-157d04ea55ef-P/latest");
    }
}
