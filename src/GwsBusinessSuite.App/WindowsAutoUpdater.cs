using System.Diagnostics;
using System.Text.Json;

namespace GwsBusinessSuite.App;

// Windows desktop auto-update check & installer handoff (15-12-26, wired 17-12-26).
// Checks the GitHub Releases latest-release payload for a newer version carrying the per-user
// Windows installer (GWS-Business-Suite-Setup-x64.exe), validates that download URLs stay on
// trusted HTTPS GitHub hosts, downloads to a local staging directory, and launches Inno Setup
// silently so running GWS apps close and restart cleanly on the new version.

public sealed record WindowsUpdateCheckResult(
    bool UpdateAvailable,
    string CurrentVersion,
    string? LatestVersion,
    string? InstallerDownloadUrl,
    string? ReleasePageUrl,
    string? ReleaseNotes,
    string StatusMessage);

internal static class WindowsAutoUpdater
{
    public const string Repository = "granticusmaximus/GwsBusinessSuite";
    public const string LatestReleaseApiUrl = $"https://api.github.com/repos/{Repository}/releases/latest";
    public const string ExpectedInstallerAssetName = "GWS-Business-Suite-Setup-x64.exe";
    public const string SilentInstallArguments = "/SILENT /CLOSEAPPLICATIONS /RESTARTAPPLICATIONS";

    private static readonly string[] AllowedHosts =
    [
        "github.com",
        "objects.githubusercontent.com",
        "release-assets.githubusercontent.com",
        "github-releases.githubusercontent.com"
    ];

    public static bool TryParseSemanticVersion(string? raw, out Version version)
    {
        version = new Version(0, 0, 0);
        if (string.IsNullOrWhiteSpace(raw)) return false;

        var cleaned = raw.Trim();
        if (cleaned.StartsWith('v') || cleaned.StartsWith('V'))
        {
            cleaned = cleaned[1..];
        }

        var suffixIndex = cleaned.IndexOfAny(['-', '+']);
        if (suffixIndex >= 0)
        {
            cleaned = cleaned[..suffixIndex];
        }

        var parts = cleaned.Split('.', StringSplitOptions.RemoveEmptyEntries);
        if (parts.Length is < 2 or > 4) return false;
        if (!Version.TryParse(parts.Length == 2 ? $"{parts[0]}.{parts[1]}.0" : cleaned, out var parsed) || parsed is null)
        {
            return false;
        }

        version = new Version(
            parsed.Major,
            Math.Max(0, parsed.Minor),
            Math.Max(0, parsed.Build),
            Math.Max(0, parsed.Revision));
        return true;
    }

    public static bool IsNewerVersion(string? currentRaw, string? latestRaw)
    {
        if (!TryParseSemanticVersion(currentRaw, out var current)) return false;
        if (!TryParseSemanticVersion(latestRaw, out var latest)) return false;
        return latest > current;
    }

    public static bool IsTrustedDownloadUrl(string? url)
    {
        if (string.IsNullOrWhiteSpace(url)) return false;
        if (!Uri.TryCreate(url.Trim(), UriKind.Absolute, out var uri)) return false;
        if (!string.Equals(uri.Scheme, Uri.UriSchemeHttps, StringComparison.OrdinalIgnoreCase)) return false;
        return AllowedHosts.Any(host => string.Equals(uri.Host, host, StringComparison.OrdinalIgnoreCase));
    }

    public static WindowsUpdateCheckResult EvaluateReleaseJson(string currentVersion, string? releaseJson)
    {
        var current = string.IsNullOrWhiteSpace(currentVersion) ? "1.0.0" : currentVersion.Trim();
        if (string.IsNullOrWhiteSpace(releaseJson))
        {
            return new WindowsUpdateCheckResult(false, current, null, null, null, null, "No release metadata was returned.");
        }

        try
        {
            using var doc = JsonDocument.Parse(releaseJson);
            var root = doc.RootElement;
            if ((root.TryGetProperty("draft", out var draftProp) && draftProp.ValueKind == JsonValueKind.True)
                || (root.TryGetProperty("prerelease", out var prereleaseProp) && prereleaseProp.ValueKind == JsonValueKind.True))
            {
                return new WindowsUpdateCheckResult(false, current, null, null, null, null, "Latest release is not a stable build.");
            }

            var tag = root.TryGetProperty("tag_name", out var tagProp) ? tagProp.GetString() : null;
            var htmlUrl = root.TryGetProperty("html_url", out var htmlProp) ? htmlProp.GetString() : null;
            var body = root.TryGetProperty("body", out var bodyProp) ? bodyProp.GetString() : null;

            string? installerUrl = null;
            if (root.TryGetProperty("assets", out var assetsProp) && assetsProp.ValueKind == JsonValueKind.Array)
            {
                foreach (var asset in assetsProp.EnumerateArray())
                {
                    var name = asset.TryGetProperty("name", out var nameProp) ? nameProp.GetString() : null;
                    var download = asset.TryGetProperty("browser_download_url", out var dlProp) ? dlProp.GetString() : null;
                    if (asset.TryGetProperty("state", out var stateProp)
                        && stateProp.ValueKind == JsonValueKind.String
                        && !string.Equals(stateProp.GetString(), "uploaded", StringComparison.OrdinalIgnoreCase))
                    {
                        continue;
                    }
                    if (string.Equals(name, ExpectedInstallerAssetName, StringComparison.OrdinalIgnoreCase)
                        && IsTrustedDownloadUrl(download))
                    {
                        installerUrl = download;
                        break;
                    }
                }
            }

            if (!IsNewerVersion(current, tag))
            {
                return new WindowsUpdateCheckResult(
                    false,
                    current,
                    tag,
                    installerUrl,
                    IsTrustedDownloadUrl(htmlUrl) ? htmlUrl : null,
                    body,
                    $"GWS Business Suite {current} is up to date.");
            }

            if (installerUrl is null)
            {
                return new WindowsUpdateCheckResult(
                    false,
                    current,
                    tag,
                    null,
                    IsTrustedDownloadUrl(htmlUrl) ? htmlUrl : null,
                    body,
                    $"Release {tag} does not include {ExpectedInstallerAssetName} yet.");
            }

            return new WindowsUpdateCheckResult(
                true,
                current,
                tag,
                installerUrl,
                IsTrustedDownloadUrl(htmlUrl) ? htmlUrl : null,
                body,
                $"Update {tag} is available for Windows.");
        }
        catch (JsonException)
        {
            return new WindowsUpdateCheckResult(false, current, null, null, null, null, "Release metadata could not be read.");
        }
    }

