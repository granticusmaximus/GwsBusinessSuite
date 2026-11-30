using System.Text.RegularExpressions;

namespace GwsBusinessSuite.Application.Hazards;

// Whether a GDELT "conflict" event is likely conflict (29-11-26). GDELT's machine coding reads
// figurative words as fighting: "farmers battle feds over prairie potholes" came through as
// "Military force by A US against American in Washington", and an 8-hour sample of what the old
// rules kept was mostly crashes, fires, crime and sport. GDELT's export has no headline, but most
// article addresses carry their headline as words, so they're the check:
//   - an address with words (4 or more) must name conflict: a clear word (strike, missile, troops,
//     militants...), or a looser one (war, attack, forces, killed...) when an armed side or two
//     countries are involved. "Battle" and "fight" aren't conflict words: they're the metaphors.
//   - historical talks and commemorations are not current incidents.
//   - an address without enough words cannot corroborate the machine classification.
public static partial class GdeltConflictCheck
{
    // CAMEO actor types that bear arms.
    private static readonly HashSet<string> ArmedTypes = new(StringComparer.Ordinal) { "MIL", "REB", "INS", "UAF", "SEP" };

    public static bool Plausible(string url, string actor1Country, string actor2Country, string actor1Type, string actor2Type)
    {
        var actors = Armed(actor1Type, actor2Type) || TwoCountries(actor1Country, actor2Country);
        var words = Words(url);
        if (words.Count < 4) return false;
        var text = string.Join(' ', words);
        if (HistoricalTopic().IsMatch(text) && HistoricalCoverage().IsMatch(text)) return false;
        return ClearWords().IsMatch(text) || (actors && LooseWords().IsMatch(text));
    }

    [GeneratedRegex(@"\b(wwii|ww2|world war ii|second world war|wwi|ww1|first world war)\b")]
    private static partial Regex HistoricalTopic();

    [GeneratedRegex(@"\b(presents?|talk|lecture|historian|exhibition|exhibit|commemoration|anniversary|museum)\b")]
    private static partial Regex HistoricalCoverage();

    public static bool Armed(string type1, string type2) => ArmedTypes.Contains(type1) || ArmedTypes.Contains(type2);

    public static bool TwoCountries(string country1, string country2) =>
        country1.Length > 0 && country2.Length > 0 && !string.Equals(country1, country2, StringComparison.Ordinal);

    // 2: the address names conflict clearly; 1: loosely; 0: not, or it has no words.
    public static int Strength(string url)
    {
        var words = Words(url);
        if (words.Count < 4) return 0;
        var text = string.Join(' ', words);
        return ClearWords().IsMatch(text) ? 2 : LooseWords().IsMatch(text) ? 1 : 0;
    }

    // The address's words as a sentence ("Iran used musk starlink to attack us forces"), when it has
    // enough of them to read; null for an id.
    public static string? Headline(string url)
    {
        var words = Words(url);
        if (words.Count < 4) return null;
        var text = string.Join(' ', words.Take(18));
        return char.ToUpperInvariant(text[0]) + text[1..];
    }

    // The last part of the address, without its extension, as words: split where the address splits
    // them, and any part with a digit dropped, so ids make no words ("explosion-afghan-school-5hjdngz-2"
    // reads "explosion afghan school"; "article_c26b9f2e-186f-5a76" reads "article").
    public static IReadOnlyList<string> Words(string url)
    {
        if (!Uri.TryCreate(url, UriKind.Absolute, out var uri)) return [];
        var segments = uri.AbsolutePath.Split('/', StringSplitOptions.RemoveEmptyEntries);
        if (segments.Length == 0) return [];
        var last = Extension().Replace(Uri.UnescapeDataString(segments[^1]).ToLowerInvariant(), string.Empty);
        return Separators().Split(last)
            .Where(token => token.Length > 1 && (token.All(char.IsLetter) || token is "ww1" or "ww2"))
            .ToList();
    }

    [GeneratedRegex(@"\b(strike|strikes|airstrike|airstrikes|drone|drones|missile|missiles|rocket|rockets|bomb|bombs|bombing|bombed|bombardment|shelling|shelled|troops|soldier|soldiers|militant|militants|militia|militias|rebel|rebels|insurgent|insurgents|insurgency|jihadist|jihadists|gunmen|artillery|ceasefire|truce|invasion|invaded|hostage|hostages|settler|settlers|idf|hamas|hezbollah|houthi|houthis|taliban|isis|shabaab|boko|warship|warships|frontline|incursion|massacre|assassinated|assassination|terrorist|terrorists|clashes)\b")]
    private static partial Regex ClearWords();

    [GeneratedRegex(@"\b(war|attack|attacks|attacked|military|army|forces|killed|explosion|blast|clash|raid|raids|armed|navy|naval|terror|coup|siege|occupation|occupied|offensive|refinery|intercept|intercepts|intercepted|airspace)\b")]
    private static partial Regex LooseWords();

    [GeneratedRegex(@"\.(html?|php|cms|aspx?|jsp|shtml)$")]
    private static partial Regex Extension();

    [GeneratedRegex(@"[-_+.,;:'\s]+")]
    private static partial Regex Separators();
}
