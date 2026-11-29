namespace GwsBusinessSuite.SentinelAgentKit;

// The Mac tab's "/" menu (29-11-26 redesign), like the web panel's: typing "/" lists the commands,
// further letters narrow it, built-in commands first. The app's commands come from the server (with
// your own); this Mac's session commands (/skills, /agent, /models, /workspace, /clear) are added here.
public static class CommandMenu
{
    public const int Shown = 8;

    public sealed record Item(string Name, string Usage, string Description, string Tag)
    {
        // A command that needs words after it is put in the box to finish; one that doesn't just runs.
        public bool NeedsInput => Usage.Contains('<', StringComparison.Ordinal) || Usage.Contains('[', StringComparison.Ordinal);
    }

    public static IReadOnlyList<Item> WithSessionCommands(IEnumerable<Item> appCommands) =>
        appCommands
            .Concat(SlashCommands.All
                .Where(command => SlashCommands.IsSessionCommand(command.Name))
                .Select(command => new Item(command.Name, command.Usage, command.Description, "this Mac")))
            .DistinctBy(item => item.Name, StringComparer.OrdinalIgnoreCase)
            .ToList();

    // What the box could be: nothing unless it's "/" and a partial name with no space yet.
    public static IReadOnlyList<Item> Matching(string? typed, IReadOnlyList<Item> all)
    {
        var text = typed ?? string.Empty;
        if (text.Length == 0 || text[0] != '/' || text.Contains(' ', StringComparison.Ordinal) || text.Contains('\n', StringComparison.Ordinal)) return [];
        var partial = text[1..];
        return all.Where(item => item.Name.StartsWith(partial, StringComparison.OrdinalIgnoreCase)).Take(Shown).ToList();
    }

    // Tab: the box becomes the chosen command's name and a space, ready for its words.
    public static string Complete(Item item) => "/" + item.Name + " ";
}
