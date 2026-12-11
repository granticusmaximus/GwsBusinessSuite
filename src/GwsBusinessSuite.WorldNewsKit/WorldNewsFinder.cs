using System.Text.RegularExpressions;

namespace GwsBusinessSuite.WorldNewsKit;

// World News search (13-11-26, Grant's priority): type a term or a question and see every story
// with similar reports: by meaning (the stories' embeddings, so "hospital ransomware" finds "clinic
// systems encrypted") and by words (the full-text archive, which reaches further back), merged and
// ranked. Cyber stories carry their status (CyberStatus) and the CVEs their reports name.
public sealed record FoundStory(
    EventOverview Event,
    double? Similarity,
    int MatchingReports,
    string? Kind,
    string? CyberStatus,
    IReadOnlyList<string> Cves,
    string? SituationId = null,
    string? SituationTitle = null)
{
    public bool IsCyber => CyberStatus is not null;

    // A word match, or a close match by meaning; the rest are shown as loosely related.
    public bool IsStrong => MatchingReports > 0 || Similarity >= WorldNewsFinder.StrongSimilarity;

    public string MatchedBy => (Similarity, MatchingReports) switch
    {
        ({ }, > 0) => "meaning and words",
        ({ }, _) => "meaning",
        _ => "words",
    };
}

public sealed record FindResult(string Query, IReadOnlyList<FoundStory> Stories, string? Note);

// The wider search's worldwide part: a GDELT report, and the World News story holding it, if any.
public sealed record WorldwideReport(WorldArticle Report, string? EventId);

public sealed record WorldwideResult(IReadOnlyList<WorldwideReport> Reports, string? Note);

public static partial class WorldNewsFinder
{
    public const double MinSimilarity = 0.45;
    // Measured 13-11-26 on the local copy: "hospital cyber attack" -> the hospital data-theft story
    // at 0.66; unrelated stories (a cat virus, a game update) scored 0.46-0.52 for one-word queries.
    public const double StrongSimilarity = 0.55;
    public const double SimilarToStory = 0.55;
    public const int Limit = 40;
    public const int PoliticsLimit = 200;
    // Story vectors are kept 30 days (matching KeepFor), so meaning reaches across the full archive.
    public static readonly TimeSpan MeaningWindow = TimeSpan.FromDays(30);
    public static readonly IReadOnlyList<int> RangeDays = [1, 3, 7, 30];

    public sealed record ParsedPrompt(
        string Raw,
        string Query,
        string SearchTerms,
        string? Country,
        string? Language,
        string? Outlet,
        string? Kind,
        int? Days,
        bool IsPrompt);

    private static readonly HashSet<string> PromptStopWords = new(StringComparer.OrdinalIgnoreCase)
    {
        "the", "and", "for", "with", "from", "that", "this", "these", "those", "are", "was", "were",
        "has", "have", "had", "been", "being", "can", "could", "would", "should", "will",
        "what", "whats", "what's", "who", "whom", "whose", "why", "when", "where", "which", "how",
        "about", "around", "into", "over", "under", "between", "through", "during",
        "any", "all", "some", "news", "latest", "recent", "current", "currently", "happened", "happening", "going",
        "tell", "show", "find", "search", "give", "summarize", "explain", "list", "get",
        "there", "here", "did", "does", "do", "today", "week", "month", "days", "year", "last", "past",
        "me", "us", "please", "on", "in", "at", "of", "to", "by", "as", "is", "it", "its", "an", "a"
    };

    // Parses inline operators (country:, lang:, language:, outlet:, kind:, days:, after:) and
    // detects natural-language prompts so stop-words are stripped for FTS5/GDELT while the full
    // prompt is preserved for semantic embeddings and AI synthesis.
    public static ParsedPrompt ParsePrompt(string? input, DateTimeOffset? now = null)
    {
        var raw = (input ?? string.Empty).Trim();
        if (raw.Length == 0) return new ParsedPrompt(raw, string.Empty, string.Empty, null, null, null, null, null, false);

        string? country = null, language = null, outlet = null, kind = null;
        int? days = null;
        var remaining = new List<string>();

        foreach (Match match in PromptToken().Matches(raw))
        {
            var token = match.Value;
            if (TryReadOperator(token, "country", out var cVal)) { country = cVal; continue; }
            if (TryReadOperator(token, "lang", out var lVal) || TryReadOperator(token, "language", out lVal)) { language = lVal; continue; }
            if (TryReadOperator(token, "outlet", out var oVal)) { outlet = oVal; continue; }
            if (TryReadOperator(token, "kind", out var kVal)) { kind = kVal.ToLowerInvariant(); continue; }
            if (TryReadOperator(token, "days", out var dVal) && int.TryParse(dVal, out var parsedDays) && parsedDays > 0)
            {
                days = SnapDays(parsedDays);
                continue;
            }
            if (TryReadOperator(token, "after", out var aVal) && DateTimeOffset.TryParse(aVal, out var afterDate))
            {
                var diff = (int)Math.Ceiling(((now ?? DateTimeOffset.UtcNow) - afterDate).TotalDays);
                if (diff > 0) days = SnapDays(diff);
                continue;
            }
            remaining.Add(token);
        }

        var query = string.Join(' ', remaining).Trim();
        var hasExplicitSyntax = query.Contains('"') || query.Contains('*') || Operator().IsMatch(query);
        var plainWords = remaining
            .Select(t => t.Trim('?', '!', '.', ',', ':', ';', '(', ')'))
            .Where(t => t.Length > 0)
            .ToList();
        var isPrompt = !hasExplicitSyntax && (raw.Contains('?') || plainWords.Count >= 5
            || (plainWords.Count >= 2 && PromptStarter().IsMatch(query)));

        string searchTerms;
        if (!isPrompt)
        {
            searchTerms = query;
        }
        else
        {
            var kept = plainWords
                .Where(w => Cve().IsMatch(w) || (!PromptStopWords.Contains(w) && w.Length >= 2))
                .ToList();
            searchTerms = kept.Count > 0 ? string.Join(' ', kept) : query;
        }

        return new ParsedPrompt(raw, query, searchTerms, country, language, outlet, kind, days, isPrompt);
    }

