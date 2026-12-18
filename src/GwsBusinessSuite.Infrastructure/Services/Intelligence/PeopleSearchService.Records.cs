using System.Globalization;
using System.Net;
using System.Text.Json;
using System.Text.RegularExpressions;
using GwsBusinessSuite.Application.Abstractions;
using GwsBusinessSuite.Application.Intelligence;
using Microsoft.Extensions.Caching.Memory;

namespace GwsBusinessSuite.Infrastructure.Services.Intelligence;

// Records about anyone, public role or not (15-12-26, Grant: People search covers private
// individuals). Five sources:
//   - FEC individual contributions (public by law): who gave, to which committee, how much, when,
//     with the employer, occupation, city and state the donor reported. Street address and ZIP are
//     never read. DataGov:ApiKey (the api.data.gov key) or the shared DEMO_KEY.
//   - CourtListener court opinions that name the person (CourtListener:ApiToken; anonymous
//     searches are refused, so it says so until the token is set).
//   - ORCID researcher profiles, by given and family name (key-less).
//   - GitHub profiles whose name matches (key-less): login, name, company, bio. A profile's
//     location, email or blog is never read.
//   - Web mentions through the app's own SearXNG: pages that carry the full name. People-search
//     broker sites are dropped, and phone numbers are blanked from what's shown.
// Never kept: home addresses, phone numbers, live location, broker sites, anyone under 18.
public sealed class PeopleRecordsOptions
{
    public string? FecApiKey { get; set; }
    public string? CourtListenerToken { get; set; }
    // Expanded live registries & optional BYO telecom / social APIs (18-12-26).
    public string? GoogleFactCheckApiKey { get; set; }
    public string? UkCompaniesHouseApiKey { get; set; }
    public string? TwilioAccountSid { get; set; }
    public string? TwilioAuthToken { get; set; }
    public string? AbstractPhoneApiKey { get; set; }
    public string? NumverifyApiKey { get; set; }
    public string? XApiBearerToken { get; set; }
}

public sealed partial class PeopleSearchService
{
    private PeopleRecordsOptions? RecordsCfg => records?.Value;
    public const string FecContributions = "https://api.open.fec.gov/v1/schedules/schedule_a/";
    public const string CourtListenerSearch = "https://www.courtlistener.com/api/rest/v4/search/";
    public const string OrcidSearch = "https://pub.orcid.org/v3.0/expanded-search/";
    public const string GitHubUserSearch = "https://api.github.com/search/users";
    private const int GitHubProfiles = 5;
    private const int WebMentions = 15;

    // ---- FEC ----

    private async Task<Found> FecAsync(string name, CancellationToken ct)
    {
        var key = string.IsNullOrWhiteSpace(records?.Value.FecApiKey) ? "DEMO_KEY" : records!.Value.FecApiKey!.Trim();
        var query = $"?contributor_name={Uri.EscapeDataString(name)}&per_page=30&sort=-contribution_receipt_date&is_individual=true";
        var body = await http.GetStringAsync(FecContributions + query + "&api_key=" + Uri.EscapeDataString(key), ct);
        // The key isn't part of what's recorded.
        return new Found(PeopleSourceNames.Fec, FecContributions + query, body, ParseFec(body));
    }

