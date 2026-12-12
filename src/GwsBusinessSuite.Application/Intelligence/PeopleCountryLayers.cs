using System.Globalization;
using System.Text.RegularExpressions;
using GwsBusinessSuite.Application.Hazards;

namespace GwsBusinessSuite.Application.Intelligence;

// Overwatch's "People intelligence" layers (people search unit F, approved design 11-12-26): four
// country shadings, one at a time. Each counts something per country; none is ever where a person
// is. A country's card links to People search with that country filled in.
public sealed record PeopleCountryLayer(string Key, string Label, string Legend, string Tone, bool OwnerOnly);

public sealed record PeopleCountryShade(string Code, string Name, int Count, int Step);

public interface IPeopleCountryLayerService
{
    // Count per ISO 3166-1 alpha-2 country for one layer. The footprint and offshore layers read
    // only the owner's own graph.
    Task<IReadOnlyDictionary<string, int>> CountsAsync(string layer, string owner, CancellationToken cancellationToken = default);
}

// The sanctions lists name no country per person, but their programmes do (OFAC RUSSIA-EO14024,
// the UK's "Russia" regime, EU "RUS", the UN's DPRK list). A person listed under a country's
// programme counts for that country; thematic programmes (terrorism, cyber, human rights) count
// for none.
public interface ISanctionsCountryTally
{
    Task<IReadOnlyDictionary<string, int>> PeopleByProgrammeCountryAsync(CancellationToken cancellationToken = default);
}

public static partial class PeopleCountryLayers
{
    public const string Sanctions = "sanctions";
    public const string News = "news";
    public const string Footprint = "footprint";
    public const string Offshore = "offshore";
    public const int Steps = 4;
    public const string PinKind = "people-country";

    public static readonly IReadOnlyList<PeopleCountryLayer> All =
    [
        new(Sanctions, "Sanctions exposure", "People on the sanctions lists under each country's programmes", "#ef233c", false),
        new(News, "Adverse news", "World News stories placed in a country that mention wrongdoing, legal action or sanctions (last 7 days)", "#ffd166", false),
        new(Footprint, "Your investigations", "People in your own searches and profiles, by the country their sources give", "#9b5de5", true),
        new(Offshore, "Offshore records", "Offshore Leaks records in your own searches, by the countries ICIJ gives them", "#00bbf9", true),
    ];

    public const string Caveat = "Counts per country, never where anyone is.";

    public static PeopleCountryLayer? Find(string? key) => All.FirstOrDefault(l => l.Key == key);

    // Why a layer drew nothing, so an empty map says what would fill it (12-12-26: Grant took the
    // empty layers for broken ones; his searches had found no one in public records yet).
    public static string EmptyReason(string key) => key switch
    {
        Sanctions => "THE SANCTIONS LISTS HAVEN'T LOADED YET. TRY AGAIN IN A MINUTE",
        News => "NO WORLD NEWS STORY PLACED IN A COUNTRY MENTIONS WRONGDOING IN THE LAST 7 DAYS",
        Footprint => "NONE OF YOUR PEOPLE SEARCHES HAS FOUND ANYONE IN PUBLIC RECORDS YET",
        Offshore => "NONE OF YOUR PEOPLE SEARCHES HAS FOUND AN OFFSHORE LEAKS RECORD YET",
        _ => "NOTHING TO SHOW YET",
    };

    // Shown while the layer loads. Only sanctions can take a while (the lists download on a cold start).
    public static string LoadingText(PeopleCountryLayer layer) => layer.Key == Sanctions
        ? $"{layer.Label.ToUpperInvariant()}: READING THE SANCTIONS LISTS…"
        : $"{layer.Label.ToUpperInvariant()}: LOADING…";

    // Log steps 1..Steps, so one very large country doesn't wash the rest out to the palest step.
    public static IReadOnlyList<PeopleCountryShade> Shade(IReadOnlyDictionary<string, int> counts, Func<string, string?> name)
    {
        var kept = counts.Where(c => c.Value > 0 && name(c.Key) is not null).ToList();
        if (kept.Count == 0) return [];
        var most = kept.Max(c => c.Value);
        return kept
            .Select(c => new PeopleCountryShade(c.Key, name(c.Key)!, c.Value,
                most == 1 ? Steps : Math.Clamp((int)Math.Ceiling(Steps * Math.Log(1 + c.Value) / Math.Log(1 + most)), 1, Steps)))
            .OrderByDescending(s => s.Count).ThenBy(s => s.Name, StringComparer.Ordinal)
            .ToList();
    }

    public static string SearchHref(string code) => "admin/threat-intel?view=people&country=" + Uri.EscapeDataString(code);

    public static string Severity(int step) => step switch { >= 4 => "major", 3 => "moderate", _ => "minor" };

    // One pin per country at its centre: the Mac's Apple map has no country outlines, and the web
    // globe shades the country under it.
    public static HazardFeature Pin(PeopleCountryLayer layer, PeopleCountryShade shade, double latitude, double longitude, DateTimeOffset at) =>
        new($"{layer.Key}:{shade.Code}", PinKind, $"{shade.Name}: {shade.Count.ToString("N0", CultureInfo.InvariantCulture)}",
            $"{layer.Label}. {layer.Legend}. {Caveat}", latitude, longitude, Severity(shade.Step), SearchHref(shade.Code), at);

