using System.Text.RegularExpressions;
using FluentAssertions;
using GwsBusinessSuite.Application.Overwatch;

namespace GwsBusinessSuite.Tests;

// One set of map glyphs for the Mac, the web and the PWA (tactical, approved 12-12-26).
public sealed class OverwatchGlyphsTests
{
    private static readonly string RepoRoot = Path.GetFullPath(Path.Combine(AppContext.BaseDirectory, "../../../../.."));
    private static string GlyphsScript => Path.Combine(RepoRoot, "src/GwsBusinessSuite.Web/wwwroot/js/overwatch-glyphs.js");

    // The web reads the generated file; run with GWS_WRITE_GLYPHS=1 to write it after changing the catalogue.
    [Fact]
    public void TheWebCatalogue_IsGeneratedFromTheCSharpOne()
    {
        var expected = OverwatchGlyphs.ToJavaScript();
        if (Environment.GetEnvironmentVariable("GWS_WRITE_GLYPHS") == "1") File.WriteAllText(GlyphsScript, expected);
        File.ReadAllText(GlyphsScript).ReplaceLineEndings("\n").Should().Be(expected,
            "overwatch-glyphs.js is generated: run this test with GWS_WRITE_GLYPHS=1 to rewrite it");
    }

    [Fact]
    public void EveryPath_HoldsOnlyAbsoluteMoveLineCurveClose_InsideItsGrid()
    {
        foreach (var glyph in OverwatchGlyphs.All.Values)
        {
            glyph.Parts.Should().NotBeEmpty(glyph.Id);
            foreach (var part in glyph.Parts)
            {
                var commands = OverwatchGlyphs.Commands(part.Path);
                commands[0].Op.Should().Be('M', glyph.Id);
                commands.SelectMany(c => c.Points).Should().OnlyContain(v => v >= -1 && v <= 25, $"{glyph.Id} stays on its 24-unit grid");
                part.Stroke.Should().BeInRange(0, 3, glyph.Id);
            }
        }
        foreach (var path in OverwatchGlyphs.Frames.Values.Append(OverwatchGlyphs.Brackets).Append(OverwatchGlyphs.Leader))
            OverwatchGlyphs.Commands(path).SelectMany(c => c.Points).Should().OnlyContain(v => v >= -4 && v <= 48);
        OverwatchGlyphs.Frames.Keys.Should().BeEquivalentTo(Enum.GetValues<OverwatchGlyphs.Frame>());
        OverwatchGlyphs.Placement.Keys.Should().BeEquivalentTo(Enum.GetValues<OverwatchGlyphs.Frame>());
    }

    [Fact]
    public void Commands_ReadEachSegment_AndRefuseAnythingElse()
    {
        var commands = OverwatchGlyphs.Commands("M 1 2 L 3 4 C 5 6 7 8 9 10 Z");
        commands.Select(c => c.Op).Should().Equal('M', 'L', 'C', 'Z');
        commands[2].Points.Should().Equal(5, 6, 7, 8, 9, 10);
        FluentActions.Invoking(() => OverwatchGlyphs.Commands("M 1 2 a 1 1 0 0 1 2 2")).Should().Throw<FormatException>();
        FluentActions.Invoking(() => OverwatchGlyphs.Commands("M 1 2 L 3")).Should().Throw<FormatException>();
    }

    // Every glyph the Mac map (NativeShapes.Marker) or the web (macMarker) asks for is in the catalogue,
    // and the two ask for the same set.
    [Fact]
    public void BothMaps_AskOnlyForGlyphsInTheCatalogue_AndTheSameOnes()
    {
        var shapes = File.ReadAllText(Path.Combine(RepoRoot, "src/GwsBusinessSuite.Application/Overwatch/NativeShapes.cs"));
        var marker = shapes[shapes.IndexOf("public static MarkerStyle Marker(", StringComparison.Ordinal)..shapes.IndexOf("public static bool HasHeading(", StringComparison.Ordinal)];
        var mac = Regex.Matches(marker, "new\\(\"(?<s>[a-z-]+)\"").Select(m => m.Groups["s"].Value).ToHashSet();
        var js = File.ReadAllText(Path.Combine(RepoRoot, "src/GwsBusinessSuite.Web/wwwroot/js/tactical-globe.js"));
        var web = Regex.Matches(js, "macStyle\\('(?<s>[a-z-]+)'").Select(m => m.Groups["s"].Value).ToHashSet();

        mac.Should().HaveCountGreaterThan(45);
        mac.Except(OverwatchGlyphs.All.Keys).Should().BeEmpty("the Mac draws only catalogue glyphs");
        web.Should().BeEquivalentTo(mac, "the web asks for the glyphs the Mac does");
        OverwatchGlyphs.All.Keys.Except(mac).Should().BeEmpty("no glyph is left unused");
        OverwatchGlyphs.Get("no-such-glyph").Id.Should().Be(OverwatchGlyphs.Fallback);
    }

    [Theory]
    [InlineData("aircraft", OverwatchGlyphs.Frame.Moving)]
    [InlineData("cargo", OverwatchGlyphs.Frame.Moving)]
    [InlineData("camera", OverwatchGlyphs.Frame.Fixed)]
    [InlineData("quake", OverwatchGlyphs.Frame.Threat)]
    [InlineData("sanctioned", OverwatchGlyphs.Frame.Threat)]
    [InlineData("people", OverwatchGlyphs.Frame.Own)]
    public void TheFrame_SaysWhatKindOfThingItIs(string id, OverwatchGlyphs.Frame frame) =>
        OverwatchGlyphs.Get(id).Frame.Should().Be(frame);

