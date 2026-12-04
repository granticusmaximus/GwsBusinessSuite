using System.Net;
using System.Text.Json;
using FluentAssertions;
using GwsBusinessSuite.Application.ThreatIntel;
using GwsBusinessSuite.Infrastructure.Services;

namespace GwsBusinessSuite.Tests;

// OSINT expansion phase 2a (04-12-26). Fixtures are trimmed from each source's live answer that day.
public sealed class ThreatIntelPhase2aTests
{
    private static JsonElement Data(string json) => JsonDocument.Parse(json).RootElement.Clone();

    [Fact]
    public void Network_ParsesRipeStatAnswers()
    {
        NetworkIntelService.ParseNetworkInfo(Data("""{"asns": ["15169"], "prefix": "8.8.8.0/24"}"""))
            .Should().Be(("8.8.8.0/24", 15169));
        var (contacts, rir) = NetworkIntelService.ParseAbuseContacts(Data("""{"abuse_contacts": ["network-abuse@google.com", "not-an-email"], "authoritative_rir": "arin"}"""));
        contacts.Should().Equal("network-abuse@google.com");
        rir.Should().Be("arin");
        NetworkIntelService.ParseAsHolder(Data("""{"type": "as", "holder": "GOOGLE - Google LLC", "announced": true}""")).Should().Be("GOOGLE - Google LLC");

        var routing = NetworkIntelService.ParseRouting(Data("""
            {"first_seen": {"prefix": "8.8.8.0/24", "origin": "21284", "time": "2002-11-06T16:00:00"},
             "visibility": {"v4": {"ris_peers_seeing": 322, "total_ris_peers": 322}, "v6": {"ris_peers_seeing": 0, "total_ris_peers": 0}}}
            """));
        routing.Should().NotBeNull();
        routing!.FirstSeen.Should().Be(new DateTimeOffset(2002, 11, 6, 16, 0, 0, TimeSpan.Zero));
        routing.FirstOriginAsn.Should().Be(21284);
        (routing.RisPeersSeeing, routing.TotalRisPeers).Should().Be((322, 322));
    }

    [Fact]
    public void Network_ParsesPeeringDbAndTeamCymru()
    {
        var net = NetworkIntelService.ParsePeeringDb("""
            {"data": [{"name": "Google LLC", "aka": "Google, YouTube", "website": "https://about.google/intl/en/",
              "info_type": "Content", "info_scope": "Global", "policy_general": "Selective"}]}
            """);
        net.Should().Be(new PeeringDbNetwork("Google LLC", "Google, YouTube", "https://about.google/intl/en/", "Content", "Global", "Selective"));
        NetworkIntelService.ParsePeeringDb("""{"data": []}""").Should().BeNull();

        var cymru = NetworkIntelService.ParseCymruOrigin(["15169 | 8.8.8.0/24 | US | arin | 2023-12-28"]);
        cymru.Should().Be(new NetworkIntelService.CymruOrigin(15169, "8.8.8.0/24", "US", "arin", new DateOnly(2023, 12, 28)));
        NetworkIntelService.ParseCymruOrigin(["\"13335 209242 | 1.1.1.0/24 | AU | apnic | \""])!.Asn.Should().Be(13335);
        NetworkIntelService.ParseCymruOrigin([]).Should().BeNull();
    }

    [Theory]
    [InlineData("8.8.4.4", "4.4.8.8.origin.asn.cymru.com")]
    [InlineData("2001:4860::8888", "8.8.8.8.0.0.0.0.0.0.0.0.0.0.0.0.0.0.0.0.0.0.0.0.0.6.8.4.1.0.0.2.origin6.asn.cymru.com")]
    public void Network_BuildsTeamCymruNames(string ip, string expected) =>
        NetworkIntelService.CymruOriginName(IPAddress.Parse(ip)).Should().Be(expected);

    [Fact]
    public void Exploits_IndexExploitDbByCve()
    {
        const string csv = """
            id,file,description,date_published,author,type,platform,port,date_added,date_updated,verified,codes,tags
            16929,exploits/aix/dos/16929.rb,"AIX Calendar Manager, Opcode 21 - Buffer Overflow (Metasploit)",2010-11-11,Metasploit,dos,aix,,2010-11-11,2011-03-06,1,CVE-2009-3699;OSVDB-58726,"Metasploit Framework (MSF)"
            19046,exploits/aix/dos/19046.txt,"No CVE here",1999-10-15,"Chris Wedgwood",dos,aix,,1999-10-15,2014-01-02,1,OSVDB-5970,
            51000,exploits/multiple/webapps/51000.py,"Two CVEs",2024-04-20,someone,webapps,multiple,,2024-04-20,2024-04-20,0,CVE-2024-3400;CVE-2024-0001,
            """;
        var index = ExploitIntelService.ParseExploitDb(new StringReader(csv));

        index.Keys.Should().BeEquivalentTo("CVE-2009-3699", "CVE-2024-3400", "CVE-2024-0001");
        var exploit = index["CVE-2009-3699"].Single();
        exploit.Title.Should().Be("AIX Calendar Manager, Opcode 21 - Buffer Overflow (Metasploit)");
        exploit.Verified.Should().BeTrue();
        exploit.Url.Should().Be("https://www.exploit-db.com/exploits/16929");
        index["CVE-2024-3400"].Single().Published.Should().Be(new DateOnly(2024, 4, 20));
    }

