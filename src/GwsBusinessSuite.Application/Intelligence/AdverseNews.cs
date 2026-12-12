using System.Text.RegularExpressions;

namespace GwsBusinessSuite.Application.Intelligence;

// Adverse news (people search unit C, 11-12-26): reports in World News and Media Watch's own crawl
// that name a person beside a word about wrongdoing, legal action or sanctions. Only the name is
// matched, so a report may be about someone else with the same name: every mention says so, and
// none is ever treated as a finding on its own. Only the headline, outlet, date and link are kept.
public interface IAdverseNewsSearch
{
    Task<IReadOnlyList<NewsMention>> SearchAsync(string name, CancellationToken cancellationToken = default);
}

public sealed record NewsMention(string Title, string Url, string Outlet, DateTimeOffset? At, string Origin, IReadOnlyList<string> Terms);

public static partial class AdverseNews
{
    public const string WorldNews = "World News";
    public const string MediaWatch = "Media Watch";
    public const int MaxMentions = 20;
    public const string Caveat = "Matched by name only: a report may be about someone else with the same name. Read it before relying on it.";

    // Words about misconduct, legal action and sanctions. Nothing about health, faith, politics,
    // sexuality or other sensitive matters is ever looked for.
    public static readonly IReadOnlyList<string> Terms =
    [
        "arrested", "arrest", "charged", "charges", "indicted", "indictment", "convicted", "conviction", "sentenced",
        "pleaded guilty", "guilty", "fraud", "embezzlement", "bribery", "bribe", "corruption", "money laundering",
        "laundering", "extortion", "racketeering", "smuggling", "trafficking", "tax evasion", "insider trading",
        "ponzi", "scam", "sanctioned", "sanctions", "lawsuit", "sued", "investigation", "investigated", "probe",
        "raided", "fined", "penalty", "disqualified", "struck off", "banned", "wanted", "fugitive", "extradited",
        "extradition", "misconduct", "forgery", "cybercrime", "hacking", "terrorism", "terrorist"
    ];

    // The full name as written words, in either order ("Jane Doe", "Doe, Jane"), with accents folded.
    public static bool Names(string person, string text)
    {
        var name = NameMatcher.Normalize(person);
        var words = name.Split(' ', StringSplitOptions.RemoveEmptyEntries);
        if (words.Length < 2) return false;
        var haystack = " " + NameMatcher.Normalize(text) + " ";
        if (haystack.Contains(" " + name + " ", StringComparison.Ordinal)) return true;
        var reversed = string.Join(' ', words.Skip(1).Append(words[0]));
        return haystack.Contains(" " + reversed + " ", StringComparison.Ordinal);
    }

    // The adverse words in a headline or summary, lower case, each once.
    public static IReadOnlyList<string> Flags(string text)
    {
        var lowered = " " + Word().Replace((text ?? string.Empty).ToLowerInvariant(), " ") + " ";
        return Terms.Where(term => lowered.Contains(" " + term + " ", StringComparison.Ordinal))
            .Distinct(StringComparer.Ordinal)
            .ToList();
    }

    // A report is kept when it names the person and carries an adverse word.
    public static NewsMention? Mention(string person, string title, string? summary, string url, string outlet, DateTimeOffset? at, string origin)
    {
        if (!url.StartsWith("https://", StringComparison.OrdinalIgnoreCase) && !url.StartsWith("http://", StringComparison.OrdinalIgnoreCase)) return null;
        var text = title + " " + summary;
        if (!Names(person, text)) return null;
        var flags = Flags(text);
        if (flags.Count == 0) return null;
        return new NewsMention(Clip(title.Trim(), 300), url, Clip(outlet, 120), at, origin, flags);
    }

    // Newest first, one per link.
    public static IReadOnlyList<NewsMention> Merge(IEnumerable<NewsMention> mentions) =>
        mentions.GroupBy(m => m.Url, StringComparer.OrdinalIgnoreCase)
            .Select(g => g.First())
            .OrderByDescending(m => m.At ?? DateTimeOffset.MinValue)
            .Take(MaxMentions)
            .ToList();

    private static string Clip(string text, int max) => text.Length <= max ? text : text[..max];

    [GeneratedRegex(@"[^\p{L}\p{N}]+")]
    private static partial Regex Word();
}
