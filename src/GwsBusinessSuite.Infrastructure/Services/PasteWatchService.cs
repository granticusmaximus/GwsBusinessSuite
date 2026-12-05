using System.Text;
using System.Text.Json;
using GwsBusinessSuite.Application.ThreatIntel;
using Microsoft.Extensions.Caching.Memory;
using Microsoft.Extensions.Logging;

namespace GwsBusinessSuite.Infrastructure.Services;

// Both lists confirmed live 04-12-26:
//   api.github.com/gists/public?per_page=100: the newest 100 public gists (about 30 minutes' worth
//     that day), one of the 60 unauthenticated API requests an hour; the monitor asks every 15
//     minutes, so it sees every gist. File contents come from gist.githubusercontent.com raw URLs,
//     which don't count against that limit.
//   api.paste.gg/v1/pastes: the newest public pastes; /v1/pastes/<id>?full=true has the contents.
// Each paste is read once (ids remembered for 3 hours). Text files up to 512 KB, and at most 8 MB
// a scan, so a burst of huge pastes can't run the droplet's bandwidth up.
public sealed class PasteWatchService(HttpClient httpClient, IMemoryCache cache, ILogger<PasteWatchService> logger) : IPasteWatchService
{
    internal const int MaxFileBytes = 512 * 1024;
    internal const long MaxScanBytes = 8L * 1024 * 1024;
    private static readonly TimeSpan SeenFor = TimeSpan.FromHours(3);

    public async Task<IReadOnlyList<PasteHit>> ScanAsync(IReadOnlyCollection<string> domains, CancellationToken cancellationToken = default)
    {
        if (domains.Count == 0) return [];
        var budget = new Budget();
        var hits = new List<PasteHit>();
        hits.AddRange(await ScanGistsAsync(domains, budget, cancellationToken));
        hits.AddRange(await ScanPasteGgAsync(domains, budget, cancellationToken));
        return hits;
    }

    private sealed class Budget
    {
        public long Used;
        public bool Spent => Used >= MaxScanBytes;
    }

    internal sealed record PasteFile(string RawUrl, long Size, string? Type);
    internal sealed record Gist(string Id, string Url, DateTimeOffset Created, IReadOnlyList<PasteFile> Files);

    private async Task<IReadOnlyList<PasteHit>> ScanGistsAsync(IReadOnlyCollection<string> domains, Budget budget, CancellationToken ct)
    {
        IReadOnlyList<Gist> gists;
        try
        {
            using var request = new HttpRequestMessage(HttpMethod.Get, "https://api.github.com/gists/public?per_page=100");
            request.Headers.Accept.ParseAdd("application/vnd.github+json");
            using var response = await httpClient.SendAsync(request, ct);
            if (!response.IsSuccessStatusCode) return [];
            gists = ParseGists(await response.Content.ReadAsStringAsync(ct));
        }
        catch (Exception ex) when (ex is HttpRequestException or TaskCanceledException or JsonException)
        {
            logger.LogInformation(ex, "GitHub's public gist list didn't answer");
            return [];
        }

        var hits = new List<PasteHit>();
        foreach (var gist in gists)
        {
            if (budget.Spent || !FirstSighting("gist:" + gist.Id)) continue;
            var text = new StringBuilder();
            foreach (var file in gist.Files.Where(f => f.Size <= MaxFileBytes && IsText(f.Type)))
            {
                if (budget.Spent) break;
                if (await ReadBoundedAsync(file.RawUrl, budget, ct) is { } content) text.AppendLine(content);
            }
            hits.AddRange(Match("GitHub Gist", gist.Id, gist.Url, gist.Created, text.ToString(), domains));
        }
        return hits;
    }

    private async Task<IReadOnlyList<PasteHit>> ScanPasteGgAsync(IReadOnlyCollection<string> domains, Budget budget, CancellationToken ct)
    {
        IReadOnlyList<(string Id, DateTimeOffset Created)> pastes;
        try
        {
            pastes = ParsePasteGgList(await httpClient.GetStringAsync("https://api.paste.gg/v1/pastes", ct));
        }
        catch (Exception ex) when (ex is HttpRequestException or TaskCanceledException or JsonException)
        {
            logger.LogInformation(ex, "paste.gg's public list didn't answer");
            return [];
        }

        var hits = new List<PasteHit>();
        foreach (var (id, created) in pastes)
        {
            if (budget.Spent || !FirstSighting("pastegg:" + id)) continue;
            if (await ReadBoundedAsync($"https://api.paste.gg/v1/pastes/{Uri.EscapeDataString(id)}?full=true", budget, ct) is not { } json) continue;
            string text;
            try { text = ParsePasteGgContent(json); }
            catch (JsonException) { continue; }
            hits.AddRange(Match("paste.gg", id, $"https://paste.gg/{Uri.EscapeDataString(id)}", created, text, domains));
        }
        return hits;
    }

