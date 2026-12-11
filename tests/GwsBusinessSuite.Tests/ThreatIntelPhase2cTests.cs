using System.Text;
using System.Text.Json;
using FluentAssertions;
using GwsBusinessSuite.Application.ThreatIntel;
using GwsBusinessSuite.Infrastructure.Services;

namespace GwsBusinessSuite.Tests;

// OSINT expansion phase 2c (04-12-26). Fixtures are trimmed from each source's live answer that day.
public sealed class ThreatIntelPhase2cTests
{
    [Theory]
    [InlineData("someone@Example.com", IndicatorKind.Email, "someone@example.com", "example.com")]
    [InlineData("AS15169", IndicatorKind.Asn, "AS15169", null)]
    [InlineData("asn 13335", IndicatorKind.Asn, "AS13335", null)]
    [InlineData("8.8.8.0/24", IndicatorKind.Cidr, "8.8.8.0/24", null)]
    [InlineData("1A1zP1eP5QGefi2DMPTfTL5SLmv7DivfNa", IndicatorKind.BitcoinAddress, "1A1zP1eP5QGefi2DMPTfTL5SLmv7DivfNa", null)]
    [InlineData("bc1qar0srrr7xfkvy5l643lydnw9re59gtzzwf5mdq", IndicatorKind.BitcoinAddress, "bc1qar0srrr7xfkvy5l643lydnw9re59gtzzwf5mdq", null)]
    [InlineData("0xde0B295669a9FD93d5F28D9Ec85E40f4cb697BAe", IndicatorKind.EthereumAddress, "0xde0b295669a9fd93d5f28d9ec85e40f4cb697bae", null)]
    [InlineData("example.com", IndicatorKind.Domain, "example.com", "example.com")]
    [InlineData("44d88612fea8a8f36de82e1278abb02f", IndicatorKind.Md5, "44d88612fea8a8f36de82e1278abb02f", null)]
    public void Classifier_RecognisesTheNewKinds(string input, IndicatorKind kind, string value, string? host)
    {
        var indicator = ThreatIndicatorClassifier.Classify(input);
        indicator.Kind.Should().Be(kind);
        indicator.Value.Should().Be(value);
        indicator.Host.Should().Be(host);
    }

    // IPAddress.TryParse reads "443" as 0.0.1.187; a port or shorthand isn't an address (04-12-26).
    [Theory]
    [InlineData("443", IndicatorKind.Unknown)]
    [InlineData("10.1", IndicatorKind.Unknown)]
    [InlineData("185.220.101.4", IndicatorKind.IpAddress)]
    [InlineData("[2001:db8::1]", IndicatorKind.IpAddress)]
    public void Classifier_NeedsAWholeAddress(string input, IndicatorKind kind) =>
        ThreatIndicatorClassifier.Classify(input).Kind.Should().Be(kind);

    [Fact]
    public void Extractor_PullsDistinctIndicatorsOutOfAReport()
    {
        const string report = """
            The actor used hxxps://evil[.]example/payload and 185.220.101.4, such as 3 servers in AS60729.
            C2 at bad-c2.example[.]net; contact abuse@example.org. Hash 44d88612fea8a8f36de82e1278abb02f (report.pdf).
            Exploits CVE-2024-3400 against 10.0.0.0/8 ranges; ransom to bc1qar0srrr7xfkvy5l643lydnw9re59gtzzwf5mdq.
            Again: 185.220.101.4 and https://evil.example/payload
            """;

        var found = ThreatIndicatorExtractor.Extract(report);

        found.Select(f => (f.Kind, f.Value)).Should().Equal(
            (IndicatorKind.Url, "https://evil.example/payload"),
            (IndicatorKind.IpAddress, "185.220.101.4"),
            (IndicatorKind.Asn, "AS60729"),
            (IndicatorKind.Domain, "bad-c2.example.net"),
            (IndicatorKind.Email, "abuse@example.org"),
            (IndicatorKind.Md5, "44d88612fea8a8f36de82e1278abb02f"),
            (IndicatorKind.Cve, "CVE-2024-3400"),
            (IndicatorKind.Cidr, "10.0.0.0/8"),
            (IndicatorKind.BitcoinAddress, "bc1qar0srrr7xfkvy5l643lydnw9re59gtzzwf5mdq"));
    }

