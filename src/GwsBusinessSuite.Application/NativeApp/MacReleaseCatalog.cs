using System.Text.Json;

namespace GwsBusinessSuite.Application.NativeApp;

public sealed record MacRelease(
    Version Version,
    Uri Page,
    Uri? DownloadUrl = null,
    string? AssetName = null);

public static class MacReleaseCatalog
{
    private const string Repository = "granticusmaximus/GwsBusinessSuite";
    public static readonly Uri Feed = new($"https://api.github.com/repos/{Repository}/releases?per_page=100");
    public const string Package = "GWS-Business-Suite-macOS-arm64.pkg";
    public const string DiskImage = "GWS-Business-Suite-macOS-arm64.dmg";

    public static MacRelease? Latest(JsonElement releases)
    {
        if (releases.ValueKind != JsonValueKind.Array) return null;

        MacRelease? latest = null;
        foreach (var release in releases.EnumerateArray())
        {
            if (release.TryGetProperty("draft", out var draftProp) && draftProp.GetBoolean()) continue;
            if (release.TryGetProperty("prerelease", out var prereleaseProp) && prereleaseProp.GetBoolean()) continue;

            var tag = release.TryGetProperty("tag_name", out var tagProp) ? tagProp.GetString() : null;
            if (!TryParseReleaseTag(tag, out var version)) continue;

            if (!release.TryGetProperty("assets", out var assetsProp) || assetsProp.ValueKind != JsonValueKind.Array) continue;

            var asset = SelectOfficialAsset(assetsProp, tag!);
            if (asset is null) continue;

            if (latest is null || version > latest.Version)
            {
                latest = new MacRelease(
                    version,
                    new Uri($"https://github.com/{Repository}/releases/tag/{tag}"),
                    asset.Value.DownloadUrl,
                    asset.Value.AssetName);
            }
        }
        return latest;
    }

    public static bool IsNewer(Version available, Version installed) =>
        available > new Version(installed.Major, installed.Minor, Math.Max(installed.Build, 0));

    private static bool TryParseReleaseTag(string? tag, out Version version)
    {
        version = default!;
        if (string.IsNullOrEmpty(tag)) return false;

        string prefix;
        if (tag.StartsWith("mac-v", StringComparison.Ordinal))
        {
            prefix = "mac-v";
        }
        else if (tag.StartsWith('v'))
        {
            prefix = "v";
        }
        else
        {
            return false;
        }

        if (!Version.TryParse(tag[prefix.Length..], out var parsed)
            || parsed.Build < 0
            || parsed.Revision >= 0
            || !string.Equals(tag, $"{prefix}{parsed}", StringComparison.Ordinal))
        {
            return false;
        }

        version = parsed;
        return true;
    }

    private static (Uri DownloadUrl, string AssetName)? SelectOfficialAsset(JsonElement assets, string tag)
    {
        (Uri DownloadUrl, string AssetName)? dmgFallback = null;
        foreach (var asset in assets.EnumerateArray())
        {
            var name = asset.TryGetProperty("name", out var nameProp) ? nameProp.GetString() : null;
            if (name != Package && name != DiskImage) continue;

            var state = asset.TryGetProperty("state", out var stateProp) ? stateProp.GetString() : null;
            if (!string.Equals(state, "uploaded", StringComparison.Ordinal)) continue;

            var expectedUrl = $"https://github.com/{Repository}/releases/download/{tag}/{name}";
            var downloadUrl = asset.TryGetProperty("browser_download_url", out var urlProp) ? urlProp.GetString() : null;
            if (!string.Equals(downloadUrl, expectedUrl, StringComparison.Ordinal)) continue;

            var parsed = (new Uri(expectedUrl), name);
            if (name == Package) return parsed;
            dmgFallback ??= parsed;
        }

        return dmgFallback;
    }
}