    internal static IEnumerable<PasteHit> Match(string source, string id, string url, DateTimeOffset created, string text, IEnumerable<string> domains)
    {
        if (string.IsNullOrEmpty(text)) yield break;
        foreach (var domain in domains)
        {
            var matches = domain.StartsWith(PasteMatcher.IdentityPrefix, StringComparison.Ordinal)
                ? PasteMatcher.FindIdentity(text, domain[PasteMatcher.IdentityPrefix.Length..])
                : PasteMatcher.Find(text, domain);
            if (matches.Count > 0) yield return new PasteHit(source, id, url, created, domain, matches);
        }
    }

    private bool FirstSighting(string key)
    {
        if (cache.TryGetValue("paste-seen:" + key, out _)) return false;
        cache.Set("paste-seen:" + key, true, SeenFor);
        return true;
    }

    // Reads up to MaxFileBytes, from GitHub's raw host or paste.gg's API only; null past the cap.
    private async Task<string?> ReadBoundedAsync(string url, Budget budget, CancellationToken ct)
    {
        if (!Uri.TryCreate(url, UriKind.Absolute, out var uri) || uri.Scheme != Uri.UriSchemeHttps
            || uri.Host is not ("gist.githubusercontent.com" or "api.paste.gg")) return null;
        try
        {
            using var response = await httpClient.GetAsync(uri, HttpCompletionOption.ResponseHeadersRead, ct);
            if (!response.IsSuccessStatusCode || response.Content.Headers.ContentLength > MaxFileBytes) return null;
            await using var body = await response.Content.ReadAsStreamAsync(ct);
            using var buffer = new MemoryStream();
            var chunk = new byte[16384];
            int read;
            while ((read = await body.ReadAsync(chunk, ct)) > 0)
            {
                if (buffer.Length + read > MaxFileBytes) return null;
                buffer.Write(chunk, 0, read);
            }
            budget.Used += buffer.Length;
            return Encoding.UTF8.GetString(buffer.GetBuffer(), 0, (int)buffer.Length);
        }
        catch (Exception ex) when (ex is HttpRequestException or TaskCanceledException)
        {
            logger.LogDebug(ex, "Couldn't read paste content from {Host}", uri.Host);
            return null;
        }
    }

    internal static bool IsText(string? type) =>
        type is null || type.StartsWith("text/", StringComparison.OrdinalIgnoreCase)
        || type is "application/json" or "application/xml" or "application/javascript" or "application/x-sh" or "application/x-yaml" or "application/sql";

    internal static IReadOnlyList<Gist> ParseGists(string json)
    {
        using var doc = JsonDocument.Parse(json);
        if (doc.RootElement.ValueKind != JsonValueKind.Array) return [];
        var gists = new List<Gist>();
        foreach (var g in doc.RootElement.EnumerateArray())
        {
            if (Text(g, "id") is not { } id || Text(g, "html_url") is not { } url
                || !DateTimeOffset.TryParse(Text(g, "created_at"), System.Globalization.CultureInfo.InvariantCulture, System.Globalization.DateTimeStyles.AssumeUniversal, out var created)) continue;
            var files = new List<PasteFile>();
            if (g.TryGetProperty("files", out var fileMap) && fileMap.ValueKind == JsonValueKind.Object)
                foreach (var f in fileMap.EnumerateObject())
                    if (Text(f.Value, "raw_url") is { } raw)
                        files.Add(new PasteFile(raw, f.Value.TryGetProperty("size", out var size) && size.TryGetInt64(out var n) ? n : long.MaxValue, Text(f.Value, "type")));
            gists.Add(new Gist(id, url, created, files));
        }
        return gists;
    }

    internal static IReadOnlyList<(string Id, DateTimeOffset Created)> ParsePasteGgList(string json)
    {
        using var doc = JsonDocument.Parse(json);
        if (!doc.RootElement.TryGetProperty("result", out var result) || result.ValueKind != JsonValueKind.Array) return [];
        var list = new List<(string, DateTimeOffset)>();
        foreach (var p in result.EnumerateArray())
            if (Text(p, "id") is { } id && Text(p, "visibility") is "public"
                && DateTimeOffset.TryParse(Text(p, "created_at"), System.Globalization.CultureInfo.InvariantCulture, System.Globalization.DateTimeStyles.AssumeUniversal, out var created))
                list.Add((id, created));
        return list;
    }

    internal static string ParsePasteGgContent(string json)
    {
        using var doc = JsonDocument.Parse(json);
        if (!doc.RootElement.TryGetProperty("result", out var result) || !result.TryGetProperty("files", out var files) || files.ValueKind != JsonValueKind.Array) return string.Empty;
        var text = new StringBuilder();
        foreach (var file in files.EnumerateArray())
            if (file.TryGetProperty("content", out var content) && Text(content, "format") == "text" && Text(content, "value") is { } value)
                text.AppendLine(value);
        return text.ToString();
    }

    private static string? Text(JsonElement e, string name) =>
        e.ValueKind == JsonValueKind.Object && e.TryGetProperty(name, out var v) && v.ValueKind == JsonValueKind.String && !string.IsNullOrWhiteSpace(v.GetString()) ? v.GetString() : null;
}