    // ISO codes in an attribute ("GB", "MH ZA GB") or, failing that, a country's name.
    public static IReadOnlyList<string> Codes(string? value, Func<string, string?> codeForName)
    {
        if (string.IsNullOrWhiteSpace(value)) return [];
        var trimmed = value.Trim();
        if (CodeList().IsMatch(trimmed))
            return CodeWord().Matches(trimmed).Select(m => m.Value.ToUpperInvariant() is "UK" ? "GB" : m.Value.ToUpperInvariant()).Distinct(StringComparer.Ordinal).ToList();
        // One name, or several joined by commas ("Marshall Islands, United Kingdom"); a whole
        // name with a comma in it ("Korea, Republic of") is tried first.
        if (codeForName(trimmed) is { } whole) return [whole];
        return trimmed.Split(',', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries)
            .Select(codeForName).Where(c => c is not null).Select(c => c!).Distinct(StringComparer.Ordinal).ToList();
    }

    // Programme words to the country each is about. Checked word by word, so "IRAN" matches
    // "IRAN-HR" but "IRAQ" doesn't match "IRAN".
    private static readonly IReadOnlyDictionary<string, string> ProgrammeWords = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase)
    {
        ["RUSSIA"] = "RU", ["RUS"] = "RU", ["RUSSIAN"] = "RU",
        ["UKRAINE"] = "UA", ["UKR"] = "UA",
        ["BELARUS"] = "BY", ["BLR"] = "BY",
        ["IRAN"] = "IR", ["IRN"] = "IR",
        ["SYRIA"] = "SY", ["SYR"] = "SY",
        ["DPRK"] = "KP", ["PRK"] = "KP", ["NKOREA"] = "KP",
        ["CUBA"] = "CU", ["CUB"] = "CU",
        ["VENEZUELA"] = "VE", ["VEN"] = "VE",
        ["BURMA"] = "MM", ["MYANMAR"] = "MM", ["MMR"] = "MM",
        ["LIBYA"] = "LY", ["LBY"] = "LY",
        ["SUDAN"] = "SD", ["SDN"] = "SD", ["DARFUR"] = "SD",
        ["SSUDAN"] = "SS", ["SSD"] = "SS",
        ["SOMALIA"] = "SO", ["SOM"] = "SO",
        ["YEMEN"] = "YE", ["YEM"] = "YE",
        ["IRAQ"] = "IQ", ["IRQ"] = "IQ",
        ["LEBANON"] = "LB", ["LBN"] = "LB",
        ["MALI"] = "ML", ["MLI"] = "ML",
        ["CAR"] = "CF", ["CAF"] = "CF",
        ["DRC"] = "CD", ["COD"] = "CD", ["CONGO"] = "CD",
        ["NICARAGUA"] = "NI", ["NIC"] = "NI",
        ["ZIMBABWE"] = "ZW", ["ZWE"] = "ZW",
        ["AFGHANISTAN"] = "AF", ["AFG"] = "AF", ["TALIBAN"] = "AF",
        ["HAITI"] = "HT", ["HTI"] = "HT",
        ["ETHIOPIA"] = "ET", ["ETH"] = "ET",
        ["GUINEA"] = "GN", ["GIN"] = "GN",
        ["BOSNIA"] = "BA", ["BIH"] = "BA",
        ["MOLDOVA"] = "MD", ["MDA"] = "MD",
        ["GUATEMALA"] = "GT", ["GTM"] = "GT",
        ["TUNISIA"] = "TN", ["TUN"] = "TN",
        ["EGYPT"] = "EG", ["EGY"] = "EG",
        ["NIGER"] = "NE", ["NER"] = "NE",
        ["BURUNDI"] = "BI", ["BDI"] = "BI",
    };

    public static IReadOnlySet<string> ProgrammeCountries(string? programme)
    {
        if (string.IsNullOrWhiteSpace(programme)) return new HashSet<string>();
        // "South Sudan" and "North Korea" are two words on the UK list.
        var text = Regex.Replace(programme, @"south\s+sudan", "SSUDAN", RegexOptions.IgnoreCase);
        text = Regex.Replace(text, @"north\s+korea|democratic people.s republic of korea", "NKOREA", RegexOptions.IgnoreCase);
        text = Regex.Replace(text, @"central african republic", "CAR", RegexOptions.IgnoreCase);
        text = Regex.Replace(text, @"democratic republic of (the )?congo", "DRC", RegexOptions.IgnoreCase);
        return Word().Matches(text).Select(m => ProgrammeWords.TryGetValue(m.Value, out var code) ? code : null)
            .Where(code => code is not null).Select(code => code!).ToHashSet(StringComparer.Ordinal);
    }

    [GeneratedRegex(@"^[A-Za-z]{2}([\s,;/]+[A-Za-z]{2})*$")]
    private static partial Regex CodeList();

    [GeneratedRegex(@"[A-Za-z]{2}")]
    private static partial Regex CodeWord();

    [GeneratedRegex(@"[A-Za-z]+")]
    private static partial Regex Word();
}