    [Fact]
    public void Sanctions_CsvReaderHandlesQuotesSeparatorsAndLineBreaks()
    {
        var rows = SanctionsService.Csv(new StringReader("a,\"b, with comma\",\"line one\nline two\",\"say \"\"hi\"\"\"\r\nnext,row\n"), ',').ToList();
        rows.Should().HaveCount(2);
        rows[0].Should().Equal("a", "b, with comma", "line one\nline two", "say \"hi\"");
        rows[1].Should().Equal("next", "row");
    }

    [Fact]
    public void Sanctions_ReadsOfacUkAndEuAndMatchesNames()
    {
        var ofac = SanctionsService.ReadOfac(new StringReader(
            "36,\"AEROCARIBBEAN AIRLINES\",-0-,\"CUBA\",-0-,-0-,-0-,-0-,-0-,-0-,-0-,\"Havana, Cuba.\"\n" +
            "41020,\"ISIL KHORASAN\",-0-,\"SDGT] [FTO\",-0-,-0-,-0-,-0-,-0-,-0-,-0-,\"Digital Currency Address - TRX TVXHp8bMrpRd5HGy3w1yu9f87qwRrMHFp8.\"\n"));
        ofac.Entries.Select(e => e.Name).Should().Equal("AEROCARIBBEAN AIRLINES", "ISIL KHORASAN");
        ofac.Entries[1].Programme.Should().Be("SDGT, FTO");
        ofac.AddressRefs["TVXHp8bMrpRd5HGy3w1yu9f87qwRrMHFp8"].Should().Equal("41020");

        var uk = SanctionsService.ReadUk(new StringReader(
            "Report Date: 02-Dec-2026\n" +
            "Last Updated,Unique ID,OFSI Group ID,UN Reference Number,Name 6,Name 1,Name 2,Name 3,Name 4,Name 5,Name type,Alias strength,Title,Name non-latin script,Non-latin script type,Non-latin script language,Regime Name,Designation Type\n" +
            "04/08/2026,RUS0001,1,,ROSNEFT,,,,,,Primary Name,,,,,,The Russia (Sanctions) (EU Exit) Regulations 2019,Entity\n" +
            "04/08/2026,RUS0002,2,,PETROV,Ivan,,,,,Primary Name,,,,,,The Russia Regulations,Individual\n"));
        uk.Entries.Select(e => e.Name).Should().Equal("ROSNEFT", "Ivan PETROV");

        var eu = SanctionsService.ReadEu(new StringReader(
            "fileGenerationDate;Entity_LogicalId;Entity_EU_ReferenceNumber;Entity_SubjectType;Entity_Regulation_Programme;NameAlias_WholeName\n" +
            "2026-12-01;123;EU.1.2;enterprise;RUS;Rosneft Aero\n"));
        eu.Entries.Single().Type.Should().Be("Entity");

        var all = ofac.Entries.Concat(uk.Entries).Concat(eu.Entries).ToList();
        var matches = SanctionsService.Match(all, SanctionsService.Tokens("Rosneft"));
        matches.Select(m => (m.List, m.ExactName)).Should().Equal(("UK", true), ("EU", false));
        SanctionsService.Match(all, SanctionsService.Tokens("Aerocaribbean Airlines Ltd.")).Single().ExactName.Should().BeTrue("corporate suffixes are ignored");
        SanctionsService.Match(all, SanctionsService.Tokens("Petrov, Ivan")).Should().ContainSingle();
    }

    [Theory]
    [InlineData("", 0)]
    [InlineData("hello", 613153351)]
    [InlineData("The quick brown fox jumps over the lazy dog", 776992547)]
    public void Website_MurmurHash3MatchesReferenceVectors(string text, int expected) =>
        WebsiteReportService.MurmurHash3(Encoding.ASCII.GetBytes(text)).Should().Be(expected);

