using System.Text.Json;
using FluentAssertions;
using GwsBusinessSuite.Application.Abstractions;
using GwsBusinessSuite.Application.Hazards;
using GwsBusinessSuite.Application.ThreatIntel;
using GwsBusinessSuite.Infrastructure.Services;

namespace GwsBusinessSuite.Tests;

// Intelligence plan units 12-14 (11-12-26): STIX 2.1 for cases, OONI censorship and RIS route
// origins, and the EUVD, Red Hat CSAF and SigmaHQ additions to a CVE's exploit picture.
public sealed class IntelligenceSourcesTests
{
    // ---- Unit 14: exploitability ---------------------------------------------------------------

    [Fact]
    public void Euvd_ReadsScoresExploitationAndProducts()
    {
        var euvd = ExploitIntelService.ParseEuvd("""
            {"id":"EUVD-2024-31989","baseScore":10.0,"baseScoreVersion":"3.1","epss":97.5,
             "exploitedSince":"Apr 12, 2024, 12:00:00 AM",
             "enisaIdProduct":[{"product":{"name":"PAN-OS","vendor":{"name":"Palo Alto Networks"}},"product_version":"11.1.0 <11.1.2-h3"},
                               {"product":{"name":"PAN-OS","vendor":{"name":"Palo Alto Networks"}},"product_version":"11.0.0 <11.0.4-h1"}]}
            """);

        euvd.Should().NotBeNull();
        euvd!.Id.Should().Be("EUVD-2024-31989");
        euvd.BaseScore.Should().Be(10.0);
        euvd.Epss.Should().Be(97.5);
        euvd.ExploitedSince.Should().Be(new DateOnly(2024, 4, 12));
        euvd.Products.Should().Equal("Palo Alto Networks PAN-OS");
        euvd.Url.Should().Be("https://euvd.enisa.europa.eu/vulnerability/EUVD-2024-31989");
        ExploitIntelService.ParseEuvd("""{"message":"not found"}""").Should().BeNull();
    }

    [Fact]
    public void CsafVex_CountsProductsByStatus()
    {
        var advisory = ExploitIntelService.ParseCsafVex("""
            {"document":{"title":"xz: malicious code","aggregate_severity":{"text":"Critical"},"tracking":{"current_release_date":"2026-11-23T13:58:23+00:00"}},
             "vulnerabilities":[{"cve":"CVE-2024-3094","product_status":{"fixed":["a","b"],"known_affected":["c"],"known_not_affected":["d","e","f"]}}]}
            """, "Red Hat", "https://access.redhat.com/security/cve/CVE-2024-3094");

        advisory.Should().Be(new VendorAdvisory("Red Hat", "xz: malicious code", "Critical", 2, 1, 3, 0,
            new DateTimeOffset(2026, 11, 23, 13, 58, 23, TimeSpan.Zero), "https://access.redhat.com/security/cve/CVE-2024-3094"));
        ExploitIntelService.ParseCsafVex("""{"document":{}}""", "Red Hat", "x").Should().BeNull();
    }

    [Fact]
    public void Sigma_IndexesRulesByTheCveInTheirPath()
    {
        var index = ExploitIntelService.ParseSigmaTree(new StringReader("""
            {"tree":[
              {"path":"rules-emerging-threats/2024/Exploits/CVE-2024-3400/paloalto_globalprotect_exploit_cve_2024_3400_command_injection.yml"},
              {"path":"rules-emerging-threats/2024/Exploits/CVE-2024-3400/file_event_cve_2024_3400.yml"},
              {"path":"regression_data/rules-emerging-threats/2024/Exploits/CVE-2024-49113/info.yml"},
              {"path":"rules/windows/process_creation/proc_creation_win_exploit_cve_2021_44228.yml"},
              {"path":"rules/windows/README.md"}
            ]}
            """));

        index.Keys.Should().BeEquivalentTo("CVE-2024-3400", "CVE-2021-44228");
        index["CVE-2024-3400"].Should().HaveCount(2);
        index["CVE-2021-44228"].Single().Url.Should().Be("https://github.com/SigmaHQ/sigma/blob/master/rules/windows/process_creation/proc_creation_win_exploit_cve_2021_44228.yml");
    }

    [Fact]
    public void ExploitIntel_SavedBeforeUnit14_StillLoads_AndDetectionComesFromSigmaOrNuclei()
    {
        var old = JsonSerializer.Deserialize<ExploitIntel>("""{"cveId":"CVE-2024-3400","exploitDb":[],"gitHubPocs":[],"template":null,"ssvc":null,"errors":[]}""",
            new JsonSerializerOptions(JsonSerializerDefaults.Web));
        old!.Euvd.Should().BeNull();
        old.HasDetection.Should().BeFalse();

        (old with { SigmaRules = [new SigmaRule("rule", "rules/x.yml")] }).HasDetection.Should().BeTrue();
        (old with { Template = new NucleiTemplate("t", "high", "x.yaml") }).HasDetection.Should().BeTrue();
    }

