using System.Globalization;
using System.Text;

namespace GwsBusinessSuite.Application.SentinelAgent;

// SentinelGPT's commands (29-11-26, Grant: "more command options for me to run within the app";
// .claude/plans/sentinelgpt-commands-and-smarts-2026-11-29.md). Type "/" in the panel, or in the Mac
// app's SentinelGPT tab. A command is a fixed recipe: exact instructions and the tool areas it needs,
// so it works the same way every time on the Mac's small model, where free text depends on the model
// guessing which tools to reach for. /help, /commands and /open answer at once, without the model.
// Your own commands (SentinelCommandDefinition rows, the Commands page) work like the built-in ones.
public sealed record SentinelCommand(
    string Name,
    string Usage,
    string Description,
    IReadOnlyList<string> Areas,
    string Recipe,
    bool Direct = false,
    bool Custom = false);

// A page /open can go to.
public sealed record SentinelPageLink(string Title, string Href, string? About = null);

// The app's pages, for /open (the Web project knows them).
public interface ISentinelPageDirectory
{
    IReadOnlyList<SentinelPageLink> Pages { get; }
}

public static class SentinelCommands
{
    public const string Help = "help";
    public const string Commands = "commands";
    public const string Open = "open";
    public const string CommandsPage = "/admin/sentinelgpt/commands";
    public const int MaxNameLength = 30;

    // {input} is what follows the command; {today} is the date in words. The open page's details and
    // any selected text go with every message, so a recipe can say "the open page" or "my selection".
    public static IReadOnlyList<SentinelCommand> BuiltIn { get; } =
    [
        new("brief", "/brief", "Your day: cards due, mail, what's slipping, local events and the top world stories.",
            ["brief", "mail"],
            "Give me my brief for {today}. First call daily_brief. Then call list_mail for my unread mail. Then write the brief in " +
            "these parts, each a bold heading with 1 to 4 short bullet points: **Today** (cards due or overdue, tickets, follow-ups), " +
            "**Mail** (unread that needs me), **Slipping** (loose ends), **Around town** (today's local events), **The world** " +
            "(the top stories). Leave out a part with nothing in it. Be specific and brief, with no preamble."),
        new("events", "/events [when] [town] [kind]", "What's on in Perry, Warner Robins, Kathleen and Macon.",
            ["civic"],
            "Find local events: {input}. Today is {today}. Call find_local_events once, with from and to as yyyy-MM-dd dates " +
            "(\"this weekend\" is Saturday and Sunday; with no dates, the next 7 days), and the kind and town if I named them. " +
            "Then list them by day: the time, the title, the place and the source. If there are none, say so and suggest wider dates."),
        new("news", "/news <topic>", "What the news is saying about a topic, outlet by outlet.",
            ["research", "news"],
            "What is the news saying about: {input}. Call search_world_news with it. Then say in a short paragraph what is " +
            "happening, then what the different outlets report, naming them, and where they differ. End with the sources."),
        new("story", "/story", "The World News story open on this page: what happened and how the outlets differ.",
            ["news"],
            "Explain the World News story open on this page. Its id is in the page details; call get_story with it. Say what " +
            "happened in 2 or 3 sentences, then what the outlets say, naming them, where they agree and which figures or claims " +
            "differ. If no story is open, ask me which one."),
        new("watch", "/watch <topic>", "Start watching a topic in Media Watch.",
            ["watch"],
            "Start watching this topic in Media Watch: {input}. Call add_watched_topic with a short name and its keywords " +
            "(the words articles should mention, separated by commas). Then tell me it's set up and what it will look for."),
        new("clip", "/clip [address]", "Clip an article to Sentinel with its full text.",
            ["watch"],
            "Clip this article to Sentinel: {input}. If that's a web address, call clip_article with it. If I gave none, clip the " +
            "article open on this page (its address is in the page details), or ask me for the address if there isn't one."),
        new("todo", "/todo <what> [when]", "Add something to your to-do list.",
            ["sentinel"],
            "Add to my to-do list: {input}. Call find_sentinel_pages for my page titled \"To-do\". If it exists, call " +
            "add_todo_items on it; if it doesn't, call create_todo_list with the title \"To-do\". Keep my words for each item, " +
            "and if I gave a date or time, put it at the end of the item."),
        new("draft", "/draft <what>", "Draft a reply, an email or a post from what's open.",
            [],
            "Draft {input} for me, from what is open on this page. Write only the draft, ready to use, with no preamble. " +
            "Don't send or save anything."),
        new("summarize", "/summarize [what]", "Summarize the page, your selection or a thread.",
            [],
            "Summarize {input}. If I didn't say what, summarize my selected text if there is any, otherwise the open page. " +
            "Use 3 to 5 bullet points, then one line on what needs my attention."),
        new("find", "/find <words>", "Find anything in the app: pages, contacts, deals, cards, tickets, posts.",
            ["research"],
            "Find everything in the app about: {input}. Call search_app with it. List what you found, grouped by kind, each " +
            "with its link. If nothing matches, say so and suggest other words."),
        new("research", "/research <question>", "Research a question on the web, with sources.",
            ["research"],
            "Research this on the web: {input}. Call search_web, then read_web_page on the 2 or 3 best results. Answer in one " +
            "or two short paragraphs with what the sources say, say where they disagree, and list the sources with their addresses."),
        new("plan", "/plan <job>", "Plan a job step by step before anything changes.",
            [],
            "Plan this job before changing anything: {input}. Research what you need first, then call show_plan with every step, " +
            "and wait for my Go."),
        new("undo", "/undo", "Undo the last change SentinelGPT made in this chat.",
            [],
            "Undo the last change you made in this chat: call undo_change for it, then tell me what was undone."),
        new("memory", "/memory", "What SentinelGPT remembers about you, and how to change it.",
            ["memory"],
            "Tell me what you remember about me and how I like things done, as a short list. Then tell me I can say " +
            "\"remember ...\" or \"forget ...\" to change it."),
        new(Open, "/open <page>", "Go to any page in the app.", [], "", Direct: true),
        new(Commands, "/commands", "Make your own commands.", [], "", Direct: true),
        new(Help, "/help", "List the commands.", [], "", Direct: true),
    ];

