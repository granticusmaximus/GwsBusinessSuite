using System.Text.Json.Nodes;
using GwsBusinessSuite.Domain.Entities;

namespace GwsBusinessSuite.Application.Wiki;

// F-556 convert blocks into a database (03-12-26): list items, to-dos or paragraphs chosen in the
// editor become the rows of a new database under the page, each line its row's name. To-dos keep
// whether they were done in a "Done" checkbox.
public sealed record SentinelBlockRowSeed(string Title, bool? Done);

public static class SentinelBlocksToDatabase
{
    public const int MaxRows = 500;

    public static async Task<WikiDatabase> ConvertAsync(IWikiDatabaseService databases, Guid parentPageId, string? title,
        IReadOnlyList<SentinelBlockRowSeed> items, string performedBy, CancellationToken cancellationToken = default)
    {
        var rows = items.Where(item => !string.IsNullOrWhiteSpace(item.Title)).Take(MaxRows).ToList();
        if (rows.Count == 0) throw new ArgumentException("Choose some blocks with text to turn into a database.");
        var name = string.IsNullOrWhiteSpace(title) ? "Untitled database" : title.Trim();
        var database = await databases.CreateDatabaseAsync(name, parentPageId, performedBy, cancellationToken);
        var loaded = await databases.GetDatabaseAsync(database.Id, cancellationToken) ?? database;
        var titleProperty = loaded.Properties.First(property => property.Type == WikiDatabasePropertyTypes.Title);
        WikiDatabaseProperty? doneProperty = null;
        if (rows.Any(row => row.Done is not null))
        {
            doneProperty = await databases.SavePropertyAsync(database.Id,
                new WikiDatabasePropertyEditor { Name = "Done", Type = WikiDatabasePropertyTypes.Checkbox }, performedBy, cancellationToken);
        }
        foreach (var row in rows)
        {
            var values = new Dictionary<string, JsonNode?> { [titleProperty.Id.ToString()] = row.Title.Trim() };
            if (doneProperty is not null) values[doneProperty.Id.ToString()] = row.Done == true;
            await databases.SaveRowAsync(database.Id, new WikiDatabaseRowEditor { Values = values }, performedBy, cancellationToken);
        }
        return loaded;
    }
}