    // One record per donor (name, city, state, employer): their gifts, newest first. "WATSON, GRANT A"
    // reads as "Grant A Watson".
    internal static List<Hit> ParseFec(string json)
    {
        using var doc = JsonDocument.Parse(json);
        if (!doc.RootElement.TryGetProperty("results", out var results) || results.ValueKind != JsonValueKind.Array) return [];
        var donors = new Dictionary<string, (string Name, string? Employer, string? Occupation, string? Place, List<(string Line, DateTimeOffset? Date)> Gifts, string Url)>(StringComparer.Ordinal);
        foreach (var row in results.EnumerateArray())
        {
            if (Str(row, "entity_type") is { } kind && kind != "IND") continue;
            var raw = Str(row, "contributor_name");
            if (string.IsNullOrWhiteSpace(raw)) continue;
            var name = FecName(raw);
            var city = Str(row, "contributor_city");
            var state = Str(row, "contributor_state");
            var place = string.Join(", ", new[] { city is null ? null : TitleCase(city), state }.OfType<string>());
            var employer = Clean(Str(row, "contributor_employer"));
            var occupation = Clean(Str(row, "contributor_occupation"));
            var received = Str(row, "contribution_receipt_date");
            DateTimeOffset? date = received is { Length: >= 10 } && DateTimeOffset.TryParseExact(received[..10], "yyyy-MM-dd",
                CultureInfo.InvariantCulture, DateTimeStyles.AssumeUniversal, out var d) ? d : null;
            var amount = row.TryGetProperty("contribution_receipt_amount", out var a) && a.ValueKind == JsonValueKind.Number ? a.GetDecimal() : (decimal?)null;
            var committee = row.TryGetProperty("committee", out var c) && c.ValueKind == JsonValueKind.Object ? Str(c, "name") : null;
            var line = string.Join(" ", new[]
            {
                amount is { } m ? GwsMoney.UsdCents(m) : null,
                committee is null ? null : "to " + TitleCase(committee),
                date is { } on ? "on " + on.ToString("dd-MM-yy", CultureInfo.InvariantCulture) : null,
            }.OfType<string>());
            var key = string.Join("|", NameMatcher.Normalize(name), place, employer ?? string.Empty);
            if (!donors.TryGetValue(key, out var donor))
            {
                var url = $"https://www.fec.gov/data/receipts/individual-contributions/?contributor_name={Uri.EscapeDataString(raw)}"
                    + (state is null ? "" : "&contributor_state=" + Uri.EscapeDataString(state))
                    + (city is null ? "" : "&contributor_city=" + Uri.EscapeDataString(city));
                donors[key] = donor = (name, employer, occupation, place.Length == 0 ? null : place, [], url);
            }
            if (line.Length > 0) donor.Gifts.Add((line, date));
        }
        return donors.Values.Select(donor =>
        {
            var gifts = donor.Gifts.OrderByDescending(g => g.Date?.UtcTicks ?? 0).ToList();
            var detail = string.Join(" · ", new[]
            {
                donor.Occupation,
                donor.Place,
                gifts.Count == 0 ? null : $"{gifts.Count} contribution{(gifts.Count == 1 ? "" : "s")}: " + string.Join("; ", gifts.Take(3).Select(g => g.Line)) + (gifts.Count > 3 ? "; …" : ""),
            }.OfType<string>());
            return new Hit(donor.Name, "Political donor (FEC)", donor.Employer, "US", null, donor.Url, detail.Length == 0 ? null : detail,
                gifts.FirstOrDefault().Date, "fec:" + Clip(NameMatcher.Normalize(donor.Name) + ":" + (donor.Place ?? "") + ":" + (donor.Employer ?? ""), 180));
        }).ToList();
    }

    // "WATSON, GRANT A" -> "Grant A Watson"; "GRANT WATSON" stays in order.
    internal static string FecName(string raw)
    {
        var comma = raw.IndexOf(',', StringComparison.Ordinal);
        var text = comma > 0 ? raw[(comma + 1)..].Trim() + " " + raw[..comma].Trim() : raw.Trim();
        text = Regex.Replace(text, @"\b(MR|MRS|MS|DR|JR|SR|III|II)\b\.?", " ", RegexOptions.IgnoreCase);
        return TitleCase(Regex.Replace(text, @"\s+", " ").Trim());
    }

    private static string? Clean(string? value) =>
        string.IsNullOrWhiteSpace(value) || value.Trim().ToUpperInvariant() is "N/A" or "NONE" or "INFORMATION REQUESTED" or "NOT EMPLOYED"
            ? null : TitleCase(value.Trim());