    // True only for a real command attempt: "/" and a bare word (letters, digits, hyphens), so a
    // message opening with a path ("/app/data is full") stays an ordinary question. The same rule as
    // SentinelAgentKit's SlashCommands, which the Mac app and SentinelCLI use.
    public static bool TryParse(string? message, out string name, out string input)
    {
        name = string.Empty;
        input = string.Empty;
        var trimmed = message?.Trim();
        if (trimmed is not { Length: > 1 } || trimmed[0] != '/') return false;
        var space = trimmed.IndexOfAny([' ', '\n', '\t']);
        var token = space < 0 ? trimmed[1..] : trimmed[1..space];
        if (token.Length == 0 || !char.IsLetter(token[0]) || !token.All(c => char.IsLetterOrDigit(c) || c == '-')) return false;
        name = token.ToLowerInvariant();
        input = space < 0 ? string.Empty : trimmed[(space + 1)..].Trim();
        return true;
    }

    // A built-in command first; your own can't take a built-in's name.
    public static SentinelCommand? Find(string name, IEnumerable<SentinelCommand>? custom = null) =>
        BuiltIn.FirstOrDefault(c => c.Name == name)
        ?? custom?.FirstOrDefault(c => string.Equals(c.Name, name, StringComparison.OrdinalIgnoreCase));

    // For the panel's menu: the commands starting with what's typed after "/", built-in first.
    public static IReadOnlyList<SentinelCommand> Matching(string typed, IEnumerable<SentinelCommand>? custom = null)
    {
        var prefix = typed.TrimStart('/').Trim().ToLowerInvariant();
        return BuiltIn.Concat(custom ?? [])
            .Where(c => c.Name.StartsWith(prefix, StringComparison.OrdinalIgnoreCase))
            .ToList();
    }

    // What the model is asked, for a recipe command.
    public static string Expand(SentinelCommand command, string input, DateTimeOffset now)
    {
        var today = now.ToString("dddd dd-MM-yy", CultureInfo.InvariantCulture) + $" ({now:yyyy-MM-dd})";
        var asked = input.Length > 0 ? input : command.Custom ? string.Empty : "(nothing more)";
        var prompt = command.Recipe.Replace("{input}", asked, StringComparison.Ordinal).Replace("{today}", today, StringComparison.Ordinal);
        return command.Custom && input.Length > 0 && !command.Recipe.Contains("{input}", StringComparison.Ordinal)
            ? $"{prompt}\n\n{input}"
            : prompt;
    }

