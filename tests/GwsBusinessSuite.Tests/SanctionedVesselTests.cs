using FluentAssertions;
using GwsBusinessSuite.Application.Overwatch;
using GwsBusinessSuite.Infrastructure.Services;

namespace GwsBusinessSuite.Tests;

// Overwatch's ships layer flags a ship whose name matches a sanctioned vessel (04-12-26).
public sealed class SanctionedVesselTests
{
    [Fact]
    public void VesselIndex_KeepsOnlyVessels_AndMatchesAisNamesByTheirWords()
    {
        const string sdn = """
            15036,"ADRIAN DARYA 1","vessel","IRAN] [SDGT","-0- ","-0- ","-0- ","-0- ","-0- ","-0- ","-0- ","Vessel Registration Identification IMO 9116412."
            15037,"ADRIAN DARYA","individual","SDGT","-0- ","-0- ","-0- ","-0- ","-0- ","-0- ","-0- ","-0- "
            15038,"SEA","vessel","IRAN","-0- ","-0- ","-0- ","-0- ","-0- ","-0- ","-0- ","-0- "
            """;
        var vessels = SanctionsService.VesselIndex(SanctionsService.ReadOfac(new StringReader(sdn)).Entries);

        vessels.Keys.Should().Equal("ADRIAN DARYA 1");
        vessels.ContainsKey(SanctionsService.VesselKey("Adrian-Darya 1")).Should().BeTrue();
        vessels.ContainsKey(SanctionsService.VesselKey("ADRIAN DARYA")).Should().BeFalse("only the vessel's own name counts");
        vessels["ADRIAN DARYA 1"].List.Should().Be("OFAC");
    }

    [Fact]
    public void MacMarker_ForASanctionedShip_IsRedAndProminent()
    {
        var item = new Dictionary<string, object?> { ["name"] = "ADRIAN DARYA 1", ["type"] = "tanker", ["sanctioned"] = "OFAC SANCTIONS" };
        var marker = NativeShapes.Marker("setShips", item);
        marker.Symbol.Should().Be("exclamationmark.octagon.fill");
        marker.Tone.Should().Be(NativeShapes.MarkerTone.Red);
    }

    // Sanctioned aircraft (11-12-26): OFAC's Mode S code is the ICAO24 a flight feed carries.
    [Fact]
    public void ModeS_IsReadFromRemarks()
    {
        const string sdn = """
            32211,"EP-MNE","aircraft","IRAN] [SDGT","-0- ","-0- ","-0- ","-0- ","-0- ","-0- ","Mahan Air","Aircraft Construction Number (also called L/N or S/N or F/N) 1093; Aircraft Manufacture Date 1991; Aircraft Model A300; Aircraft Mode S Transponder Code 73063D; Aircraft Tail Number EP-MNE."
            """;
        var data = SanctionsService.ReadOfac(new StringReader(sdn));
        data.ModeSRefs.Should().ContainKey("73063D").WhoseValue.Should().Equal("32211");
        GwsBusinessSuite.Application.ThreatIntel.SanctionedAircraft.ModeSKey(" 73063d ").Should().Be("73063D");
        GwsBusinessSuite.Application.ThreatIntel.SanctionedAircraft.ModeSKey("7306").Should().BeNull();
        GwsBusinessSuite.Application.ThreatIntel.SanctionedAircraft.ModeSKey("ZZZZZZ").Should().BeNull();
    }

    [Fact]
    public void MacMarker_ForASanctionedAircraft_IsRedUnlessItsAnEmergency()
    {
        var listed = new Dictionary<string, object?> { ["id"] = "73063d", ["sanctioned"] = "OFAC SANCTIONS · MODE S 73063D" };
        NativeShapes.Marker("setAircraft", listed).Symbol.Should().Be("exclamationmark.octagon.fill");
        NativeShapes.Marker("setAircraft", new Dictionary<string, object?>(listed) { ["emergency"] = "General emergency (7700)" }).Symbol
            .Should().Be("airplane.circle.fill", "an emergency squawk outranks the listing");
        NativeShapes.Marker("setAircraft", new Dictionary<string, object?> { ["id"] = "abc123" }).Symbol.Should().Be("airplane");
    }
}
