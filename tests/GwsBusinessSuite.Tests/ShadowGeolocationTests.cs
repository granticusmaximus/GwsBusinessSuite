using FluentAssertions;
using GwsBusinessSuite.Application.Overwatch;

namespace GwsBusinessSuite.Tests;

// Overwatch shadow geolocation (04-12-26), after Bellingcat's ShadowFinder.
public sealed class ShadowGeolocationTests
{
    [Fact]
    public void SunElevation_IsOverheadAtTheTropicOnTheJuneSolsticeNoon() =>
        ShadowGeolocation.SunElevation(23.44, 0.4, new DateTimeOffset(2024, 6, 20, 12, 0, 0, TimeSpan.Zero)).Should().BeGreaterThan(89);

    [Fact]
    public void Elevation_FollowsTheShadowRatio()
    {
        ShadowGeolocation.ElevationFromShadow(10, 10).Should().BeApproximately(45, 1e-9);
        ShadowGeolocation.ElevationFromShadow(0, 10).Should().Be(double.NaN);
        ShadowGeolocation.ToleranceFor(10, 10, 0.05).Should().BeInRange(1.2, 1.6);
    }

    [Fact]
    public void Band_ContainsTheTruePlace_AndASecondShadowNarrowsIt()
    {
        // A pole in London at two times on one day.
        const double lat = 51.5, lon = -0.12;
        var morning = new DateTimeOffset(2024, 6, 20, 9, 0, 0, TimeSpan.Zero);
        var afternoon = new DateTimeOffset(2024, 6, 20, 15, 0, 0, TimeSpan.Zero);
        var first = new ShadowObservation(morning, ShadowGeolocation.SunElevation(lat, lon, morning), 1.0);
        var second = new ShadowObservation(afternoon, ShadowGeolocation.SunElevation(lat, lon, afternoon), 1.0);

        ShadowGeolocation.Matches(first, lat, lon).Should().BeTrue();
        var one = ShadowGeolocation.Band([first]);
        var both = ShadowGeolocation.Band([first, second]);

        one.Should().Contain(r => Math.Abs(r.Lat - lat) <= 0.25 && r.West <= lon && r.East >= lon);
        both.Should().Contain(r => Math.Abs(r.Lat - lat) <= 0.25 && r.West <= lon && r.East >= lon);
        both.Sum(r => r.East - r.West).Should().BeLessThan(one.Sum(r => r.East - r.West) / 4, "two shadows overlap to a far smaller area");
        ShadowGeolocation.Matches(first, -33.9, 151.2).Should().BeFalse("Sydney is in darkness then");
    }
}

// Overwatch historical imagery (04-12-26): Esri World Imagery Wayback releases.
public sealed class WaybackImageryTests
{
    [Fact]
    public void Releases_AreDatedNewestFirstWithCesiumTemplates()
    {
        var releases = WaybackImageryService.Parse("""
            {"10": {"itemTitle": "World Imagery (Wayback 2014-02-20)", "itemURL": "https://wayback.maptiles.arcgis.com/arcgis/rest/services/World_Imagery/WMTS/1.0.0/default028mm/MapServer/tile/10/{level}/{row}/{col}"},
             "64776": {"itemTitle": "World Imagery (Wayback 2023-08-31)", "itemURL": "https://wayback.maptiles.arcgis.com/arcgis/rest/services/World_Imagery/WMTS/1.0.0/default028mm/MapServer/tile/64776/{level}/{row}/{col}"},
             "99": {"itemTitle": "No date here", "itemURL": "https://example.test/{level}"},
             "100": {"itemTitle": "World Imagery (Wayback 2020-01-01)", "itemURL": "http://insecure.test/{level}/{row}/{col}"}}
            """);

        releases.Select(r => r.Id).Should().Equal(64776, 10);
        releases[0].Date.Should().Be(new DateOnly(2023, 8, 31));
        releases[0].TileUrlTemplate.Should().EndWith("/tile/64776/{z}/{y}/{x}");
    }
}

// Overwatch mapped surveillance (04-12-26): OpenStreetMap cameras and plate readers.
public sealed class SurveillanceCameraTests
{
    [Fact]
    public void Parse_NamesPlateReadersAndDetails()
    {
        var features = SurveillanceCameraService.Parse("""
            {"elements": [
              {"type": "node", "id": 1, "lat": 32.6, "lon": -83.6, "tags": {"man_made": "surveillance", "surveillance:type": "ALPR", "operator": "Flock Safety", "camera:direction": "90"}},
              {"type": "node", "id": 2, "lat": 32.7, "lon": -83.7, "tags": {"man_made": "surveillance", "surveillance": "public"}},
              {"type": "node", "id": 3}
            ]}
            """);

        features.Should().HaveCount(2);
        features[0].Title.Should().Be("Licence-plate reader");
        features[0].Detail.Should().Contain("Flock Safety").And.Contain("Faces 90°");
        features[0].Severity.Should().Be("moderate");
        features[1].Title.Should().Be("Surveillance camera");
        features[1].Url.Should().Be("https://www.openstreetmap.org/node/2");
    }

    [Fact]
    public async Task WideViews_AreNotQueried()
    {
        var service = new SurveillanceCameraService(new HttpClient(), Microsoft.Extensions.Logging.Abstractions.NullLogger<SurveillanceCameraService>.Instance);
        (await service.InViewAsync(40, 30, -80, -90)).Should().BeNull("a view wider than a metro area isn't sent to Overpass");
        SurveillanceCameraService.MaxSpanDegrees.Should().BeGreaterThanOrEqualTo(1.5, "a metro area shows without zooming to street level");
    }
}