    // ---- Unit 13: censorship and route hijacks ---------------------------------------------------

    [Fact]
    public void Ooni_GroupsBlocksStillInForceByCountry()
    {
        var now = new DateTimeOffset(2026, 12, 11, 0, 0, 0, TimeSpan.Zero);
        var blocks = InternetOutageService.ParseOoni("""
            {"incidents":[
              {"title":"Russia blocked Telegram","slug":"2026-russia-telegram","start_time":"2026-03-20T00:00:00.000000Z","end_time":null,"published":true,"CCs":["RU"]},
              {"title":"Russia blocked Bluesky","slug":"2026-russia-bluesky","start_time":"2026-04-11T00:00:00.000000Z","end_time":null,"published":true,"CCs":["RU"]},
              {"title":"Old block, lifted","slug":"old","start_time":"2020-01-01T00:00:00Z","end_time":"2021-01-01T00:00:00Z","published":true,"CCs":["TR"]},
              {"title":"Just lifted","slug":"recent","start_time":"2026-11-01T00:00:00Z","end_time":"2026-12-08T00:00:00Z","published":true,"CCs":["NP"]},
              {"title":"Draft","slug":"draft","start_time":"2026-11-01T00:00:00Z","end_time":null,"published":false,"CCs":["GA"]}
            ]}
            """, WorldNewsPlaces.Instance, now);

        blocks.Select(b => b.Id).Should().Equal("ooni-NP", "ooni-RU");
        var russia = blocks.Single(b => b.Id == "ooni-RU");
        russia.Kind.Should().Be(HazardKinds.Internet);
        russia.Title.Should().StartWith("Censorship - ");
        russia.Detail.Should().StartWith("Russia blocked Bluesky (since 11-04-26) · Russia blocked Telegram (since 20-03-26)");
        russia.Url.Should().Be("https://explorer.ooni.org/findings/2026-russia-bluesky");
    }

    [Fact]
    public void RoutingStatus_ListsEveryOriginAs()
    {
        using var doc = JsonDocument.Parse("""
            {"first_seen":{"origin":"15169","time":"2002-11-06T16:00:00"},
             "origins":[{"origin":64500,"route_objects":[]},{"origin":15169,"route_objects":["RADB"]}],
             "visibility":{"v4":{"ris_peers_seeing":300,"total_ris_peers":320}}}
            """);
        NetworkIntelService.ParseRouting(doc.RootElement)!.Origins.Should().Equal(15169, 64500);
    }

    // ---- Unit 12: STIX 2.1 ------------------------------------------------------------------------

    private static ThreatCaseDetail SampleCase()
    {
        var at = new DateTimeOffset(2026, 12, 11, 9, 0, 0, TimeSpan.Zero);
        var caseId = Guid.Parse("11111111-1111-4111-8111-111111111111");
        var ip = new ThreatCaseEntryView(Guid.Parse("22222222-2222-4222-8222-222222222222"), "indicator", "203.0.113.7", "Scanner", "IpAddress", null, null, null, null, null, at);
        var hash = new ThreatCaseEntryView(Guid.NewGuid(), "indicator", new string('a', 64), null, "Sha256", null, null, null, null, null, at.AddMinutes(1));
        var cve = new ThreatCaseEntryView(Guid.NewGuid(), "indicator", "cve-2024-3400", "PAN-OS", "Cve", null, null, null, null, null, at.AddMinutes(2));
        var quote = new ThreatCaseEntryView(Guid.NewGuid(), "indicator", "https://evil.example/it's", null, "Url", null, null, null, null, null, at.AddMinutes(3));
        var hypothesis = new ThreatCaseEntryView(Guid.NewGuid(), "hypothesis", "It's a botnet", null, null, null, "supported", null, null, null, at.AddMinutes(4));
        var file = new ThreatCaseEntryView(Guid.NewGuid(), "evidence", "capture.pcap", null, null, null, null, new string('b', 64), 2048, null, at.AddMinutes(5));
        var profile = new ThreatCaseEntryView(Guid.NewGuid(), "indicator", "https://github.com/someone", null, "Public profile", null, null, null, null, null, at.AddMinutes(6));
        return new ThreatCaseDetail(
            new ThreatCaseSummary(caseId, "VPN brute force", "From the firewall log", "open", 7, at, null, null),
            [ip, hash, cve, quote, hypothesis, file, profile],
            [new ThreatCaseLinkView(hypothesis.Id, ip.Id, true)],
            new ThreatCaseGraph([], []), []);
    }

