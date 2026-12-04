using System.Text.Json;
using GwsBusinessSuite.Application.NativeApp;

namespace GwsBusinessSuite.Tests;

public sealed class MacReleaseCatalogTests
{
    [Fact]
    public void SelectsTheHighestStableVersionWithTheOfficialInstaller()
    {
        using var feed = JsonDocument.Parse(JsonSerializer.Serialize(new[]
        {
            Release("mac-v1.10.0"),
            Release("mac-v1.9.9"),
            Release("mac-v2.0.0", prerelease: true),
            Release("mac-v3.0.0", draft: true),
            Release("mac-v4.0.0", assetName: "source.zip"),
            Release("mac-v5.0.0", host: "example.com"),
            Release("mac-v6.0.0", state: "new"),
            Release("v7.0.0"),
            Release("mac-v8.0.0-beta")
        }));

        var latest = MacReleaseCatalog.Latest(feed.RootElement);
        Assert.NotNull(latest);
        Assert.Equal(new Version(1, 10, 0), latest.Version);
        Assert.Equal("https://github.com/granticusmaximus/GwsBusinessSuite/releases/tag/mac-v1.10.0", latest.Page.AbsoluteUri);
    }

    [Fact]
    public void HandlesTheEmptyPublicReleaseFeed()
    {
        using var feed = JsonDocument.Parse("[]");
        Assert.Null(MacReleaseCatalog.Latest(feed.RootElement));
    }

    [Theory]
    [InlineData("1.0.0", "1.0", false)]
    [InlineData("1.0.1", "1.0", true)]
    [InlineData("1.9.9", "1.10.0", false)]
    public void ComparesAReleaseToTheInstalledBundle(string release, string installed, bool expected) =>
        Assert.Equal(expected, MacReleaseCatalog.IsNewer(Version.Parse(release), Version.Parse(installed)));

    private static object Release(string tag, bool prerelease = false, bool draft = false,
        string assetName = MacReleaseCatalog.Package, string host = "github.com", string state = "uploaded") =>
        new
        {
            tag_name = tag,
            draft,
            prerelease,
            assets = new[]
            {
                new { name = assetName, state, browser_download_url = $"https://{host}/granticusmaximus/GwsBusinessSuite/releases/download/{tag}/{assetName}" }
            }
        };
}
