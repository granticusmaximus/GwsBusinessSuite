using System.Globalization;
using System.Text.Json;
using System.Text.RegularExpressions;
using GwsBusinessSuite.Application.Intelligence;
using Microsoft.Extensions.Caching.Memory;
using Microsoft.Extensions.Logging;

namespace GwsBusinessSuite.Infrastructure.Services.Intelligence;

// Unit A sources, all key-less: OpenAlex researchers, UK Parliament members and the members of
// the US Congress (the congress-legislators project's list). Party, gender, photos, phone
// numbers and office addresses that some of these carry are never read: a party is a political
// opinion (PeopleSafeguards' sensitive categories).
public sealed partial class PeopleSearchService
{
    public const string OpenAlexAuthors = "https://api.openalex.org/authors";
    public const string UkParliamentMembers = "https://members-api.parliament.uk/api/Members/Search";
    public const string CongressLegislators = "https://unitedstates.github.io/congress-legislators/legislators-current.json";
    private const string CongressCacheKey = "people:congress-legislators";

    private async Task<Found> OpenAlexAsync(string name, CancellationToken ct)
    {
        var url = $"{OpenAlexAuthors}?search={Uri.EscapeDataString(name)}&per-page=10";
        var body = await http.GetStringAsync(url, ct);
        return new Found(PeopleSourceNames.OpenAlex, url, body, ParseOpenAlex(body));
    }

    // A researcher: their latest institution, its country and how much they've published. Works
    // and topics stay on OpenAlex (the link).
    internal static List<Hit> ParseOpenAlex(string json)
    {
        using var doc = JsonDocument.Parse(json);
        if (!doc.RootElement.TryGetProperty("results", out var results) || results.ValueKind != JsonValueKind.Array) return [];
        var hits = new List<Hit>();
        foreach (var author in results.EnumerateArray())
        {
            var id = Str(author, "id");
            var name = Str(author, "display_name")?.Trim();
            if (id is null || !Regex.IsMatch(id, "^https://openalex\\.org/A[0-9]+$") || string.IsNullOrEmpty(name)) continue;
            string? institution = null, country = null;
            if (author.TryGetProperty("last_known_institutions", out var inst) && inst.ValueKind == JsonValueKind.Array && inst.GetArrayLength() > 0)
            {
                institution = Str(inst[0], "display_name");
                country = Str(inst[0], "country_code");
            }
            var works = Int(author, "works_count");
            var cited = Int(author, "cited_by_count");
            var detail = string.Join(" · ", new[]
            {
                works is { } w ? $"{w.ToString("N0", CultureInfo.InvariantCulture)} works" : null,
                cited is { } c ? $"cited {c.ToString("N0", CultureInfo.InvariantCulture)} times" : null,
                Str(author, "orcid") is { } orcid && orcid.StartsWith("https://orcid.org/", StringComparison.Ordinal) ? "ORCID " + orcid["https://orcid.org/".Length..] : null,
            }.OfType<string>());
            hits.Add(new Hit(name, "Researcher (OpenAlex)", institution, country, null, id, detail.Length == 0 ? null : detail, null,
                "openalex:" + id[(id.LastIndexOf('/') + 1)..]));
        }
        return hits;
    }

    private async Task<Found> UkParliamentAsync(string name, CancellationToken ct)
    {
        var url = $"{UkParliamentMembers}?Name={Uri.EscapeDataString(name)}&take=20";
        var body = await http.GetStringAsync(url, ct);
        return new Found(PeopleSourceNames.UkParliament, url, body, ParseUkParliament(body));
    }

    // A member of the Commons (house 1) or the Lords (house 2), current or past: the seat and the
    // years of their latest membership, which is a public office.
    internal static List<Hit> ParseUkParliament(string json)
    {
        using var doc = JsonDocument.Parse(json);
        if (!doc.RootElement.TryGetProperty("items", out var items) || items.ValueKind != JsonValueKind.Array) return [];
        var hits = new List<Hit>();
        foreach (var item in items.EnumerateArray())
        {
            if (!item.TryGetProperty("value", out var member) || member.ValueKind != JsonValueKind.Object) continue;
            var id = Int(member, "id");
            var name = Str(member, "nameDisplayAs")?.Trim();
            if (id is null || string.IsNullOrEmpty(name)) continue;
            string role = "Member of the UK Parliament";
            string? seat = null;
            int? from = null, to = null;
            if (member.TryGetProperty("latestHouseMembership", out var house) && house.ValueKind == JsonValueKind.Object)
            {
                role = Int(house, "house") switch
                {
                    1 => "Member of the House of Commons",
                    2 => "Member of the House of Lords",
                    _ => role,
                };
                seat = Str(house, "membershipFrom");
                from = YearOf(Str(house, "membershipStartDate"));
                to = YearOf(Str(house, "membershipEndDate"));
            }
            var post = new PersonPost(role + (seat is null ? "" : $", {seat}"), PersonPost.Office, from, to);
            hits.Add(new Hit(name, role, "UK Parliament", "United Kingdom", null,
                $"https://members.parliament.uk/member/{id.Value.ToString(CultureInfo.InvariantCulture)}/career", seat, null,
                "ukparliament:" + id.Value.ToString(CultureInfo.InvariantCulture), Posts: [post]));
        }
        return hits;
    }

