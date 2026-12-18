using System.Globalization;
using System.Text.Json;
using GwsBusinessSuite.Application.Intelligence;

namespace GwsBusinessSuite.Infrastructure.Services.Intelligence;

// Phase C Expanded Official Free Registries (18-12-26):
//   - Interpol Red Notices Public API (key-less JSON)
//   - SEC Form D Private Placements / Startups / Funds (via SEC EDGAR EFTS)
//   - FCC ULS Radio / Aviation / Maritime License API (key-less JSON)
//   - FINRA BrokerCheck Public Individual API (key-less JSON)
//   - USPTO PatentsView Inventor Search
//   - Wayback Machine CDX & crt.sh Certificate Transparency parsers for autonomous Wave 2 pivots.
public sealed partial class PeopleSearchService
{
    public const string InterpolRedApi = "https://ws-public.interpol.int/notices/v1/red";
    public const string FccUlsApi = "https://data.fcc.gov/api/license-view/basicSearch/getLicenses";
    public const string FinraIndividualApi = "https://api.brokercheck.finra.org/search/individual";
    public const string PatentsViewApi = "https://search.patentsview.org/api/v1/patent/";

    // ---- Interpol Red Notices (key-less public JSON) ----

    private async Task<Found> InterpolAsync(string name, CancellationToken ct)
    {
        var words = NameMatcher.Normalize(name).Split(' ', StringSplitOptions.RemoveEmptyEntries);
        if (words.Length < 2) return new Found(PeopleSourceNames.Interpol, null, string.Empty, []);
        var url = $"{InterpolRedApi}?forename={Uri.EscapeDataString(words[0])}&name={Uri.EscapeDataString(words[^1])}&resultPerPage=10";
        using var req = new HttpRequestMessage(HttpMethod.Get, url);
        req.Headers.TryAddWithoutValidation("Accept", "application/json");
        using var res = await http.SendAsync(req, ct);
        if (!res.IsSuccessStatusCode) return new Found(PeopleSourceNames.Interpol, url, string.Empty, []);
        var body = await res.Content.ReadAsStringAsync(ct);
        return new Found(PeopleSourceNames.Interpol, url, body, ParseInterpolRed(body));
    }

    internal static List<Hit> ParseInterpolRed(string json)
    {
        using var doc = JsonDocument.Parse(json);
        if (!doc.RootElement.TryGetProperty("_embedded", out var emb) || emb.ValueKind != JsonValueKind.Object
            || !emb.TryGetProperty("notices", out var notices) || notices.ValueKind != JsonValueKind.Array)
            return [];
        var hits = new List<Hit>();
        foreach (var n in notices.EnumerateArray().Take(10))
        {
            var entityId = Str(n, "entity_id");
            var forename = Str(n, "forename")?.Trim();
            var surname = Str(n, "name")?.Trim();
            var full = string.Join(' ', new[] { forename, surname }.OfType<string>()).Trim();
            if (string.IsNullOrWhiteSpace(full) || string.IsNullOrWhiteSpace(entityId)) continue;
            int? birthYear = null;
            if (Str(n, "date_of_birth") is { Length: >= 4 } dob && int.TryParse(dob[..4], NumberStyles.None, CultureInfo.InvariantCulture, out var y))
                birthYear = y;
            string? nat = null;
            if (n.TryGetProperty("nationalities", out var nats) && nats.ValueKind == JsonValueKind.Array && nats.GetArrayLength() > 0)
                nat = nats[0].GetString();
            var url = $"https://www.interpol.int/How-we-work/Notices/Red-Notices/View-Red-Notices#{Uri.EscapeDataString(entityId)}";
            hits.Add(new Hit(TitleCase(full), "Interpol Red Notice", "Interpol", nat, birthYear, url,
                $"Red Notice ID {entityId}", null, "interpol:" + entityId));
        }
        return hits;
    }

    // ---- SEC Form D (Private Placements, Startups, VCs & Hedge Funds) ----

