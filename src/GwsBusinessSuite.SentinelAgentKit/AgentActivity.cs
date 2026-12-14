namespace GwsBusinessSuite.SentinelAgentKit;

// What SentinelGPT is doing right now, in words (13-12-26, Grant: the dots showed "but nothing
// visually happens"). Patterns taken from both kinds of app people already read at a glance:
// - AI assistants (ChatGPT, Claude, Perplexity) name the current step ("Searching...", "Reading
//   ..."), list the steps as they go with the finished ones ticked, count the time, and fold it all
//   into "Worked for 14s" afterwards.
// - Messaging apps (iMessage, WhatsApp, Telegram) put a short present-tense status where the
//   other person's name is ("typing...", Telegram's "sending a photo..."), so you can see it's
//   working without looking at the bubble.
public static class AgentActivity
{
    // How many steps the live list shows: the newest few, like a terminal tail.
    public const int Shown = 4;

    // The newest step is the one in progress (unless the turn is finished); earlier ones are done.
    public static IReadOnlyList<AgentActivityLine> Lines(IReadOnlyList<string> steps, bool finished = false)
    {
        var start = Math.Max(0, steps.Count - Shown);
        var lines = new List<AgentActivityLine>(steps.Count - start);
        for (var index = start; index < steps.Count; index++)
            lines.Add(new AgentActivityLine(steps[index].Trim(), finished || index < steps.Count - 1));
        return lines;
    }

    // The header's "typing..." for SentinelGPT: what kind of thing the newest step is doing.
    public static string Status(string? latestStep, bool writing = false, bool thinking = false)
    {
        if (writing) return "writing…";
        if (string.IsNullOrWhiteSpace(latestStep)) return thinking ? "thinking…" : "working…";
        var step = latestStep.Trim().ToLowerInvariant();
        if (Has(step, "think", "plan")) return "thinking…";
        if (Has(step, "search", "look", "find", "found", "match", "recall", "remember")) return "searching…";
        if (Has(step, "read", "open", "fetch", "load", "list", "get ")) return "reading…";
        if (Has(step, "check", "verif", "confirm", "correct")) return "checking…";
        if (Has(step, "creat", "add", "mov", "updat", "chang", "delet", "remov", "sav", "writ", "undo", "send", "fix")) return "making changes…";
        return "working…";
    }

    public static string Elapsed(TimeSpan elapsed)
    {
        var seconds = Math.Max(0, (int)elapsed.TotalSeconds);
        return seconds < 60 ? $"{seconds}s" : $"{seconds / 60}m {seconds % 60:00}s";
    }

    // The folded summary once the answer is in, like ChatGPT's "Thought for 14s".
    public static string WorkedFor(TimeSpan elapsed, int steps) =>
        $"Worked for {Elapsed(elapsed)}" + steps switch { 0 => "", 1 => " · 1 step", _ => $" · {steps} steps" };

    // A running snapshot owns the visible draft, including an empty draft sent when the model
    // switches from writing to tools. A finished snapshot must not clear the final answer.
    public static string VisibleDraft(string current, string? draft, bool running) =>
        running ? draft ?? string.Empty : current;

    private static bool Has(string text, params string[] stems) => stems.Any(stem => text.Contains(stem, StringComparison.Ordinal));
}

// One step in the live list: ticked once done, the newest one still going.
public sealed record AgentActivityLine(string Text, bool Done)
{
    public bool Pending => !Done;
}
