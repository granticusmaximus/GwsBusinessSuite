using System.Globalization;

namespace GwsBusinessSuite.SentinelAgentKit;

// The Mac tab's chat list (29-11-26 redesign): pinned chats first, then Today, Yesterday and Earlier,
// newest first in each, and a search over the titles and everything said in them.
public static class ChatHistory
{
    public const string Pinned = "Pinned";
    public const string Today = "Today";
    public const string Yesterday = "Yesterday";
    public const string Earlier = "Earlier";
    private const int TitleLength = 48;

    public sealed record Entry(string Path, string Title, DateTimeOffset UpdatedAt, int MessageCount, bool IsPinned, IReadOnlyList<string> Texts);

    public sealed record Group(string Name, IReadOnlyList<Entry> Entries);

    public static IReadOnlyList<Group> Arrange(IEnumerable<Entry> entries, string? search, DateTimeOffset now)
    {
        var matching = entries.Where(entry => Matches(entry, search)).OrderByDescending(entry => entry.UpdatedAt).ToList();
        var groups = new List<Group>();
        Add(Pinned, matching.Where(entry => entry.IsPinned));
        var rest = matching.Where(entry => !entry.IsPinned).ToList();
        Add(Today, rest.Where(entry => DaysAgo(entry.UpdatedAt, now) <= 0));
        Add(Yesterday, rest.Where(entry => DaysAgo(entry.UpdatedAt, now) == 1));
        Add(Earlier, rest.Where(entry => DaysAgo(entry.UpdatedAt, now) > 1));
        return groups;

        void Add(string name, IEnumerable<Entry> members)
        {
            var list = members.ToList();
            if (list.Count > 0) groups.Add(new Group(name, list));
        }
    }

    // A chat's name: its first question, on one line, cut to fit the list.
    public static string Title(string? firstQuestion)
    {
        var flat = string.Join(' ', (firstQuestion ?? string.Empty).Split((char[]?)null, StringSplitOptions.RemoveEmptyEntries));
        if (flat.Length == 0) return "New chat";
        return flat.Length <= TitleLength ? flat : flat[..TitleLength].TrimEnd() + "…";
    }

    // Under a chat's name: the time for today's, the date for older ones (dd-MM-yy, 24-hour).
    public static string When(DateTimeOffset updatedAt, DateTimeOffset now) =>
        DaysAgo(updatedAt, now) <= 0
            ? updatedAt.ToOffset(now.Offset).ToString("HH:mm", CultureInfo.InvariantCulture)
            : updatedAt.ToOffset(now.Offset).ToString("dd-MM-yy", CultureInfo.InvariantCulture);

    public static bool Matches(Entry entry, string? search)
    {
        var words = (search ?? string.Empty).Split((char[]?)null, StringSplitOptions.RemoveEmptyEntries);
        return words.All(word => entry.Title.Contains(word, StringComparison.OrdinalIgnoreCase)
                                 || entry.Texts.Any(text => text.Contains(word, StringComparison.OrdinalIgnoreCase)));
    }

    private static int DaysAgo(DateTimeOffset at, DateTimeOffset now) =>
        (now.Date - at.ToOffset(now.Offset).Date).Days;
}
