using System.Globalization;
using System.Net;
using System.Net.Http.Headers;
using System.Text;
using System.Text.Json;
using GwsBusinessSuite.Application.Abstractions;
using GwsBusinessSuite.Application.Intelligence;
using GwsBusinessSuite.Domain.Entities;

namespace GwsBusinessSuite.Infrastructure.Services.Intelligence;

// Expanded free live registries & 2nd-degree sanctions/org exposure (18-12-26):
//   - ProPublica Nonprofit Explorer (Form 990, key-less public JSON API)
//   - Google Fact Check Tools API (ClaimReview search; uses optional GoogleFactCheckApiKey)
//   - UK Companies House Officers API (official UK Gov A1 registry; uses optional UkCompaniesHouseApiKey)
//   - USAspending Federal Awards (via existing IFederalAwardsService)
//   - 2nd-Degree Org Sanctions & Federal Award Exposure cross-check.
public sealed partial class PeopleSearchService
{
    public const string ProPublicaSearch = "https://projects.propublica.org/nonprofits/api/v2/search.json";
    public const string GoogleFactCheckApi = "https://factchecktools.googleapis.com/v1alpha1/claims:search";
    public const string UkCompaniesHouseOfficers = "https://api.company-information.service.gov.uk/search/officers";

    // ---- ProPublica Nonprofit Explorer (Form 990, key-less) ----

