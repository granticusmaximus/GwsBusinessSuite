using FluentAssertions;
using GwsBusinessSuite.Application.CameraIntel;

namespace GwsBusinessSuite.Tests;

// 05-12-26: Maryland CHART (live video), ALERTCalifornia (wildfire cameras) and Austin, each
// parsed from the shape the source returned that day.
public sealed class MoreCameraSourcesTests
{
    [Fact]
    public void MarylandChart_PlaysEachOnlineCameraFromItsOwnStateStreamServer()
    {
        const string json = """
            [
              {"cctvIp":"strmr5.sha.maryland.gov","commMode":"ONLINE","description":"I-270 & Old Hundred Rd (MD 109)(CAM 165)","id":"7a00a1dc01250075004d823633235daa","lat":39.2773,"lon":-77.3236},
              {"cctvIp":"strmr5.sha.maryland.gov","commMode":"OFFLINE","description":"Off","id":"7a00a1dc01250075004d823633235dab","lat":39.2,"lon":-77.3},
              {"cctvIp":"evil.example.com","commMode":"ONLINE","description":"Elsewhere","id":"7a00a1dc01250075004d823633235dac","lat":39.2,"lon":-77.3},
              {"cctvIp":"strmr5.sha.maryland.gov","commMode":"ONLINE","description":"Bad id","id":"../../x","lat":39.2,"lon":-77.3}
            ]
            """;

        var cameras = MarylandChartCameraProvider.Parse(json, "Maryland CHART");

        cameras.Should().ContainSingle().Which.Should().Match<CameraFeed>(c =>
            c.Name == "Maryland: I-270 & Old Hundred Rd (MD 109)(CAM 165)"
            && c.StreamKind == CameraStreamKind.Hls
            && c.StreamUrl == "https://strmr5.sha.maryland.gov/rtplive/7a00a1dc01250075004d823633235daa/playlist.m3u8");
    }

    [Fact]
    public void AlertCalifornia_ShowsTheLatestFrame_AndDropsCamerasSilentForADay()
    {
        var now = DateTimeOffset.FromUnixTimeSeconds(1_796_492_300);
        const string json = """
            {"type":"FeatureCollection","features":[
              {"type":"Feature","geometry":{"type":"Point","coordinates":[-118.620451,34.122602,534]},"properties":{"id":"africalookout-cam01","name":"Africa Lookout 1","state":"CA","last_frame_ts":1796492240}},
              {"type":"Feature","geometry":{"type":"Point","coordinates":[-118.5,34.1]},"properties":{"id":"stale-cam","name":"Stale","state":"CA","last_frame_ts":1700000000}},
              {"type":"Feature","geometry":{"type":"Point","coordinates":[-118.5,34.1]},"properties":{"id":"bad/id","name":"Bad"}}
            ]}
            """;

        var cameras = AlertCaliforniaCameraProvider.Parse(json, "ALERTCalifornia", now);

        cameras.Should().ContainSingle().Which.Should().Match<CameraFeed>(c =>
            c.Name == "Wildfire camera: Africa Lookout 1 (CA)"
            && c.StreamUrl == "https://cameras.alertcalifornia.org/public-camera-data/africalookout-cam01/latest-frame.jpg"
            && c.StreamKind == CameraStreamKind.Snapshot);
    }

    [Fact]
    public void Austin_ShowsCamerasThatAreOn()
    {
        const string json = """
            [
              {"camera_id":"229","location_name":" BEN WHITE BLVD SVRD / LAMAR BLVD SVRD","camera_status":"TURNED_ON","screenshot_address":"https://cctv.austinmobility.io/image/229.jpg","location":{"type":"Point","coordinates":[-97.796661,30.233683]}},
              {"camera_id":"230","location_name":"Off","camera_status":"TURNED_OFF","screenshot_address":"https://cctv.austinmobility.io/image/230.jpg","location":{"type":"Point","coordinates":[-97.79,30.23]}},
              {"camera_id":"231","location_name":"No https","camera_status":"TURNED_ON","screenshot_address":"http://cctv.austinmobility.io/image/231.jpg","location":{"type":"Point","coordinates":[-97.79,30.23]}}
            ]
            """;

        AustinTrafficCameraProvider.Parse(json, "City of Austin").Should().ContainSingle().Which.Should().Match<CameraFeed>(c =>
            c.Id == "austin-229" && c.Name == "Austin: BEN WHITE BLVD SVRD / LAMAR BLVD SVRD" && c.StreamUrl == "https://cctv.austinmobility.io/image/229.jpg");
    }

