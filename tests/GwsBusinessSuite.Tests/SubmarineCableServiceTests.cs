using FluentAssertions;
using GwsBusinessSuite.Application.Overwatch;

namespace GwsBusinessSuite.Tests;

// Overwatch's submarine cable layer (04-12-26); the fixture is trimmed from TeleGeography's answer.
public sealed class SubmarineCableServiceTests
{
    [Fact]
    public void Parse_MergesACablesFeaturesAndRoundsCoordinates()
    {
        const string json = """
            {"type":"FeatureCollection","features":[
              {"type":"Feature","properties":{"id":"kysttele2-kt2","name":"KystTele2 (KT2)","color":"#939597","feature_id":"kysttele2-kt2-0"},
               "geometry":{"type":"MultiLineString","coordinates":[[[10.39205906,63.43],[10.3921,63.4301],[12.5,65.25]]]}},
              {"type":"Feature","properties":{"id":"kysttele2-kt2","name":"KystTele2 (KT2)","color":"#939597","feature_id":"kysttele2-kt2-1"},
               "geometry":{"type":"LineString","coordinates":[[12.5,65.25],[17.1458,68.4821]]}},
              {"type":"Feature","properties":{"id":"bad","name":"No colour","color":"red"},
               "geometry":{"type":"LineString","coordinates":[[0,0],[1,1]]}},
              {"type":"Feature","properties":{"id":"short","name":"One point"},
               "geometry":{"type":"LineString","coordinates":[[0,0]]}}
            ]}
            """;

        var cables = SubmarineCableService.Parse(json);

        cables.Select(c => c.Id).Should().Equal("kysttele2-kt2", "bad");
        var kt2 = cables[0];
        kt2.Color.Should().Be("#939597");
        kt2.Lines.Should().HaveCount(2);
        kt2.Lines[0].Should().HaveCount(2, "points within about 100 m collapse into one");
        kt2.Lines[0][0].Should().Equal(10.392, 63.43);
        cables[1].Color.Should().Be("#7fa3d9", "an invalid colour falls back to the accent");
    }
}