    private async Task<Found> ProPublica990Async(string name, CancellationToken ct)
    {
        var url = $"{ProPublicaSearch}?q={Uri.EscapeDataString($"\"{name}\"")}";
        using var response = await http.GetAsync(url, ct);
        response.EnsureSuccessStatusCode();
        var body = await response.Content.ReadAsStringAsync(ct);
        return new Found(PeopleSourceNames.ProPublica990, url, body, ParseProPublica990(body, name));
    }

    internal static List<Hit> ParseProPublica990(string json, string queryName)
    {
        using var doc = JsonDocument.Parse(json);
        if (!doc.RootElement.TryGetProperty("organizations", out var orgs) || orgs.ValueKind != JsonValueKind.Array) return [];
        var hits = new List<Hit>();
        var wanted = NameMatcher.Normalize(queryName);
        foreach (var org in orgs.EnumerateArray().Take(12))
        {
            var ein = org.TryGetProperty("ein", out var einProp)
                ? einProp.ValueKind == JsonValueKind.Number ? einProp.GetInt64().ToString(CultureInfo.InvariantCulture) : einProp.GetString()
                : null;
            var orgName = Str(org, "name")?.Trim();
            if (string.IsNullOrWhiteSpace(ein) || string.IsNullOrWhiteSpace(orgName)) continue;
            // Keep matches where the nonprofit name carries the person's name (family foundations, trusts) or close match.
            var normOrg = NameMatcher.Normalize(orgName);
            var nameWords = wanted.Split(' ', StringSplitOptions.RemoveEmptyEntries);
            if (nameWords.Length >= 2 && !nameWords.All(w => normOrg.Contains(w, StringComparison.Ordinal))) continue;
            var city = Str(org, "city");
            var state = Str(org, "state");
            var place = string.Join(", ", new[] { city is null ? null : TitleCase(city), state }.OfType<string>());
            var ntee = Str(org, "ntee_code");
            var detail = string.Join(" · ", new[]
            {
                $"EIN {ein}",
                place.Length > 0 ? place : null,
                ntee is not null ? $"NTEE {ntee}" : null,
            }.OfType<string>());
            var url = $"https://projects.propublica.org/nonprofits/organizations/{Uri.EscapeDataString(ein)}";
            hits.Add(new Hit(queryName, "Associated nonprofit / foundation (Form 990)", TitleCase(orgName), "US", null, url, detail, null, "propublica:" + ein));
        }
        return hits;
    }

    // ---- Google Fact Check Tools API (optional free Google key) ----

    private async Task<Found> FactCheckAsync(string name, CancellationToken ct)
    {
        var key = records?.Value.GoogleFactCheckApiKey?.Trim();
        if (string.IsNullOrEmpty(key))
            return new Found(PeopleSourceNames.FactCheck, null, string.Empty, [],
                "Set optional GoogleFactCheck__ApiKey for automatic ClaimReview hits, or open Fact Check Explorer in the OSINT Toolbox.");
        var query = $"?query={Uri.EscapeDataString(name)}&pageSize=10&languageCode=en";
        var body = await http.GetStringAsync(GoogleFactCheckApi + query + "&key=" + Uri.EscapeDataString(key), ct);
        return new Found(PeopleSourceNames.FactCheck, GoogleFactCheckApi + query, body, ParseFactCheck(body, name));
    }

    internal static List<Hit> ParseFactCheck(string json, string queryName)
    {
        using var doc = JsonDocument.Parse(json);
        if (!doc.RootElement.TryGetProperty("claims", out var claims) || claims.ValueKind != JsonValueKind.Array) return [];
        var hits = new List<Hit>();
        var idx = 0;
        foreach (var claim in claims.EnumerateArray().Take(10))
        {
            var text = Str(claim, "text")?.Trim();
            var claimant = Str(claim, "claimant")?.Trim();
            if (string.IsNullOrWhiteSpace(text)) continue;
            string? rating = null, publisher = null, reviewUrl = null;
            DateTimeOffset? date = null;
            if (claim.TryGetProperty("claimReview", out var reviews) && reviews.ValueKind == JsonValueKind.Array && reviews.GetArrayLength() > 0)
            {
                var first = reviews[0];
                rating = Str(first, "textualRating");
                reviewUrl = Str(first, "url");
                if (first.TryGetProperty("publisher", out var pub) && pub.ValueKind == JsonValueKind.Object)
                    publisher = Str(pub, "name") ?? Str(pub, "site");
                if (DateTimeOffset.TryParse(Str(first, "reviewDate"), CultureInfo.InvariantCulture, DateTimeStyles.AssumeUniversal, out var dt))
                    date = dt;
            }
            var url = reviewUrl is not null && Uri.TryCreate(reviewUrl, UriKind.Absolute, out var u) && u.Scheme is "http" or "https"
                ? u.ToString()
                : $"https://toolbox.google.com/factcheck/explorer/search/{Uri.EscapeDataString(queryName)};hl=en";
            var detail = string.Join(" · ", new[]
            {
                rating is not null ? $"Rating: {rating}" : null,
                claimant is not null ? $"Claimant: {claimant}" : null,
                Clip(text, 200)
            }.OfType<string>());
            hits.Add(new Hit(queryName, "Fact-checked claim (ClaimReview)", publisher ?? "Fact Check Explorer", null, null, url, detail, date, "factcheck:" + (++idx)));
        }
        return hits;
    }

    // ---- UK Companies House Officers API (optional free UK Gov API key) ----

    private async Task<Found> UkCompaniesHouseAsync(string name, CancellationToken ct)
    {
        var key = records?.Value.UkCompaniesHouseApiKey?.Trim();
        if (string.IsNullOrEmpty(key))
            return new Found(PeopleSourceNames.UkCompaniesHouse, null, string.Empty, [],
                "Set optional UkCompaniesHouse__ApiKey for automatic UK officer searches, or open UK Companies House in the OSINT Toolbox.");
        var url = $"{UkCompaniesHouseOfficers}?q={Uri.EscapeDataString(name)}&items_per_page=15";
        using var req = new HttpRequestMessage(HttpMethod.Get, url);
        req.Headers.Authorization = new AuthenticationHeaderValue("Basic", Convert.ToBase64String(Encoding.ASCII.GetBytes(key + ":")));
        using var res = await http.SendAsync(req, ct);
        if (res.StatusCode is HttpStatusCode.Unauthorized or HttpStatusCode.Forbidden)
            return new Found(PeopleSourceNames.UkCompaniesHouse, url, string.Empty, [], "UK Companies House didn't accept UkCompaniesHouse__ApiKey.");
        res.EnsureSuccessStatusCode();
        var body = await res.Content.ReadAsStringAsync(ct);
        return new Found(PeopleSourceNames.UkCompaniesHouse, url, body, ParseUkCompaniesHouse(body));
    }

    internal static List<Hit> ParseUkCompaniesHouse(string json)
    {
        using var doc = JsonDocument.Parse(json);
        if (!doc.RootElement.TryGetProperty("items", out var items) || items.ValueKind != JsonValueKind.Array) return [];
        var hits = new List<Hit>();
        foreach (var item in items.EnumerateArray().Take(15))
        {
            var title = Str(item, "title")?.Trim();
            if (string.IsNullOrWhiteSpace(title)) continue;
            var name = FecName(title); // Converts "WATSON, Grant" -> "Grant Watson" cleanly too
            int? birthYear = null;
            if (item.TryGetProperty("date_of_birth", out var dob) && dob.ValueKind == JsonValueKind.Object)
                birthYear = Int(dob, "year");
            var count = Int(item, "appointment_count");
            var description = Str(item, "description");
            var selfLink = item.TryGetProperty("links", out var links) && links.ValueKind == JsonValueKind.Object ? Str(links, "self") : null;
            var url = selfLink is not null && selfLink.StartsWith('/')
                ? "https://find-and-update.company-information.service.gov.uk" + selfLink
                : $"https://find-and-update.company-information.service.gov.uk/search/officers?q={Uri.EscapeDataString(name)}";
            var detail = string.Join(" · ", new[]
            {
                count is { } c ? $"{c.ToString(CultureInfo.InvariantCulture)} appointment{(c == 1 ? "" : "s")}" : null,
                description
            }.OfType<string>());
            hits.Add(new Hit(name, "UK Company Officer (Companies House)", null, "GB", birthYear, url, detail.Length > 0 ? detail : null, null,
                "ukch:" + (selfLink?.Trim('/') ?? NameMatcher.Normalize(name))));
        }
        return hits;
    }

    // ---- USAspending Federal Awards (when an organisation is queried) ----

    private async Task<Found> UsaSpendingOrgAsync(string organisation, CancellationToken ct)
    {
        if (federalAwards is null)
            return new Found(PeopleSourceNames.UsaSpending, null, string.Empty, []);
        var recipients = await federalAwards.SearchAsync(organisation, ct);
        var hits = recipients.Take(10).Select(r => new Hit(
            r.Name,
            "Federal contract/grant recipient (USAspending)",
            null,
            "US",
            null,
            r.Url,
            $"Total federal awards: {GwsMoney.Usd(r.Amount)}" + (r.Uei is { Length: > 0 } uei ? $" · UEI {uei}" : string.Empty),
            null,
            "usaspending:" + (r.Uei ?? NameMatcher.Normalize(r.Name)),
            IntelEntityKinds.Organisation)).ToList();
        return new Found(PeopleSourceNames.UsaSpending, "https://www.usaspending.gov/search", JsonSerializer.Serialize(recipients), hits);
    }

    // ---- 2nd-Degree Organisation Sanctions & Federal Award Exposure ----

    private async Task<IReadOnlyList<SecondDegreeExposure>> CheckSecondDegreeExposureAsync(
        IReadOnlyList<PersonRecord> records, CancellationToken ct)
    {
        var orgNames = records
            .Where(r => r.Source != PeopleSourceNames.Sanctions && r.Source != PeopleSourceNames.WebMentions
                && !string.IsNullOrWhiteSpace(r.Organisation))
            .Select(r => (Org: r.Organisation!.Trim(), Source: r.Source))
            .Where(x => x.Org.Length >= 4 && !x.Org.Contains('.', StringComparison.Ordinal))
            .DistinctBy(x => x.Org, StringComparer.OrdinalIgnoreCase)
            .Take(5)
            .ToList();

        if (orgNames.Count == 0) return [];
        var exposures = new List<SecondDegreeExposure>();

        foreach (var (org, source) in orgNames)
        {
            try
            {
                var hits = await sanctions.SearchAsync(org, ct);
                foreach (var hit in hits.Where(h => NameMatcher.Compare(org, h.Name).Score >= 0.88).Take(2))
                {
                    exposures.Add(new SecondDegreeExposure(
                        org,
                        $"Linked via {source}",
                        PeopleSourceNames.Sanctions,
                        hit.Name,
                        $"{hit.List}" + (!string.IsNullOrWhiteSpace(hit.Programme) ? $" ({hit.Programme})" : string.Empty),
                        hit.Url));
                }
            }
            catch (Exception ex) when (ex is HttpRequestException or TaskCanceledException or InvalidOperationException)
            {
                // Ignore transient errors on secondary hop.
            }

            if (federalAwards is not null)
            {
                try
                {
                    var awards = await federalAwards.SearchAsync(org, ct);
                    foreach (var award in awards.Where(a => a.Amount >= 1_000_000m && NameMatcher.Compare(org, a.Name).Score >= 0.88).Take(1))
                    {
                        exposures.Add(new SecondDegreeExposure(
                            org,
                            $"Linked via {source}",
                            PeopleSourceNames.UsaSpending,
                            award.Name,
                            $"US federal awards totaling {GwsMoney.Usd(award.Amount)}",
                            award.Url));
                    }
                }
                catch (Exception ex) when (ex is HttpRequestException or TaskCanceledException or InvalidOperationException)
                {
                    // Ignore transient errors on secondary hop.
                }
            }
        }

        return exposures;
    }
}
