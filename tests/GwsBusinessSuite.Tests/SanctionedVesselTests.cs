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
}
