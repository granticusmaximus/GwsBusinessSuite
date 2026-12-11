using System.Net.Http.Json;
using System.Text.Json;
using GwsBusinessSuite.Application.Abstractions;
using GwsBusinessSuite.Application.ContentStudio;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;

namespace GwsBusinessSuite.Infrastructure.Services;

// LibreTranslate, 05-12-26. Since 10-12-26 it runs beside the app on the web droplet (the
// docker-compose.yml "libretranslate" service, WorldNews:TranslatorUrl): on the AI droplet it had 1.4 GB
// and 9 languages and spent its time swapping models. Without that setting it is the AI droplet's own
// host (ContentStudio:BaseUrl) on port 5000; a local or test setup (localhost Ollama) has none.
// WorldNews:Translator = "off" turns it off. An unreachable translator is left alone for 5 minutes.
public sealed class LibreTranslateClient : IMachineTranslator
{
    internal const int PerRequest = 25;
    private static readonly TimeSpan DownFor = TimeSpan.FromMinutes(5);
    private static readonly TimeSpan LanguagesFor = TimeSpan.FromHours(1);

    private readonly HttpClient _http;
    private readonly ILogger<LibreTranslateClient> _logger;
    private readonly TimeProvider _time;
    private readonly Uri? _baseUrl;
    private DateTimeOffset _downUntil;
    private (DateTimeOffset At, HashSet<string> Codes)? _languages;

    public LibreTranslateClient(HttpClient http, IConfiguration configuration, IOptions<ContentStudioOptions> ollama,
        ILogger<LibreTranslateClient> logger, TimeProvider? time = null)
    {
        _http = http;
        _logger = logger;
        _time = time ?? TimeProvider.System;
        _baseUrl = ResolveBaseUrl(configuration["WorldNews:Translator"], configuration["WorldNews:TranslatorUrl"], ollama.Value.BaseUrl);
    }

    public bool IsConfigured => _baseUrl is not null;

    public static Uri? ResolveBaseUrl(string? mode, string? explicitUrl, string? ollamaBaseUrl)
    {
        if (string.Equals(mode, "off", StringComparison.OrdinalIgnoreCase)) return null;
        if (!string.IsNullOrWhiteSpace(explicitUrl))
            return Uri.TryCreate(explicitUrl.Trim().TrimEnd('/') + "/", UriKind.Absolute, out var url) ? url : null;
        if (!Uri.TryCreate(ollamaBaseUrl, UriKind.Absolute, out var ollama) || ollama.IsLoopback
            || ollama.Host.Equals("localhost", StringComparison.OrdinalIgnoreCase)) return null;
        return new UriBuilder(Uri.UriSchemeHttp, ollama.Host, 5000, "/").Uri;
    }

    public async Task<IReadOnlyDictionary<string, string>?> ToEnglishAsync(IReadOnlyList<MachineTranslationItem> items, CancellationToken cancellationToken = default)
    {
        if (_baseUrl is null || _time.GetUtcNow() < _downUntil) return null;
        if (items.Count == 0) return new Dictionary<string, string>();
        try
        {
            var codes = await CodesAsync(cancellationToken);
            var english = new Dictionary<string, string>(StringComparer.Ordinal);
            foreach (var group in items.GroupBy(item => CodeFor(item.Language)))
            {
                if (group.Key is not { } code || code == "en" || !codes.Contains(code)) continue;
                foreach (var chunk in group.Chunk(PerRequest))
                {
                    using var response = await _http.PostAsJsonAsync(new Uri(_baseUrl, "translate"),
                        new { q = chunk.Select(item => item.Text).ToArray(), source = code, target = "en", format = "text" }, cancellationToken);
                    response.EnsureSuccessStatusCode();
                    var translated = ParseTranslations(await response.Content.ReadAsStringAsync(cancellationToken));
                    for (var i = 0; i < chunk.Length && i < translated.Count; i++)
                    {
                        var text = translated[i]?.Trim();
                        if (string.IsNullOrEmpty(text) || text.Equals(chunk[i].Text.Trim(), StringComparison.Ordinal)) continue;
                        english[chunk[i].Id] = text.Length <= 300 ? text : text[..300].TrimEnd() + "…";
                    }
                }
            }
            return english;
        }
        catch (Exception ex) when (ex is HttpRequestException or TaskCanceledException or JsonException && !cancellationToken.IsCancellationRequested)
        {
            _downUntil = _time.GetUtcNow() + DownFor;
            _logger.LogInformation(ex, "LibreTranslate didn't answer; headlines use the language model for the next 5 minutes");
            return null;
        }
    }

