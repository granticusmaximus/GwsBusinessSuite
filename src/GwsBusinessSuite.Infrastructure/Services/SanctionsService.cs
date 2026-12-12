using System.Globalization;
using System.Text;
using System.Text.RegularExpressions;
using GwsBusinessSuite.Application.Intelligence;
using GwsBusinessSuite.Application.ThreatIntel;
using Microsoft.Extensions.Caching.Memory;
using Microsoft.Extensions.Logging;

namespace GwsBusinessSuite.Infrastructure.Services;

// Phase 2c of the OSINT expansion (04-12-26). Lists, each confirmed live that day:
//   OFAC: sdn.csv (no header: ent_num, name, type, programme, ..., remarks), alt.csv (aliases:
//     ent_num, alt_num, type, name, remarks) and sdn_comments.csv (overflow remarks, where most
//     "Digital Currency Address - XBT <address>" entries live). treasury.gov redirects to S3.
//   UK Sanctions List (FCDO, sanctionslist.fcdo.gov.uk/docs/UK-Sanctions-List.csv, ~50 MB): a
//     "Report Date" line, then a header; Name 1-5 plus Name 6 make a name; quoted fields can span lines.
//   EU consolidated list (webgate.ec.europa.eu, ~25 MB, semicolon-separated, one row per name alias).
// The lists load on first search, are reduced to a name index, and are let go after a few idle hours.
public sealed partial class SanctionsService(
    HttpClient httpClient,
    IMemoryCache cache,
    ILogger<SanctionsService> logger) : ISanctionsService, ISanctionsCountryTally
{
    private const string OfacBase = "https://www.treasury.gov/ofac/downloads/";
    private const string UkCsv = "https://sanctionslist.fcdo.gov.uk/docs/UK-Sanctions-List.csv";
    private const string EuCsv = "https://webgate.ec.europa.eu/fsd/fsf/public/files/csvFullSanctionsList_1_1/content?token=dG9rZW4tMjAxNw";
    private const int MaxResults = 25;
    private static readonly SemaphoreSlim LoadGate = new(1, 1);

    internal sealed record Entry(string List, string Name, string[] Tokens, string? Type, string? Programme, string? Reference, string Url)
    {
        public long? Imo { get; init; }
    }
    internal sealed record Index(List<Entry> Entries, Dictionary<string, List<Entry>> Addresses)
    {
        // Mode S code -> the listed aircraft (OFAC remarks and comments).
        public Dictionary<string, SanctionsMatch> Aircraft { get; } = new(StringComparer.Ordinal);
    }

    // People (not companies, vessels or aliases twice) under each country's programmes (unit F).
    public async Task<IReadOnlyDictionary<string, int>> PeopleByProgrammeCountryAsync(CancellationToken cancellationToken = default) =>
        TallyByProgrammeCountry((await LoadAsync(cancellationToken)).Entries);

    internal static IReadOnlyDictionary<string, int> TallyByProgrammeCountry(IEnumerable<Entry> entries) =>
        entries.Where(e => e.Type is not null && Regex.IsMatch(e.Type, "individual|person", RegexOptions.IgnoreCase))
            .DistinctBy(e => (e.List, e.Reference ?? e.Name))
            .SelectMany(e => PeopleCountryLayers.ProgrammeCountries(e.Programme))
            .GroupBy(code => code, StringComparer.Ordinal)
            .ToDictionary(g => g.Key, g => g.Count(), StringComparer.Ordinal);

    public async Task<IReadOnlyDictionary<string, SanctionsMatch>> ListedAircraftAsync(CancellationToken cancellationToken = default) =>
        (await LoadAsync(cancellationToken)).Aircraft;

    public async Task<IReadOnlyList<SanctionsMatch>> SearchAsync(string name, CancellationToken cancellationToken = default)
    {
        var query = Tokens(name);
        if (query.Length == 0 || query.All(t => t.Length < 2)) return [];
        var index = await LoadAsync(cancellationToken);
        return Match(index.Entries, query);
    }

    public async Task<IReadOnlyList<SanctionsMatch>> FindAddressAsync(string address, CancellationToken cancellationToken = default)
    {
        if (string.IsNullOrWhiteSpace(address)) return [];
        var index = await LoadAsync(cancellationToken);
        return index.Addresses.TryGetValue(address.Trim(), out var entries)
            ? entries.Select(e => ToMatch(e, exact: true)).ToList()
            : [];
    }

    private (Index Source, IReadOnlyDictionary<string, SanctionsMatch> Vessels)? _vessels;

    public async Task<IReadOnlyDictionary<string, SanctionsMatch>> ListedVesselsAsync(CancellationToken cancellationToken = default)
    {
        var index = await LoadAsync(cancellationToken);
        if (_vessels is { } known && ReferenceEquals(known.Source, index)) return known.Vessels;
        var vessels = VesselIndex(index.Entries);
        _vessels = (index, vessels);
        return vessels;
    }

    private (Index Source, IReadOnlyDictionary<long, SanctionsMatch> Imos)? _imos;

    public async Task<IReadOnlyDictionary<long, SanctionsMatch>> ListedVesselImosAsync(CancellationToken cancellationToken = default)
    {
        var index = await LoadAsync(cancellationToken);
        if (_imos is { } known && ReferenceEquals(known.Source, index)) return known.Imos;
        var imos = VesselImoIndex(index.Entries);
        _imos = (index, imos);
        return imos;
    }

    internal static IReadOnlyDictionary<long, SanctionsMatch> VesselImoIndex(IEnumerable<Entry> entries)
    {
        var imos = new Dictionary<long, SanctionsMatch>();
        foreach (var entry in entries)
            if (entry.Imo is { } imo) imos.TryAdd(imo, ToMatch(entry, exact: true));
        return imos;
    }

    // An IMO number is seven digits whose last is a check digit (weights 7..2 on the first six).
    public static bool IsValidImo(long imo)
    {
        if (imo is < 1_000_000 or > 9_999_999) return false;
        var digits = imo.ToString(System.Globalization.CultureInfo.InvariantCulture);
        var sum = 0;
        for (var i = 0; i < 6; i++) sum += (digits[i] - '0') * (7 - i);
        return sum % 10 == digits[6] - '0';
    }

    internal static long? ImoIn(string? text)
    {
        if (string.IsNullOrWhiteSpace(text)) return null;
        foreach (Match match in ImoPattern().Matches(text))
            if (long.TryParse(match.Groups[1].Value, out var imo) && IsValidImo(imo)) return imo;
        return null;
    }

    // An AIS name and a listed name compare as their words: upper case, no punctuation or accents.
    public static string VesselKey(string? name) => string.Join(' ', Tokens(name));

    // Names of four characters or more, so a two-letter AIS name can't match a fragment.
    internal static IReadOnlyDictionary<string, SanctionsMatch> VesselIndex(IEnumerable<Entry> entries)
    {
        var vessels = new Dictionary<string, SanctionsMatch>(StringComparer.Ordinal);
        foreach (var entry in entries.Where(e => e.Type is { } type && (type.Equals("vessel", StringComparison.OrdinalIgnoreCase) || type.Equals("ship", StringComparison.OrdinalIgnoreCase))))
        {
            var key = VesselKey(entry.Name);
            if (key.Length >= 4) vessels.TryAdd(key, ToMatch(entry, exact: true));
        }
        return vessels;
    }

    // Every query word must appear in the listed name; an identical set of words ranks first.
    internal static IReadOnlyList<SanctionsMatch> Match(IEnumerable<Entry> entries, string[] query)
    {
        var wanted = query.ToHashSet(StringComparer.Ordinal);
        return entries
            .Where(e => wanted.All(w => e.Tokens.Contains(w)))
            .Select(e => (Entry: e, Exact: e.Tokens.Length == wanted.Count))
            .OrderByDescending(x => x.Exact).ThenBy(x => x.Entry.Tokens.Length).ThenBy(x => x.Entry.List)
            .DistinctBy(x => (x.Entry.List, x.Entry.Reference, x.Entry.Name))
            .Take(MaxResults)
            .Select(x => ToMatch(x.Entry, x.Exact))
            .ToList();
    }

    private static SanctionsMatch ToMatch(Entry e, bool exact) => new(e.List, e.Name, e.Type, e.Programme, e.Reference, e.Url, exact);

    private static readonly HashSet<string> NoiseWords = new(StringComparer.Ordinal)
    {
        "THE", "OF", "AND", "LTD", "LIMITED", "LLC", "INC", "CO", "CORP", "CORPORATION", "COMPANY", "JSC", "OJSC",
        "PJSC", "CJSC", "OOO", "AO", "PAO", "ZAO", "LLP", "GMBH", "SA", "AG", "BV", "PLC", "FZE", "FZCO", "SRL",
    };

    // Upper case, accents and punctuation removed, corporate suffixes dropped.
    internal static string[] Tokens(string? name)
    {
        if (string.IsNullOrWhiteSpace(name)) return [];
        var normalized = name.Normalize(NormalizationForm.FormD);
        var builder = new StringBuilder(normalized.Length);
        foreach (var c in normalized)
        {
            if (CharUnicodeInfo.GetUnicodeCategory(c) == UnicodeCategory.NonSpacingMark) continue;
            builder.Append(char.IsLetterOrDigit(c) ? char.ToUpperInvariant(c) : ' ');
        }
        return builder.ToString().Split(' ', StringSplitOptions.RemoveEmptyEntries).Where(t => !NoiseWords.Contains(t)).Distinct().ToArray();
    }

    private const string IndexKey = "sanctions-index";

    // Each list gets this long; one that doesn't answer in time (Canada's site never answers the droplet,
    // 12-12-26) is left out of the index for SkipSlowListFor, so it can't hold every search, the
    // aircraft check and Overwatch's sanctions layer up for minutes again.
    internal static readonly TimeSpan PerListTimeout = TimeSpan.FromSeconds(90);
    internal static readonly TimeSpan SkipSlowListFor = TimeSpan.FromHours(12);

    // Loads the lists again and swaps the index in (SanctionsWarmup, every 12 hours), so nobody waits for
    // the download. A failed reload keeps the index there was.
    public async Task<int> RefreshAsync(CancellationToken cancellationToken = default)
    {
        var index = await LoadAsync(cancellationToken, fresh: true);
        return index.Entries.Count;
    }

    private async Task<Index> LoadAsync(CancellationToken cancellationToken, bool fresh = false)
    {
        const string key = IndexKey;
        if (!fresh && cache.TryGetValue(key, out Index? cached) && cached is not null) return cached;
        await LoadGate.WaitAsync(cancellationToken);
        try
        {
            if (!fresh && cache.TryGetValue(key, out cached) && cached is not null) return cached;
            var index = new Index([], new Dictionary<string, List<Entry>>(StringComparer.OrdinalIgnoreCase));
            var ofac = LoadListAsync("OFAC", r => ReadOfac(r), OfacBase + "sdn.csv", cancellationToken);
            var ofacAlt = LoadListAsync("OFAC aliases", r => ReadOfacAliases(r), OfacBase + "alt.csv", cancellationToken);
            var ofacComments = LoadListAsync("OFAC comments", r => ReadOfacComments(r), OfacBase + "sdn_comments.csv", cancellationToken);
            var uk = LoadListAsync("UK", r => ReadUk(r), UkCsv, cancellationToken);
            var eu = LoadListAsync("EU", r => ReadEu(r), EuCsv, cancellationToken);
            var un = LoadListAsync("UN", r => ReadUn(r), UnXml, cancellationToken);
            var canada = LoadWorkbookAsync("Canada", s => ReadCanada(s), CanadaXlsx, cancellationToken);
            var swiss = LoadListAsync("Switzerland", r => ReadSwiss(r), SwissXml, cancellationToken);
            await Task.WhenAll(ofac, ofacAlt, ofacComments, uk, eu, un, canada, swiss);

            var primary = await ofac;
            var byEntNum = primary.Entries.Where(e => e.Reference is not null).GroupBy(e => e.Reference!).ToDictionary(g => g.Key, g => g.First());
            index.Entries.AddRange(primary.Entries);
            // Aliases take their programme and type from the primary record.
            foreach (var alias in (await ofacAlt).Entries)
                index.Entries.Add(alias.Reference is { } r && byEntNum.TryGetValue(r, out var main) ? alias with { Type = main.Type, Programme = main.Programme } : alias);
            foreach (var (address, entNums) in primary.AddressRefs.Concat((await ofacComments).AddressRefs))
                foreach (var entNum in entNums)
                    if (byEntNum.TryGetValue(entNum, out var main))
                    {
                        if (!index.Addresses.TryGetValue(address, out var list)) index.Addresses[address] = list = [];
                        if (!list.Contains(main)) list.Add(main);
                    }
            foreach (var (code, entNums) in primary.ModeSRefs.Concat((await ofacComments).ModeSRefs))
                foreach (var entNum in entNums)
                    if (byEntNum.TryGetValue(entNum, out var main)) index.Aircraft.TryAdd(code, ToMatch(main, exact: true));
            index.Entries.AddRange((await uk).Entries);
            index.Entries.AddRange((await eu).Entries);
            index.Entries.AddRange((await un).Entries);
            index.Entries.AddRange((await canada).Entries);
            index.Entries.AddRange((await swiss).Entries);
            if (index.Entries.Count > 0)
                cache.Set(key, index, new MemoryCacheEntryOptions { AbsoluteExpirationRelativeToNow = TimeSpan.FromHours(26) });
            else if (fresh && cache.TryGetValue(key, out Index? kept) && kept is not null)
                return kept;
            return index;
        }
        finally
        {
            LoadGate.Release();
        }
    }

    internal sealed record ListData(List<Entry> Entries, Dictionary<string, List<string>> AddressRefs)
    {
        // Mode S code -> the OFAC entry numbers whose remarks give it.
        public Dictionary<string, List<string>> ModeSRefs { get; } = new(StringComparer.Ordinal);
    }

    private async Task<ListData> LoadListAsync(string name, Func<TextReader, ListData> read, string url, CancellationToken cancellationToken)
    {
        if (Skipped(name)) return new ListData([], []);
        using var limit = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        limit.CancelAfter(PerListTimeout);
        try
        {
            using var response = await httpClient.GetAsync(url, HttpCompletionOption.ResponseHeadersRead, limit.Token);
            response.EnsureSuccessStatusCode();
            await using var stream = await response.Content.ReadAsStreamAsync(limit.Token);
            using var reader = new StreamReader(stream, Encoding.UTF8, detectEncodingFromByteOrderMarks: true);
            return read(reader);
        }
        catch (Exception ex) when (ex is HttpRequestException or OperationCanceledException or IOException or System.Xml.XmlException
            && !cancellationToken.IsCancellationRequested)
        {
            NoteFailure(name, ex);
            return new ListData([], []);
        }
    }

    // A list that timed out (or whose server can't be reached) waits SkipSlowListFor before it's tried again.
    // Kept in the shared cache (the service itself is made per request), so it lasts across requests.
    private bool Skipped(string name) => cache.TryGetValue("sanctions-slow:" + name, out _);

    private void NoteFailure(string name, Exception ex)
    {
        var slow = ex is OperationCanceledException || (ex is HttpRequestException { InnerException: System.Net.Sockets.SocketException });
        if (slow) cache.Set("sanctions-slow:" + name, true, SkipSlowListFor);
        logger.LogWarning(ex, slow ? "The {List} sanctions list didn't answer in time; it's left out for 12 hours" : "The {List} sanctions list didn't load", name);
    }

    internal static ListData ReadOfac(TextReader reader)
    {
        var data = new ListData([], []);
        foreach (var row in Csv(reader, ','))
        {
            if (row.Count < 4 || row[1] is "" or "-0-") continue;
            var entNum = row[0].Trim();
            data.Entries.Add(NewEntry("OFAC", row[1], Clean(row[2]) ?? "Entity", OfacProgrammes(row[3]), entNum,
                $"https://sanctionssearch.ofac.treas.gov/Details.aspx?id={entNum}") with { Imo = row.Count > 11 ? ImoIn(row[11]) : null });
            if (row.Count > 11) AddAddresses(data, entNum, row[11]);
        }
        return data;
    }

    internal static ListData ReadOfacAliases(TextReader reader)
    {
        var data = new ListData([], []);
        foreach (var row in Csv(reader, ','))
        {
            if (row.Count < 4 || row[3] is "" or "-0-") continue;
            var entNum = row[0].Trim();
            data.Entries.Add(NewEntry("OFAC", row[3], null, null, entNum, $"https://sanctionssearch.ofac.treas.gov/Details.aspx?id={entNum}"));
        }
        return data;
    }

    internal static ListData ReadOfacComments(TextReader reader)
    {
        var data = new ListData([], []);
        foreach (var row in Csv(reader, ','))
            if (row.Count >= 2) AddAddresses(data, row[0].Trim(), row[1]);
        return data;
    }

    private static void AddAddresses(ListData data, string entNum, string remarks)
    {
        foreach (Match match in ModeSPattern().Matches(remarks))
        {
            if (SanctionedAircraft.ModeSKey(match.Groups[1].Value) is not { } code) continue;
            if (!data.ModeSRefs.TryGetValue(code, out var aircraft)) data.ModeSRefs[code] = aircraft = [];
            aircraft.Add(entNum);
        }
        foreach (Match match in DigitalCurrencyAddress().Matches(remarks))
        {
            var address = match.Groups[1].Value;
            if (!data.AddressRefs.TryGetValue(address, out var refs)) data.AddressRefs[address] = refs = [];
            refs.Add(entNum);
        }
    }

    internal static ListData ReadUk(TextReader reader)
    {
        var data = new ListData([], []);
        Dictionary<string, int>? columns = null;
        foreach (var row in Csv(reader, ','))
        {
            if (columns is null)
            {
                // The first line is "Report Date: ..."; the header follows.
                if (row.Contains("Name 6") && row.Contains("Unique ID"))
                    columns = row.Select((name, i) => (name, i)).ToDictionary(c => c.name.Trim(), c => c.i, StringComparer.OrdinalIgnoreCase);
                continue;
            }
            string Field(string name) => columns.TryGetValue(name, out var i) && i < row.Count ? row[i].Trim() : string.Empty;
            var parts = new[] { "Name 1", "Name 2", "Name 3", "Name 4", "Name 5", "Name 6" }.Select(Field).Where(p => p.Length > 0);
            var name = string.Join(' ', parts);
            if (name.Length == 0) continue;
            data.Entries.Add(NewEntry("UK", name, Clean(Field("Designation Type")), Clean(Field("Regime Name")), Clean(Field("Unique ID")),
                "https://www.gov.uk/government/publications/the-uk-sanctions-list") with { Imo = ImoIn("IMO " + Field("IMO number")) });
        }
        return data;
    }

    internal static ListData ReadEu(TextReader reader)
    {
        var data = new ListData([], []);
        Dictionary<string, int>? columns = null;
        foreach (var row in Csv(reader, ';'))
        {
            if (columns is null)
            {
                columns = row.Select((name, i) => (name: name.Trim().TrimStart('﻿'), i)).ToDictionary(c => c.name, c => c.i, StringComparer.OrdinalIgnoreCase);
                continue;
            }
            string Field(string name) => columns.TryGetValue(name, out var i) && i < row.Count ? row[i].Trim() : string.Empty;
            var name = Field("NameAlias_WholeName");
            if (name.Length == 0) continue;
            var type = Field("Entity_SubjectType") switch { "person" or "P" => "Individual", "enterprise" or "E" => "Entity", var other => Clean(other) };
            data.Entries.Add(NewEntry("EU", name, type, Clean(Field("Entity_Regulation_Programme")), Clean(Field("Entity_EU_ReferenceNumber")) ?? Clean(Field("Entity_LogicalId")),
                "https://webgate.ec.europa.eu/fsd/fsf"));
        }
        return data;
    }

    private static Entry NewEntry(string list, string name, string? type, string? programme, string? reference, string url) =>
        new(list, name.Trim(), Tokens(name), type, programme, reference, url);

    // OFAC writes several programmes as "SDGT] [FTO".
    internal static string? OfacProgrammes(string? value) =>
        Clean(value) is { } v ? string.Join(", ", v.Split("] [").Select(p => p.Trim('[', ']', ' '))) : null;

    private static string? Clean(string? value) => string.IsNullOrWhiteSpace(value) || value.Trim() == "-0-" ? null : value.Trim();

    // A CSV reader that handles quoted fields with separators, doubled quotes and line breaks.
    internal static IEnumerable<List<string>> Csv(TextReader reader, char separator)
    {
        var row = new List<string>();
        var field = new StringBuilder();
        var quoted = false;
        int c;
        while ((c = reader.Read()) != -1)
        {
            var ch = (char)c;
            if (quoted)
            {
                if (ch == '"')
                {
                    if (reader.Peek() == '"') { field.Append('"'); reader.Read(); }
                    else quoted = false;
                }
                else field.Append(ch);
            }
            else if (ch == '"' && field.Length == 0) quoted = true;
            else if (ch == separator) { row.Add(field.ToString()); field.Clear(); }
            else if (ch == '\n')
            {
                row.Add(field.ToString().TrimEnd('\r'));
                field.Clear();
                yield return row;
                row = [];
            }
            else field.Append(ch);
        }
        if (field.Length > 0 || row.Count > 0)
        {
            row.Add(field.ToString().TrimEnd('\r'));
            yield return row;
        }
    }

    [GeneratedRegex(@"Digital Currency Address - [A-Z0-9]{2,6} ([A-Za-z0-9]{20,100})")]
    private static partial Regex DigitalCurrencyAddress();

    // "Aircraft Mode S Transponder Code 15103D" (sometimes "...Code: 0x15103D").
    [GeneratedRegex(@"Mode S Transponder Code\s*:?\s*(?:0x)?([0-9A-Fa-f]{6})\b", RegexOptions.IgnoreCase)]
    private static partial Regex ModeSPattern();

    [GeneratedRegex(@"\bIMO\s*(?:number|no\.?)?\s*:?\s*(\d{7})\b", RegexOptions.IgnoreCase)]
    private static partial Regex ImoPattern();
}
