using FluentAssertions;
using GwsBusinessSuite.Application.Overwatch;

namespace GwsBusinessSuite.Tests;

// Overwatch's power and telecom layer (04-12-26): OpenStreetMap data through Overpass.
public sealed class InfrastructureServiceTests
{
    [Fact]
    public void Parse_SplitsSitesFromLines_WithVoltagesAndNames()
    {
        const string json = """
            {"elements":[
              {"type":"way","id":11,"tags":{"power":"line","voltage":"400000;132000"},"geometry":[{"lat":51.5,"lon":-0.1},{"lat":51.51,"lon":-0.09}]},
              {"type":"way","id":12,"tags":{"man_made":"pipeline","substance":"gas"},"geometry":[{"lat":51.5,"lon":-0.2},{"lat":51.52,"lon":-0.21}]},
              {"type":"way","id":13,"tags":{"power":"substation","name":"Bankside","operator":"UKPN"},"geometry":[{"lat":51.50,"lon":-0.10},{"lat":51.52,"lon":-0.12}]},
              {"type":"node","id":14,"lat":51.53,"lon":-0.13,"tags":{"man_made":"mast","tower:type":"communication"}},
              {"type":"node","id":15,"lat":51.54,"lon":-0.14,"tags":{"power":"plant","plant:source":"gas"}},
              {"type":"way","id":16,"tags":{"power":"line"},"geometry":[{"lat":51.5,"lon":-0.1}]}
            ]}
            """;

        var view = InfrastructureService.Parse(json);

        view.Lines.Select(l => l.Title).Should().Equal("Power line, 400 kV / 132 kV", "Pipeline (gas)");
        view.Lines[0].Path[0].Should().Equal(-0.1, 51.5);
        view.Sites.Select(s => s.Title).Should().Equal("Substation", "Telecom mast", "Power plant (gas)");
        var substation = view.Sites[0];
        substation.Latitude.Should().BeApproximately(51.51, 0.001, "a way's site sits at its centre");
        substation.Detail.Should().StartWith("Bankside · Operated by UKPN");
        substation.Url.Should().Be("https://www.openstreetmap.org/way/13");
    }

    [Fact]
    public async Task InView_RefusesAViewTooWideToAsk() =>
        (await new InfrastructureService(new HttpClient(), Microsoft.Extensions.Logging.Abstractions.NullLogger<InfrastructureService>.Instance)
            .InViewAsync(52, 50, 1, -1)).Should().BeNull();
}
