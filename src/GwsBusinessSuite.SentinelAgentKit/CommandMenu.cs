namespace GwsBusinessSuite.SentinelAgentKit;

// The Mac tab's "/" menu (29-11-26 redesign), like the web panel's: typing "/" lists the commands,
// further letters narrow it, built-in commands first. The app's commands come from the server (with
// your own); this Mac's session commands (/skills, /agent, /models, /workspace, /clear) are added here.
//
// One row is a CommandMenuItem, a top-level type: the Mac tab's XAML names it in x:DataType, and the
// XAML compiler can't resolve a nested type ("local:CommandMenu.Item" broke every Native Clients
// build from 29-11-26 until it moved here).
public sealed record CommandMenuItem(string Name, string Usage, string Description, string Tag)
{
    // A command that needs words after it is put in the box to finish; one that doesn't just runs.
    public bool NeedsInput => Usage.Contains('<', StringComparison.Ordinal) || Usage.Contains('[', StringComparison.Ordinal);
}

public static class CommandMenu
{
    public const int Shown = 8;

    public static IReadOnlyList<CommandMenuItem> WithSessionCommands(IEnumerable<CommandMenuItem> appCommands) =>
        appCommands
            .Concat(SlashCommands.All
                .Where(command => SlashCommands.IsSessionCommand(command.Name))
                .Select(command => new CommandMenuItem(command.Name, command.Usage, command.Description, "this Mac")))
            .DistinctBy(item => item.Name, StringComparer.OrdinalIgnoreCase)
            .ToList();

    // What the box could be: nothing unless it's "/" and a partial name with no space yet.
    public static IReadOnlyList<CommandMenuItem> Matching(string? typed, IReadOnlyList<CommandMenuItem> all)
    {
        var text = typed ?? string.Empty;
        if (text.Length == 0 || text[0] != '/' || text.Contains(' ', StringComparison.Ordinal) || text.Contains('\n', StringComparison.Ordinal)) return [];
        var partial = text[1..];
        return all.Where(item => item.Name.StartsWith(partial, StringComparison.OrdinalIgnoreCase)).Take(Shown).ToList();
    }

    // Tab: the box becomes the chosen command's name and a space, ready for its words.
    public static string Complete(CommandMenuItem item) => "/" + item.Name + " ";
}
