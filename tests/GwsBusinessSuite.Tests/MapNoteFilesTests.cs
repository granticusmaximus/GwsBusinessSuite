using System.IO.Compression;
using System.Text;
using FluentAssertions;
using GwsBusinessSuite.Infrastructure.Services;

namespace GwsBusinessSuite.Tests;

// Overwatch map notes in and out of KML, KMZ and GeoJSON (04-12-26, after Urban Explorer).
public sealed class MapNoteFilesTests
{
    private static readonly MapNoteView Pin = new(Guid.NewGuid(), "grant", MapNoteKinds.Pin, "Old mill", "Gate on the north side", "#ffd166",
        [new MapNotePoint(32.61, -83.63)], false, DateTimeOffset.UnixEpoch, MapNoteStatuses.WantToVisit, 2, "Mills");
    private static readonly MapNoteView Area = new(Guid.NewGuid(), "grant", MapNoteKinds.Area, "Yard", "", "#4dabff",
        [new MapNotePoint(32.6, -83.6), new MapNotePoint(32.6, -83.5), new MapNotePoint(32.7, -83.5)], false, DateTimeOffset.UnixEpoch);

    [Fact]
    public void Kml_RoundTripsPinsAndAreas()
    {
        var kml = MapNoteFiles.ToKml([Pin, Area], "Notes");
        var back = MapNoteFiles.Parse("notes.kml", Encoding.UTF8.GetBytes(kml));

        back.Should().HaveCount(2);
        back[0].Kind.Should().Be(MapNoteKinds.Pin);
        back[0].Points.Single().Should().Be(new MapNotePoint(32.61, -83.63));
        back[0].Body.Should().Contain("WANT TO VISIT").And.Contain("★★");
        back[1].Points.Should().HaveCount(3, "the closing point of the ring is dropped");
    }

    [Fact]
    public void GeoJson_RoundTripsWithCategory()
    {
        var back = MapNoteFiles.Parse("notes.geojson", Encoding.UTF8.GetBytes(MapNoteFiles.ToGeoJson([Pin, Area])));
        back.Select(n => n.Kind).Should().Equal(MapNoteKinds.Pin, MapNoteKinds.Area);
        back[0].Category.Should().Be("Mills");
        back[0].Color.Should().Be("#ffd166");
    }

    [Fact]
    public void Kmz_ReadsTheKmlInsideAndFolderBecomesCategory()
    {
        const string kml = """
            <kml xmlns="http://www.opengis.net/kml/2.2"><Document><Folder><name>Bridges</name>
              <Placemark><name>Rail bridge</name><Point><coordinates>-83.6,32.6,0</coordinates></Point></Placemark>
              <Placemark><name>A line</name><LineString><coordinates>-83.6,32.6 -83.7,32.7</coordinates></LineString></Placemark>
            </Folder></Document></kml>
            """;
        using var zipped = new MemoryStream();
        using (var zip = new ZipArchive(zipped, ZipArchiveMode.Create, leaveOpen: true))
        using (var writer = new StreamWriter(zip.CreateEntry("doc.kml").Open()))
            writer.Write(kml);

        var notes = MapNoteFiles.Parse("export.kmz", zipped.ToArray());

        notes.Should().ContainSingle("lines aren't map notes");
        notes[0].Title.Should().Be("Rail bridge");
        notes[0].Category.Should().Be("Bridges");
    }

    [Fact]
    public void Kml_WithADtdIsRefused()
    {
        const string hostile = """<?xml version="1.0"?><!DOCTYPE kml [<!ENTITY x SYSTEM "file:///etc/passwd">]><kml><Placemark><name>&x;</name></Placemark></kml>""";
        var act = () => MapNoteFiles.Parse("evil.kml", Encoding.UTF8.GetBytes(hostile));
        act.Should().Throw<System.Xml.XmlException>();
    }

    [Fact]
    public void UnknownFormats_AreRefused()
    {
        var act = () => MapNoteFiles.Parse("notes.csv", [1, 2, 3]);
        act.Should().Throw<FormatException>();
    }
}
