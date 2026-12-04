using GwsBusinessSuite.Domain.Entities;

namespace GwsBusinessSuite.Application.Wiki;

public interface IWikiDatabaseService
{
    Task<IReadOnlyList<WikiDatabase>> ListDatabasesAsync(bool includeTrashed = false, CancellationToken cancellationToken = default);
    Task<IReadOnlyList<WikiDatabase>> ListTrashedDatabasesAsync(CancellationToken cancellationToken = default);
    Task<WikiDatabase?> GetDatabaseAsync(Guid wikiDatabaseId, CancellationToken cancellationToken = default);
    // F-297 (03-12-26): the database as this person may see it - restricted properties removed.
    // A null person (a public link) sees no restricted property.
    Task<WikiDatabase?> GetDatabaseForAsync(Guid wikiDatabaseId, string? username, CancellationToken cancellationToken = default);
    Task<IReadOnlySet<string>> HiddenPropertyKeysAsync(Guid wikiDatabaseId, string? username, CancellationToken cancellationToken = default);
    Task<WikiInlineDatabaseSnapshot?> RedactSnapshotAsync(WikiInlineDatabaseSnapshot? snapshot, string? username, CancellationToken cancellationToken = default);
    Task<WikiDatabase> CreateDatabaseAsync(string title, Guid? parentWikiPageId, string performedBy, CancellationToken cancellationToken = default);
    Task<WikiDatabase> CreateDatabaseFromDesignAsync(SentinelDatabaseDesign design, Guid? parentWikiPageId, string performedBy, CancellationToken cancellationToken = default);
    Task<WikiDatabase> DuplicateDatabaseAsync(Guid wikiDatabaseId, string performedBy, CancellationToken cancellationToken = default);
    Task<WikiDatabaseTemplateSnapshot> CreateTemplateSnapshotAsync(Guid wikiDatabaseId, CancellationToken cancellationToken = default);
    Task<WikiDatabase> CreateDatabaseFromTemplateAsync(WikiDatabaseTemplateSnapshot snapshot, Guid? parentWikiPageId, string performedBy, CancellationToken cancellationToken = default);
    Task<WikiDatabase> RenameDatabaseAsync(Guid wikiDatabaseId, string title, string? icon, string performedBy, CancellationToken cancellationToken = default);
    Task<WikiDatabase> SetDatabaseLockAsync(Guid wikiDatabaseId, bool isLocked, string performedBy, CancellationToken cancellationToken = default);

    // Soft-delete: unlike TrashPageAsync, this does not cascade to the database's rows - they
    // stay physically untouched and are simply hidden transitively because the database itself
    // is excluded from normal loads, reappearing automatically when the database is restored.
    Task TrashDatabaseAsync(Guid wikiDatabaseId, string performedBy, CancellationToken cancellationToken = default);
    Task RestoreDatabaseAsync(Guid wikiDatabaseId, string performedBy, CancellationToken cancellationToken = default);
    Task DeleteDatabasePermanentlyAsync(Guid wikiDatabaseId, string performedBy, CancellationToken cancellationToken = default);
    Task ReorderDatabaseAsync(Guid wikiDatabaseId, Guid? newParentWikiPageId, int newSortOrder, string performedBy, CancellationToken cancellationToken = default);

    Task<WikiDatabaseProperty> SavePropertyAsync(Guid wikiDatabaseId, WikiDatabasePropertyEditor editor, string performedBy, CancellationToken cancellationToken = default);
    Task DeletePropertyAsync(Guid wikiDatabaseId, Guid propertyId, string performedBy, CancellationToken cancellationToken = default);

    Task<WikiDatabaseRow> SaveRowAsync(Guid wikiDatabaseId, WikiDatabaseRowEditor editor, string performedBy, CancellationToken cancellationToken = default);

    // Stores an upload for a Files property and returns the value to add to the row (see
    // WikiFileValues). Saving the row itself is a separate SaveRowAsync, as for any other edit.
    Task<string> StorePropertyFileAsync(Guid wikiDatabaseId, Guid propertyId, string fileName, byte[] content, CancellationToken cancellationToken = default);

