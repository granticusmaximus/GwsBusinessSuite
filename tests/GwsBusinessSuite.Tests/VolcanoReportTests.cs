using FluentAssertions;

namespace GwsBusinessSuite.Tests;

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
