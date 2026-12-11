using System.Text.Json;
using FluentAssertions;
using GwsBusinessSuite.Application.Briefings;
using GwsBusinessSuite.Application.CameraIntel;
using GwsBusinessSuite.Application.Hazards;
using GwsBusinessSuite.Application.LiveLayers;
using GwsBusinessSuite.Application.Overwatch;
using GwsBusinessSuite.Application.ThreatIntel;
using GwsBusinessSuite.Infrastructure.Services;
using Microsoft.Extensions.Logging.Abstractions;

namespace GwsBusinessSuite.Tests;

// Intelligence plan units 15-17 (11-12-26): Admiralty grades and the INTSUM, the area brief's new
// sources, and sanctioned (by IMO) and dark ships.
public sealed class IntelligenceTradecraftTests
{
    // ---- Unit 15 ----------------------------------------------------------------------------------

    [Theory]
    [InlineData("A1", true)]
    [InlineData("f6", true)]
    [InlineData("G1", false)]
    [InlineData("A7", false)]
    [InlineData("A", false)]
    [InlineData(null, false)]
    public void Admiralty_ParsesOnlyRealGrades(string? grade, bool valid) => (AdmiraltyGrade.Parse(grade) is not null).Should().Be(valid);

    [Fact]
    public void Admiralty_WeightsAndConfidence()
    {
        AdmiraltyGrade.Weight("A1").Should().Be(1);
        AdmiraltyGrade.Weight(null).Should().Be(0.5, "ungraded counts half");
        AdmiraltyGrade.Weight("E5").Should().BeLessThan(AdmiraltyGrade.Weight("B2"));
        AdmiraltyGrade.StixConfidence("B2").Should().Be(68);
        AdmiraltyGrade.StixConfidence("F3").Should().BeNull("a source that can't be judged has no confidence");
        AdmiraltyGrade.Explain("b2").Should().Be("usually reliable source, probably true");
    }

    private static ThreatCaseDetail GradedCase()
    {
        var at = new DateTimeOffset(2026, 12, 11, 9, 0, 0, TimeSpan.Zero);
        ThreatCaseEntryView Entry(string kind, string title, string? grade, string? verdict = null, string? body = null, string? indicatorKind = null) =>
            new(Guid.NewGuid(), kind, title, body, indicatorKind, null, verdict, null, null, null, at, grade);
        var ip = Entry("indicator", "203.0.113.7", "A1", indicatorKind: "IpAddress");
        var tip = Entry("note", "Tip from a forum", "E5");
        var log = Entry("note", "Firewall log", null);
        var botnet = Entry("hypothesis", "It's a botnet", null, ThreatCaseVerdicts.Supported);
        var insider = Entry("hypothesis", "An insider did it", null, ThreatCaseVerdicts.Open, body: "Who had VPN access?");
        return new ThreatCaseDetail(
            new ThreatCaseSummary(Guid.NewGuid(), "VPN brute force", null, "open", 5, at, null, null),
            [ip, tip, log, botnet, insider],
            [new ThreatCaseLinkView(botnet.Id, ip.Id, true), new ThreatCaseLinkView(botnet.Id, tip.Id, false), new ThreatCaseLinkView(insider.Id, tip.Id, true)],
            new ThreatCaseGraph([], []), []);
    }

    [Fact]
    public void Intsum_JudgesEachHypothesisFromItsGradedEvidence()
    {
        var judgements = ThreatCaseIntsum.Judgements(GradedCase());

        judgements.Select(j => j.Hypothesis.Title).Should().Equal("It's a botnet", "An insider did it");
        judgements[0].Probability.Should().BeApproximately((1 + 1.0) / (2 + 1.0 + 0.02), 1e-9, "an A1 for outweighs an E5 against");
        judgements[1].Probability.Should().BeApproximately((1 + 0.02) / (2 + 0.02), 1e-9);
    }

    [Fact]
    public void Intsum_WritesBottomLineJudgementsGapsAndMasks()
    {
        var md = ThreatCaseIntsum.Build(GradedCase(), "grant", new DateTimeOffset(2026, 12, 11, 14, 5, 0, TimeSpan.Zero), mask: false);

        md.Should().StartWith("# INTSUM: VPN brute force")
            .And.Contain("Prepared 11-12-26 14:05 UTC by grant")
            .And.Contain("- We assess that it's a botnet. On the graded evidence this is likely (55–80%).")
            .And.Contain("  - For: [A1] 203[.]0[.]113[.]7", "unmasked reports write indicators defanged")
            .And.Contain("  - Against: [E5] Tip from a forum")
            .And.Contain("1 of 3 evidence items are ungraded")
            .And.Contain("Open questions on \"An insider did it\": Who had VPN access?")
            .And.Contain("## What would change this assessment");

        var masked = ThreatCaseIntsum.Build(GradedCase(), "grant", DateTimeOffset.UnixEpoch, mask: true);
        masked.Should().NotContain("203.0.113.7").And.NotContain("by grant").And.Contain("[A1] IND-1");
    }

    [Fact]
    public void Stix_CarriesTheGradeAsConfidenceAndALabel()
    {
        using var doc = JsonDocument.Parse(ThreatCaseStix.Export(GradedCase(), "grant", DateTimeOffset.UnixEpoch));
        var indicator = doc.RootElement.GetProperty("objects").EnumerateArray().Single(o => o.GetProperty("type").GetString() == "indicator");

        indicator.GetProperty("confidence").GetInt32().Should().Be(100);
        indicator.GetProperty("labels").EnumerateArray().Select(l => l.GetString()).Should().Contain("admiralty:A1");
    }