    // See WikiDatabaseBulkUpdateResult's own comment for why this is best-effort per row
    // rather than all-or-nothing. value is passed through as-is (already the right JSON shape
    // for propertyId's type, e.g. built via WikiPropertyValues.SetText/SetNumber/SetCheckbox on
    // an empty JsonObject and read back) - this method stays property-type-agnostic rather than
    // re-implementing per-type value construction that already exists on the caller's side.
    // F-544 (03-12-26): copies of the given rows (values, page body, icon, cover), each placed in the
    // same parent; computed and automatic values (formula, rollup, unique ID, created/edited) are
    // left for the new row to work out. Returns how many were copied.
    Task<int> DuplicateRowsAsync(Guid wikiDatabaseId, IReadOnlyCollection<Guid> rowIds, string performedBy, CancellationToken cancellationToken = default);
    Task<WikiDatabaseBulkUpdateResult> BulkSetPropertyValueAsync(
        Guid wikiDatabaseId, IReadOnlyList<Guid> rowIds, Guid propertyId, System.Text.Json.Nodes.JsonNode? value,
        string performedBy, CancellationToken cancellationToken = default);
    Task<WikiDatabaseCsvImportResult> ImportCsvAsync(Guid wikiDatabaseId, string csv, string performedBy, CancellationToken cancellationToken = default);
    Task<IReadOnlyList<WikiDatabaseRowTemplate>> ListRowTemplatesAsync(Guid wikiDatabaseId, CancellationToken cancellationToken = default);
    Task<WikiDatabaseRowTemplate> CreateRowTemplateFromRowAsync(Guid wikiDatabaseId, Guid sourceRowId, string name, string performedBy, CancellationToken cancellationToken = default);
    // A template leaves the title empty; `title` names the new row (a board card, a recurring row).
    Task<WikiDatabaseRow> CreateRowFromTemplateAsync(Guid wikiDatabaseId, Guid templateId, Guid? parentRowId, string performedBy, string? title = null, CancellationToken cancellationToken = default);
    Task DeleteRowTemplateAsync(Guid wikiDatabaseId, Guid templateId, CancellationToken cancellationToken = default);

    // Row-level soft-delete, independent of TrashDatabaseAsync - for trashing a single row
    // without trashing the whole database. Reference cleanup (removing this row from other
    // rows' Relation properties) only happens on permanent delete, since trash is reversible.
    Task<IReadOnlyList<WikiDatabaseRow>> ListTrashedRowsAsync(Guid wikiDatabaseId, CancellationToken cancellationToken = default);
    Task TrashRowAsync(Guid wikiDatabaseId, Guid rowId, string performedBy, CancellationToken cancellationToken = default);
    Task RestoreRowAsync(Guid wikiDatabaseId, Guid rowId, string performedBy, CancellationToken cancellationToken = default);
    Task DeleteRowPermanentlyAsync(Guid wikiDatabaseId, Guid rowId, string performedBy, CancellationToken cancellationToken = default);
    Task<WikiInlineDatabaseSnapshot?> GetInlineDatabaseAsync(Guid wikiDatabaseId, CancellationToken cancellationToken = default);
    // A linked database is a live projection of one canonical saved view. It reuses the
    // source rows (edits write through) while applying that view's shared filters and sorts.
    Task<WikiInlineDatabaseSnapshot?> GetLinkedDatabaseAsync(Guid wikiDatabaseId, Guid? viewId, CancellationToken cancellationToken = default);
    Task<WikiInlineDatabaseSnapshot> AddInlineRowAsync(Guid wikiDatabaseId, string performedBy, CancellationToken cancellationToken = default);
    Task<WikiInlineDatabaseSnapshot> AddInlineBoardRowAsync(Guid wikiDatabaseId, Guid groupByPropertyId, string? groupOptionId, string? title, string performedBy, CancellationToken cancellationToken = default);
    Task<WikiInlineDatabaseSnapshot> SaveInlineCellAsync(Guid wikiDatabaseId, Guid rowId, Guid propertyId, string? value, string performedBy, CancellationToken cancellationToken = default);

