using System.Net;
using System.Net.Http.Json;
using System.Net.Sockets;
using System.Text;
using System.Text.Json;
using GwsBusinessSuite.Application.ThreatIntel;
using Microsoft.Extensions.Caching.Memory;
using Microsoft.Extensions.Logging;

namespace GwsBusinessSuite.Infrastructure.Services;

// Phase 2c of the OSINT expansion (04-12-26). Sources, each confirmed live that day:
//   MDN HTTP Observatory: POST observatory-api.mdn.mozilla.net/api/v2/scan?host= (no key; one
//     scan a minute per site, later calls return the cached grade).
//   The site itself: http://host/ followed hop by hop (no automatic redirects), the final page's
//     headers and up to 512 KB of HTML, /favicon.ico and /.well-known/security.txt.
//   webappanalyzer's technology fingerprints (27 JSON files plus categories, ~3.3 MB), loaded daily.
// The page fetches run from this server, so the HTTP handler refuses to connect to private,
// loopback, link-local or other non-public addresses (checked at connect time, so a DNS answer
// can't be swapped in between). See CreateHandler.
public sealed class WebsiteReportService(
    HttpClient httpClient,
    IMemoryCache cache,
    ILogger<WebsiteReportService> logger) : IWebsiteReportService
{
    private const int MaxHops = 8;
    private const int MaxHtmlBytes = 512 * 1024;
    private const string Fingerprints = "https://raw.githubusercontent.com/enthec/webappanalyzer/main/src/";
    private static readonly SemaphoreSlim FingerprintGate = new(1, 1);

    internal static readonly string[] SecurityHeaderNames =
        ["Strict-Transport-Security", "Content-Security-Policy", "X-Content-Type-Options", "X-Frame-Options", "Referrer-Policy", "Permissions-Policy"];

    // The handler this service's HttpClient is built on (registered in DependencyInjection).
    public static SocketsHttpHandler CreateHandler() => new()
    {
        AllowAutoRedirect = false,
        AutomaticDecompression = DecompressionMethods.All,
        UseCookies = false,
        ConnectTimeout = TimeSpan.FromSeconds(10),
        ConnectCallback = async (context, cancellationToken) =>
        {
            var address = PublicAddressOrThrow(context.DnsEndPoint.Host, await Dns.GetHostAddressesAsync(context.DnsEndPoint.Host, cancellationToken));
            var socket = new Socket(address.AddressFamily, SocketType.Stream, ProtocolType.Tcp) { NoDelay = true };
            try
            {
                await socket.ConnectAsync(new IPEndPoint(address, context.DnsEndPoint.Port), cancellationToken);
                return new NetworkStream(socket, ownsSocket: true);
            }
            catch
            {
                socket.Dispose();
                throw;
            }
        },
    };

    // The address to connect to: refused when the name resolves to no public address, or to any
    // private one (a name pointing at both is how internal services get reached).
    internal static IPAddress PublicAddressOrThrow(string host, IPAddress[] addresses)
    {
        if (addresses.Length == 0 || addresses.All(ExposureIntelService.IsNonPublic))
            throw new HttpRequestException($"{host} doesn't resolve to a public address, so it isn't fetched.");
        if (addresses.Any(ExposureIntelService.IsNonPublic))
            throw new HttpRequestException($"{host} also resolves to a private address, so it isn't fetched.");
        return addresses[0];
    }

    public async Task<WebsiteReport> GetAsync(string host, CancellationToken cancellationToken = default)
    {
        var indicator = ThreatIndicatorClassifier.Classify(host);
        if (indicator.Host is not { } target || indicator.Kind is not (IndicatorKind.Domain or IndicatorKind.Url))
            return new WebsiteReport(host, null, [], [], [], null, null, ["Enter a domain name."]);
        var key = "website-report:" + target;
        if (cache.TryGetValue(key, out WebsiteReport? cached) && cached is not null) return cached;

        var errors = new List<string>();
        var observatoryTask = TryAsync(() => GetObservatoryAsync(target, cancellationToken), "MDN Observatory", errors);
        var pageTask = TryAsync(() => FollowAsync(target, cancellationToken), "The site", errors);
        await Task.WhenAll(observatoryTask, pageTask);

        var page = await pageTask;
        IReadOnlyList<SecurityHeaderCheck> securityHeaders = [];
        IReadOnlyList<DetectedTechnology> technologies = [];
        int? favicon = null;
        string? securityTxt = null;
        if (page?.Final is { } final)
        {
            securityHeaders = SecurityHeaderNames
                .Select(name => new SecurityHeaderCheck(name, final.Headers.TryGetValue(name.ToLowerInvariant(), out var v), v))
                .ToList();
            var origin = new Uri(final.Url).GetLeftPart(UriPartial.Authority);
            var fingerprintsTask = TryAsync(() => GetFingerprintsAsync(cancellationToken), "Technology fingerprints", errors);
            var faviconTask = TryAsync(() => GetFaviconHashAsync(origin, cancellationToken), "Favicon", errors);
            var securityTxtTask = TryAsync(() => GetSecurityTxtAsync(origin, cancellationToken), "security.txt", errors);
            await Task.WhenAll(fingerprintsTask, faviconTask, securityTxtTask);
            if (await fingerprintsTask is { } fingerprints)
                technologies = fingerprints.Detect(final.Url, final.Headers, final.Cookies, final.Html);
            favicon = await faviconTask;
            securityTxt = await securityTxtTask;
        }

        var report = new WebsiteReport(target, await observatoryTask, page?.Hops ?? [], securityHeaders, technologies, favicon, securityTxt, errors);
        cache.Set(key, report, TimeSpan.FromHours(1));
        return report;
    }

    private async Task<T?> TryAsync<T>(Func<Task<T>> load, string source, List<string> errors)
    {
        try { return await load(); }
        catch (Exception ex) when (ex is HttpRequestException or TaskCanceledException or JsonException or IOException or UriFormatException)
        {
            logger.LogInformation(ex, "{Source} failed in the website report", source);
            // The connect guard's reason ("... private address") arrives wrapped in another exception.
            var refusal = Enumerable.Range(0, 4).Aggregate((Exception?)ex, (e, _) => e?.Message.Contains("public address", StringComparison.Ordinal) == true
                || e?.Message.Contains("private address", StringComparison.Ordinal) == true ? e : e?.InnerException);
            lock (errors)
            {
                var message = refusal?.Message ?? $"{source} didn't answer.";
                if (!errors.Contains(message)) errors.Add(message);
            }
            return default;
        }
    }

    private async Task<ObservatoryGrade?> GetObservatoryAsync(string host, CancellationToken cancellationToken)
    {
        using var response = await httpClient.PostAsync($"https://observatory-api.mdn.mozilla.net/api/v2/scan?host={Uri.EscapeDataString(host)}", null, cancellationToken);
        response.EnsureSuccessStatusCode();
        return ParseObservatory(await response.Content.ReadAsStringAsync(cancellationToken));
    }

    internal static ObservatoryGrade? ParseObservatory(string json)
    {
        using var doc = JsonDocument.Parse(json);
        var root = doc.RootElement;
        if (!root.TryGetProperty("grade", out var grade) || grade.GetString() is not { } g) return null;
        static int I(JsonElement e, string n) => e.TryGetProperty(n, out var v) && v.TryGetInt32(out var i) ? i : 0;
        return new ObservatoryGrade(g, I(root, "score"), I(root, "tests_passed"), I(root, "tests_failed"),
            root.TryGetProperty("details_url", out var url) && url.GetString() is { } u ? u : "https://developer.mozilla.org/en-US/observatory");
    }

    internal sealed record FetchedPage(string Url, Dictionary<string, string> Headers, Dictionary<string, string> Cookies, string Html);
    internal sealed record FollowResult(IReadOnlyList<RedirectHop> Hops, FetchedPage? Final);

    private async Task<FollowResult> FollowAsync(string host, CancellationToken cancellationToken)
    {
        var hops = new List<RedirectHop>();
        var url = new Uri($"http://{host}/");
        for (var i = 0; i < MaxHops; i++)
        {
            using var request = new HttpRequestMessage(HttpMethod.Get, url);
            request.Headers.Accept.ParseAdd("text/html,application/xhtml+xml;q=0.9,*/*;q=0.8");
            using var response = await httpClient.SendAsync(request, HttpCompletionOption.ResponseHeadersRead, cancellationToken);
            hops.Add(new RedirectHop(url.ToString(), (int)response.StatusCode));
            if ((int)response.StatusCode is >= 300 and < 400 && response.Headers.Location is { } location)
            {
                url = location.IsAbsoluteUri ? location : new Uri(url, location);
                if (url.Scheme is not ("http" or "https")) break;
                continue;
            }
            var headers = response.Headers.Concat(response.Content.Headers)
                .GroupBy(h => h.Key.ToLowerInvariant())
                .ToDictionary(g => g.Key, g => string.Join(", ", g.SelectMany(h => h.Value)));
            var cookies = response.Headers.TryGetValues("Set-Cookie", out var setCookies)
                ? setCookies.Select(c => c.Split(';')[0].Split('=', 2)).Where(p => p.Length == 2).GroupBy(p => p[0].Trim()).ToDictionary(g => g.Key, g => g.First()[1])
                : [];
            var html = await ReadCappedAsync(response.Content, MaxHtmlBytes, cancellationToken);
            return new FollowResult(hops, new FetchedPage(url.ToString(), headers, cookies, html));
        }
        return new FollowResult(hops, null);
    }

    private static async Task<string> ReadCappedAsync(HttpContent content, int maxBytes, CancellationToken cancellationToken)
    {
        await using var stream = await content.ReadAsStreamAsync(cancellationToken);
        var buffer = new byte[maxBytes];
        var total = 0;
        int read;
        while (total < maxBytes && (read = await stream.ReadAsync(buffer.AsMemory(total, maxBytes - total), cancellationToken)) > 0) total += read;
        return Encoding.UTF8.GetString(buffer, 0, total);
    }

    private async Task<int?> GetFaviconHashAsync(string origin, CancellationToken cancellationToken)
    {
        using var response = await httpClient.GetAsync(origin + "/favicon.ico", cancellationToken);
        if (!response.IsSuccessStatusCode) return null;
        var bytes = await response.Content.ReadAsByteArrayAsync(cancellationToken);
        return bytes.Length is 0 or > 1_000_000 ? null : FaviconHash(bytes);
    }

    private async Task<string?> GetSecurityTxtAsync(string origin, CancellationToken cancellationToken)
    {
        var url = origin + "/.well-known/security.txt";
        using var response = await httpClient.GetAsync(url, cancellationToken);
        if (!response.IsSuccessStatusCode) return null;
        var text = await ReadCappedAsync(response.Content, 32 * 1024, cancellationToken);
        return text.Contains("Contact:", StringComparison.OrdinalIgnoreCase) ? url : null;
    }

    private async Task<TechnologyFingerprints?> GetFingerprintsAsync(CancellationToken cancellationToken)
    {
        const string key = "webappanalyzer-fingerprints";
        if (cache.TryGetValue(key, out TechnologyFingerprints? cached) && cached is not null) return cached;
        await FingerprintGate.WaitAsync(cancellationToken);
        try
        {
            if (cache.TryGetValue(key, out cached) && cached is not null) return cached;
            var files = await Task.WhenAll("_abcdefghijklmnopqrstuvwxyz".Select(c =>
                httpClient.GetStringAsync($"{Fingerprints}technologies/{c}.json", cancellationToken)));
            var categories = await httpClient.GetStringAsync(Fingerprints + "categories.json", cancellationToken);
            var fingerprints = TechnologyFingerprints.Load(files, categories);
            cache.Set(key, fingerprints, new MemoryCacheEntryOptions { AbsoluteExpirationRelativeToNow = TimeSpan.FromHours(24), SlidingExpiration = TimeSpan.FromHours(3) });
            return fingerprints;
        }
        finally
        {
            FingerprintGate.Release();
        }
    }

    // Shodan's http.favicon.hash: MurmurHash3 (x86, 32-bit, seed 0, signed) of the favicon in
    // base64 with a newline after every 76 characters and at the end (Python's encodebytes).
    internal static int FaviconHash(byte[] favicon)
    {
        var base64 = Convert.ToBase64String(favicon);
        var builder = new StringBuilder(base64.Length + base64.Length / 76 + 1);
        for (var i = 0; i < base64.Length; i += 76)
            builder.Append(base64, i, Math.Min(76, base64.Length - i)).Append('\n');
        return MurmurHash3(Encoding.ASCII.GetBytes(builder.ToString()));
    }

    internal static int MurmurHash3(byte[] data, uint seed = 0)
    {
        const uint c1 = 0xcc9e2d51, c2 = 0x1b873593;
        var h = seed;
        var blocks = data.Length / 4;
        for (var i = 0; i < blocks; i++)
        {
            var k = BitConverter.ToUInt32(data, i * 4);
            k *= c1; k = (k << 15) | (k >> 17); k *= c2;
            h ^= k; h = (h << 13) | (h >> 19); h = h * 5 + 0xe6546b64;
        }
        uint tail = 0;
        var rest = data.Length & 3;
        if (rest == 3) tail ^= (uint)data[blocks * 4 + 2] << 16;
        if (rest >= 2) tail ^= (uint)data[blocks * 4 + 1] << 8;
        if (rest >= 1)
        {
            tail ^= data[blocks * 4];
            tail *= c1; tail = (tail << 15) | (tail >> 17); tail *= c2; h ^= tail;
        }
        h ^= (uint)data.Length;
        h ^= h >> 16; h *= 0x85ebca6b; h ^= h >> 13; h *= 0xc2b2ae35; h ^= h >> 16;
        return unchecked((int)h);
    }
}
