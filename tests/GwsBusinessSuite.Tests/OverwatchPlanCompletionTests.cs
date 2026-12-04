using System.IO.Compression;
using GwsBusinessSuite.Application.Overwatch;
using GwsBusinessSuite.Infrastructure.Services;
using Microsoft.Extensions.Logging.Abstractions;

namespace GwsBusinessSuite.Tests;

public sealed class OverwatchPlanCompletionTests
{
    [Fact]
    public void SweptAreaGrid_TakesTheShortPathAcrossTheDateLine()
    {
        var grid = SweptAreaGrid.Between((10, 170), (0, -170), 2);
        Assert.NotNull(grid);
        Assert.Equal(new[] { "A1", "A2", "B1", "B2" }, grid.Cells.Select(cell => cell.Label));
        Assert.Equal((7.5, 175d), (grid.Cells[0].Latitude, grid.Cells[0].Longitude));
        Assert.Equal((2.5, -175d), (grid.Cells[3].Latitude, grid.Cells[3].Longitude));
        Assert.All(grid.Cells, cell => Assert.Equal(2, cell.SweepMark.Count));
        Assert.Equal(6, grid.Lines.Count);
        Assert.Null(SweptAreaGrid.Between((10, 170), (10, -170), 2));
        Assert.Null(SweptAreaGrid.Between((0, 0), (10, 10), 9));
    }

    [Theory]
    [InlineData("40.1,-80.3", true)]
    [InlineData("NaN,40", false)]
    [InlineData("91,0", false)]
    [InlineData("15,16,17", false)]
    public void PhotoCoordinates_RequireAValidPair(string text, bool valid) =>
        Assert.Equal(valid, AnalystGeometry.TryCoordinates(text) is not null);

    [Theory]
    [InlineData("{\"countryCode\":\"gb\",\"evidence\":\"A recognizable public landmark.\"}", "GB")]
    [InlineData("{\"countryCode\":\"52.3,-8.5\",\"evidence\":\"Uncertain.\"}", null)]
    [InlineData("The answer is unknown.", null)]
    public void PhotoVision_OnlyAcceptsCountryCodes(string output, string? expected) =>
        Assert.Equal(expected, PhotoLocationService.Parse(output).CountryCode);

    [Fact]
    public void CameraKeyframes_UseSixHourSlotsAndPrivateRetention()
    {
        var root = Directory.CreateTempSubdirectory("camera-keyframes-");
        try
        {
            var store = new CameraWatchFrameStore(root.FullName, NullLogger<CameraWatchFrameStore>.Instance);
            var at = new DateTimeOffset(2026, 12, 1, 00, 10, 0, TimeSpan.Zero);
            byte[] first = [0xFF, 0xD8, 0xFF, 1];
            store.SaveKeyframe("grant", "camera", first, at);
            store.SaveKeyframe("grant", "camera", [0xFF, 0xD8, 0xFF, 2], at.AddMinutes(10));
            var next = at.AddHours(6);
            store.SaveKeyframe("grant", "camera", [0xFF, 0xD8, 0xFF, 3], next);
            Assert.Equal(new[] { next.ToUnixTimeSeconds(), at.ToUnixTimeSeconds() }, store.ListKeyframes("grant", "camera", next));
            Assert.Equal(first, store.ReadKeyframe("grant", "camera", at.ToUnixTimeSeconds(), next));
            Assert.Null(store.ReadKeyframe("another", "camera", at.ToUnixTimeSeconds(), next));
            var expired = next.AddDays(91);
            Assert.Empty(store.ListKeyframes("grant", "camera", expired));
            store.MaintainKeyframes(expired);
            Assert.Empty(root.GetFiles("*.frame", SearchOption.AllDirectories));
        }
        finally { root.Delete(recursive: true); }
    }

    [Fact]
    public void Metadata_ReadsOnlyBoundedOfficePropertiesAndProducesAHash()
    {
        using var content = new MemoryStream();
        using (var zip = new ZipArchive(content, ZipArchiveMode.Create, leaveOpen: true))
        using (var writer = new StreamWriter(zip.CreateEntry("docProps/core.xml").Open()))
            writer.Write("<properties><title>Example</title><creator>Sample author</creator></properties>");
        var service = new FileMetadataService(NullLogger<FileMetadataService>.Instance);
        var report = service.Analyze(content.ToArray(), "example.docx");
        Assert.Equal("Office Open XML", report.Kind);
        Assert.Contains(report.Fields, field => field.Name == "creator" && field.Value == "Sample author");
        Assert.Equal(64, report.Sha256.Length);
        Assert.Null(report.ElaPngBase64);
    }
}