    [Fact]
    public void MovingThings_WithAHeading_GetTheLeader_AndSanctionedOrDarkShipsDont()
    {
        NativeShapes.Marker("setAircraft", new Dictionary<string, object?> { ["heading"] = 270.0 }).Leader.Should().BeTrue();
        NativeShapes.Marker("setAircraft", new Dictionary<string, object?> { ["heading"] = null }).Leader.Should().BeFalse();
        NativeShapes.Marker("setShips", new Dictionary<string, object?> { ["heading"] = 90.0, ["type"] = "Tanker" })
            .Should().Be(new NativeShapes.MarkerStyle("tanker", NativeShapes.MarkerTone.Orange, false, true));
        NativeShapes.Marker("setShips", new Dictionary<string, object?> { ["heading"] = 90.0, ["dark"] = "yes" }).Leader.Should().BeFalse();
        NativeShapes.Marker("setShips", new Dictionary<string, object?> { ["heading"] = "abc" }).Leader.Should().BeFalse();
        OverwatchGlyphs.ClusterText(24).Should().Be("×24");
        OverwatchGlyphs.ClusterWidth(24).Should().Be(35);
    }
}

// Country shading on the Mac's map (12-12-26): what the page sends, as the bridge reads it.
public sealed class NativeCountryShadingTests
{
    private static Dictionary<string, object?> Country(string code, double alpha, params object?[][] polygons) =>
        new(StringComparer.Ordinal) { ["code"] = code, ["alpha"] = alpha, ["polygons"] = polygons };

    private static object?[] Ring(params double[] lonLat) => lonLat.Cast<object?>().ToArray();

    [Fact]
    public void CountryShading_GroupsCountriesByFill_KeepsHoles_AndDropsBadShapes()
    {
        var square = Ring(0, 0, 10, 0, 10, 10, 0, 10, 0, 0);
        var hole = Ring(2, 2, 4, 2, 4, 4, 2, 2);
        var layer = NativeShapes.CountryShading(
        [
            "people",
            new object?[]
            {
                Country("FR", 0.24, new object?[] { square, hole }),
                Country("DE", 0.24, new object?[] { square }),
                Country("IT", 0.5, new object?[] { square }),
                Country("XX", 0.5, new object?[] { Ring(1, 1, 2, 2) }),
                new Dictionary<string, object?> { ["code"] = "YY", ["polygons"] = new object?[] { new object?[] { square } } },
            },
            "#EF233C",
        ])!;

        layer.Layer.Should().Be("people");
        layer.Tone.Should().Be("#ef233c");
        layer.Steps.Select(s => s.Alpha).Should().Equal(0.24, 0.5);
        layer.Steps[0].Polygons.Should().HaveCount(2);
        layer.Steps[0].Polygons[0].Holes.Should().ContainSingle();
        layer.Steps[0].Polygons[0].Outer[1].Should().Be((0.0, 10.0), "rings are [lon, lat]");
        layer.Steps[1].Polygons.Should().ContainSingle("a ring of two points and a country without a fill draw nothing");
    }

    [Fact]
    public void CountryShading_RefusesAnOddLayer_AndFallsBackToTheAccent()
    {
        NativeShapes.CountryShading(["Peo|ple", Array.Empty<object?>(), "#ffffff"]).Should().BeNull();
        NativeShapes.CountryShading([null]).Should().BeNull();
        NativeShapes.CountryShading(["news", Array.Empty<object?>(), "rgb(1,2,3)"])!.Tone.Should().Be(OverwatchMapLook.Green);
    }

    [Fact]
    public void ShadingTitle_RoundTrips_AndOtherTitlesAreNotShading()
    {
        NativeShapes.ShadingStyle(NativeShapes.ShadingTitle("news", 0.3, "#7fa3d9")).Should().Be((0.3, "#7fa3d9"));
        NativeShapes.ShadingStyle("setPowerOutages").Should().BeNull();
        NativeShapes.ShadingStyle("shade|news|x|#7fa3d9").Should().BeNull();
    }
}

// Close in (12-12-26): the tag beside a moving thing, and which nodes become bare silhouettes.
public sealed class OverwatchCloseInTests
{
    [Theory]
    [InlineData("setAircraft", 35_040.0, 459.6, "FL350 460KT")]
    [InlineData("setAircraft", 9_950.0, 180.0, "10,000FT 180KT")]
    [InlineData("setAircraft", null, 250.0, "250KT")]
    [InlineData("setShips", null, 13.5, "14KN")]
    [InlineData("setShips", null, null, null)]
    [InlineData("setHazards", 1.0, 1.0, null)]
    public void Tag_SaysHeightAndSpeed(string operation, double? feet, double? knots, string? expected) =>
        NativeShapes.Tag(operation, new Dictionary<string, object?> { ["altitudeFeet"] = feet, ["speedKnots"] = knots }).Should().Be(expected);

    [Fact]
    public void OnlyUnflaggedMovingThings_BecomeSilhouettes()
    {
        NativeShapes.ShowsSilhouette(NativeShapes.Marker("setAircraft", new Dictionary<string, object?> { ["heading"] = 90.0 })).Should().BeTrue();
        NativeShapes.ShowsSilhouette(NativeShapes.Marker("setAircraft", new Dictionary<string, object?> { ["heading"] = 90.0, ["emergency"] = "7700" })).Should().BeFalse();
        NativeShapes.ShowsSilhouette(NativeShapes.Marker("setShips", new Dictionary<string, object?> { ["heading"] = 90.0, ["sanctioned"] = "OFAC" })).Should().BeFalse();
        NativeShapes.ShowsSilhouette(NativeShapes.Marker("setShips", new Dictionary<string, object?>())).Should().BeFalse("no heading, no turn");
        NativeShapes.ShowsSilhouette(NativeShapes.Marker("setCameraPins", new Dictionary<string, object?>())).Should().BeFalse();
    }
}
