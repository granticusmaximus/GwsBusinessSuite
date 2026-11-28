using System.Globalization;
using System.Text.Json;

namespace GwsBusinessSuite.Application.Boards;

// One card from an import file (Boards: Import cards, 28-11-26). Column, priority and epic are
// labels as the board shows them; "me" as an assignee is whoever runs the import. Body is
// Markdown and becomes the card's page; each sub-item becomes a sub-item row under the card.
public sealed record KanbanImportCard(
    string Title,
    string? Column = null,
    string? Priority = null,
    IReadOnlyList<string>? Assignees = null,
    decimal? Estimate = null,
    DateOnly? Due = null,
    string? Epic = null,
    string? Body = null,
    IReadOnlyList<string>? SubItems = null);

public sealed record KanbanImportResult(int Added, int Skipped, int SubItems, IReadOnlyList<string> Warnings);

// Reads an import file: a JSON array of cards, or { "cards": [...] }. Everything is checked
// before anything is written, so a bad file adds nothing.
public static class KanbanCardImport
{
    public const int MaxCards = 2000;
    public const int MaxTitleLength = 300;
    public const int MaxBodyLength = 60_000;
    public const int MaxSubItems = 50;
    public const long MaxFileBytes = 8 * 1024 * 1024;

    private sealed class FileCard
    {
        public string? Title { get; set; }
        public string? Column { get; set; }
        public string? Priority { get; set; }
        public List<string>? Assignees { get; set; }
        public decimal? Estimate { get; set; }
        public string? Due { get; set; }
        public string? Epic { get; set; }
        public string? Body { get; set; }
        public List<string>? SubItems { get; set; }
    }

    private static readonly JsonSerializerOptions Options = new()
    {
        PropertyNameCaseInsensitive = true,
        ReadCommentHandling = JsonCommentHandling.Skip,
        AllowTrailingCommas = true
    };

    public static IReadOnlyList<KanbanImportCard> Parse(string json)
    {
        JsonDocument document;
        try { document = JsonDocument.Parse(json, new JsonDocumentOptions { CommentHandling = JsonCommentHandling.Skip, AllowTrailingCommas = true }); }
        catch (JsonException ex) { throw new ArgumentException($"That file isn't valid JSON: {ex.Message}", nameof(json), ex); }

        using (document)
        {
            var root = document.RootElement;
            if (root.ValueKind == JsonValueKind.Object && TryGetCards(root, out var list)) root = list;
            if (root.ValueKind != JsonValueKind.Array)
                throw new ArgumentException("The file needs a list of cards: [ {...}, ... ] or { \"cards\": [ ... ] }.", nameof(json));
            if (root.GetArrayLength() > MaxCards)
                throw new ArgumentException($"One file can add up to {MaxCards:N0} cards; this one has {root.GetArrayLength():N0}.", nameof(json));

            var cards = new List<KanbanImportCard>();
            var number = 0;
            foreach (var element in root.EnumerateArray())
            {
                number++;
                FileCard? card;
                try { card = element.Deserialize<FileCard>(Options); }
                catch (JsonException ex) { throw new ArgumentException($"Card {number}: {ex.Message}", nameof(json), ex); }
                cards.Add(Check(card, number));
            }
            return cards;
        }
    }

    // P0 to P3 (the usual backlog shorthand) read as the board's Urgent, High, Medium and Low.
    public static KanbanOption? ResolvePriority(string? value, IReadOnlyList<KanbanOption> options)
    {
        if (string.IsNullOrWhiteSpace(value)) return null;
        var wanted = value.Trim();
        var label = wanted.ToUpperInvariant() switch
        {
            "P0" => "Urgent",
            "P1" => "High",
            "P2" => "Medium",
            "P3" => "Low",
            _ => wanted
        };
        return options.FirstOrDefault(option => string.Equals(option.Label, label, StringComparison.OrdinalIgnoreCase))
            ?? options.FirstOrDefault(option => string.Equals(option.Label, wanted, StringComparison.OrdinalIgnoreCase));
    }

    private static bool TryGetCards(JsonElement root, out JsonElement cards)
    {
        foreach (var property in root.EnumerateObject())
        {
            if (string.Equals(property.Name, "cards", StringComparison.OrdinalIgnoreCase))
            {
                cards = property.Value;
                return true;
            }
        }
        cards = default;
        return false;
    }

    private static KanbanImportCard Check(FileCard? card, int number)
    {
        if (card is null) throw new ArgumentException($"Card {number} is empty.");
        var title = card.Title?.Trim();
        if (string.IsNullOrEmpty(title)) throw new ArgumentException($"Card {number} has no title.");
        if (title.Length > MaxTitleLength) throw new ArgumentException($"Card {number}'s title is over {MaxTitleLength} characters.");
        if (card.Body is { Length: > MaxBodyLength }) throw new ArgumentException($"Card {number} ({title}) has a page over {MaxBodyLength:N0} characters.");
        if (card.Estimate is < 0) throw new ArgumentException($"Card {number} ({title}) has a negative estimate.");
        var subItems = (card.SubItems ?? []).Select(item => item?.Trim() ?? string.Empty).Where(item => item.Length > 0).ToList();
        if (subItems.Count > MaxSubItems) throw new ArgumentException($"Card {number} ({title}) has over {MaxSubItems} sub-items.");
        if (subItems.Any(item => item.Length > MaxTitleLength)) throw new ArgumentException($"Card {number} ({title}) has a sub-item over {MaxTitleLength} characters.");
        DateOnly? due = null;
        if (!string.IsNullOrWhiteSpace(card.Due))
        {
            if (!DateOnly.TryParseExact(card.Due.Trim(), "yyyy-MM-dd", CultureInfo.InvariantCulture, DateTimeStyles.None, out var parsed))
                throw new ArgumentException($"Card {number} ({title}) has a due date that isn't yyyy-MM-dd.");
            due = parsed;
        }
        var assignees = (card.Assignees ?? []).Select(person => person?.Trim() ?? string.Empty).Where(person => person.Length > 0).ToList();
        return new KanbanImportCard(title, Blank(card.Column), Blank(card.Priority), assignees, card.Estimate, due, Blank(card.Epic), card.Body, subItems);
    }

    private static string? Blank(string? value) => string.IsNullOrWhiteSpace(value) ? null : value.Trim();
}
