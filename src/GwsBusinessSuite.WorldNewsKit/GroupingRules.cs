using System.Text.RegularExpressions;

namespace GwsBusinessSuite.WorldNewsKit;

// Checks on top of similarity when a report joins an event or two events merge (18-11-26).
// PlaceGuard: two headlines that each name countries, none of them shared, are about different
// places ("Floods in Spain" and "Floods in Portugal" score as alike as one story told twice).
// QuietPenalty: an event that has gone quiet needs a closer match to take a new report, rising
// linearly from QuietAfter to the event window's end, so a fresh story doesn't drift into
// yesterday's similar one.
// EvidenceBonus: two events whose headlines share a distinctive number (a toll, a magnitude, a
// flight) and name no different places merge this much below the merge threshold (18-11-26).
// TemplateGuard (29-11-26 headline audit): headlines built from a template look alike to the model
// whatever they're about. Fixture lists ("Holywell Town v Llandudno") had grouped 82 different matches
// into one story, and dated round-ups ("Morning Briefing: Nov. 28") each day's into one.
public sealed record GroupingRules(bool PlaceGuard = true, double QuietPenalty = 0.05, double EvidenceBonus = 0.03, bool TemplateGuard = true)
{
    public static readonly TimeSpan QuietAfter = TimeSpan.FromHours(12);

    public bool Conflicts(string titleA, string titleB) =>
        (PlaceGuard && HeadlineCountries.Conflict(HeadlineCountries.In(titleA), HeadlineCountries.In(titleB)))
        || (TemplateGuard && HeadlineTemplates.Conflict(titleA, titleB));

    // The similarity two events need to merge. Only worth the headline parsing near the threshold.
    public double MergeThreshold(double threshold, double similarity, string titleA, string titleB) =>
        EvidenceBonus > 0 && similarity >= threshold - EvidenceBonus && similarity < threshold && SharedNumbers(titleA, titleB).Count > 0
        && !HeadlineCountries.Conflict(HeadlineCountries.In(titleA), HeadlineCountries.In(titleB))
            ? threshold - EvidenceBonus
            : threshold;

    public static IReadOnlyList<string> SharedNumbers(string titleA, string titleB) =>
        HeadlineNumbers.In(titleA).Intersect(HeadlineNumbers.In(titleB), StringComparer.Ordinal).Order(StringComparer.Ordinal).ToList();

    // Why two headlines look like one story, in words: "similarity 0.87; both name 7.1 and Japan".
    public static string Explain(double similarity, string titleA, string titleB)
    {
        var shared = SharedNumbers(titleA, titleB)
            .Concat(HeadlineCountries.In(titleA).Intersect(HeadlineCountries.In(titleB), StringComparer.Ordinal).Order(StringComparer.Ordinal))
            .ToList();
        var why = $"similarity {similarity:0.00}";
        return shared.Count == 0 ? why : $"{why}; both name {JoinAnd(shared)}";
    }

    private static string JoinAnd(IReadOnlyList<string> items) =>
        items.Count == 1 ? items[0] : string.Join(", ", items.Take(items.Count - 1)) + " and " + items[^1];

    // The similarity a report needs to join an event last seen `gap` before it.
    public double Required(double threshold, TimeSpan gap, TimeSpan window)
    {
        if (QuietPenalty <= 0 || gap <= QuietAfter || window <= QuietAfter) return threshold;
        var share = Math.Min(1, (gap - QuietAfter) / (window - QuietAfter));
        return threshold + QuietPenalty * share;
    }
}

// A headline's distinctive numbers: two or more digits or a decimal ("47", "7.1", "1,200"), so a
// toll or a magnitude, but not years (1900-2099) or a lone digit, which say little.
public static partial class HeadlineNumbers
{
    public static IReadOnlySet<string> In(string headline)
    {
        var found = new HashSet<string>(StringComparer.Ordinal);
        foreach (Match match in Number().Matches(headline))
        {
            var value = ThousandsSeparator().Replace(match.Value, "");
            if (value.Length < 2 && !value.Contains('.')) continue;
            if (value.Length == 4 && int.TryParse(value, out var year) && year is >= 1900 and <= 2099) continue;
            found.Add(value);
        }
        return found;
    }

    [GeneratedRegex(@"(?<![\d.,])\d{1,3}(?:,\d{3})+(?![\d,])|(?<![\d.,])\d+(?:\.\d+)?(?![\d])")]
    private static partial Regex Number();

    [GeneratedRegex(@",(?=\d{3})")]
    private static partial Regex ThousandsSeparator();
}

