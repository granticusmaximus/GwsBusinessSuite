using System.Text.Json.Nodes;

namespace GwsBusinessSuite.Application.Wiki;

// Told after a save changed a row's property values, by whatever path: a board, a Sentinel table cell,
// a bulk edit, a drag in Sentinel's board view, or a rule (automation-engine writes included, unlike
// the row-changed trigger). Boards use it to free the cards waiting on one that just finished
// (28-11-26). WikiDatabaseService resolves handlers when it needs them, so one may depend on it.
public interface IWikiDatabaseRowsChangedHandler
{
    Task RowChangedAsync(Guid wikiDatabaseId, Guid rowId, JsonObject before, JsonObject after, string performedBy, CancellationToken cancellationToken = default);
}