    // ---- CourtListener ----

    private async Task<Found> CourtListenerAsync(string name, CancellationToken ct)
    {
        var token = records?.Value.CourtListenerToken?.Trim();
        if (string.IsNullOrEmpty(token))
            return new Found(PeopleSourceNames.CourtListener, null, string.Empty, [],
                "CourtListener refuses searches without a free API token: set CourtListener__ApiToken.");
        var url = $"{CourtListenerSearch}?q={Uri.EscapeDataString($"\"{name}\"")}&type=o&order_by=dateFiled%20desc";
        using var request = new HttpRequestMessage(HttpMethod.Get, url);
        request.Headers.TryAddWithoutValidation("Authorization", "Token " + token);
        using var response = await http.SendAsync(request, ct);
        if (response.StatusCode is HttpStatusCode.Unauthorized or HttpStatusCode.Forbidden)
            return new Found(PeopleSourceNames.CourtListener, url, string.Empty, [], "CourtListener didn't accept the API token (CourtListener__ApiToken).");
        response.EnsureSuccessStatusCode();
        var body = await response.Content.ReadAsStringAsync(ct);
        return new Found(PeopleSourceNames.CourtListener, url, body, ParseCourtListener(body, name));
    }

    // Opinions whose text carries the full name (the query is the quoted name): one record each, the
    // case as the detail and the court as the organisation.
    internal static List<Hit> ParseCourtListener(string json, string name)
    {
        using var doc = JsonDocument.Parse(json);
        if (!doc.RootElement.TryGetProperty("results", out var results) || results.ValueKind != JsonValueKind.Array) return [];
        var hits = new List<Hit>();
        foreach (var result in results.EnumerateArray().Take(20))
        {
            var path = Str(result, "absolute_url");
            var caseName = Str(result, "caseName");
            if (path is null || !path.StartsWith('/') || string.IsNullOrWhiteSpace(caseName)) continue;
            DateTimeOffset? filed = DateTimeOffset.TryParseExact(Str(result, "dateFiled"), "yyyy-MM-dd", CultureInfo.InvariantCulture,
                DateTimeStyles.AssumeUniversal, out var d) ? d : null;
            var docket = Str(result, "docketNumber") is { } number ? Regex.Replace(number.Trim(), @"^(?:No\.?\s*)+", "", RegexOptions.IgnoreCase) : null;
            if (string.IsNullOrWhiteSpace(docket)) docket = null;
            var detail = caseName + (docket is null ? "" : $" (No. {docket})") + (filed is { } f ? $", filed {f:dd-MM-yy}" : "");
            hits.Add(new Hit(name, "Named in a court opinion (CourtListener)", Str(result, "court"), "US", null,
                "https://www.courtlistener.com" + path, detail, filed, "courtlistener:" + path.Trim('/')));
        }
        return hits;
    }

    // ---- ORCID ----

    private async Task<Found> OrcidAsync(string name, CancellationToken ct)
    {
        var words = NameMatcher.Normalize(name).Split(' ', StringSplitOptions.RemoveEmptyEntries);
        if (words.Length < 2) return new Found(PeopleSourceNames.Orcid, null, string.Empty, [], "ORCID needs a given and a family name.");
        var q = $"given-names:{OrcidTerm(words[0])} AND family-name:{OrcidTerm(words[^1])}";
        var url = $"{OrcidSearch}?q={Uri.EscapeDataString(q)}&rows=20";
        using var request = new HttpRequestMessage(HttpMethod.Get, url);
        request.Headers.TryAddWithoutValidation("Accept", "application/json");
        using var response = await http.SendAsync(request, ct);
        response.EnsureSuccessStatusCode();
        var body = await response.Content.ReadAsStringAsync(ct);
        return new Found(PeopleSourceNames.Orcid, url, body, ParseOrcidPeople(body));
    }

    private static string OrcidTerm(string word) => Regex.Replace(word, "[^\\p{L}\\p{N}'-]", "");

    internal static List<Hit> ParseOrcidPeople(string json)
    {
        using var doc = JsonDocument.Parse(json);
        if (!doc.RootElement.TryGetProperty("expanded-result", out var results) || results.ValueKind != JsonValueKind.Array) return [];
        var hits = new List<Hit>();
        foreach (var person in results.EnumerateArray())
        {
            var id = Str(person, "orcid-id");
            if (id is null || !Regex.IsMatch(id, @"^\d{4}-\d{4}-\d{4}-\d{3}[\dX]$")) continue;
            var name = string.Join(" ", new[] { Str(person, "given-names"), Str(person, "family-names") }.OfType<string>()).Trim();
            if (name.Length == 0) continue;
            var institutions = person.TryGetProperty("institution-name", out var inst) && inst.ValueKind == JsonValueKind.Array
                ? inst.EnumerateArray().Select(i => i.GetString()).OfType<string>().Where(i => i.Length > 0).Distinct().ToList()
                : [];
            var credit = Str(person, "credit-name");
            var detail = string.Join(" · ", new[]
            {
                credit is not null && credit != name ? "publishes as " + credit : null,
                institutions.Count > 1 ? "also " + string.Join(", ", institutions.Skip(1).Take(3)) : null,
            }.OfType<string>());
            hits.Add(new Hit(name, "Researcher (ORCID)", institutions.FirstOrDefault(), null, null, "https://orcid.org/" + id,
                detail.Length == 0 ? null : detail, null, "orcid:" + id));
        }
        return hits;
    }

    // ---- GitHub ----

    private async Task<Found> GitHubPeopleAsync(string name, CancellationToken ct)
    {
        var url = $"{GitHubUserSearch}?q={Uri.EscapeDataString($"\"{name}\" in:name")}&per_page={GitHubProfiles}";
        using var request = new HttpRequestMessage(HttpMethod.Get, url);
        request.Headers.TryAddWithoutValidation("Accept", "application/vnd.github+json");
        using var response = await http.SendAsync(request, ct);
        if (response.StatusCode is HttpStatusCode.Forbidden or HttpStatusCode.TooManyRequests)
            return new Found(PeopleSourceNames.GitHub, url, string.Empty, [], "GitHub asked for fewer searches just now; try again in a minute.");
        response.EnsureSuccessStatusCode();
        var body = await response.Content.ReadAsStringAsync(ct);
        var logins = GitHubLogins(body);
        var profiles = new List<string>();
        foreach (var login in logins)
        {
            var profile = await cache.GetOrCreateAsync("people:github:" + login, async entry =>
            {
                entry.AbsoluteExpirationRelativeToNow = TimeSpan.FromDays(1);
                using var profileRequest = new HttpRequestMessage(HttpMethod.Get, GitHubUsers + Uri.EscapeDataString(login));
                profileRequest.Headers.TryAddWithoutValidation("Accept", "application/vnd.github+json");
                using var profileResponse = await http.SendAsync(profileRequest, ct);
                return profileResponse.IsSuccessStatusCode ? await profileResponse.Content.ReadAsStringAsync(ct) : null;
            });
            if (profile is not null) profiles.Add(profile);
        }
        return new Found(PeopleSourceNames.GitHub, url, body + "\n" + string.Join("\n", profiles), profiles.SelectMany(ParseGitHubPerson).ToList());
    }

    internal static IReadOnlyList<string> GitHubLogins(string json)
    {
        using var doc = JsonDocument.Parse(json);
        if (!doc.RootElement.TryGetProperty("items", out var items) || items.ValueKind != JsonValueKind.Array) return [];
        return items.EnumerateArray()
            .Where(item => Str(item, "type") is null or "User")
            .Select(item => Str(item, "login"))
            .OfType<string>()
            .Where(login => Regex.IsMatch(login, "^[A-Za-z0-9](?:[A-Za-z0-9]|-(?=[A-Za-z0-9])){0,38}$"))
            .Take(GitHubProfiles)
            .ToList();
    }

    // Name, company and bio, as the person wrote them; location, email and blog are never read.
    internal static IReadOnlyList<Hit> ParseGitHubPerson(string json)
    {
        using var doc = JsonDocument.Parse(json);
        var u = doc.RootElement;
        if (Str(u, "html_url") is not { } url || !url.StartsWith("https://github.com/", StringComparison.Ordinal)) return [];
        var login = Str(u, "login");
        var name = Str(u, "name")?.Trim();
        if (string.IsNullOrEmpty(name) || login is null) return [];
        var repos = Int(u, "public_repos");
        DateTimeOffset? joined = DateTimeOffset.TryParse(Str(u, "created_at"), CultureInfo.InvariantCulture, DateTimeStyles.AssumeUniversal, out var j) ? j : null;
        var detail = string.Join(" · ", new[]
        {
            "@" + login,
            Str(u, "bio") is { } bio ? Clip(RedactPhones(bio.Trim()), 200) : null,
            repos is { } r ? $"{r.ToString(CultureInfo.InvariantCulture)} public repositories" : null,
            joined is { } since ? $"on GitHub since {since:yyyy}" : null,
        }.OfType<string>());
        return [new Hit(name, "GitHub profile", Str(u, "company")?.Trim().TrimStart('@'), null, null, url, detail, null, "github:" + login.ToLowerInvariant())];
    }

    // ---- Web mentions ----

    private async Task<Found> WebMentionsAsync(string name, CancellationToken ct)
    {
        if (web is null || !web.IsConfigured)
            return new Found(PeopleSourceNames.WebMentions, null, string.Empty, [], "Web search isn't set up on this server (OllamaWeb__SearxngUrl).");
        var results = await web.SearchAsync($"\"{name}\"", WebMentions, ct);
        return new Found(PeopleSourceNames.WebMentions, null, JsonSerializer.Serialize(results), ParseWebMentions(results, name));
    }

    // Opt-in passive broker-index sighting detector (18-12-26): reads ONLY the search-engine
    // metadata already returned by SearXNG without ever scraping the broker pages. Extortion /
    // mugshot sites stay permanently excluded.
    internal static List<BrokerSighting> ExtractBrokerSightings(IReadOnlyList<OllamaWebSearchResult> results, string name)
    {
        var wanted = NameMatcher.Normalize(name);
        if (wanted.Length < 3) return [];
        var seen = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        var sightings = new List<BrokerSighting>();
        foreach (var result in results)
        {
            if (!Uri.TryCreate(result.Url, UriKind.Absolute, out var uri) || uri.Scheme is not ("http" or "https")) continue;
            var host = uri.Host.StartsWith("www.", StringComparison.OrdinalIgnoreCase) ? uri.Host[4..] : uri.Host;
            var lowerHost = host.ToLowerInvariant().TrimEnd('.');
            if (IsMugshotSite(lowerHost)) continue;
            var tool = PeopleOsintToolbox.MatchByHost(lowerHost);
            var isBroker = tool is { IsDataBroker: true } || IsBrokerSite(lowerHost);
            if (!isBroker) continue;
            var text = (result.Title ?? string.Empty) + " " + (result.Content ?? string.Empty);
            if (!(" " + NameMatcher.Normalize(text) + " ").Contains(" " + wanted + " ", StringComparison.Ordinal)) continue;
            var canonicalDomain = tool?.Domain ?? lowerHost;
            if (!seen.Add(canonicalDomain)) continue;
            var title = Clip(RedactPhones(Regex.Replace(result.Title ?? canonicalDomain, @"\s+", " ").Trim()), 140);
            sightings.Add(new BrokerSighting(tool?.Name ?? canonicalDomain, canonicalDomain, uri.ToString(), title, tool?.OptOutUrl));
        }
        return sightings;
    }

    internal static bool IsMugshotSite(string host) =>
        host == "arrests.org" || host.EndsWith(".arrests.org", StringComparison.Ordinal)
        || host == "mugshots.com" || host.EndsWith(".mugshots.com", StringComparison.Ordinal);

    // Pages whose title or text carries the full name. Broker sites are dropped; phone numbers in a
    // snippet are blanked.
    internal static List<Hit> ParseWebMentions(IReadOnlyList<OllamaWebSearchResult> results, string name)
    {
        var wanted = NameMatcher.Normalize(name);
        var hits = new List<Hit>();
        foreach (var result in results)
        {
            if (!Uri.TryCreate(result.Url, UriKind.Absolute, out var uri) || uri.Scheme is not ("http" or "https")) continue;
            var host = uri.Host.StartsWith("www.", StringComparison.OrdinalIgnoreCase) ? uri.Host[4..] : uri.Host;
            if (IsBrokerSite(host)) continue;
            var text = (result.Title ?? string.Empty) + " " + (result.Content ?? string.Empty);
            if (!(" " + NameMatcher.Normalize(text) + " ").Contains(" " + wanted + " ", StringComparison.Ordinal)) continue;
            var snippet = Clip(RedactPhones(Regex.Replace(result.Content ?? string.Empty, @"\s+", " ").Trim()), 280);
            var title = Clip(Regex.Replace(result.Title ?? host, @"\s+", " ").Trim(), 160);
            hits.Add(new Hit(name, "Mentioned on the web", host.ToLowerInvariant(), null, null, uri.ToString(),
                snippet.Length == 0 ? title : title + " — " + snippet, null, "web:" + Clip(uri.GetLeftPart(UriPartial.Path).ToLowerInvariant(), 180)));
        }
        return hits;
    }

    // People-search brokers: they sell addresses and phone numbers, which People search never keeps.
    private static readonly string[] BrokerSites =
    [
        "whitepages.com", "spokeo.com", "beenverified.com", "truepeoplesearch.com", "fastpeoplesearch.com", "intelius.com",
        "peoplefinders.com", "radaris.com", "mylife.com", "instantcheckmate.com", "truthfinder.com", "zabasearch.com",
        "peekyou.com", "thatsthem.com", "usphonebook.com", "anywho.com", "411.com", "addresses.com", "clustrmaps.com",
        "nuwber.com", "familytreenow.com", "searchpeoplefree.com", "cyberbackgroundchecks.com", "publicrecordsnow.com",
        "peoplelooker.com", "ussearch.com", "checkpeople.com", "smartbackgroundchecks.com", "voterrecords.com",
        "fastbackgroundcheck.com", "peoplesearchnow.com", "idcrawl.com", "advancedbackgroundchecks.com", "rocketreach.co",
        "zoominfo.com", "contactout.com", "lusha.com", "signalhire.com", "socialcatfish.com", "officialusa.com",
        "neighbor.report", "peoplebyname.com", "infotracer.com", "propeoplesearch.com", "unmask.com", "veripages.com",
        "freepeopledirectory.com", "people-search.org", "allpeople.com", "arrests.org", "mugshots.com", "privateeye.com",
    ];

    internal static bool IsBrokerSite(string host)
    {
        host = host.ToLowerInvariant().TrimEnd('.');
        return BrokerSites.Any(site => host == site || host.EndsWith("." + site, StringComparison.Ordinal));
    }

    // (555) 123-4567, 555-123-4567, +1 555 123 4567, 555.123.4567 and international forms.
    internal static string RedactPhones(string text) =>
        Regex.Replace(text, @"(?<!\w)(?:\+?\d{1,3}[\s.-]?)?(?:\(\d{2,4}\)|\d{2,4})[\s.-]?\d{3,4}[\s.-]?\d{3,4}(?!\w)", "[phone removed]");
}