    [Fact]
    public void Exploits_ParseNucleiPocsAndSsvc()
    {
        var nuclei = ExploitIntelService.ParseNucleiIndex(new StringReader("""
            {"ID":"CVE-2000-0114","Info":{"Name":"Microsoft FrontPage Extensions - Information Disclosure","Severity":"medium"},"file_path":"http/cves/2000/CVE-2000-0114.yaml"}
            not json
            """));
        nuclei["CVE-2000-0114"].Url.Should().Be("https://github.com/projectdiscovery/nuclei-templates/blob/main/http/cves/2000/CVE-2000-0114.yaml");

        var pocs = ExploitIntelService.ParsePocs("""
            [{"full_name": "a/low", "html_url": "https://github.com/a/low", "description": null, "stargazers_count": 1, "created_at": "2024-04-13T05:16:21Z"},
             {"full_name": "b/high", "html_url": "https://github.com/b/high", "description": "PoC", "stargazers_count": 90}]
            """);
        pocs.Select(p => p.FullName).Should().Equal("b/high", "a/low");

        var ssvc = ExploitIntelService.ParseSsvc("""
            {"containers": {"adp": [{"title": "CVE Program Container"},
              {"metrics": [{"other": {"type": "ssvc", "content": {"options": [{"Exploitation": "active"}, {"Automatable": "yes"}, {"Technical Impact": "total"}]}}}]}]}}
            """);
        ssvc.Should().Be(new SsvcRating("active", "yes", "total"));
    }

    [Fact]
    public void KnownFile_ParsesHashlookup()
    {
        var known = KnownFileService.Parse("""
            {"FileName": "wow64.manifest", "ProductCode": {"ProductName": "Cumulative Update for Windows Server 2016"}, "source": "NSRL", "hashlookup:trust": 50}
            """);
        known.Should().Be(new KnownFile("wow64.manifest", "Cumulative Update for Windows Server 2016", null, "NSRL", 50));
        KnownFileService.Parse("""{"message": "Non existing SHA-1", "query": "00"}""").Should().BeNull();
    }

    [Theory]
    [InlineData("MX", "10 alt3.aspmx.l.google.com.", "alt3.aspmx.l.google.com")]
    [InlineData("NS", "ns1.example.com.", "ns1.example.com")]
    [InlineData("A", "93.184.216.34", "93.184.216.34")]
    [InlineData("A", "*.Example.com", "example.com")]
    [InlineData("TXT", "v=spf1 include:example.com ~all", null)]
    [InlineData("CAA", "0 issue \"letsencrypt.org\"", null)]
    public void PivotTarget_ExtractsInvestigableValues(string type, string value, string? expected) =>
        ThreatPivotLinks.PivotTarget(type, value).Should().Be(expected);

    [Fact]
    public void PivotLinks_CoverEveryKindWithEscapedValues()
    {
        ThreatPivotLinks.For(ThreatIndicatorClassifier.Classify("8.8.8.8")).Should().Contain(l => l.Url == "https://www.shodan.io/host/8.8.8.8");
        ThreatPivotLinks.For(ThreatIndicatorClassifier.Classify("example[.]com")).Should().Contain(l => l.Url == "https://crt.sh/?q=example.com");
        ThreatPivotLinks.For(ThreatIndicatorClassifier.Classify("CVE-2024-3400")).Should().Contain(l => l.Name == "Exploit-DB");
        ThreatPivotLinks.For(ThreatIndicatorClassifier.Classify("hxxps://evil.example/a b"))
            .Should().OnlyContain(l => !l.Url.Contains(' '), "values are escaped");
        ThreatPivotLinks.For(ThreatIndicatorClassifier.Classify("44d88612fea8a8f36de82e1278abb02f")).Should().Contain(l => l.Name == "MalwareBazaar");
    }

    [Fact]
    public void Snapshot_SavedBeforePhase2a_StillLoads()
    {
        const string old = """{"domain":null,"exposure":null,"cve":null,"matches":[]}""";
        var snapshot = JsonSerializer.Deserialize<ThreatInvestigationSnapshot>(old, new JsonSerializerOptions(JsonSerializerDefaults.Web));

        snapshot.Should().NotBeNull();
        snapshot!.Network.Should().BeNull();
        snapshot.Exploits.Should().BeNull();
    }

    [Fact]
    public void Markdown_IncludesNetworkAndExploits()
    {
        var snapshot = new ThreatInvestigationSnapshot(null, null,
            new CveDetail("CVE-2024-3400", "desc", null, 10, "CRITICAL", "3.1", null, null, null, [], []), [],
            new NetworkIntelResult("8.8.8.8", "8.8.8.0/24", 15169, "GOOGLE", "arin", "US", null, ["abuse@example.com"], null, null, []),
            new ExploitIntel("CVE-2024-3400", [new PublicExploit(1, "PAN-OS RCE", "webapps", null, null, true)], [], null, new SsvcRating("active", "yes", "total"), []));

        var md = ThreatInvestigationMarkdown.Build("8.8.8.8", "s", DateTimeOffset.UnixEpoch, "grant", snapshot);

        md.Should().Contain("AS15169 (GOOGLE)").And.Contain("Abuse contact: abuse@example.com")
            .And.Contain("Public exploit: yes").And.Contain("exploitation active");
    }
}