// The countries an English headline names, by name, short form or adjective. Other languages name
// none here, so the place guard leaves them to similarity alone.
public static partial class HeadlineCountries
{
    private static readonly Dictionary<string, string> Names = Build(new Dictionary<string, string[]>
    {
        ["United States"] = ["united states", "us", "u.s.", "usa", "america", "american", "americans"],
        ["United Kingdom"] = ["united kingdom", "uk", "u.k.", "britain", "british", "scotland", "scottish", "wales", "welsh"],
        ["Russia"] = ["russia", "russian", "russians"], ["Ukraine"] = ["ukraine", "ukrainian", "ukrainians"],
        ["China"] = ["china", "chinese"], ["Japan"] = ["japan", "japanese"], ["India"] = ["india", "indian"],
        ["Pakistan"] = ["pakistan", "pakistani"], ["Iran"] = ["iran", "iranian"], ["Iraq"] = ["iraq", "iraqi"],
        ["Israel"] = ["israel", "israeli", "israelis"], ["Palestine"] = ["gaza", "palestinian", "palestinians", "west bank"],
        ["Lebanon"] = ["lebanon", "lebanese"], ["Syria"] = ["syria", "syrian"], ["Turkey"] = ["turkey", "turkish", "türkiye"],
        ["Egypt"] = ["egypt", "egyptian"], ["Saudi Arabia"] = ["saudi", "saudi arabia"], ["Yemen"] = ["yemen", "yemeni", "houthi", "houthis"],
        ["France"] = ["france", "french"], ["Germany"] = ["germany", "german"], ["Italy"] = ["italy", "italian"],
        ["Spain"] = ["spain", "spanish"], ["Portugal"] = ["portugal", "portuguese"], ["Greece"] = ["greece", "greek"],
        ["Netherlands"] = ["netherlands", "dutch"], ["Belgium"] = ["belgium", "belgian"], ["Poland"] = ["poland", "polish"],
        ["Sweden"] = ["sweden", "swedish"], ["Norway"] = ["norway", "norwegian"], ["Ireland"] = ["ireland", "irish"],
        ["Switzerland"] = ["switzerland", "swiss"], ["Austria"] = ["austria", "austrian"], ["Romania"] = ["romania", "romanian"],
        ["Canada"] = ["canada", "canadian"], ["Mexico"] = ["mexico", "mexican"], ["Brazil"] = ["brazil", "brazilian"],
        ["Argentina"] = ["argentina", "argentine", "argentinian"], ["Chile"] = ["chile", "chilean"], ["Colombia"] = ["colombia", "colombian"],
        ["Peru"] = ["peru", "peruvian"], ["Venezuela"] = ["venezuela", "venezuelan"], ["Cuba"] = ["cuba", "cuban"],
        ["Nigeria"] = ["nigeria", "nigerian"], ["Kenya"] = ["kenya", "kenyan"], ["South Africa"] = ["south africa", "south african"],
        ["Ethiopia"] = ["ethiopia", "ethiopian"], ["Sudan"] = ["sudan", "sudanese"], ["Congo"] = ["congo", "congolese"],
        ["Indonesia"] = ["indonesia", "indonesian"], ["Philippines"] = ["philippines", "philippine", "filipino"],
        ["Vietnam"] = ["vietnam", "vietnamese"], ["Thailand"] = ["thailand", "thai"], ["Malaysia"] = ["malaysia", "malaysian"],
        ["South Korea"] = ["south korea", "south korean", "seoul"], ["North Korea"] = ["north korea", "north korean", "pyongyang"],
        ["Taiwan"] = ["taiwan", "taiwanese"], ["Bangladesh"] = ["bangladesh", "bangladeshi"], ["Afghanistan"] = ["afghanistan", "afghan"],
        ["Australia"] = ["australia", "australian"], ["New Zealand"] = ["new zealand"],
    });

    public static IReadOnlySet<string> In(string headline)
    {
        var found = new HashSet<string>(StringComparer.Ordinal);
        var words = Word().Matches(headline.ToLowerInvariant())
            .Select(match => Names.ContainsKey(match.Value) ? match.Value : match.Value.TrimEnd('.'))
            .ToList();
        for (var i = 0; i < words.Count; i++)
        {
            // Up to three words, longest first, so "south korea" isn't read as "korea".
            for (var length = Math.Min(3, words.Count - i); length >= 1; length--)
            {
                var phrase = string.Join(' ', words.Skip(i).Take(length));
                if (!Names.TryGetValue(phrase, out var country)) continue;
                // Lower-case "us" is the pronoun; only "US" or "U.S." names the country.
                if (phrase == "us" && !UnitedStatesAbbreviation().IsMatch(headline)) break;
                found.Add(country);
                i += length - 1;
                break;
            }
        }
        return found;
    }

