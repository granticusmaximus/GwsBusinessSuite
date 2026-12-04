using System.Text.Json;
using System.Text.RegularExpressions;
using GwsBusinessSuite.Application.ThreatIntel;

namespace GwsBusinessSuite.Infrastructure.Services;

// A matcher for the open webappanalyzer fingerprints (github.com/enthec/webappanalyzer, the
// community continuation of Wappalyzer's data; 04-12-26). Each technology may list patterns for
// response headers, cookies, meta tags, script src URLs, the HTML and the URL; a pattern is a
// regex optionally followed by "\;version:\1". DOM, JS-variable and DNS rules need a browser or
// extra lookups and are skipped. Patterns are compiled with a short timeout, since they come from
// outside data and run against pages from arbitrary sites.
public sealed class TechnologyFingerprints
{
    private static readonly TimeSpan PatternTimeout = TimeSpan.FromMilliseconds(25);

    internal sealed record Pattern(Regex Regex, string? VersionTemplate);

    internal sealed record Technology(
        string Name,
        IReadOnlyList<int> Categories,
        Dictionary<string, Pattern> Headers,
        Dictionary<string, Pattern> Cookies,
        Dictionary<string, Pattern> Meta,
        List<Pattern> ScriptSrc,
        List<Pattern> Html,
        List<Pattern> Url,
        List<string> Implies,
        List<string> Requires);

    private readonly List<Technology> _technologies;
    private readonly Dictionary<string, Technology> _byName;
    private readonly Dictionary<int, string> _categories;

    // Names can repeat with different casing across the data files ("FastSpring", "Fastspring",
    // 04-12-26); the first wins.
    private TechnologyFingerprints(List<Technology> technologies, Dictionary<int, string> categories)
    {
        _technologies = technologies;
        _byName = technologies.GroupBy(t => t.Name, StringComparer.OrdinalIgnoreCase).ToDictionary(g => g.Key, g => g.First(), StringComparer.OrdinalIgnoreCase);
        _categories = categories;
    }

    public int Count => _technologies.Count;

    public static TechnologyFingerprints Load(IEnumerable<string> technologyFiles, string? categoriesJson)
    {
        var technologies = new List<Technology>();
        foreach (var json in technologyFiles)
        {
            using var doc = JsonDocument.Parse(json);
            foreach (var tech in doc.RootElement.EnumerateObject())
            {
                var t = tech.Value;
                var parsed = new Technology(tech.Name,
                    t.TryGetProperty("cats", out var cats) && cats.ValueKind == JsonValueKind.Array ? cats.EnumerateArray().Where(c => c.ValueKind == JsonValueKind.Number).Select(c => c.GetInt32()).ToList() : [],
                    PatternMap(t, "headers"), PatternMap(t, "cookies"), PatternMap(t, "meta"),
                    PatternList(t, "scriptSrc"), PatternList(t, "html"), PatternList(t, "url"),
                    StringList(t, "implies"), StringList(t, "requires"));
                if (parsed.Headers.Count + parsed.Cookies.Count + parsed.Meta.Count + parsed.ScriptSrc.Count + parsed.Html.Count + parsed.Url.Count > 0
                    || parsed.Implies.Count > 0)
                    technologies.Add(parsed);
            }
        }
        var categories = new Dictionary<int, string>();
        if (categoriesJson is not null)
        {
            using var doc = JsonDocument.Parse(categoriesJson);
            foreach (var cat in doc.RootElement.EnumerateObject())
                if (int.TryParse(cat.Name, out var id) && cat.Value.TryGetProperty("name", out var name) && name.GetString() is { } n)
                    categories[id] = n;
        }
        return new TechnologyFingerprints(technologies, categories);
    }

    // headers: lower-case names; html: the page (already capped by the caller).
    public IReadOnlyList<DetectedTechnology> Detect(string url, IReadOnlyDictionary<string, string> headers, IReadOnlyDictionary<string, string> cookies, string html)
    {
        var meta = MetaTags(html);
        var scripts = ScriptSources(html);
        var found = new Dictionary<string, string?>(StringComparer.OrdinalIgnoreCase);
        var byName = _byName;

        foreach (var tech in _technologies)
        {
            string? version = null;
            var hit = false;
            foreach (var (name, pattern) in tech.Headers)
                if (headers.TryGetValue(name.ToLowerInvariant(), out var value) && Try(pattern, value, ref version)) hit = true;
            foreach (var (name, pattern) in tech.Cookies)
                if (cookies.TryGetValue(name, out var value) && Try(pattern, value, ref version)) hit = true;
            foreach (var (name, pattern) in tech.Meta)
                if (meta.TryGetValue(name.ToLowerInvariant(), out var value) && Try(pattern, value, ref version)) hit = true;
            foreach (var pattern in tech.ScriptSrc)
                foreach (var src in scripts)
                    if (Try(pattern, src, ref version)) { hit = true; break; }
            foreach (var pattern in tech.Html)
                if (Try(pattern, html, ref version)) hit = true;
            foreach (var pattern in tech.Url)
                if (Try(pattern, url, ref version)) hit = true;
            if (hit && (!found.TryGetValue(tech.Name, out var existing) || existing is null)) found[tech.Name] = version;
        }

        // Implied technologies ("WordPress" implies "PHP"), followed to a fixed depth.
        for (var depth = 0; depth < 3; depth++)
            foreach (var name in found.Keys.ToList())
                if (byName.TryGetValue(name, out var tech))
                    foreach (var implied in tech.Implies)
                    {
                        var impliedName = implied.Split("\\;")[0];
                        if (byName.ContainsKey(impliedName)) found.TryAdd(impliedName, null);
                    }

        return found
            .Where(f => !byName.TryGetValue(f.Key, out var t) || t.Requires.Count == 0 || t.Requires.Any(found.ContainsKey))
            .Select(f => new DetectedTechnology(f.Key, f.Value,
                byName.TryGetValue(f.Key, out var t) ? t.Categories.Select(c => _categories.GetValueOrDefault(c)).OfType<string>().ToList() : []))
            .OrderBy(t => t.Categories.FirstOrDefault() ?? "~").ThenBy(t => t.Name)
            .ToList();
    }

