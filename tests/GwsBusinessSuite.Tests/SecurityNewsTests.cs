using FluentAssertions;
using GwsBusinessSuite.Application.ThreatIntel;
using GwsBusinessSuite.Infrastructure.Services;

namespace GwsBusinessSuite.Tests;

// Security news in Threat Intelligence's Signals stream, with each article's indicators (04-12-26).
public sealed class SecurityNewsTests
{
    private const string Hash = "e3b0c44298fc1c149afbf4c8996fb92427ae41e4649b934ca495991b7852b855";

    [Fact]
    public void Indicators_KeepWhatTheWriterMarked_NotEveryHostOrNumber()
    {
        var plain = SecurityNewsText.PlainText(
            $"<p>Read more on <a href=\"https://news.example/a\">news.example</a>. The loader (SHA-256 {Hash}) " +
            "called hxxps://evil-cdn[.]example/stage2 and 45.133.1[.]20, patched in CVE-2026-1234. " +
            "Version 10.4.2.1 fixes it; the lab used 192.168.1.10.</p><script>var x='8.8.8.8';</script>");

        var found = SecurityNewsText.Indicators(plain, plainIpsAreIndicators: false);

        found.Select(i => i.Value).Should().BeEquivalentTo(
            [Hash, "https://evil-cdn.example/stage2", "45.133.1.20", "CVE-2026-1234"]);
    }

    [Fact]
    public void Indicators_SansDiariesKeepPlainPublicIps()
    {
        const string plain = "Scans came from 45.133.1.20 and 10.0.0.5, and 203.0.113.9 in the example.";
        SecurityNewsText.Indicators(plain, plainIpsAreIndicators: true).Select(i => i.Value).Should().Equal("45.133.1.20");
        SecurityNewsText.Indicators(plain, plainIpsAreIndicators: false).Should().BeEmpty();
    }

    [Fact]
    public void Summary_CutsAtAWord()
    {
        var text = string.Join(' ', Enumerable.Repeat("word", 100));
        var summary = SecurityNewsText.Summary(text);
        summary.Should().EndWith("word…");
        summary.Length.Should().BeLessThanOrEqualTo(SecurityNewsText.SummaryLength + 1);
        SecurityNewsText.Summary("short").Should().Be("short");
    }

    [Fact]
    public void Parse_ReadsRecentHttpsArticlesOnly()
    {
        var now = new DateTimeOffset(2026, 12, 4, 12, 0, 0, TimeSpan.Zero);
        const string xml = $"""
            <?xml version="1.0"?>
            <rss version="2.0" xmlns:content="http://purl.org/rss/1.0/modules/content/"><channel><title>t</title>
            <item><title>Loader &amp; friends</title><link>https://isc.example/diary/1</link><pubDate>Thu, 03 Dec 2026 10:00:00 GMT</pubDate>
              <description>Short summary.</description><content:encoded><![CDATA[<p>From 45.133.1.20, hash {Hash}</p>]]></content:encoded></item>
            <item><title>Old</title><link>https://isc.example/diary/0</link><pubDate>Thu, 05 Nov 2026 10:00:00 GMT</pubDate><description>x</description></item>
            <item><title>Plain http</title><link>http://isc.example/diary/2</link><pubDate>Thu, 03 Dec 2026 10:00:00 GMT</pubDate><description>x</description></item>
            </channel></rss>
            """;

        var items = SecurityNewsService.Parse(new SecurityNewsService.Feed("SANS ISC", "https://isc.example/rss", true), xml, now);

        var item = items.Should().ContainSingle().Subject;
        item.Title.Should().Be("Loader & friends");
        item.Summary.Should().Be("Short summary.");
        item.Indicators.Select(i => i.Value).Should().Equal("45.133.1.20", Hash);
        item.HasActionableIndicators.Should().BeTrue();
    }

    // Mastodon's tag RSS has no <title> on its posts (live, 05-12-26); every post had been dropped.
    [Fact]
    public void Parse_AnUntitledPost_TakesItsOpeningWordsAsTheTitle()
    {
        var now = new DateTimeOffset(2026, 12, 5, 17, 0, 0, TimeSpan.Zero);
        const string xml = """
            <?xml version="1.0"?><rss version="2.0"><channel><title>#infosec</title>
            <item><guid>https://mastodon.example/@ninja/1</guid><link>https://mastodon.example/@ninja/1</link><pubDate>Sat, 05 Dec 2026 16:40:02 +0000</pubDate>
            <description>&lt;p&gt;American Bar Association: ‘AI-powered malicious activity’ has kept website down for 10 days, says the group, and more words follow here&lt;/p&gt;</description></item>
            </channel></rss>
            """;
        var item = SecurityNewsService.Parse(new SecurityNewsService.Feed("Mastodon · #infosec", "https://mastodon.example/tags/infosec.rss", false), xml, now)
            .Should().ContainSingle().Subject;
        item.Title.Should().StartWith("American Bar Association").And.EndWith("…");
        item.Title.Length.Should().BeLessThanOrEqualTo(101);
    }

    [Fact]
    public void Stream_ShowsNewsWithIndicatorsInAll_AndTheRestUnderItsChip()
    {
        var at = DateTimeOffset.UtcNow;
        var cve = new ClassifiedIndicator(IndicatorKind.Cve, "CVE-2026-1", null);
        var ip = new ClassifiedIndicator(IndicatorKind.IpAddress, "45.133.1.20", null);
        var signals = ThreatSignalStream.Build(new ThreatSignalInputs([], [], [], [], [], [], [], News:
        [
            new SecurityNewsItem("CISA", "Advisory", "About a CVE", "https://cisa.example/1", at, [cve]),
            new SecurityNewsItem("SANS ISC", "Diary", "Scans", "https://isc.example/1", at, [ip]),
        ]));

        signals.Should().HaveCount(2).And.OnlyContain(s => s.Source == ThreatSignalSource.News);
        signals.Where(ThreatSignalStream.InAll).Select(s => s.Title).Should().Equal("Diary");
        signals.Single(s => s.Title == "Diary").Severity.Should().Be(ThreatSignalSeverity.Medium);
        signals.Single(s => s.Title == "Advisory").Indicators.Should().ContainSingle();
        signals.Single(s => s.Title == "Diary").Detail.Should().StartWith("SANS ISC: ");
    }
}