    private async Task<Found> SecFormDAsync(string name, CancellationToken ct)
    {
        if (string.IsNullOrWhiteSpace(sec.Value.ContactEmail))
            return new Found(PeopleSourceNames.SecFormD, null, string.Empty, []);
        var url = $"{EdgarSearch}?q={Uri.EscapeDataString($"\"{name}\"")}&forms=D,D/A";
        using var req = new HttpRequestMessage(HttpMethod.Get, url);
        req.Headers.UserAgent.ParseAdd($"GwsBusinessSuite/1.0 ({sec.Value.ContactEmail.Trim()})");
        using var res = await http.SendAsync(req, ct);
        if (!res.IsSuccessStatusCode) return new Found(PeopleSourceNames.SecFormD, url, string.Empty, []);
        var body = await res.Content.ReadAsStringAsync(ct);
        return new Found(PeopleSourceNames.SecFormD, url, body, ParseSecFormD(body, name));
    }

    internal static List<Hit> ParseSecFormD(string json, string queryName)
    {
        using var doc = JsonDocument.Parse(json);
        if (!doc.RootElement.TryGetProperty("hits", out var outer) || outer.ValueKind != JsonValueKind.Object
            || !outer.TryGetProperty("hits", out var rows) || rows.ValueKind != JsonValueKind.Array)
            return [];
        var hits = new List<Hit>();
        foreach (var row in rows.EnumerateArray().Take(10))
        {
            if (!row.TryGetProperty("_source", out var src) || src.ValueKind != JsonValueKind.Object) continue;
            var form = (Str(src, "form") ?? Str(src, "root_form"))?.Trim();
            if (string.IsNullOrWhiteSpace(form)
                || (!string.Equals(form, "D", StringComparison.OrdinalIgnoreCase)
                    && !form.StartsWith("D/", StringComparison.OrdinalIgnoreCase)))
                continue;
            var displayName = src.TryGetProperty("display_names", out var dn) && dn.ValueKind == JsonValueKind.Array && dn.GetArrayLength() > 0
                ? dn[0].GetString() : null;
            var fileDate = Str(src, "file_date");
            DateTimeOffset? date = fileDate is { Length: >= 10 } && DateTimeOffset.TryParseExact(fileDate[..10], "yyyy-MM-dd",
                CultureInfo.InvariantCulture, DateTimeStyles.AssumeUniversal, out var d) ? d : null;
            var cik = src.TryGetProperty("ciks", out var ciks) && ciks.ValueKind == JsonValueKind.Array && ciks.GetArrayLength() > 0
                ? ciks[0].GetString() : null;
            var adsh = Str(src, "adsh") ?? Str(row, "_id") ?? string.Empty;
            if (string.IsNullOrWhiteSpace(displayName) && string.IsNullOrWhiteSpace(cik)) continue;
            var url = !string.IsNullOrWhiteSpace(cik)
                ? $"https://www.sec.gov/edgar/browse/?CIK={Uri.EscapeDataString(cik)}"
                : $"https://www.sec.gov/edgar/search/#/q={Uri.EscapeDataString($"\"{queryName}\"")}&forms=D";
            var detail = $"SEC Form {form} private placement" + (date is { } dt ? $", filed {dt:dd-MM-yy}" : string.Empty) + (cik is not null ? $" · CIK {cik}" : string.Empty);
            hits.Add(new Hit(queryName, "Private offering executive / promoter (SEC Form D)", displayName, "US", null, url, detail, date, "secformd:" + (adsh.Length > 0 ? adsh : cik ?? NameMatcher.Normalize(displayName ?? queryName))));
        }
        return hits;
    }

    // ---- FCC ULS Public Licenses (Amateur Radio / Aviation / Maritime / Commercial) ----

    private async Task<Found> FccUlsAsync(string name, CancellationToken ct)
    {
        var url = $"{FccUlsApi}?searchValue={Uri.EscapeDataString(name)}&format=json";
        using var res = await http.GetAsync(url, ct);
        if (!res.IsSuccessStatusCode) return new Found(PeopleSourceNames.FccUls, url, string.Empty, []);
        var body = await res.Content.ReadAsStringAsync(ct);
        return new Found(PeopleSourceNames.FccUls, url, body, ParseFccUls(body));
    }

    internal static List<Hit> ParseFccUls(string json)
    {
        using var doc = JsonDocument.Parse(json);
        if (!doc.RootElement.TryGetProperty("Licenses", out var licObj) || licObj.ValueKind != JsonValueKind.Object
            || !licObj.TryGetProperty("License", out var list) || list.ValueKind != JsonValueKind.Array)
            return [];
        var hits = new List<Hit>();
        foreach (var item in list.EnumerateArray().Take(12))
        {
            var rawName = Str(item, "licName")?.Trim();
            var callsign = Str(item, "callsign")?.Trim();
            if (string.IsNullOrWhiteSpace(rawName) || string.IsNullOrWhiteSpace(callsign)) continue;
            var parsedName = FecName(rawName);
            var service = Str(item, "serviceDesc");
            var status = Str(item, "statusDesc");
            var frn = Str(item, "frn");
            var licUrl = Str(item, "licDetailURL") is { } u && u.StartsWith("https://", StringComparison.OrdinalIgnoreCase)
                ? u : $"https://wireless2.fcc.gov/UlsApp/UlsSearch/license.jsp?licKey={Uri.EscapeDataString(Str(item, "licenseID") ?? callsign)}";
            var detail = string.Join(" · ", new[]
            {
                $"Callsign {callsign}",
                service,
                status,
                frn is not null ? $"FRN {frn}" : null
            }.OfType<string>());
            hits.Add(new Hit(parsedName, "FCC Licensed Operator (ULS)", service, "US", null, licUrl, detail, null, "fcc:" + callsign));
        }
        return hits;
    }

    // ---- FINRA BrokerCheck (Financial Industry Public Registrations) ----

    private async Task<Found> FinraBrokerCheckAsync(string name, CancellationToken ct)
    {
        var url = $"{FinraIndividualApi}?query={Uri.EscapeDataString(name)}&nrows=10&hl=false&wt=json";
        using var req = new HttpRequestMessage(HttpMethod.Get, url);
        req.Headers.TryAddWithoutValidation("Accept", "application/json");
        using var res = await http.SendAsync(req, ct);
        if (!res.IsSuccessStatusCode) return new Found(PeopleSourceNames.FinraBrokerCheck, url, string.Empty, []);
        var body = await res.Content.ReadAsStringAsync(ct);
        return new Found(PeopleSourceNames.FinraBrokerCheck, url, body, ParseFinraBrokerCheck(body));
    }

    internal static List<Hit> ParseFinraBrokerCheck(string json)
    {
        using var doc = JsonDocument.Parse(json);
        if (!doc.RootElement.TryGetProperty("hits", out var outer) || outer.ValueKind != JsonValueKind.Object
            || !outer.TryGetProperty("hits", out var rows) || rows.ValueKind != JsonValueKind.Array)
            return [];
        var hits = new List<Hit>();
        foreach (var row in rows.EnumerateArray().Take(10))
        {
            if (!row.TryGetProperty("_source", out var s) || s.ValueKind != JsonValueKind.Object) continue;
            var crd = Str(s, "ind_source_id");
            var first = Str(s, "ind_firstname")?.Trim();
            var last = Str(s, "ind_lastname")?.Trim();
            var full = string.Join(' ', new[] { first, last }.OfType<string>()).Trim();
            if (string.IsNullOrWhiteSpace(full) || string.IsNullOrWhiteSpace(crd)) continue;
            var disclosures = Str(s, "ind_bc_disclosure_fl");
            var scope = Str(s, "ind_bc_scope");
            string? firm = null;
            if (s.TryGetProperty("ind_current_employments", out var emps) && emps.ValueKind == JsonValueKind.Array && emps.GetArrayLength() > 0)
                firm = Str(emps[0], "firm_name");
            var detail = string.Join(" · ", new[]
            {
                $"CRD #{crd}",
                scope is not null ? $"Status: {scope}" : null,
                string.Equals(disclosures, "Y", StringComparison.OrdinalIgnoreCase) ? "Regulatory disclosures on file" : "No regulatory disclosures"
            }.OfType<string>());
            hits.Add(new Hit(TitleCase(full), "Registered Broker / Adviser (FINRA)", firm is null ? null : TitleCase(firm), "US", null,
                $"https://brokercheck.finra.org/individual/summary/{Uri.EscapeDataString(crd)}", detail, null, "finra:" + crd));
        }
        return hits;
    }

    // ---- Wayback Machine CDX & crt.sh Parsers (used by Autonomous Wave 2 & Canvas Transforms) ----

    internal static IReadOnlyList<WaybackSnapshotView> ParseWaybackCdx(string json)
    {
        using var doc = JsonDocument.Parse(json);
        if (doc.RootElement.ValueKind != JsonValueKind.Array || doc.RootElement.GetArrayLength() < 2) return [];
        var list = new List<WaybackSnapshotView>();
        foreach (var row in doc.RootElement.EnumerateArray().Skip(1).Take(20))
        {
            if (row.ValueKind != JsonValueKind.Array || row.GetArrayLength() < 5) continue;
            var ts = row[0].GetString() ?? string.Empty;
            var orig = row[1].GetString() ?? string.Empty;
            var mime = row[2].GetString() ?? string.Empty;
            var statusStr = row[3].GetString() ?? string.Empty;
            if (ts.Length < 14 || !orig.StartsWith("http", StringComparison.OrdinalIgnoreCase)) continue;
            if (!DateTimeOffset.TryParseExact(ts[..14], "yyyyMMddHHmmss", CultureInfo.InvariantCulture, DateTimeStyles.AssumeUniversal, out var dt)) continue;
            _ = int.TryParse(statusStr, NumberStyles.None, CultureInfo.InvariantCulture, out var statusCode);
            list.Add(new WaybackSnapshotView(orig, $"https://web.archive.org/web/{ts}/{orig}", dt, statusCode, mime));
        }
        return list.OrderByDescending(x => x.CapturedAt).ToList();
    }

    internal static IReadOnlyList<string> ParseCertTransparency(string json, string rootDomain)
    {
        using var doc = JsonDocument.Parse(json);
        if (doc.RootElement.ValueKind != JsonValueKind.Array) return [];
        var cleanRoot = rootDomain.Trim().ToLowerInvariant();
        var set = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        foreach (var row in doc.RootElement.EnumerateArray())
        {
            var raw = Str(row, "name_value") ?? Str(row, "common_name");
            if (string.IsNullOrWhiteSpace(raw)) continue;
            foreach (var line in raw.Split('\n', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries))
            {
                var host = line.TrimStart('*', '.').ToLowerInvariant();
                if (host.Length > 3 && (host == cleanRoot || host.EndsWith("." + cleanRoot, StringComparison.Ordinal)))
                    set.Add(host);
            }
            if (set.Count >= 40) break;
        }
        return set.Order(StringComparer.OrdinalIgnoreCase).ToList();
    }
}
