using System.Text;
using FluentAssertions;
using GwsBusinessSuite.Application.ThreatIntel;
using GwsBusinessSuite.Infrastructure.Services;

namespace GwsBusinessSuite.Tests;

// Case report downloads (04-12-26): PDF, CSV and JSON, masked the same way as the Sentinel export.
public sealed class ThreatCaseReportsTests
{
    private static ThreatCaseDetail Detail()
    {
        var indicator = new ThreatCaseEntryView(Guid.NewGuid(), "indicator", "evil.example", "Resolves to 203.0.113.7", "Domain", null, null, null, null, null, DateTimeOffset.UnixEpoch);
        var ip = new ThreatCaseEntryView(Guid.NewGuid(), "indicator", "203.0.113.7", "On EXAMPLE-AS", "IpAddress", null, null, null, null, null, DateTimeOffset.UnixEpoch.AddMinutes(1));
        var note = new ThreatCaseEntryView(Guid.NewGuid(), "note", "=HYPERLINK(\"x\")", "evil.example shares a certificate, says \"analyst\"", null, null, null, null, null, null, DateTimeOffset.UnixEpoch.AddMinutes(2));
        var summary = new ThreatCaseSummary(Guid.NewGuid(), "VPN brute force", null, "open", 3, new DateTimeOffset(2026, 12, 4, 10, 0, 0, TimeSpan.Zero), null, null);
        var graph = ThreatCaseAnalysis.BuildGraph([new ThreatCaseIndicator(indicator, null), new ThreatCaseIndicator(ip, null)]);
        return new ThreatCaseDetail(summary, [indicator, ip, note], [], graph, []);
    }

    [Fact]
    public void Csv_MasksIndicators_AndNeutralisesFormulas()
    {
        var csv = ThreatCaseReports.Csv(Detail(), mask: true);
        csv.Should().NotContain("evil.example").And.NotContain("203.0.113.7");
        csv.Should().Contain("indicator,IND-1,Domain,Resolves to IND-2");
        csv.Should().Contain("\"'=HYPERLINK(\"\"x\"\")\"", "a leading = can't run as a spreadsheet formula");

        ThreatCaseReports.Csv(Detail(), mask: false).Should().Contain("evil[.]example", "unmasked is defanged");
    }

    [Fact]
    public void Json_MasksTheSameWay()
    {
        var json = ThreatCaseReports.Json(Detail(), mask: true);
        json.Should().NotContain("evil.example").And.Contain("\"IND-1\"").And.Contain("\"masked\": true");
    }

    [Fact]
    public void Pdf_RendersTheReport()
    {
        var pdf = ThreatCasePdf.Render(Detail(), mask: true, "grant", DateTimeOffset.UnixEpoch);
        Encoding.ASCII.GetString(pdf, 0, 5).Should().Be("%PDF-");
        ThreatCaseReports.FileName(Detail().Case, "pdf").Should().Be("case-20261204-vpn-brute-force.pdf");
    }
}