    private static int SnapDays(int d) => RangeDays.FirstOrDefault(r => r >= d, RangeDays[^1]);

    private static bool TryReadOperator(string token, string name, out string value)
    {
        value = string.Empty;
        if (!token.StartsWith(name + ":", StringComparison.OrdinalIgnoreCase)) return false;
        var raw = token[(name.Length + 1)..].Trim().Trim('"').Trim();
        if (raw.Length == 0) return false;
        value = raw;
        return true;
    }

    public static IReadOnlyList<string> Cves(IEnumerable<string?> texts) =>
        texts.Where(t => !string.IsNullOrEmpty(t)).SelectMany(t => Cve().Matches(t!).Select(m => m.Value.ToUpperInvariant()))
            .Distinct(StringComparer.Ordinal).Order(StringComparer.Ordinal).ToList();

    // The words as the archive is searched: each plain word of four letters or more also matches
    // its longer forms (hack -> hacked, hackers), and a CVE id is kept whole as a phrase (FTS splits
    // it at the hyphens). Typed operators, quotes or * are left exactly as written.
    public static string WordQuery(string query)
    {
        var text = query.Trim();
        if (text.Contains('"') || text.Contains('*') || Operator().IsMatch(text)) return text;
        return string.Join(' ', text.Split(' ', StringSplitOptions.RemoveEmptyEntries).Select(word =>
            Cve().IsMatch(word) ? $"\"{word.ToUpperInvariant()}\""
            : word.Count(char.IsLetterOrDigit) >= 4 && word.All(char.IsLetterOrDigit) ? word + "*" : word));
    }

    // What the wider sources (documents, web, archive, civic records) are asked for (10-12-26):
    // a question's key words, otherwise what was typed, without the operators (country:, days:).
    // Handing them the whole question made the Internet Archive answer "what is happening with
    // steel tariffs this week" with CIA reading-room files about Adam and Eve.
    public static string WiderTerms(string query)
    {
        var parsed = ParsePrompt(query);
        return parsed.SearchTerms.Length > 0 ? parsed.SearchTerms : parsed.Query;
    }

    // Whether a wider result is about the search: its title and summary name the search's key
    // words (all of one or two, most of more). A word also matches its longer forms and a plural
    // its singular (tariffs -> tariff, hack -> hacked). With no key words, everything passes.
    public static bool Mentions(string terms, params string?[] texts)
    {
        var words = KeyWords(terms);
        if (words.Count == 0) return true;
        var text = string.Join(' ', texts.Where(t => !string.IsNullOrWhiteSpace(t)));
        if (text.Length == 0) return false;
        var found = words.Count(word => Regex.IsMatch(text, $@"(?<![\p{{L}}\p{{N}}]){Regex.Escape(word)}", RegexOptions.IgnoreCase | RegexOptions.CultureInvariant));
        return words.Count <= 2 ? found == words.Count : found >= (int)Math.Ceiling(words.Count * 0.6);
    }

    private static List<string> KeyWords(string terms) =>
        GdeltToken().Matches(terms ?? string.Empty)
            .SelectMany(m => m.Value.Trim('"').Split(' ', StringSplitOptions.RemoveEmptyEntries))
            .Select(w => w.Trim('?', '!', '.', ',', ':', ';', '(', ')', '"', '\'', '*'))
            .Where(w => Cve().IsMatch(w) || (w.Length >= 3 && w.Any(char.IsLetterOrDigit) && !PromptStopWords.Contains(w) && w is not ("AND" or "OR" or "NOT")))
            .Select(w => w.Length > 4 && w.EndsWith("s", StringComparison.OrdinalIgnoreCase) && !w.EndsWith("ss", StringComparison.OrdinalIgnoreCase) ? w[..^1] : w)
            .Distinct(StringComparer.OrdinalIgnoreCase)
            .ToList();

