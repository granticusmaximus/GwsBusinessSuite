using System.Net;
using FluentAssertions;
using GwsBusinessSuite.Application.ThreatIntel;
using GwsBusinessSuite.Infrastructure.Services;

namespace GwsBusinessSuite.Tests;

// OSINT expansion phase 2b (04-12-26). Fixtures are trimmed from each source's live answer that day.
public sealed class ThreatIntelPhase2bTests
{
    [Fact]
    public void Blocklists_ParsePlainIpsNetworksAndIpsumCounts()
    {
        var plain = BlocklistService.ParsePlainIps("# FireHOL\n0.0.0.0/8\n1.10.16.0/20\n2.57.122.164/32\n101.32.116.104\n\nnot-an-ip\n");
        plain.Addresses.Keys.Should().BeEquivalentTo("2.57.122.164", "101.32.116.104");
        plain.Networks.Select(n => n.ToString()).Should().Equal("0.0.0.0/8", "1.10.16.0/20");

        var ipsum = BlocklistService.ParseIpsum("# IPsum\n193.47.62.153\t11\n2.57.122.164\t9\n");
        ipsum.Addresses.Should().Contain(new KeyValuePair<string, int>("193.47.62.153", 11));
    }

    [Fact]
    public void Blocklists_ParsePhishingDomainsAndUrlHosts()
    {
        BlocklistService.ParseDomains("evil.example.com\nShop-Login.Example.org.\n# comment\n")
            .Should().BeEquivalentTo("evil.example.com", "shop-login.example.org");
        BlocklistService.ParseUrlHosts("https://amazon-slot.bar\nhttp://itm.ebay.co.uk.6e960cfc01e049.de/aw/x\nnot a url\n")
            .Should().BeEquivalentTo("amazon-slot.bar", "itm.ebay.co.uk.6e960cfc01e049.de");
    }

    [Fact]
    public void Blocklists_CheckAHostAndItsParentsButNeverTheBareTld() =>
        BlocklistService.HostAndParents("login.secure.example.com").Should().Equal("login.secure.example.com", "secure.example.com", "example.com");

    [Fact]
    public void Activity_ParsesIscReports()
    {
        var isc = IpActivityService.ParseIsc("""
            {"ip":{"number":"45.148.10.95","count":null,"attacks":null,"maxdate":null,"mindate":null,
             "threatfeeds":{"blocklistde22":{"lastseen":"2026-11-10","firstseen":"2020-04-15"},"blocklistde25":{"lastseen":"2026-11-10"}},
             "weblogs":{"count":18,"firstseen":"2026-11-27","lastseen":"2026-12-04"}}}
            """);
        isc.Should().NotBeNull();
        isc!.Reports.Should().Be(18);
        isc.FirstSeen.Should().Be(new DateOnly(2026, 11, 27));
        isc.ThreatFeeds.Should().Equal("blocklistde22", "blocklistde25");
        isc.Seen.Should().BeTrue();

        IpActivityService.ParseIsc("""{"ip":{"number":"8.8.8.8","count":null,"attacks":null}}""")!.Seen.Should().BeFalse();
    }

    [Fact]
    public void Activity_ParsesGreyNoiseAndOnionoo()
    {
        var noisy = IpActivityService.ParseGreyNoise("185.220.101.4", """
            {"ip": "185.220.101.4", "noise": true, "riot": false, "classification": "malicious", "name": "unknown",
             "link": "https://viz.greynoise.io/ip/185.220.101.4", "last_seen": "2026-12-04", "message": "Success"}
            """);
        noisy.Should().Be(new GreyNoiseReport(true, false, "malicious", null, new DateOnly(2026, 12, 4), "https://viz.greynoise.io/ip/185.220.101.4"));
        var quiet = IpActivityService.ParseGreyNoise("8.8.8.8", """{"ip": "8.8.8.8", "noise": false, "riot": false, "message": "IP not observed scanning the internet."}""");
        quiet.Noise.Should().BeFalse();
        quiet.Link.Should().Be("https://viz.greynoise.io/ip/8.8.8.8");

        var relays = IpActivityService.ParseOnionoo("""
            {"relays":[{"nickname": "artikel10ber15", "fingerprint": "119D595A81A67D6C1E4D66B747717FD95225F9F8", "or_addresses": ["185.220.101.4:9003", "[2a0b:f4c2::4]:9003"],
              "last_seen": "2026-12-04 15:00:00", "first_seen": "2024-01-01 00:00:00", "running": true, "flags": ["Exit", "Fast", "Running"]},
             {"nickname": "neighbour", "fingerprint": "AA", "or_addresses": ["185.220.101.40:9003"], "running": true, "flags": ["Exit"]}]}
            """, "185.220.101.4");
        relays.Single().IsExit.Should().BeTrue();
        relays.Single().FirstSeen.Should().Be(new DateTimeOffset(2024, 1, 1, 0, 0, 0, TimeSpan.Zero));
    }

    [Fact]
    public void Markdown_IncludesActivity()
    {
        var snapshot = new ThreatInvestigationSnapshot(null, null, null, [], Activity: new IpActivityResult("1.2.3.4",
            new IscReport(5, 2, null, new DateOnly(2026, 12, 1), ["blocklistde22"]),
            new GreyNoiseReport(true, false, "malicious", null, null, "https://viz.greynoise.io/ip/1.2.3.4"), [], []));

        ThreatInvestigationMarkdown.Build("1.2.3.4", "s", DateTimeOffset.UnixEpoch, "grant", snapshot)
            .Should().Contain("SANS ISC: 5 reports against 2 targets").And.Contain("scanning the internet, classified malicious");
    }

    [Fact]
    public void Ransomware_ParsesRansomLookAndMatchesWholeWords()
    {
        var victims = RansomwareLeakService.Parse("""
            [{"post_title": "marinercapital.com", "discovered": "2026-12-04 19:21:36.323141", "description": "An investment firm.", "link": "/breaches#304fcf", "group_name": "scarlettgroup"},
             {"post_title": "No date", "group_name": "x"}]
            """);
        var victim = victims.Single();
        victim.Url.Should().Be("https://www.ransomlook.io/breaches#304fcf");
        victim.Names("marinercapital.com").Should().BeTrue();
        victim.Names("capital").Should().BeFalse("a word inside another doesn't count");
        victim.Names("ab").Should().BeFalse("too short to match safely");

        var signals = ThreatSignalStream.Build(new ThreatSignalInputs([], [], [], [], [], [], [], victims));
        signals.Single().Title.Should().Be("marinercapital.com (claimed by scarlettgroup)");
    }
}
