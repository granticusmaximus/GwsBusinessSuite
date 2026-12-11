using System.Globalization;
using System.Text;

namespace GwsBusinessSuite.Application.Intelligence;

// Whether two written names could be the same person or organisation, and why (10-12-26,
// intelligence plan G2). Names arrive as "COOK TIMOTHY M", "Cook, Tim", "Timothy D. Cook",
// "Тимоти Кук": accents and Cyrillic are folded to plain Latin letters, honorifics and suffixes
// dropped, word order ignored, an initial matches a whole name, and near spellings (Jon, John)
// count for less than exact ones. A score is a reason to look, never proof of identity.
public static class NameMatcher
{
    private static readonly HashSet<string> Dropped = new(StringComparer.Ordinal)
    {
        "mr", "mrs", "ms", "miss", "dr", "prof", "sir", "dame", "lord", "hon", "rev",
        "jr", "sr", "ii", "iii", "iv", "esq", "phd", "md"
    };

    private static readonly Dictionary<char, string> Cyrillic = new()
    {
        ['а'] = "a", ['б'] = "b", ['в'] = "v", ['г'] = "g", ['д'] = "d", ['е'] = "e", ['ё'] = "e", ['ж'] = "zh",
        ['з'] = "z", ['и'] = "i", ['й'] = "y", ['к'] = "k", ['л'] = "l", ['м'] = "m", ['н'] = "n", ['о'] = "o",
        ['п'] = "p", ['р'] = "r", ['с'] = "s", ['т'] = "t", ['у'] = "u", ['ф'] = "f", ['х'] = "kh", ['ц'] = "ts",
        ['ч'] = "ch", ['ш'] = "sh", ['щ'] = "shch", ['ъ'] = "", ['ы'] = "y", ['ь'] = "", ['э'] = "e", ['ю'] = "yu",
        ['я'] = "ya", ['і'] = "i", ['ї'] = "yi", ['є'] = "ye", ['ґ'] = "g"
    };

    // Lower case, plain Latin letters and digits, single spaces, honorifics and suffixes gone.
    // "Cook, Timothy" becomes "timothy cook": the part after the comma is the given name.
    public static string Normalize(string? name)
    {
        var text = (name ?? string.Empty).Trim();
        var comma = text.IndexOf(',');
        if (comma > 0 && text.IndexOf(',', comma + 1) < 0) text = text[(comma + 1)..] + " " + text[..comma];
        // Greek, Arabic, Hebrew, Hangul and kana words are turned into Latin letters first, before
        // FormD would split Hangul syllables apart (people search unit 2, 11-12-26).
        var lowered = text.ToLowerInvariant();
        if (lowered.Any(NameVariants.NeedsTransliteration))
            lowered = string.Join(' ', lowered.Split(' ', StringSplitOptions.RemoveEmptyEntries).Select(NameVariants.Transliterate));
        var builder = new StringBuilder(text.Length);
        foreach (var c in lowered.Normalize(NormalizationForm.FormD))
        {
            if (CharUnicodeInfo.GetUnicodeCategory(c) == UnicodeCategory.NonSpacingMark) continue;
            if (Cyrillic.TryGetValue(c, out var latin)) builder.Append(latin);
            else if (c is 'ß') builder.Append("ss");
            else builder.Append(char.IsLetterOrDigit(c) ? c : ' ');
        }
        return string.Join(' ', Tokens(builder.ToString()));
    }

    private static IEnumerable<string> Tokens(string normalized) =>
        normalized.Split(' ', StringSplitOptions.RemoveEmptyEntries).Where(t => !Dropped.Contains(t));