    // The words as GDELT's DOC API takes them: it refuses words under three letters and some
    // punctuation, so those are dropped; quoted phrases and OR are kept; a CVE id is quoted.
    public static string? GdeltQuery(string query)
    {
        var parts = new List<string>();
        foreach (Match m in GdeltToken().Matches(query))
        {
            var token = m.Value;
            if (token.StartsWith('"'))
            {
                var phrase = token.Trim('"').Trim();
                if (phrase.Length >= 3) parts.Add($"\"{phrase}\"");
            }
            else if (token == "OR") { if (parts.Count > 0 && parts[^1] != "OR") parts.Add("OR"); }
            else if (Cve().IsMatch(token)) parts.Add($"\"{token.ToUpperInvariant()}\"");
            else
            {
                var word = new string(token.Where(c => char.IsLetterOrDigit(c) || c is '-' or '\'').ToArray()).Trim('-', '\'');
                if (word.Length >= 3 && word is not ("AND" or "NOT")) parts.Add(word);
            }
        }
        while (parts.Count > 0 && parts[^1] == "OR") parts.RemoveAt(parts.Count - 1);
        while (parts.Count > 0 && parts[0] == "OR") parts.RemoveAt(0);
        if (parts.Count == 0) return null;
        // GDELT needs OR'd terms in parentheses.
        return parts.Contains("OR") ? "(" + string.Join(' ', parts) + ")" : string.Join(' ', parts);
    }

    public static bool IsCyberQuery(string query) => CyberWords().IsMatch(query) || Cve().IsMatch(query);

    // Meaning hits (event, similarity) and word hits (event, matching reports), one list: similarity
    // first, a few matching reports lifting a story, word-only stories after by how many reports match.
    public static IReadOnlyList<(string EventId, double? Similarity, int Reports)> Merge(
        IEnumerable<(string EventId, double Similarity)> meaning, IEnumerable<(string EventId, int Reports)> words, int limit = Limit)
    {
        var merged = new Dictionary<string, (double? Similarity, int Reports)>(StringComparer.Ordinal);
        foreach (var (id, similarity) in meaning) merged[id] = (similarity, 0);
        foreach (var (id, reports) in words)
            merged[id] = merged.TryGetValue(id, out var hit) ? (hit.Similarity, reports) : (null, reports);
        return merged
            .Select(pair => (EventId: pair.Key, pair.Value.Similarity, pair.Value.Reports))
            .OrderByDescending(hit => Score(hit.Similarity, hit.Reports))
            .Take(limit)
            .ToList();
    }

    public static double Score(double? similarity, int reports) =>
        (similarity ?? 0.35) + Math.Min(0.25, Math.Log2(1 + reports) * 0.05);

    // The cyber status a story's headlines give, or null for a story that isn't about an attack.
    // A story counts as cyber when it was classified so, or when a headline plainly says so (the
    // classifier hadn't placed "Hackers release AfD party emails", measured 13-11-26).
    public static string? CyberStatusOf(string? kind, IEnumerable<string?> headlines)
    {
        var list = headlines.Where(h => !string.IsNullOrWhiteSpace(h)).ToList();
        return kind == SituationKinds.Cyber || list.Any(IsCyberHeadline) ? CyberStatus.Of(list) : null;
    }

    // Stricter than a query: a headline about an attack, a breach or an exploited flaw.
    public static bool IsCyberHeadline(string? headline) => headline is not null && (CyberHeadline().IsMatch(headline) || Cve().IsMatch(headline));

    [GeneratedRegex(@"\b(cyber[- ]?(attack|attacks|attacked|crime|criminals?|espionage|incident|breach)|ransomware|malware|spyware|data breach|breach(ed)? (of )?(customer|patient|user|personal) data|hack(ed|ers?|ing)\b|ddos|phishing|zero[- ]day|data leak|leak site|botnet|wiper|infostealer|exploited (flaw|vulnerability|bug))", RegexOptions.IgnoreCase)]
    private static partial Regex CyberHeadline();

    [GeneratedRegex("\"[^\"]*\"?|\\S+")]
    private static partial Regex GdeltToken();

    [GeneratedRegex(@"\b(AND|OR|NOT)\b")]
    private static partial Regex Operator();

    [GeneratedRegex(@"\bCVE-\d{4}-\d{4,7}\b", RegexOptions.IgnoreCase)]
    private static partial Regex Cve();

    [GeneratedRegex(@"\b(cyber\w*|ransomware|malware|breach(es|ed)?|hack(s|ed|ers?|ing)?|ddos|phishing|zero[- ]day|exploit(s|ed)?|vulnerabilit(y|ies)|data leak|leak site|botnet|spyware|wiper|apt\d*|threat actor|outage|compromis(e|ed))\b", RegexOptions.IgnoreCase)]
    private static partial Regex CyberWords();

    [GeneratedRegex(@"[a-zA-Z]+:""[^""]*""|""[^""]*""?|\S+")]
    private static partial Regex PromptToken();

    [GeneratedRegex(@"^(what|who|why|when|where|which|how|tell|show|find|summarize|explain|list|are|is|was|were|did|does|do)\b", RegexOptions.IgnoreCase)]
    private static partial Regex PromptStarter();
}
