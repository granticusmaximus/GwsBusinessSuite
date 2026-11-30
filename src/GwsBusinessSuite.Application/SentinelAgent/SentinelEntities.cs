using System.Text.RegularExpressions;
using GwsBusinessSuite.Application.SuiteSearch;

namespace GwsBusinessSuite.Application.SentinelAgent;

// Knows who and what you mean (30-11-26, plan sentinelgpt-model-intelligence unit 12). When a message
// names a person, company, project or page ("Davis", "GW", "the Perry job"), each name is matched to the
// records it could mean (the suite search, as the person: contacts and companies, Sentinel pages and
// their "Also known as" names, boards and cards) and the model gets a short card per name: who it is,
// which ones it could be (so it asks), or that there's no such record (so it doesn't invent one).
public static partial class SentinelEntities
{
    public const int MaxNames = 3;
    public const int MaxMatches = 3;
    public static readonly TimeSpan Wait = TimeSpan.FromSeconds(3);

    // Capitalised words that start sentences or name days, months and the like, not people or things.
    private static readonly HashSet<string> NotNames = new(StringComparer.Ordinal)
    {
        "What", "Who", "Whom", "Whose", "When", "Where", "Why", "How", "Which", "Can", "Could", "Would", "Will", "Should", "Shall",
        "Please", "Email", "Send", "Add", "Find", "Show", "Tell", "Give", "Make", "Create", "Move", "Put", "Call", "Draft", "Write",
        "Reply", "Ask", "List", "Get", "Set", "Open", "Look", "Check", "Summarize", "Summarise", "Remind", "Schedule", "Book", "Update",
        "Delete", "Remove", "Mark", "Is", "Are", "Was", "Were", "Do", "Does", "Did", "Have", "Has", "Had", "I", "I'm", "I'd", "I'll",
        "The", "A", "An", "And", "Or", "But", "If", "So", "Then", "Hi", "Hello", "Hey", "Thanks", "Thank", "Yes", "No", "Ok", "Okay",
        "Today", "Tomorrow", "Yesterday", "Monday", "Tuesday", "Wednesday", "Thursday", "Friday", "Saturday", "Sunday",
        "January", "February", "March", "April", "May", "June", "July", "August", "September", "October", "November", "December",
        "My", "Our", "We", "Us", "Me", "You", "Your", "It", "This", "That", "These", "Those", "There", "Here", "Let", "Let's", "Also",
        "SentinelGPT", "Sentinel", "AM", "PM", "OK", "OKAY"
    };

    [GeneratedRegex("[\"“”']([^\"“”']{2,40})[\"“”']")]
    private static partial Regex Quoted();

    [GeneratedRegex(@"[A-Za-z][A-Za-z'’&.-]*")]
    private static partial Regex Word();

    // The names in a message, at most MaxNames: quoted phrases, runs of capitalised words, and short
    // all-capital acronyms (GW, IRS). A single capitalised word opening a sentence ("See you Monday",
    // "Great, thanks") isn't taken for a name unless it's an acronym or part of a longer name.
    public static IReadOnlyList<string> Names(string message)
    {
        var names = new List<string>();
        foreach (Match quoted in Quoted().Matches(message)) Add(quoted.Groups[1].Value.Trim());

        var text = Quoted().Replace(message, " ");
        var run = new List<string>();
        var runOpensSentence = false;
        var lastEnd = 0;
        foreach (Match word in Word().Matches(text))
        {
            // Punctuation between two words ends a name too: "Ann, Ben and Cy" is three names.
            if (text.AsSpan(lastEnd, word.Index - lastEnd).Trim().Length > 0) Flush();
            lastEnd = word.Index + word.Length;
            var value = word.Value.TrimEnd('.', '-', '\'', '’');
            if (value.EndsWith("'s", StringComparison.Ordinal) || value.EndsWith("’s", StringComparison.Ordinal)) value = value[..^2];
            var acronym = IsAcronym(value);
            var capitalised = value.Length >= 2 && char.IsUpper(value[0]) && value.Skip(1).Any(char.IsLower);
            if ((acronym || capitalised) && !NotNames.Contains(value))
            {
                if (run.Count == 0) runOpensSentence = OpensSentence(text, word.Index);
                run.Add(value);
                continue;
            }
            Flush();
        }
        Flush();
        return names.Take(MaxNames).ToList();

        void Flush()
        {
            if (run.Count > 0 && !(run.Count == 1 && runOpensSentence && !IsAcronym(run[0]))) Add(string.Join(' ', run));
            run.Clear();
        }

        void Add(string name)
        {
            if (name.Length >= 2 && !NotNames.Contains(name) && !names.Contains(name, StringComparer.OrdinalIgnoreCase)) names.Add(name);
        }
    }

    private static bool IsAcronym(string word) => word.Length is >= 2 and <= 5 && word.All(char.IsUpper);

    // The first word, or one after a full stop, question or exclamation mark, or a new line.
    private static bool OpensSentence(string text, int index)
    {
        for (var i = index - 1; i >= 0; i--)
        {
            if (char.IsWhiteSpace(text[i]) && text[i] != '\n') continue;
            return text[i] is '.' or '!' or '?' or '\n';
        }
        return true;
    }

    public sealed record Card(string Name, IReadOnlyList<SuiteSearchResult> Matches);

    // Each name's matches, searched as the person; nothing when it takes longer than Wait.
    public static async Task<IReadOnlyList<Card>> ResolveAsync(ISuiteSearchService search, IReadOnlyList<string> names, string username,
        CancellationToken cancellationToken)
    {
        using var wait = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        wait.CancelAfter(Wait);
        var cards = new List<Card>();
        try
        {
            foreach (var name in names)
            {
                var found = await search.SearchAsync(name, username, MaxMatches + 2, wait.Token);
                cards.Add(new Card(name, found.DistinctBy(result => result.Url).Take(MaxMatches).ToList()));
            }
        }
        catch (OperationCanceledException) when (!cancellationToken.IsCancellationRequested)
        {
            // Too slow: the model answers without the cards, as before.
            return [];
        }
        return cards;
    }

    public static string Describe(IReadOnlyList<Card> cards) =>
        "Who and what this message names, matched to the person's own records (searched as them):\n"
        + string.Join('\n', cards.Select(card => card.Matches.Count switch
        {
            0 => $"- \"{card.Name}\": nothing in the app is called that. If it's meant as a person, company or record, don't invent one: say it isn't in the app.",
            1 => $"- \"{card.Name}\" is {Line(card.Matches[0])}.",
            _ => $"- \"{card.Name}\" could be any of: {string.Join("; ", card.Matches.Select(Line))}. If it matters which, ask which one before doing anything."
        }));

    private static string Line(SuiteSearchResult result) =>
        $"{result.Title} ({result.Category}{(string.IsNullOrWhiteSpace(result.Subtitle) ? "" : ", " + result.Subtitle)}) [{result.Url}]";
}