    public static async Task<WindowsUpdateCheckResult> CheckForUpdateAsync(
        HttpClient httpClient,
        string latestReleaseApiUrl,
        string currentVersion,
        CancellationToken cancellationToken = default)
    {
        if (!Uri.TryCreate(latestReleaseApiUrl, UriKind.Absolute, out var uri)
            || !string.Equals(uri.Scheme, Uri.UriSchemeHttps, StringComparison.OrdinalIgnoreCase))
        {
            return new WindowsUpdateCheckResult(false, currentVersion, null, null, null, null, "Invalid update check URL.");
        }

        using var request = new HttpRequestMessage(HttpMethod.Get, uri);
        request.Headers.UserAgent.ParseAdd("GwsBusinessSuite-WindowsUpdater/1.0");
        request.Headers.Accept.ParseAdd("application/vnd.github+json");
        using var response = await httpClient.SendAsync(request, cancellationToken);
        if (!response.IsSuccessStatusCode)
        {
            return new WindowsUpdateCheckResult(false, currentVersion, null, null, null, null, $"Update server returned {(int)response.StatusCode}.");
        }

        var json = await response.Content.ReadAsStringAsync(cancellationToken);
        return EvaluateReleaseJson(currentVersion, json);
    }

    public static async Task<string> DownloadInstallerAsync(
        HttpClient httpClient,
        string installerUrl,
        string destinationDirectory,
        CancellationToken cancellationToken = default)
    {
        if (!IsTrustedDownloadUrl(installerUrl))
        {
            throw new InvalidOperationException("Refusing to download installer from an untrusted URL.");
        }

        if (string.IsNullOrWhiteSpace(destinationDirectory))
        {
            throw new ArgumentException("Destination directory is required.", nameof(destinationDirectory));
        }

        Directory.CreateDirectory(destinationDirectory);
        var targetPath = Path.Combine(destinationDirectory, ExpectedInstallerAssetName);
        var tempPath = $"{targetPath}.{Guid.NewGuid():N}.part";

        try
        {
            using var request = new HttpRequestMessage(HttpMethod.Get, new Uri(installerUrl.Trim()));
            request.Headers.UserAgent.ParseAdd("GwsBusinessSuite-WindowsUpdater/1.0");
            using var response = await httpClient.SendAsync(request, HttpCompletionOption.ResponseHeadersRead, cancellationToken);
            response.EnsureSuccessStatusCode();

            var finalUri = response.RequestMessage?.RequestUri;
            if (finalUri is not null && !IsTrustedDownloadUrl(finalUri.AbsoluteUri))
            {
                throw new InvalidOperationException("Installer download redirected to an untrusted host.");
            }

            await using (var source = await response.Content.ReadAsStreamAsync(cancellationToken))
            await using (var destination = new FileStream(tempPath, FileMode.Create, FileAccess.Write, FileShare.None, 81920, useAsync: true))
            {
                await source.CopyToAsync(destination, cancellationToken);
            }

            File.Move(tempPath, targetPath, overwrite: true);
            return targetPath;
        }
        catch
        {
            try
            {
                if (File.Exists(tempPath)) File.Delete(tempPath);
            }
            catch
            {
                // Ignore best-effort temp cleanup failure.
            }
            throw;
        }
    }

    public static ProcessStartInfo BuildSilentInstallStartInfo(string installerPath)
    {
        if (string.IsNullOrWhiteSpace(installerPath))
        {
            throw new ArgumentException("Installer path is required.", nameof(installerPath));
        }

        return new ProcessStartInfo
        {
            FileName = installerPath,
            Arguments = SilentInstallArguments,
            UseShellExecute = true
        };
    }
}