    public async Task<IReadOnlyCollection<string>> LanguagesAsync(CancellationToken cancellationToken = default)
    {
        if (_baseUrl is null || _time.GetUtcNow() < _downUntil) return [];
        try
        {
            var codes = await CodesAsync(cancellationToken);
            return Codes.Where(pair => pair.Value != "en" && codes.Contains(pair.Value)).Select(pair => pair.Key).ToList();
        }
        catch (Exception ex) when (ex is HttpRequestException or TaskCanceledException or JsonException && !cancellationToken.IsCancellationRequested)
        {
            _downUntil = _time.GetUtcNow() + DownFor;
            _logger.LogInformation(ex, "LibreTranslate didn't answer; headlines use the language model for the next 5 minutes");
            return [];
        }
    }

    private async Task<HashSet<string>> CodesAsync(CancellationToken cancellationToken)
    {
        if (_languages is { } cached && _time.GetUtcNow() - cached.At < LanguagesFor) return cached.Codes;
        var json = await _http.GetStringAsync(new Uri(_baseUrl!, "languages"), cancellationToken);
        var codes = ParseLanguageCodes(json);
        _languages = (_time.GetUtcNow(), codes);
        return codes;
    }

    public static HashSet<string> ParseLanguageCodes(string json)
    {
        using var doc = JsonDocument.Parse(json);
        var codes = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        if (doc.RootElement.ValueKind != JsonValueKind.Array) return codes;
        foreach (var language in doc.RootElement.EnumerateArray())
            if (language.TryGetProperty("code", out var code) && code.GetString() is { Length: > 0 } value)
            {
                codes.Add(value);
                // Newer versions name Chinese zh-Hans; World News asks for zh.
                if (value.StartsWith("zh", StringComparison.OrdinalIgnoreCase)) codes.Add("zh");
            }
        return codes;
    }

    public static IReadOnlyList<string?> ParseTranslations(string json)
    {
        using var doc = JsonDocument.Parse(json);
        if (!doc.RootElement.TryGetProperty("translatedText", out var text)) return [];
        return text.ValueKind switch
        {
            JsonValueKind.Array => text.EnumerateArray().Select(t => t.ValueKind == JsonValueKind.String ? t.GetString() : null).ToList(),
            JsonValueKind.String => [text.GetString()],
            _ => [],
        };
    }

    // "Spanish" -> "es"; null for a language not listed. A fixed table: the container runs with the
    // invariant culture, where .NET lists no languages.
    public static string? CodeFor(string language) =>
        string.IsNullOrWhiteSpace(language) ? null : Codes.TryGetValue(language.Trim(), out var code) ? code : null;

    private static readonly Dictionary<string, string> Codes = new(StringComparer.OrdinalIgnoreCase)
    {
        ["English"] = "en", ["Spanish"] = "es", ["Chinese"] = "zh", ["Korean"] = "ko", ["Arabic"] = "ar", ["Japanese"] = "ja",
        ["German"] = "de", ["Portuguese"] = "pt", ["French"] = "fr", ["Greek"] = "el", ["Turkish"] = "tr", ["Vietnamese"] = "vi",
        ["Indonesian"] = "id", ["Polish"] = "pl", ["Italian"] = "it", ["Ukrainian"] = "uk", ["Dutch"] = "nl", ["Russian"] = "ru",
        ["Swedish"] = "sv", ["Malay"] = "ms", ["Romanian"] = "ro", ["Bengali"] = "bn", ["Czech"] = "cs", ["Norwegian"] = "nb",
        ["Hebrew"] = "he", ["Finnish"] = "fi", ["Thai"] = "th", ["Hungarian"] = "hu", ["Hindi"] = "hi", ["Persian"] = "fa",
        ["Urdu"] = "ur", ["Swahili"] = "sw", ["Danish"] = "da", ["Bulgarian"] = "bg", ["Slovak"] = "sk", ["Catalan"] = "ca",
        ["Croatian"] = "hr", ["Serbian"] = "sr", ["Slovenian"] = "sl", ["Lithuanian"] = "lt", ["Latvian"] = "lv", ["Estonian"] = "et",
        ["Tagalog"] = "tl", ["Irish"] = "ga", ["Albanian"] = "sq", ["Azerbaijani"] = "az",
    };
}