    public static NameComparison Compare(string? a, string? b)
    {
        var left = Normalize(a).Split(' ', StringSplitOptions.RemoveEmptyEntries);
        var right = Normalize(b).Split(' ', StringSplitOptions.RemoveEmptyEntries);
        if (left.Length == 0 || right.Length == 0) return new(0, []);
        if (string.Join(' ', left) == string.Join(' ', right)) return new(1, ["Same name"]);

        var (shorter, longer) = left.Length <= right.Length ? (left, right) : (right, left);
        var used = new bool[longer.Length];
        var reasons = new List<string>();
        double total = 0;
        var fullWordsMatched = 0;
        var order = new List<int>();
        foreach (var token in shorter)
        {
            var best = (Index: -1, Score: 0.0, Why: string.Empty);
            for (var i = 0; i < longer.Length; i++)
            {
                if (used[i]) continue;
                var other = longer[i];
                var (tokenScore, why) = TokenScore(token, other);
                if (tokenScore > best.Score) best = (i, tokenScore, why);
            }
            if (best.Index < 0 || best.Score < 0.8) return new(0, []);
            used[best.Index] = true;
            order.Add(best.Index);
            total += best.Score;
            if (token.Length > 1 && longer[best.Index].Length > 1) fullWordsMatched++;
            if (best.Why.Length > 0) reasons.Add(best.Why);
        }

        // An initial alone ("J") never identifies anyone: at least one whole word must agree.
        if (fullWordsMatched == 0) return new(0, []);
        var score = total / shorter.Length;
        if (shorter.Length == 1) { score *= 0.6; reasons.Add("Only one name to compare"); }
        if (longer.Length > shorter.Length) { score *= 0.95; reasons.Add("One has a name the other lacks"); }
        if (order.Zip(order.Skip(1)).Any(pair => pair.First > pair.Second)) reasons.Add("Names in a different order");
        if (reasons.Count == 0) reasons.Add("Same names");
        return new(Math.Round(score, 3), reasons.Distinct().ToList());
    }

    private static (double Score, string Why) TokenScore(string a, string b)
    {
        if (a == b) return (1, string.Empty);
        if (a.Length == 1 && b.StartsWith(a, StringComparison.Ordinal)) return (0.85, $"Initial {a.ToUpperInvariant()} fits {Title(b)}");
        if (b.Length == 1 && a.StartsWith(b, StringComparison.Ordinal)) return (0.85, $"Initial {b.ToUpperInvariant()} fits {Title(a)}");
        if (a.Length < 3 || b.Length < 3) return NameVariants.SameName(a, b) ? (0.9, $"{Title(a)} is a form of {Title(b)}") : (0, string.Empty);
        // A short form of a longer name (Tim, Timothy).
        if (a.Length >= 3 && b.Length > a.Length && b.StartsWith(a, StringComparison.Ordinal)) return (0.85, $"{Title(a)} could be short for {Title(b)}");
        if (b.Length >= 3 && a.Length > b.Length && a.StartsWith(b, StringComparison.Ordinal)) return (0.85, $"{Title(b)} could be short for {Title(a)}");
        // A common form or spelling of the same name (Bill, William; Mohammed, Muhammad), unit 2.
        if (NameVariants.SameName(a, b)) return (0.9, $"{Title(a)} is a form of {Title(b)}");
        var jw = JaroWinkler(a, b);
        return jw >= 0.9 ? (jw, $"{Title(a)} and {Title(b)} are spelled differently") : (0, string.Empty);
    }

    private static string Title(string word) => char.ToUpperInvariant(word[0]) + word[1..];

    public static double JaroWinkler(string a, string b)
    {
        if (a == b) return 1;
        if (a.Length == 0 || b.Length == 0) return 0;
        var window = Math.Max(0, Math.Max(a.Length, b.Length) / 2 - 1);
        var aMatched = new bool[a.Length];
        var bMatched = new bool[b.Length];
        var matches = 0;
        for (var i = 0; i < a.Length; i++)
        {
            for (var j = Math.Max(0, i - window); j < Math.Min(b.Length, i + window + 1); j++)
            {
                if (bMatched[j] || a[i] != b[j]) continue;
                aMatched[i] = bMatched[j] = true;
                matches++;
                break;
            }
        }
        if (matches == 0) return 0;
        var transpositions = 0;
        for (int i = 0, k = 0; i < a.Length; i++)
        {
            if (!aMatched[i]) continue;
            while (!bMatched[k]) k++;
            if (a[i] != b[k]) transpositions++;
            k++;
        }
        var m = (double)matches;
        var jaro = (m / a.Length + m / b.Length + (m - transpositions / 2.0) / m) / 3;
        var prefix = 0;
        while (prefix < Math.Min(4, Math.Min(a.Length, b.Length)) && a[prefix] == b[prefix]) prefix++;
        return jaro + prefix * 0.1 * (1 - jaro);
    }
}

public sealed record NameComparison(double Score, IReadOnlyList<string> Reasons);
