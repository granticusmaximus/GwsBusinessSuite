using System.Text;
using FluentAssertions;
using GwsBusinessSuite.Application.ThreatIntel;
using GwsBusinessSuite.Infrastructure.Services;

namespace GwsBusinessSuite.Tests;

// Threat Intelligence's email analyzer (04-12-26, after OSINT Toolkit's).
public sealed class EmailAnalyzerTests
{
    private const string Phish = """
        Return-Path: <bounce@mailer-cheap.example>
        Received: from mx.victim.example (mx.victim.example [198.51.100.20]) by inbox.victim.example; Thu, 4 Dec 2026 10:05:00 +0000
        Received: from sender.bad.example (unknown [203.0.113.66]) by mx.victim.example; Thu, 4 Dec 2026 10:04:58 +0000
        Authentication-Results: mx.victim.example; spf=softfail smtp.mailfrom=mailer-cheap.example; dkim=none; dmarc=fail header.from=paypal.example
        From: "security@paypal.example" <alerts@paypal-security.example>
        Reply-To: <collect@harvest.example>
        To: grant@victim.example
        Subject: Your account is locked
        Date: Thu, 4 Dec 2026 10:04:55 +0000
        Message-ID: <abc@paypal-security.example>
        MIME-Version: 1.0
        Content-Type: multipart/mixed; boundary="b1"

        --b1
        Content-Type: text/plain

        Unlock now: https://paypal-login.example/verify?id=1 or call us.
        --b1
        Content-Type: application/octet-stream; name="invoice.html"
        Content-Disposition: attachment; filename="invoice.html"
        Content-Transfer-Encoding: base64

        PGh0bWw+aGk8L2h0bWw+
        --b1--
        """;

    [Fact]
    public void Analyze_ReadsThePathChecksLinksAttachmentsAndWarns()
    {
        var result = new EmailAnalyzer().Analyze(new MemoryStream(Encoding.UTF8.GetBytes(Phish.Replace("\n", "\r\n"))));

        result.Subject.Should().Be("Your account is locked");
        result.Hops.Select(h => h.Address).Should().Equal("203.0.113.66", "198.51.100.20");
        (result.Spf, result.Dkim, result.Dmarc).Should().Be(("softfail", "none", "fail"));
        result.Links.Should().Equal("https://paypal-login.example/verify?id=1");
        result.Attachments.Single().FileName.Should().Be("invoice.html");
        result.Attachments.Single().Sha256.Should().HaveLength(64);
        result.Warnings.Should().Contain(w => w.Contains("Replies go to")).And.Contain(w => w.Contains("display name"))
            .And.Contain(w => w.StartsWith("DMARC: fail")).And.Contain(w => w.Contains("Don't open it"));
        result.Indicators.Should().Contain(i => i.Kind == IndicatorKind.IpAddress && i.Value == "203.0.113.66");
    }
}