    [Fact]
    public void Website_ParsesObservatoryAndDetectsTechnologies()
    {
        WebsiteReportService.ParseObservatory("""
            {"id":138920169,"details_url":"https://developer.mozilla.org/en-US/observatory/analyze?host=grantwatson.dev","grade":"B+","score":80,"tests_failed":1,"tests_passed":11}
            """).Should().Be(new ObservatoryGrade("B+", 80, 11, 1, "https://developer.mozilla.org/en-US/observatory/analyze?host=grantwatson.dev"));

        var fingerprints = TechnologyFingerprints.Load(
        [
            """
            {"WordPress": {"cats": [1], "meta": {"generator": "^WordPress(?: ([\\d.]+))?\\;version:\\1"}, "implies": ["PHP"]},
             "PHP": {"cats": [27], "headers": {"X-Powered-By": "^php/?([\\d.]+)?\\;version:\\1"}},
             "Cloudflare": {"cats": [31], "headers": {"cf-ray": ""}},
             "jQuery": {"cats": [59], "scriptSrc": "jquery(?:-(\\d+\\.\\d+\\.\\d+))?(?:\\.min)?\\.js\\;version:\\1"},
             "Broken": {"cats": [1], "html": "(unclosed"}}
            """,
            """{"Fastspring": {"cats": [1], "headers": {"x-fs": ""}}, "FastSpring": {"cats": [1], "headers": {"x-fs2": ""}}}"""
        ], """{"1": {"name": "CMS"}, "27": {"name": "Programming languages"}, "31": {"name": "CDN"}, "59": {"name": "JavaScript libraries"}}""");

        var found = fingerprints.Detect("https://example.com/",
            new Dictionary<string, string> { ["cf-ray"] = "8a1b2c", ["server"] = "cloudflare" },
            new Dictionary<string, string>(),
            "<html><head><meta name=\"generator\" content=\"WordPress 6.7.1\"><script src=\"/js/jquery-3.7.1.min.js\"></script></head></html>");

        found.Select(t => t.Version is null ? t.Name : $"{t.Name} {t.Version}").Should().BeEquivalentTo("WordPress 6.7.1", "PHP", "Cloudflare", "jQuery 3.7.1");
        found.Single(t => t.Name == "Cloudflare").Categories.Should().Equal("CDN");
    }

    [Theory]
    [InlineData(new[] { "127.0.0.1" }, "doesn't resolve to a public address")]
    [InlineData(new[] { "169.254.169.254" }, "doesn't resolve to a public address")]
    [InlineData(new[] { "10.0.0.5", "fd00::1" }, "doesn't resolve to a public address")]
    [InlineData(new[] { "93.184.216.34", "192.168.1.10" }, "also resolves to a private address")]
    public void Website_RefusesToFetchNonPublicAddresses(string[] addresses, string reason)
    {
        var act = () => WebsiteReportService.PublicAddressOrThrow("internal.example", addresses.Select(System.Net.IPAddress.Parse).ToArray());
        act.Should().Throw<HttpRequestException>().WithMessage($"*{reason}*");
    }

    [Fact]
    public void Website_ConnectsToAPublicAddress() =>
        WebsiteReportService.PublicAddressOrThrow("example.com", [System.Net.IPAddress.Parse("93.184.216.34")]).ToString().Should().Be("93.184.216.34");

    [Fact]
    public void Crypto_ParsesMempoolAndBlockscout()
    {
        CryptoAddressService.ParseMempool("""{"chain_stats":{"funded_txo_count":2,"funded_txo_sum":250000000,"spent_txo_count":1,"spent_txo_sum":100000000,"tx_count":3}}""")
            .Should().Be((1.5m, 2.5m, 3));
        CryptoAddressService.ParseBlockscoutAddress("""{"coin_balance":"4774557507143609233781","ens_domain_name":null,"name":"Wrapped Ether"}""")
            .Should().Be((4774.557507143609233781m, "Wrapped Ether"));
        CryptoAddressService.ParseBlockscoutCounters("""{"transactions_count":"1234"}""").Should().Be(1234);
    }

