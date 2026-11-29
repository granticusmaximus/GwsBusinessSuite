using System.Text.RegularExpressions;

namespace GwsBusinessSuite.WorldNewsKit;

// Which report's headline stands for a story (29-11-26 headline audit, after Grant found an Overwatch
// window whose words and link told two different stories). A story's headline used to be its first
// report's, or its newest translated one's, so one stray report became the face of the group: in 811
// recent stories, 72 had a headline that fit under a third of their own reports ("Bring your umbrella:
// showers likely as Brisbane heads for wet summer" over the Victorian election). The most typical
// report, the one sharing real words with the most others, cut that to 22 on the same stories.
public static partial class HeadlinePicker
{
    public const int MaxCandidates = 120;

    private static readonly HashSet<string> Stop = new(StringComparer.Ordinal)
    {
        "the", "and", "for", "with", "from", "that", "this", "into", "over", "after", "about", "says", "said", "will",
        "what", "when", "where", "who", "why", "how", "are", "was", "were", "has", "have", "had", "its", "their", "his",
        "her", "they", "than", "then", "but", "not", "you", "your", "our", "out", "new", "more", "amid", "could",
        "would", "should", "may", "can", "just", "now", "via", "per", "off", "been", "being", "also", "live", "update",
        "updates", "latest", "news", "report", "reports", "video", "watch", "photos", "year", "years", "day", "days",
        "week", "first", "last", "two", "three", "one"
    };

    // The index of the headline that fits the most others (ties: the one with more to say, then the
    // earliest in the list, which callers order newest first). -1 for an empty list.
    public static int MostTypical(IReadOnlyList<string> headlines)
    {
        if (headlines.Count == 0) return -1;
        var count = Math.Min(headlines.Count, MaxCandidates);
        var words = headlines.Take(count).Select(Words).ToList();
        var best = 0;
        var bestFits = -1;
        for (var i = 0; i < count; i++)
        {
            var fits = 0;
            for (var j = 0; j < count; j++)
            {
                if (i != j && Fits(words[i], words[j])) fits++;
            }
            if (fits > bestFits || (fits == bestFits && words[i].Count > words[best].Count))
            {
                best = i;
                bestFits = fits;
            }
        }
        return best;
    }

    // Two headlines tell one story when they share two real words, or a quarter of their words.
    public static bool Fits(IReadOnlySet<string> a, IReadOnlySet<string> b)
    {
        if (a.Count == 0 || b.Count == 0) return false;
        var shared = a.Count(b.Contains);
        return shared >= 2 || shared / (double)(a.Count + b.Count - shared) >= 0.25;
    }

    public static IReadOnlySet<string> Words(string headline) =>
        WordPattern().Matches((headline ?? string.Empty).ToLowerInvariant())
            .Select(m => m.Value)
            .Where(word => word.Length >= 3 && !Stop.Contains(word))
            .ToHashSet(StringComparer.Ordinal);

    [GeneratedRegex(@"[\p{L}\p{N}]+")]
    private static partial Regex WordPattern();
}
