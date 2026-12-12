using System.Text.RegularExpressions;

namespace GwsBusinessSuite.Application.Intelligence;

// Names from a case's evidence files (people search unit C, 11-12-26): the people a text or PDF
// mentions, so they can be screened in one go. Text only: a file is read, never run or shown.
// This is a pattern guess (two to four capitalised words), so it lists candidates to check, and
// leaves out what is plainly not a person (months, days, places named "Street", organisations).
public interface IEvidenceNamesService
{
    // Null when the case or file isn't the person's own; a reason when the file has no text.
    Task<EvidenceNamesResult?> NamesAsync(string owner, Guid caseId, Guid entryId, CancellationToken cancellationToken = default);
}

public sealed record EvidenceName(string Name, int Mentions);

public sealed record EvidenceNamesResult(string FileName, IReadOnlyList<EvidenceName> Names, string? Problem);

public static partial class EvidenceNames
{
    public const int MaxNames = 60;
    public const int MaxCharacters = 400_000;

    private static readonly HashSet<string> NotNames = new(StringComparer.OrdinalIgnoreCase)
    {
        "january", "february", "march", "april", "may", "june", "july", "august", "september", "october", "november", "december",
        "monday", "tuesday", "wednesday", "thursday", "friday", "saturday", "sunday", "the", "a", "an", "and", "or", "of",
        "in", "on", "at", "to", "for", "from", "by", "with", "this", "that", "these", "those", "dear", "regards", "subject",
        "re", "fw", "fwd", "page", "section", "chapter", "table", "figure", "united", "states", "kingdom", "new", "north",
        "south", "east", "west", "street", "road", "avenue", "lane", "drive", "inc", "ltd", "llc", "plc", "corp",
        "corporation", "company", "group", "bank", "university", "department", "ministry", "court", "police", "agency",
        "office", "council", "committee", "service", "services", "limited", "holdings", "foundation", "association",
        "county", "city", "state", "republic", "federal", "national", "international", "global", "news", "times", "post",
        "daily", "report", "annex", "appendix", "exhibit", "case", "file", "note", "notes", "summary", "total", "invoice",
        "account", "please", "thank", "thanks", "best", "kind", "hello", "hi", "sent", "received", "date", "time"
    };

    private static readonly HashSet<string> Titles = new(StringComparer.OrdinalIgnoreCase)
    {
        "mr", "mrs", "ms", "miss", "dr", "prof", "sir", "dame", "lord", "lady", "judge", "senator", "rep", "gov",
        "president", "minister", "ceo", "director", "officer", "agent", "detective", "captain", "general"
    };

    private static readonly HashSet<string> Particles = new(StringComparer.Ordinal)
    {
        "de", "da", "del", "della", "der", "den", "van", "von", "bin", "ibn", "al", "el", "la", "le", "di", "du", "dos", "das"
    };

    public static IReadOnlyList<EvidenceName> Extract(string? text)
    {
        text ??= string.Empty;
        if (text.Length > MaxCharacters) text = text[..MaxCharacters];
        var counts = new Dictionary<string, (string Shown, int Count)>(StringComparer.Ordinal);
        // A capitalised word that the text also uses in lower case ("Yesterday" / "yesterday") is an
        // ordinary word starting a sentence, not part of a name.
        var ordinary = Lower().Matches(text).Select(m => m.Value).ToHashSet(StringComparer.Ordinal);
        bool Ordinary(string word) => ordinary.Contains(word.ToLowerInvariant()) && !Particles.Contains(word);
        foreach (Match match in Candidate().Matches(text))
        {
            var words = match.Value.Split(' ', StringSplitOptions.RemoveEmptyEntries).ToList();
            while (words.Count > 0 && (Titles.Contains(words[0].TrimEnd('.')) || Ordinary(words[0])
                       || (words[0].Length == 1 && words.Count > 1) || Particles.Contains(words[0]))) words.RemoveAt(0);
            while (words.Count > 0 && (Particles.Contains(words[^1]) || Ordinary(words[^1]))) words.RemoveAt(words.Count - 1);
            var capitalised = words.Count(w => w.Length > 0 && char.IsUpper(w[0]));
            if (capitalised < 2 || words.Count > 4) continue;
            if (words.Any(w => NotNames.Contains(w.TrimEnd('.')))) continue;
            // An initial alone is not a name ("J. K.").
            if (words.Count(w => w.TrimEnd('.').Length > 1) < 2) continue;
            var shown = string.Join(' ', words);
            var key = NameMatcher.Normalize(shown);
            if (key.Length < 5) continue;
            counts[key] = counts.TryGetValue(key, out var seen) ? (seen.Shown, seen.Count + 1) : (shown, 1);
        }
        return counts.Values
            .OrderByDescending(c => c.Count).ThenBy(c => c.Shown, StringComparer.OrdinalIgnoreCase)
            .Take(MaxNames)
            .Select(c => new EvidenceName(c.Shown, c.Count))
            .ToList();
    }

    // Two to five words, each a capitalised word, an initial ("J."), or a name particle, joined
    // by single spaces on one line; hyphens and apostrophes inside a word are kept.
    [GeneratedRegex(@"(?<![\p{L}\p{N}])(?:\p{Lu}\p{Ll}+(?:[\-'’]\p{Lu}?\p{Ll}+)*|\p{Lu}\.?)(?: (?:\p{Lu}\p{Ll}+(?:[\-'’]\p{Lu}?\p{Ll}+)*|\p{Lu}\.|de|da|del|della|der|den|van|von|bin|ibn|al|el|la|le|di|du|dos|das)){1,4}(?![\p{L}\p{N}])")]
    private static partial Regex Candidate();

    [GeneratedRegex(@"(?<![\p{L}\p{N}])\p{Ll}[\p{Ll}'’\-]*(?![\p{L}\p{N}])")]
    private static partial Regex Lower();
}