    public static string HelpText(IReadOnlyList<SentinelCommand> custom)
    {
        var text = new StringBuilder("**Commands** (type / to see them as you type):\n");
        foreach (var command in BuiltIn) text.Append("- `").Append(command.Usage).Append("`: ").Append(command.Description).Append('\n');
        if (custom.Count > 0)
        {
            text.Append("\n**Your commands:**\n");
            foreach (var command in custom) text.Append("- `").Append(command.Usage).Append("`: ").Append(command.Description).Append('\n');
        }
        text.Append($"\nMake your own on the [Commands page]({CommandsPage}).");
        text.Append("\nIn the Mac app's SentinelGPT tab, also: `/skills`, `/agent`, `/models`, `/workspace` and `/clear`.");
        return text.ToString();
    }

    public static string CommandsText(IReadOnlyList<SentinelCommand> custom) =>
        (custom.Count == 0 ? "You haven't made any commands yet." : $"You have {custom.Count} of your own: {string.Join(", ", custom.Select(c => "/" + c.Name))}.")
        + $" Make or change them on the [Commands page]({CommandsPage}): a name, what it's for, and the instructions SentinelGPT follows " +
        "(write {input} where the words after the command go, and {today} for the date).";

    // A typo ("/brif") or a near miss ("/event", "/briefing") is pointed at the command it meant.
    public static string UnknownText(string name, IReadOnlyList<SentinelCommand> custom)
    {
        var near = BuiltIn.Concat(custom)
            .Select(c => (command: c, distance: c.Name.StartsWith(name, StringComparison.OrdinalIgnoreCase) || name.StartsWith(c.Name, StringComparison.OrdinalIgnoreCase)
                ? 0 : Distance(name.ToLowerInvariant(), c.Name.ToLowerInvariant())))
            .Where(x => x.distance <= Math.Max(1, Math.Min(2, name.Length / 3)))
            .OrderBy(x => x.distance)
            .Select(x => x.command)
            .FirstOrDefault();
        return near is null
            ? $"There's no /{name} command. Type /help to see them all."
            : $"There's no /{name} command. Did you mean `{near.Usage}`? Type /help to see them all.";
    }

    // Edits (insert, delete, change one letter) between two short words.
    private static int Distance(string a, string b)
    {
        var previous = Enumerable.Range(0, b.Length + 1).ToArray();
        for (var i = 1; i <= a.Length; i++)
        {
            var current = new int[b.Length + 1];
            current[0] = i;
            for (var j = 1; j <= b.Length; j++)
                current[j] = Math.Min(Math.Min(current[j - 1] + 1, previous[j] + 1), previous[j - 1] + (a[i - 1] == b[j - 1] ? 0 : 1));
            previous = current;
        }
        return previous[b.Length];
    }

    // /open: the pages whose title, address or description has the most of the words asked for.
    public static IReadOnlyList<SentinelPageLink> FindPages(IReadOnlyList<SentinelPageLink> pages, string words, int max = 5)
    {
        var asked = Words(words);
        if (asked.Count == 0) return [];
        return pages
            .Select(page => (page, score: Score(page, asked)))
            .Where(x => x.score > 0)
            .OrderByDescending(x => x.score)
            .ThenBy(x => x.page.Href.Length)
            .Select(x => x.page)
            .Take(max)
            .ToList();
    }

    public static string OpenText(IReadOnlyList<SentinelPageLink> pages, string words)
    {
        if (words.Trim().Length == 0) return "Which page? For example `/open billing` or `/open world news`.";
        var found = FindPages(pages, words);
        if (found.Count == 0) return $"I couldn't find a page called \"{words.Trim()}\". Try other words, or `/find {words.Trim()}`.";
        var text = new StringBuilder($"[**{found[0].Title}**]({found[0].Href})");
        if (found[0].About is { Length: > 0 } about) text.Append(": ").Append(about);
        if (found.Count > 1)
        {
            text.Append("\n\nAlso: ").Append(string.Join(" · ", found.Skip(1).Select(p => $"[{p.Title}]({p.Href})")));
        }
        return text.ToString();
    }

    private static int Score(SentinelPageLink page, IReadOnlySet<string> asked)
    {
        var title = Words(page.Title);
        var rest = Words($"{page.Href.Replace('-', ' ').Replace('/', ' ')} {page.About}");
        return asked.Sum(word => title.Any(t => t.StartsWith(word, StringComparison.Ordinal)) ? 3 : rest.Any(t => t.StartsWith(word, StringComparison.Ordinal)) ? 1 : 0);
    }

    private static IReadOnlySet<string> Words(string text) =>
        text.ToLowerInvariant().Split([' ', '-', '/', '&', ',', '.', '(', ')'], StringSplitOptions.RemoveEmptyEntries)
            .Where(word => word.Length > 1 && word is not ("admin" or "the" or "and" or "my" or "page"))
            .ToHashSet(StringComparer.Ordinal);
}