    // The current Congress, about 540 people in a 1.5 MB file: fetched once a day and matched here.
    private async Task<Found> UsCongressAsync(string name, CancellationToken ct)
    {
        var body = await cache.GetOrCreateAsync(CongressCacheKey, async entry =>
        {
            entry.AbsoluteExpirationRelativeToNow = TimeSpan.FromHours(24);
            return await http.GetStringAsync(CongressLegislators, ct);
        }) ?? string.Empty;
        return new Found(PeopleSourceNames.UsCongress, CongressLegislators, body, ParseLegislators(body, name, time.GetUtcNow().Year),
            "Current members only.");
    }

    internal static List<Hit> ParseLegislators(string json, string name, int currentYear)
    {
        using var doc = JsonDocument.Parse(json);
        if (doc.RootElement.ValueKind != JsonValueKind.Array) return [];
        var hits = new List<Hit>();
        foreach (var person in doc.RootElement.EnumerateArray())
        {
            if (!person.TryGetProperty("id", out var ids) || Str(ids, "bioguide") is not { } bioguide || !Regex.IsMatch(bioguide, "^[A-Z][0-9]{6}$")) continue;
            if (!person.TryGetProperty("name", out var n)) continue;
            var full = Str(n, "official_full") ?? $"{Str(n, "first")} {Str(n, "last")}".Trim();
            if (full.Length == 0 || NameMatcher.Compare(name, full).Score < NameFloor) continue;
            var born = person.TryGetProperty("bio", out var bio) ? YearOf(Str(bio, "birthday")) : null;
            if (born is { } b && b > currentYear - 18) continue;
            var posts = new List<PersonPost>();
            string? state = null;
            if (person.TryGetProperty("terms", out var terms) && terms.ValueKind == JsonValueKind.Array)
            {
                // One post per chamber: from the first term's start to the last term's end.
                foreach (var chamber in terms.EnumerateArray().GroupBy(t => Str(t, "type")))
                {
                    var title = chamber.Key switch { "sen" => "US Senator", "rep" => "US Representative", _ => null };
                    if (title is null) continue;
                    var list = chamber.ToList();
                    state = Str(list[^1], "state") ?? state;
                    posts.Add(new PersonPost($"{title}, {Str(list[^1], "state")}", PersonPost.Office,
                        list.Select(t => YearOf(Str(t, "start"))).Min(), list.Select(t => YearOf(Str(t, "end"))).Max()));
                }
            }
            var current = posts.OrderByDescending(p => p.To ?? 0).FirstOrDefault();
            hits.Add(new Hit(full, current is null ? "Member of the US Congress" : current.Title.Split(',')[0], "US Congress", "United States", born,
                $"https://bioguide.congress.gov/search/bio/{bioguide}", state, null, "bioguide:" + bioguide, Posts: posts.Count == 0 ? null : posts));
        }
        return hits;
    }