    // Intelligence unit 20 (11-12-26): one hop out from a Bitcoin address.
    [Fact]
    public void Crypto_ReadsCounterpartiesOncePerDirection()
    {
        const string self = "bc1qself";
        var parties = CryptoAddressService.ParseCounterparties("""
            [{"txid":"t1","vin":[{"prevout":{"scriptpubkey_address":"bc1qpayer"}}],"vout":[{"scriptpubkey_address":"bc1qself"},{"scriptpubkey_address":"bc1qchange"}]},
             {"txid":"t2","vin":[{"prevout":{"scriptpubkey_address":"bc1qself"}}],"vout":[{"scriptpubkey_address":"bc1qshop"},{"scriptpubkey_address":"bc1qself"},{"scriptpubkey_type":"op_return"}]},
             {"txid":"t3","vin":[{"prevout":{"scriptpubkey_address":"bc1qpayer"}}],"vout":[{"scriptpubkey_address":"bc1qself"}]},
             {"txid":"t4","vin":[{"is_coinbase":true,"prevout":null}],"vout":[{"scriptpubkey_address":"bc1qself"}]}]
            """, self);

        parties.Should().Equal(("bc1qpayer", "received from", "t1"), ("bc1qshop", "sent to", "t2"));
        CryptoAddressService.ParseCounterparties("{}", self).Should().BeEmpty();
    }

    [Fact]
    public void Crypto_MarkdownNamesSanctionedCounterparties()
    {
        var match = new SanctionsMatch("OFAC SDN", "Garantex", "Entity", "CYBER2", null, "https://sanctionssearch.ofac.treas.gov/", true);
        var crypto = new CryptoAddressInfo("Bitcoin", "bc1qself", 0.1m, "BTC", 1m, 4, null, "https://mempool.space/address/bc1qself", [], [],
            [new CryptoCounterparty("bc1qbad", "sent to", "t2", match)], 3);
        crypto.SanctionedCounterparties![0].TxUrl.Should().Be("https://mempool.space/tx/t2");
        var md = ThreatInvestigationMarkdown.Build("bc1qself", "summary", DateTimeOffset.UnixEpoch, "grant",
            new ThreatInvestigationSnapshot(null, null, null, [], Crypto: crypto));
        md.Should().Contain("**Paid a sanctioned address** (OFAC SDN: Garantex): bc1qbad");
    }

    [Fact]
    public void Organisations_ParseGleifRecords()
    {
        var entities = OrganisationIntelService.ParseRecords("""
            {"data":[{"attributes":{"lei":"2138004XMWFIOIEVZN53","entity":{"legalName":{"name":"PALO ALTO NETWORKS HOLDING B.V."},
              "jurisdiction":"NL","status":"ACTIVE","legalAddress":{"city":"AMSTERDAM","country":"NL"}}}}]}
            """);
        entities.Single().Should().Be(new LegalEntity("2138004XMWFIOIEVZN53", "PALO ALTO NETWORKS HOLDING B.V.", "NL", "ACTIVE", "AMSTERDAM", "NL", null, null));
        entities.Single().Url.Should().Be("https://search.gleif.org/#/record/2138004XMWFIOIEVZN53");
    }

    [Fact]
    public void Asn_ParsesTeamCymruAndAnnouncedPrefixes()
    {
        NetworkIntelService.ParseCymruAs(["15169 | US | arin | 2000-03-30 | GOOGLE - Google LLC, US"])
            .Should().Be(new NetworkIntelService.CymruAs("US", "arin", new DateOnly(2000, 3, 30), "GOOGLE - Google LLC, US"));
        NetworkIntelService.ParseAnnouncedPrefixes(JsonDocument.Parse("""{"announced_space": {"v4": {"prefixes": 1259}, "v6": {"prefixes": 176}}}""").RootElement.Clone())
            .Should().Be((1259, 176));
    }
}