    public static bool Conflict(IReadOnlySet<string> a, IReadOnlySet<string> b) =>
        a.Count > 0 && b.Count > 0 && !a.Overlaps(b);

    private static Dictionary<string, string> Build(Dictionary<string, string[]> byCountry)
    {
        var names = new Dictionary<string, string>(StringComparer.Ordinal);
        foreach (var (country, forms) in byCountry)
        foreach (var form in forms)
            names[form] = country;
        return names;
    }

    [GeneratedRegex(@"\p{L}+(?:\.\p{L}+)*\.?")]
    private static partial Regex Word();

    [GeneratedRegex(@"(?<!\p{L})US(?!\p{L})")]
    private static partial Regex UnitedStatesAbbreviation();
}

// Template headlines that tell different stories in the same words: two fixtures of different teams,
// or two round-ups of different days.
public static partial class HeadlineTemplates
{
    public static bool Conflict(string titleA, string titleB)
    {
        if (Teams(titleA) is { } a && Teams(titleB) is { } b) return !a.SetEquals(b);
        if (RoundUp().IsMatch(titleA) && RoundUp().IsMatch(titleB)
            && Day(titleA) is { } dayA && Day(titleB) is { } dayB)
            return !string.Equals(dayA, dayB, StringComparison.Ordinal);
        return false;
    }

    // "Holywell Town v Llandudno", "Brest vs. Paris FC": the two sides, or null for any other headline.
    public static IReadOnlySet<string>? Teams(string title)
    {
        var match = Fixture().Match(title ?? string.Empty);
        // A side is a name: up to four capitalised words ("Paris FC", "Inter Kashi"), so "Why the US vs
        // China rivalry matters" isn't a fixture.
        return match.Success && TeamName().IsMatch(match.Groups["a"].Value.Trim()) && TeamName().IsMatch(match.Groups["b"].Value.Trim())
            ? new HashSet<string>([Side(match.Groups["a"].Value), Side(match.Groups["b"].Value)], StringComparer.Ordinal)
            : null;
    }

    private static string Side(string name) => Spaces().Replace(name.Trim().ToLowerInvariant(), " ");

    // "November 27, 2026", "Nov. 28", "28 November": the day named, normalized ("nov 28").
    public static string? Day(string title)
    {
        var match = MonthDay().Match(title ?? string.Empty);
        if (match.Success) return $"{match.Groups["m"].Value[..3].ToLowerInvariant()} {int.Parse(match.Groups["d"].Value, System.Globalization.CultureInfo.InvariantCulture)}";
        match = DayMonth().Match(title ?? string.Empty);
        return match.Success ? $"{match.Groups["m"].Value[..3].ToLowerInvariant()} {int.Parse(match.Groups["d"].Value, System.Globalization.CultureInfo.InvariantCulture)}" : null;
    }

    [GeneratedRegex(@"^\s*(?<a>[^:|\-–—,]{2,40}?)\s+v(?:s\.?)?\s+(?<b>[^:|\-–—,]{2,40}?)\s*$", RegexOptions.IgnoreCase)]
    private static partial Regex Fixture();

    [GeneratedRegex(@"\b(briefing|digest|round-?up|newsletter|what you need to know|things to know|morning report|evening report|news in brief)\b", RegexOptions.IgnoreCase)]
    private static partial Regex RoundUp();

    [GeneratedRegex(@"\b(?<m>jan|feb|mar|apr|may|jun|jul|aug|sep|oct|nov|dec)[a-z]*\.?\s+(?<d>\d{1,2})(?:st|nd|rd|th)?\b", RegexOptions.IgnoreCase)]
    private static partial Regex MonthDay();

    [GeneratedRegex(@"\b(?<d>\d{1,2})(?:st|nd|rd|th)?\s+(?<m>jan|feb|mar|apr|may|jun|jul|aug|sep|oct|nov|dec)[a-z]*\b", RegexOptions.IgnoreCase)]
    private static partial Regex DayMonth();

    [GeneratedRegex(@"\s+")]
    private static partial Regex Spaces();

    [GeneratedRegex(@"^[\p{Lu}\d][\p{L}\d.'&]*(?:\s+[\p{Lu}\d][\p{L}\d.'&]*){0,3}$")]
    private static partial Regex TeamName();
}