    private static bool Try(Pattern pattern, string input, ref string? version)
    {
        try
        {
            var match = pattern.Regex.Match(input);
            if (!match.Success) return false;
            if (version is null && pattern.VersionTemplate is { } template)
            {
                var resolved = Regex.Replace(template, @"\\(\d)", m => int.TryParse(m.Groups[1].Value, out var g) && g < match.Groups.Count ? match.Groups[g].Value : "");
                // "\1?a:b" ternaries are rare; keep a plain version only.
                if (resolved.Length is > 0 and < 30 && !resolved.Contains('?')) version = resolved;
            }
            return true;
        }
        catch (RegexMatchTimeoutException)
        {
            return false;
        }
    }

    private static Pattern? Compile(string raw)
    {
        var parts = raw.Split("\\;");
        string? version = parts.Skip(1).FirstOrDefault(p => p.StartsWith("version:", StringComparison.Ordinal))?["version:".Length..];
        try
        {
            return new Pattern(new Regex(parts[0], RegexOptions.IgnoreCase | RegexOptions.CultureInvariant, PatternTimeout), version);
        }
        catch (ArgumentException)
        {
            return null; // a pattern .NET can't parse is skipped
        }
    }

    private static Dictionary<string, Pattern> PatternMap(JsonElement tech, string property)
    {
        var map = new Dictionary<string, Pattern>(StringComparer.OrdinalIgnoreCase);
        if (!tech.TryGetProperty(property, out var value) || value.ValueKind != JsonValueKind.Object) return map;
        foreach (var entry in value.EnumerateObject())
        {
            var raw = entry.Value.ValueKind switch
            {
                JsonValueKind.String => entry.Value.GetString(),
                JsonValueKind.Array => entry.Value.EnumerateArray().Select(v => v.GetString()).FirstOrDefault(),
                _ => null
            };
            if (raw is not null && Compile(raw) is { } pattern) map[entry.Name] = pattern;
        }
        return map;
    }

    private static List<Pattern> PatternList(JsonElement tech, string property)
    {
        if (!tech.TryGetProperty(property, out var value)) return [];
        var raws = value.ValueKind switch
        {
            JsonValueKind.String => [value.GetString()],
            JsonValueKind.Array => value.EnumerateArray().Select(v => v.GetString()).ToList(),
            _ => []
        };
        return raws.OfType<string>().Select(Compile).OfType<Pattern>().ToList();
    }

    private static List<string> StringList(JsonElement tech, string property)
    {
        if (!tech.TryGetProperty(property, out var value)) return [];
        return value.ValueKind switch
        {
            JsonValueKind.String => [value.GetString()!],
            JsonValueKind.Array => value.EnumerateArray().Select(v => v.GetString()).OfType<string>().ToList(),
            _ => []
        };
    }

    internal static Dictionary<string, string> MetaTags(string html)
    {
        var tags = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
        foreach (Match m in Regex.Matches(html, "<meta\\s[^>]*>", RegexOptions.IgnoreCase, TimeSpan.FromSeconds(1)))
        {
            var name = Regex.Match(m.Value, "(?:name|property)\\s*=\\s*[\"']([^\"']+)[\"']", RegexOptions.IgnoreCase).Groups[1].Value;
            var content = Regex.Match(m.Value, "content\\s*=\\s*[\"']([^\"']*)[\"']", RegexOptions.IgnoreCase).Groups[1].Value;
            if (name.Length > 0) tags.TryAdd(name.ToLowerInvariant(), content);
        }
        return tags;
    }

    internal static List<string> ScriptSources(string html) =>
        Regex.Matches(html, "<script[^>]+src\\s*=\\s*[\"']([^\"']+)[\"']", RegexOptions.IgnoreCase, TimeSpan.FromSeconds(1))
            .Select(m => m.Groups[1].Value).Distinct().ToList();
}