    // ICIJ's reconciliation service over the Offshore Leaks database (Panama, Paradise and
    // Pandora Papers and others): officers whose name fits. ICIJ's own caveat goes with every
    // record, and being named there isn't a public role.
    private async Task<Found> OffshoreLeaksAsync(string name, CancellationToken ct)
    {
        var payload = JsonSerializer.Serialize(new { queries = new { q0 = new { query = name, type = "Officer", limit = 10 } } });
        using var content = new StringContent(payload, System.Text.Encoding.UTF8, "application/json");
        using var response = await http.PostAsync(OffshoreLeaksReconcile, content, ct);
        response.EnsureSuccessStatusCode();
        var body = await response.Content.ReadAsStringAsync(ct);
        var hits = ParseOffshoreLeaks(body);
        // The countries ICIJ gives each record, in one more call (unit F's offshore layer counts
        // them per country). Without it the records still stand.
        if (hits.Count > 0)
        {
            try
            {
                var ids = hits.Select(h => h.SourceKey![5..]).ToList();
                var extend = JsonSerializer.Serialize(new { extend = new { ids, properties = new[] { new { id = "country_codes" } } } });
                using var extendContent = new StringContent(extend, System.Text.Encoding.UTF8, "application/json");
                using var extended = await http.PostAsync(OffshoreLeaksReconcile, extendContent, ct);
                if (extended.IsSuccessStatusCode)
                {
                    var countries = ParseOffshoreCountries(await extended.Content.ReadAsStringAsync(ct));
                    hits = hits.Select(h => countries.TryGetValue(h.SourceKey![5..], out var codes) ? h with { Country = codes } : h).ToList();
                }
            }
            catch (Exception ex) when (ex is HttpRequestException or JsonException or TaskCanceledException && !ct.IsCancellationRequested)
            {
                logger.LogInformation(ex, "People search: Offshore Leaks countries didn't load");
            }
        }
        return new Found(PeopleSourceNames.OffshoreLeaks, OffshoreLeaksReconcile, body, hits,
            "Being named in the Offshore Leaks doesn't mean wrongdoing (ICIJ).");
    }

    // {"rows":{"80125949":{"country_codes":[{"str":"MH"},{"str":"GB"}]}}} -> 80125949: "Marshall Islands, United Kingdom".
    internal static Dictionary<string, string> ParseOffshoreCountries(string json)
    {
        using var doc = JsonDocument.Parse(json);
        var result = new Dictionary<string, string>(StringComparer.Ordinal);
        if (!doc.RootElement.TryGetProperty("rows", out var rows) || rows.ValueKind != JsonValueKind.Object) return result;
        foreach (var row in rows.EnumerateObject())
        {
            if (!row.Value.TryGetProperty("country_codes", out var list) || list.ValueKind != JsonValueKind.Array) continue;
            var codes = list.EnumerateArray().Select(c => Str(c, "str")?.Trim().ToUpperInvariant())
                .Where(c => c is { Length: 2 } && c.All(char.IsAsciiLetter)).Distinct().ToList();
            // Shown on the record, so names ("Marshall Islands, United Kingdom"), not codes.
            if (codes.Count > 0) result[row.Name] = string.Join(", ", codes.Select(c => WorldNewsPlaces.Instance.Country(c)?.Name ?? c));
        }
        return result;
    }

    public const string OffshoreLeaksReconcile = "https://offshoreleaks.icij.org/api/v1/reconcile";
    public const string OffshoreLeaksCaveat = "Named in leaked offshore records; ICIJ says this doesn't suggest wrongdoing.";

    internal static List<Hit> ParseOffshoreLeaks(string json)
    {
        using var doc = JsonDocument.Parse(json);
        if (!doc.RootElement.TryGetProperty("q0", out var q) || !q.TryGetProperty("result", out var results) || results.ValueKind != JsonValueKind.Array) return [];
        var hits = new List<Hit>();
        foreach (var r in results.EnumerateArray())
        {
            var id = Str(r, "id");
            var name = Str(r, "name")?.Trim();
            if (id is null || !Regex.IsMatch(id, "^[0-9]+$") || string.IsNullOrEmpty(name)) continue;
            var officer = r.TryGetProperty("types", out var types) && types.ValueKind == JsonValueKind.Array
                && types.EnumerateArray().Any(t => Str(t, "name") == "Officer");
            if (!officer) continue;
            // "Officer node extracted from the Pandora Papers - SFM Corporate Services data." -> the leak.
            var leak = Str(r, "description") is { } d && Regex.Match(d, @"extracted from the (.+?) data\.?$") is { Success: true } m ? m.Groups[1].Value : null;
            hits.Add(new Hit(name == name.ToUpperInvariant() ? TitleCase(name) : name, "Named in the Offshore Leaks (ICIJ)", leak, null, null,
                $"https://offshoreleaks.icij.org/nodes/{id}", OffshoreLeaksCaveat, null, "icij:" + id));
        }
        return hits;
    }

    private static string? Str(JsonElement e, string property) =>
        e.ValueKind == JsonValueKind.Object && e.TryGetProperty(property, out var v) && v.ValueKind == JsonValueKind.String ? v.GetString() : null;

    private static int? Int(JsonElement e, string property) =>
        e.ValueKind == JsonValueKind.Object && e.TryGetProperty(property, out var v) && v.ValueKind == JsonValueKind.Number && v.TryGetInt32(out var i) ? i : null;

    private static int? YearOf(string? date) =>
        date is { Length: >= 4 } && int.TryParse(date.AsSpan(0, 4), NumberStyles.None, CultureInfo.InvariantCulture, out var y) ? y : null;
}