    // Resolves an AiField property's prompt template against the row's other property
    // values, calls the configured Ollama model, and persists the result - never
    // client-writable via SaveInlineCellAsync (see its own computed-property guard).
    // Throws if Ollama is unavailable, the property isn't an AiField, or it has no
    // prompt/model configured yet.
    Task<WikiInlineDatabaseSnapshot> GenerateAiFieldValueAsync(Guid wikiDatabaseId, Guid rowId, Guid propertyId, string performedBy, CancellationToken cancellationToken = default);
    // "Fill the whole column" (Sentinel item 25): each row's resolved prompt (only empty cells when
    // onlyEmpty), then the generated values written in one go - so the model can run on the
    // user's own computer and the results can be reviewed before anything is saved.
    Task<WikiAiFieldJob> PrepareAiFieldJobAsync(Guid wikiDatabaseId, Guid propertyId, bool onlyEmpty, CancellationToken cancellationToken = default);
    Task<string> GenerateAiFieldTextAsync(string model, string prompt, CancellationToken cancellationToken = default);
    Task<int> WriteAiFieldValuesAsync(Guid wikiDatabaseId, Guid propertyId, IReadOnlyDictionary<Guid, string> values, string performedBy, CancellationToken cancellationToken = default);

    // Board-drag move: reassigns the row's groupByProperty value and renumbers SortOrder
    // among the rows now sharing that value (mirrors WikiService.ReorderPageAsync's
    // reparent-and-renumber shape, scoped by "same group option" instead of "same parent").
    Task MoveRowAsync(Guid wikiDatabaseId, Guid rowId, Guid groupByPropertyId, string? newGroupOptionId, int newSortOrder, string performedBy, CancellationToken cancellationToken = default);

    Task<WikiDatabaseView> SaveViewAsync(Guid wikiDatabaseId, Guid? viewId, string name, string type, WikiDatabaseViewConfig config, string performedBy, CancellationToken cancellationToken = default);
    Task DeleteViewAsync(Guid wikiDatabaseId, Guid viewId, string performedBy, CancellationToken cancellationToken = default);

    // Personal view overrides: a user's own Filters/Sorts/FilterGroup layered on top of a
    // shared WikiDatabaseView without changing what other users see. Every other view setting
    // (grouping, page property order, etc.) always comes from the shared view.
    Task<WikiDatabaseViewConfig?> GetPersonalViewOverrideAsync(Guid viewId, string username, CancellationToken cancellationToken = default);
    Task<WikiDatabaseViewConfig> SavePersonalViewOverrideAsync(Guid viewId, WikiDatabaseViewConfig overrideConfig, string username, CancellationToken cancellationToken = default);
    Task ClearPersonalViewOverrideAsync(Guid viewId, string username, CancellationToken cancellationToken = default);

    // Bounded DB-snapshot history for a row's page body (WikiDatabaseRowRevision), mirroring
    // IWikiService's page history members exactly.
    Task<IReadOnlyList<WikiRevisionView>> GetRowHistoryAsync(Guid rowId, CancellationToken cancellationToken = default);
    Task<string?> GetRowStructuralDiffAsync(Guid rowId, Guid fromRevisionId, Guid toRevisionId, CancellationToken cancellationToken = default);
    Task<WikiDatabaseRow> RevertRowToRevisionAsync(Guid wikiDatabaseId, Guid rowId, Guid revisionId, string performedBy, CancellationToken cancellationToken = default);
}

public sealed record WikiDatabaseCsvImportResult(
    int RowsImported,
    int RowsSkipped,
    int PropertiesCreated,
    IReadOnlyList<string> Warnings);

public static class WikiDatabaseCsvImportLimits
{
    public const int MaxFileBytes = 5 * 1024 * 1024;
    public const int MaxRows = 10_000;
    public const int MaxColumns = 200;
}