    // ---- Unit 16 ----------------------------------------------------------------------------------

    [Fact]
    public void AreaBrief_AddsInternetCensorshipAndDarkShipsInView()
    {
        var view = new BoundingBox(60, 50, 40, 20);
        var facts = new BriefingFacts("view", DateTimeOffset.UnixEpoch, []);
        HazardFeature Feature(string id, string title, double lat, double lon) => new(id, HazardKinds.Internet, title, "detail", lat, lon, "moderate", "", null);
        var silent = new DarkShip(new Ship(230000001, "NORTHERN STAR", 59.5, 24.5, 12, null, null, "tanker", null, DateTimeOffset.UnixEpoch), TimeSpan.FromHours(3));

        var briefed = OverwatchBriefing.AddNetworkAndDarkShips(facts, view,
            [Feature("ooni-RU", "Censorship - Russia", 55.7, 37.6), Feature("ioda-BR", "Internet outage - Brazil", -10, -55)], [silent]);

        briefed.Facts.Select(f => f.Kind).Should().Equal("censorship", "dark-vessel");
        briefed.Facts[1].Text.Should().StartWith("AIS went silent: NORTHERN STAR was under way at 12 kt and hasn't reported for 3 h");
        OverwatchAreaService.InternetItems(view, [Feature("ooni-RU", "x", 55.7, 37.6), Feature("ioda-BR", "y", -10, -55)])
            .Select(f => f.Id).Should().Equal("ooni-RU");
    }

    // ---- Unit 17 ----------------------------------------------------------------------------------

    [Theory]
    [InlineData(9116412, true)]
    [InlineData(9676606, true)]
    [InlineData(9116413, false)]
    [InlineData(123456, false)]
    public void Imo_CheckDigit(long imo, bool valid) => SanctionsService.IsValidImo(imo).Should().Be(valid);

    [Fact]
    public void SanctionedVessels_AreIndexedByImoFromOfacRemarksAndTheUkColumn()
    {
        const string sdn = """
            15036,"ADRIAN DARYA 1","vessel","IRAN] [SDGT","-0- ","-0- ","-0- ","-0- ","-0- ","-0- ","-0- ","Vessel Registration Identification IMO 9116412."
            15037,"BAD CHECK","vessel","IRAN","-0- ","-0- ","-0- ","-0- ","-0- ","-0- ","-0- ","IMO 9116413."
            """;
        const string uk = """
            Report Date: 11-Dec-2026
            Last Updated,Unique ID,Name 6,Name 1,Name 2,Name 3,Name 4,Name 5,Regime Name,Designation Type,IMO number
            01/01/2026,RUS1,SEA PRIDE,,,,,,Russia,Ship,9676606
            """;
        var entries = SanctionsService.ReadOfac(new StringReader(sdn)).Entries.Concat(SanctionsService.ReadUk(new StringReader(uk)).Entries);

        var imos = SanctionsService.VesselImoIndex(entries);

        imos.Keys.Should().BeEquivalentTo(new long[] { 9116412, 9676606 }, "a number failing its check digit is ignored");
        imos[9116412].List.Should().Be("OFAC");
        imos[9676606].List.Should().Be("UK");
    }

    [Fact]
    public void Ais_StaticDataCarriesTheImoIntoTheShip()
    {
        var clock = TimeProvider.System;
        using var service = new ShipService(null, NullLogger<ShipService>.Instance, clock);
        service.Ingest("""{"MessageType":"ShipStaticData","MetaData":{"MMSI":230000001},"Message":{"ShipStaticData":{"Name":"ADRIAN DARYA 1","ImoNumber":9116412,"Type":80}}}""");
        service.Ingest("""{"MessageType":"PositionReport","MetaData":{"MMSI":230000001},"Message":{"PositionReport":{"Latitude":36.1,"Longitude":-5.3,"Sog":11.5}}}""");

        service.ShipsIn(new BoundingBox(40, 30, 0, -10)).Single().Imo.Should().Be(9116412);
    }

    [Fact]
    public void DarkShips_AreMovingShipsSilentWhileWeKeptListening()
    {
        var now = new DateTimeOffset(2026, 12, 11, 12, 0, 0, TimeSpan.Zero);
        Ship At(long mmsi, double knots, double hoursAgo) => new(mmsi, $"SHIP {mmsi}", 59, 24, knots, null, null, null, null, now.AddHours(-hoursAgo));
        var ships = new[]
        {
            At(1, 12, 3),    // moving, silent 3 h: dark
            At(2, 0.2, 3),   // anchored: anchored ships report slowly
            At(3, 12, 0.2),  // heard recently
            At(4, 12, 30),   // gone too long to say
            At(5, 12, 5),    // we only started listening 4 h ago
        };

        var dark = ShipService.FindDark(ships, now, ship => ship.Mmsi == 5 ? now.AddHours(-4) : now.AddHours(-10));

        dark.Select(d => d.Ship.Mmsi).Should().Equal(1);
        dark[0].Silent.Should().Be(TimeSpan.FromHours(3));
    }

    [Fact]
    public void MacMarker_ForADarkShip_IsAProminentGreySignalSlash()
    {
        var marker = NativeShapes.Marker("setShips", new Dictionary<string, object?> { ["name"] = "SHIP", ["dark"] = "AIS SILENT 3 H" });
        marker.Symbol.Should().Be("wifi.slash");
        marker.Tone.Should().Be(NativeShapes.MarkerTone.Gray);
        marker.Prominent.Should().BeTrue();
    }
}