    [Fact]
    public void Stix_ExportsABundleWithPatternsNotesAndFiles()
    {
        var detail = SampleCase();
        var json = ThreatCaseStix.Export(detail, "analyst", DateTimeOffset.UnixEpoch);
        using var doc = JsonDocument.Parse(json);
        var objects = doc.RootElement.GetProperty("objects").EnumerateArray().ToList();
        string Type(JsonElement o) => o.GetProperty("type").GetString()!;

        doc.RootElement.GetProperty("type").GetString().Should().Be("bundle");
        objects.Select(Type).Should().Equal("identity", "report", "indicator", "indicator", "vulnerability", "indicator", "note", "file", "note");
        objects.Should().OnlyContain(o => o.GetProperty("spec_version").GetString() == "2.1");
        var patterns = objects.Where(o => Type(o) == "indicator").Select(o => o.GetProperty("pattern").GetString()).ToList();
        patterns.Should().Equal("[ipv4-addr:value = '203.0.113.7']", $"[file:hashes.'SHA-256' = '{new string('a', 64)}']", "[url:value = 'https://evil.example/it\\'s']");
        objects.Single(o => Type(o) == "vulnerability").GetProperty("name").GetString().Should().Be("CVE-2024-3400");
        objects.Single(o => Type(o) == "file").GetProperty("hashes").GetProperty("SHA-256").GetString().Should().Be(new string('b', 64));
        var hypothesis = objects.First(o => Type(o) == "note");
        hypothesis.GetProperty("content").GetString().Should().Be("Verdict: supported\nFor: 203.0.113.7");
        var report = objects[1];
        report.GetProperty("object_refs").GetArrayLength().Should().Be(7);
        report.GetProperty("name").GetString().Should().Be("VPN brute force");

        ThreatCaseStix.Export(detail, "analyst", DateTimeOffset.UnixEpoch).Should().Be(json, "the same case exports the same ids");
    }

    [Fact]
    public void Stix_RoundTripsThroughImport()
    {
        var bundle = ThreatCaseStix.Parse(ThreatCaseStix.Export(SampleCase(), "analyst", DateTimeOffset.UnixEpoch));

        bundle.Should().NotBeNull();
        bundle!.Title.Should().Be("VPN brute force");
        bundle.Description.Should().Be("From the firewall log");
        bundle.Entries.Where(e => e.Kind == "indicator").Select(e => (e.IndicatorKind, e.Title)).Should().BeEquivalentTo(new[]
        {
            ("IpAddress", "203.0.113.7"), ("Sha256", new string('a', 64)), ("Cve", "CVE-2024-3400"), ("Url", "https://evil.example/it's"), ("Sha256", new string('b', 64)),
        });
        bundle.Entries.Where(e => e.Kind == "note").Select(e => e.Title).Should().BeEquivalentTo("Hypothesis: It's a botnet", "https://github.com/someone");
    }

    [Fact]
    public void Stix_ImportsOtherToolsObjectsAndRejectsNonBundles()
    {
        var bundle = ThreatCaseStix.Parse("""
            {"type":"bundle","id":"bundle--1","objects":[
              {"type":"indicator","name":"Two","pattern":"[domain-name:value = 'bad.example'] OR [autonomous-system:number = 64500]","pattern_type":"stix"},
              {"type":"indicator","name":"Sigma","pattern":"title: x","pattern_type":"sigma"},
              {"type":"malware","name":"Emotet","description":"Loader"},
              {"type":"email-addr","value":"phish@bad.example"},
              {"type":"relationship","source_ref":"a","target_ref":"b"},
              {"type":"x-custom-thing"}
            ]}
            """);

        bundle!.Title.Should().Be("Imported STIX bundle");
        bundle.Entries.Should().BeEquivalentTo(new ThreatCaseStix.ImportedEntry[]
        {
            new("indicator", "bad.example", "Two", "Domain"),
            new("indicator", "AS64500", "Two", "Asn"),
            new("note", "Sigma", "title: x", null),
            new("note", "Malware: Emotet", "Loader", null),
            new("indicator", "phish@bad.example", null, "Email"),
        });
        bundle.Skipped.Should().Be(1);
        ThreatCaseStix.Parse("""{"type":"report"}""").Should().BeNull();
        ThreatCaseStix.Parse("not json").Should().BeNull();
    }
}
