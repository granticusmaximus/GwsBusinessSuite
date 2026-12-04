using System.Text.Json;

namespace GwsBusinessSuite.Application.NativeApp;

public sealed record MacRelease(Version Version, Uri Page);

public static class MacReleaseCatalog
{
    private const string Repository = "granticusmaximus/GwsBusinessSuite";
    public static readonly Uri Feed = new($"https://api.github.com/repos/{Repository}/releases?per_page=100");
    public const string Package = "GWS-Business-Suite-macOS-arm64.pkg";

    public static MacRelease? Latest(JsonElement releases)
    {
        MacRelease? latest = null;
        foreach (var release in releases.EnumerateArray())
        {
            if (release.GetProperty("draft").GetBoolean() || release.GetProperty("prerelease").GetBoolean()) continue;
            var tag = release.GetProperty("tag_name").GetString();
            if (tag is null || !tag.StartsWith("mac-v", StringComparison.Ordinal)
                || !Version.TryParse(tag[5..], out var version) || version.Build < 0 || version.Revision >= 0
                || tag != $"mac-v{version}") continue;

            var path = $"{Repository}/releases/download/{tag}/{Package}";
            if (!release.GetProperty("assets").EnumerateArray().Any(asset =>
                    asset.GetProperty("name").GetString() == Package
                    && asset.GetProperty("state").GetString() == "uploaded"
                    && asset.GetProperty("browser_download_url").GetString() == $"https://github.com/{path}")) continue;
            if (latest is null || version > latest.Version)
                latest = new MacRelease(version, new Uri($"https://github.com/{Repository}/releases/tag/{tag}"));
        }
        return latest;
    }

    public static bool IsNewer(Version available, Version installed) =>
        available > new Version(installed.Major, installed.Minor, Math.Max(installed.Build, 0));
}