    [Fact]
    public void SpainDgt_ReadsCamerasFromTheDatexDevicePublication()
    {
        var xml = System.Xml.Linq.XDocument.Parse("""
            <d2:payload xmlns:d2="http://levelC/schema/3/d2Payload" xmlns:ns2="http://levelC/schema/3/facilities" xmlns:loc="http://levelC/schema/3/locationReferencing" xmlns:lse="http://levelC/schema/3/locationReferencingSpanishExtension" xmlns:fse="http://levelC/schema/3/facilitiesSpanishExtension">
              <ns2:device id="176130"><ns2:typeOfDevice>camera</ns2:typeOfDevice>
                <loc:roadName>A-62</loc:roadName><loc:latitude>42.2624</loc:latitude><loc:longitude>-3.9403</loc:longitude>
                <lse:kilometerPoint>25.3</lse:kilometerPoint><lse:province>BURGOS</lse:province>
                <fse:deviceUrl>https://etraffic.dgt.es/camarasEtraffic/176130.jpg</fse:deviceUrl></ns2:device>
              <ns2:device id="2"><ns2:typeOfDevice>camera</ns2:typeOfDevice><loc:latitude>42.2</loc:latitude><loc:longitude>-3.9</loc:longitude>
                <fse:deviceUrl>https://elsewhere.example/2.jpg</fse:deviceUrl></ns2:device>
            </d2:payload>
            """);

        SpainDgtCameraProvider.Parse(xml, "DGT (Spain)").Should().ContainSingle().Which.Should().Match<CameraFeed>(c =>
            c.Id == "dgt-176130" && c.Name == "Spain: A-62 km 25.3 (Burgos)" && c.StreamUrl == "https://etraffic.dgt.es/camarasEtraffic/176130.jpg");
    }

    [Fact]
    public void Lithuania_ConvertsTheNationalGridToLatitudeAndLongitude()
    {
        // Camera 72, "Vilnius A1 10,04": on the A1 about 10 km west of Vilnius.
        var (latitude, longitude) = LithuaniaRoadCameraProvider.Lks94ToWgs84(576154, 6056867);
        latitude.Should().BeApproximately(54.64, 0.03);
        longitude.Should().BeApproximately(25.17, 0.05);

        var cameras = LithuaniaRoadCameraProvider.Parse("""[{"id":72,"name":"Vilnius A1 10,04","roadName":"Vilnius–Kaunas–Klaipėda","x":576154,"y":6056867}]""", "Eismoinfo (Lithuania)");
        cameras.Should().ContainSingle().Which.StreamUrl.Should().Be("https://eismoinfo.lt/eismoinfo-backend/image-provider/camera/last?id=72");
    }

    [Fact]
    public void Seattle_TakesTheCitysOwnCamerasOnly()
    {
        const string json = """
            {"Features":[{"PointCoordinate":[47.526783365445,-122.392755787503],"Cameras":[
              {"Id":"CMR-0112","Description":"Fauntleroy Way SW & SW Cloverdale St","ImageUrl":"Fauntleroy_SW_Cloverdale_NS.jpg","Type":"sdot"},
              {"Id":"W1","Description":"State camera","ImageUrl":"state.jpg","Type":"wsdot"},
              {"Id":"X","Description":"Bad file","ImageUrl":"../x.jpg","Type":"sdot"}]}]}
            """;

        SeattleTrafficCameraProvider.Parse(json, "Seattle DOT").Should().ContainSingle().Which.StreamUrl
            .Should().Be("https://www.seattle.gov/trafficcams/images/Fauntleroy_SW_Cloverdale_NS.jpg");

        var pattern = SeattleTrafficCameraProvider.StreamPattern("\"https://61e0c5d388c2e.streamlock.net:443/live/{stream}/playlist.m3u8\"");
        var live = SeattleTrafficCameraProvider.ToStream(SeattleTrafficCameraProvider.Parse(json, "Seattle DOT").Single(), pattern!);
        live.StreamKind.Should().Be(CameraStreamKind.Hls);
        live.StreamUrl.Should().Be("https://61e0c5d388c2e.streamlock.net/live/Fauntleroy_SW_Cloverdale_NS.stream/playlist.m3u8");
        SeattleTrafficCameraProvider.StreamPattern("https://evil.example/live/{stream}/playlist.m3u8").Should().BeNull("only the city's streaming host is trusted");
    }

    [Fact]
    public void OpenTrafficCamMap_TakesOnlyTheGapStates_FromAgencyServers()
    {
        const string json = """
            {
              "Ohio":{"Lucas":[{"description":"SR-2 at S Lightner Rd","latitude":41.50557,"longitude":-82.84921,"url":"https://itscameras.dot.state.oh.us:443/images/toledo/SR2-EB-WestSign.jpg","format":"IMAGE_STREAM"},
                               {"description":"Elsewhere","latitude":41.5,"longitude":-82.8,"url":"https://evil.example/cam.jpg","format":"IMAGE_STREAM"}]},
              "Tennessee":{"Knox":[{"description":"I-40/75 @ West Hills","latitude":35.928889,"longitude":-84.039167,"url":"https://mcleansfs1.us-east-1.skyvdn.com/rtplive/R1_010/playlist.m3u8","format":"M3U8"}]},
              "Washington":{"King":[{"description":"Covered by WSDOT","latitude":47.6,"longitude":-122.3,"url":"https://images.wsdot.wa.gov/x.jpg","format":"IMAGE_STREAM"}]}
            }
            """;

        var cameras = OpenTrafficCamMapProvider.Parse(json, "OpenTrafficCamMap");

        cameras.Should().HaveCount(2);
        cameras.Should().ContainSingle(c => c.Name == "Ohio: SR-2 at S Lightner Rd" && c.StreamUrl == "https://itscameras.dot.state.oh.us/images/toledo/SR2-EB-WestSign.jpg"
            && c.StreamKind == CameraStreamKind.Snapshot);
        cameras.Should().ContainSingle(c => c.Name.StartsWith("Tennessee:") && c.StreamKind == CameraStreamKind.Hls);
    }
}
