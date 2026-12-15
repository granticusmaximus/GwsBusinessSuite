using System.Text.Json;
using System.Text.Json.Nodes;
using GwsBusinessSuite.Domain.Entities;

namespace GwsBusinessSuite.Application.Wiki;

// Group is only meaningful for a Status property (WikiDatabaseStatusGroups) - Select and
// MultiSelect options simply leave it null.
public sealed record WikiDatabasePropertyOption(string Id, string Label, string Color, string? Group = null);

public sealed record WikiDatabasePropertyConfiguration(
    IReadOnlyList<WikiDatabasePropertyOption> Options,
    string? FormulaExpression,
    Guid? RelatedDatabaseId,
    Guid? ReciprocalPropertyId,
    Guid? RelationPropertyId,
    Guid? RollupPropertyId,
    string? RollupAggregation,
    // Button property only: which Automation workflow a click runs, and the label shown on
    // the button (falls back to the property's own Name when blank).
    Guid? AutomationWorkflowId = null,
    string? ButtonLabel = null,
    // UniqueId property only: optional short prefix shown before the number (e.g. "TASK-42").
    string? UniqueIdPrefix = null,
    // AiField property only: a template referencing other columns via "[Property Name]"
    // (same bracket syntax WikiDatabaseComputation's formula engine already resolves by
    // name) and the Ollama model to call - see WikiDatabaseService.GenerateAiFieldValueAsync.
    string? AiPromptTemplate = null,
    string? AiModel = null,
    // Validation, applies to any property type on save (WikiDatabasePropertyValidation.Validate,
    // called from WikiDatabaseService.SaveRowAsync). All optional/off by default so every
    // existing database keeps behaving exactly as it does today until someone opts in.
    bool IsRequired = false,
    // Number properties only. Either bound can be set alone.
    decimal? MinValue = null,
    decimal? MaxValue = null,
    // Text-shaped properties only (Text/Url/Email/Phone) - a .NET regex the value must match.
    // An invalid pattern is treated as "no pattern" rather than rejecting every value (see
    // WikiDatabasePropertyValidation), so a typo in the pattern can't lock the whole property.
    string? ValidationPattern = null,
    // F-260 (03-12-26): Number properties only - how values show (WikiNumberFormats).
    string? NumberFormat = null,
    // F-297 column permissions (03-12-26): when set, only these people (and the database's owner)
    // see or change this property's values. Empty means everyone who can open the database.
    IReadOnlyList<string>? VisibleTo = null,
    // F-053 property defaults (15-12-26): initial value applied automatically when a new row is
    // created without an explicit value (supports "today", "+Nd"/"-Nd" for Date and "@me" for Person).
    string? DefaultValue = null,
    // F-517 formula-based assignee (15-12-26): Person properties only - a formula expression whose
    // evaluated username(s) assign the row automatically when not manually overridden.
    string? AssigneeFormula = null,
    // F-612 map done state to field & F-611 done time metadata (15-12-26).
    Guid? DoneStatusPropertyId = null,
    Guid? DoneAtPropertyId = null,
    // F-613 derived node title (15-12-26): Title property formula computing blank row titles.
    string? TitleFormula = null)
{
    public static WikiDatabasePropertyConfiguration Empty { get; } = new([], null, null, null, null, null, null);
}

// Verification property value shape - stored as a compact JSON string in the row's scalar
// storage slot for that property (WikiPropertyValues.SetVerification/GetVerification).
public sealed record WikiVerificationState(string Status, string? VerifiedBy, DateTimeOffset? VerifiedAt)
{
    public const string Verified = "verified";
    public const string None = "none";

    public static WikiVerificationState NotVerified { get; } = new(None, null, null);
}

public static class WikiDatabaseRollupAggregations
{
    public const string Count = "count";
    public const string CountValues = "countValues";
    public const string Sum = "sum";
    public const string Average = "average";
    public const string Minimum = "minimum";
    public const string Maximum = "maximum";
    public const string ShowUnique = "showUnique";
    public const string CountEmpty = "countEmpty";
    public const string CountNotEmpty = "countNotEmpty";
    public const string PercentEmpty = "percentEmpty";
    public const string PercentNotEmpty = "percentNotEmpty";
    public const string Median = "median";
    public const string Range = "range";

    public static IReadOnlyList<string> All { get; } =
        [Count, CountValues, Sum, Average, Minimum, Maximum, ShowUnique,
         CountEmpty, CountNotEmpty, PercentEmpty, PercentNotEmpty, Median, Range];
}

public sealed record WikiDatabaseFilter(string PropertyId, string Operator, string Value);

public sealed record WikiDatabaseSort(string PropertyId, string Direction);

// F-261 conditional colouring: a filter-shaped condition and one of WikiRichTextColors.
public sealed record WikiDatabaseColorRule(WikiDatabaseFilter Condition, string Color);

// F-403 (03-12-26): rename-and-move aside, a locked view's set-up is changed only by the database's
// owner (or the app's own actors). Pure, so SaveViewAsync and tests share it.
public static class WikiDatabaseViewLock
{
    public static bool MayChange(WikiDatabaseViewConfig? before, WikiDatabaseViewConfig after, bool isOwner) =>
        isOwner || before is not { IsLocked: true } || (after.IsLocked && WikiDatabaseViewConfigJson.Serialize(before) == WikiDatabaseViewConfigJson.Serialize(after));
}

// A nested AND/OR filter tree, mirroring Notion's filter-group builder. Kept as a separate,
// optional field alongside the legacy flat WikiDatabaseFilter list (rather than replacing it)
// so already-saved views' ConfigJson keeps parsing unchanged - when FilterGroup is null or
// empty, WikiDatabaseViewLogic.ApplyFilters falls back to the flat implicit-AND Filters list.
public sealed record WikiDatabaseFilterGroup(
    string Combinator,
    IReadOnlyList<WikiDatabaseFilter> Conditions,
    IReadOnlyList<WikiDatabaseFilterGroup> Groups)
{
    public const string And = "and";
    public const string Or = "or";

    public static WikiDatabaseFilterGroup Empty { get; } = new(And, [], []);

    public bool IsEmpty => Conditions.Count == 0 && Groups.Count == 0;
}

public static class WikiDatabaseOpenPageModes
{
    public const string SidePeek = "sidePeek";
    public const string CenterPeek = "centerPeek";
    public const string FullPage = "fullPage";

    public static IReadOnlyList<string> All { get; } = [SidePeek, CenterPeek, FullPage];

    public static string Resolve(string? mode, string viewType)
    {
        if (All.Contains(mode, StringComparer.Ordinal))
        {
            return mode!;
        }

        return viewType is WikiDatabaseViewTypes.Gallery or WikiDatabaseViewTypes.Calendar
            ? CenterPeek
            : SidePeek;
    }
}

public sealed record WikiDatabaseViewConfig(
    IReadOnlyList<WikiDatabaseFilter> Filters,
    IReadOnlyList<WikiDatabaseSort> Sorts,
    string? GroupByPropertyId,
    string? OpenPageMode = null,
    IReadOnlyList<string>? PagePropertyOrder = null,
    IReadOnlyList<string>? HiddenPagePropertyIds = null,
    IReadOnlyDictionary<string, string>? Calculations = null,
    WikiDatabaseFilterGroup? FilterGroup = null,
    string? DependencyPropertyId = null,
    // Phase 5.1 - which of WikiDatabaseChartTypes a Chart view renders as; null/unrecognized
    // falls back to Bar (the original, only chart type before this field existed).
    string? ChartType = null,
    // A Board view's second grouping axis (swimlanes) - GroupByPropertyId still supplies the
    // columns. Null/unset keeps today's single-axis board unchanged, and a value equal to
    // GroupByPropertyId is treated as unset (see WikiDatabaseViewLogic.GroupForBoardMatrix) so a
    // property picker doesn't need special-case logic to prevent grouping a board by itself
    // twice. Schemaless like every other view option here - stored in WikiDatabaseView.ConfigJson,
    // not a database column, so adding it needed no migration.
    string? SecondaryGroupByPropertyId = null,
    // Form view only: questions, conditions, required answers and the thank-you message for the
    // view's form, including when it's shared publicly (SentinelPublicForms).
    WikiDatabaseFormSettings? FormSettings = null,
    // Timeline view only: a second Date property read as each row's end, so bars span start to
    // end and can be stretched. GroupByPropertyId stays the start; null keeps one-day markers.
    string? TimelineEndPropertyId = null,
    // F-261 (03-12-26): rows matching a rule take its colour (the first matching rule wins).
    IReadOnlyList<WikiDatabaseColorRule>? ColorRules = null,
    // F-528 / F-529 (03-12-26): a table view without cell borders, or without its New row button.
    bool HideGridlines = false,
    bool HideNewRowButton = false,
    // F-270 / F-081 (03-12-26): table cells wrap long text; the title column stays put while scrolling.
    bool WrapCells = false,
    bool FreezeFirstColumn = false,
    // Workload view: the Number property summed per day (null counts items) and the daily capacity.
    string? EstimatePropertyId = null,
    decimal? WorkloadCapacity = null,
    // Embed view: the address it shows.
    string? EmbedUrl = null,
    // Chart view (F-074 / F-280): the Number property a KPI adds up, the colour set, and "label"
    // to order categories by name instead of size.
    string? ChartValuePropertyId = null,
    string? ChartPaletteName = null,
    string? ChartSort = null,
    // Dashboard view (F-275 / F-276): the person's own widgets; none shows the automatic cards.
    IReadOnlyList<WikiDashboardWidget>? DashboardWidgets = null,
    // F-403 (03-12-26): a locked view's set-up (filters, sorts, grouping, style) changes only by
    // the database's owner; everyone can still narrow it for themselves.
    bool IsLocked = false,
    // F-057 manual collections (15-12-26): when set, the view shows only these curated row ids in
    // this exact order rather than a purely query-driven list.
    IReadOnlyList<Guid>? ManualRowIds = null,
    // F-573 / F-571 (15-12-26): hide metadata chrome or optional automatic dashboard/context widgets.
    bool HideMetadata = false,
    bool HideAutomaticWidgets = false,
    // F-043 card styling, F-055 multi-source database, F-086 Gantt baseline (15-12-26).
    SentinelCardStyle? CardStyle = null,
    IReadOnlyList<Guid>? AdditionalDatabaseIds = null,
    string? BaselineStartPropertyId = null,
    string? BaselineEndPropertyId = null)
{
    public static WikiDatabaseViewConfig Empty { get; } = new([], [], null, null, [], [], new Dictionary<string, string>(), null, null, null, null);
}

public static class WikiDatabaseChartTypes
{
    public const string Bar = "bar";
    public const string Line = "line";
    public const string Donut = "donut";
    // F-074 / F-278 / F-279 (03-12-26): one big number, bars split by a second property, or
    // bars side by side per value of it.
    public const string Number = "number";
    public const string Stacked = "stacked";
    public const string Grouped = "grouped";
}

// F-280 (03-12-26): chart colour sets (all readable on light and dark surfaces).
public static class WikiDatabaseChartPalettes
{
    public static readonly IReadOnlyDictionary<string, IReadOnlyList<string>> All = new Dictionary<string, IReadOnlyList<string>>
    {
        // Slate blue leads since 04-12-26 (the app-wide scheme), with amber second for contrast.
        ["default"] = ["#7fa3d9", "#f59e0b", "#34d399", "#a78bfa", "#fb7185", "#2dd4bf", "#facc15", "#f472b6"],
        ["cool"] = ["#2563eb", "#0891b2", "#059669", "#7c3aed", "#4f46e5", "#0d9488", "#64748b", "#0284c7"],
        ["warm"] = ["#dc2626", "#ea580c", "#d97706", "#ca8a04", "#db2777", "#b45309", "#e11d48", "#f97316"],
        // Okabe-Ito, safe for the common kinds of colour blindness.
        ["accessible"] = ["#e69f00", "#56b4e9", "#009e73", "#f0e442", "#0072b2", "#d55e00", "#cc79a7", "#999999"],
        ["mono"] = ["#1f2937", "#374151", "#4b5563", "#6b7280", "#9ca3af", "#d1d5db", "#111827", "#e5e7eb"]
    };

    public static IReadOnlyList<string> Get(string? name) => name is not null && All.TryGetValue(name, out var palette) ? palette : All["default"];
}

// F-275 / F-276 dashboard widgets (03-12-26): Count (rows, or those where WhereProperty is
// WhereValue), Sum (a Number property) or Breakdown (rows per value of a property).
public sealed record WikiDashboardWidget(string Id, string Kind, string Title, string? PropertyId = null, string? WherePropertyId = null, string? WhereValue = null);

public static class WikiDashboardWidgets
{
    public const string Count = "count";
    public const string Sum = "sum";
    public const string Breakdown = "breakdown";
    public const int MaxWidgets = 24;

    public static WikiDashboardWidget Duplicate(WikiDashboardWidget widget) =>
        widget with { Id = Guid.NewGuid().ToString("N"), Title = $"{widget.Title} (copy)" };

    // Rows the widget counts: all of them, or those whose value for WhereProperty is WhereValue.
    public static IReadOnlyList<WikiDatabaseRow> Rows(WikiDashboardWidget widget, IReadOnlyList<WikiDatabaseRow> rows) =>
        Guid.TryParse(widget.WherePropertyId, out var whereId) && !string.IsNullOrEmpty(widget.WhereValue)
            ? rows.Where(row =>
            {
                var values = WikiPropertyValues.ParseObject(row.PropertyValuesJson);
                return string.Equals(WikiPropertyValues.GetText(values, whereId), widget.WhereValue, StringComparison.OrdinalIgnoreCase)
                    || WikiPropertyValues.GetMultiSelect(values, whereId).Contains(widget.WhereValue, StringComparer.OrdinalIgnoreCase)
                    || (widget.WhereValue == "true" && WikiPropertyValues.GetCheckbox(values, whereId));
            }).ToList()
            : rows;
}

public sealed record WikiDatabaseChartMatrix(IReadOnlyList<string> Categories, IReadOnlyList<string> Series, IReadOnlyList<IReadOnlyList<int>> Counts)
{
    public int Maximum(bool stacked) => Math.Max(1, Counts.Select(row => stacked ? row.Sum() : row.DefaultIfEmpty().Max()).DefaultIfEmpty().Max());
}

public static class WikiDatabasePagePresentation
{
    public static IReadOnlyList<WikiDatabaseProperty> OrderProperties(
        IReadOnlyList<WikiDatabaseProperty> properties,
        WikiDatabaseViewConfig config)
    {
        var explicitOrder = (config.PagePropertyOrder ?? [])
            .Select((propertyId, index) => (propertyId, index))
            .GroupBy(item => item.propertyId, StringComparer.Ordinal)
            .ToDictionary(group => group.Key, group => group.First().index, StringComparer.Ordinal);

        return properties
            .Where(property => property.Type != WikiDatabasePropertyTypes.Title)
            .OrderBy(property => explicitOrder.TryGetValue(property.Id.ToString(), out var index) ? index : int.MaxValue)
            .ThenBy(property => property.SortOrder)
            .ThenBy(property => property.Name, StringComparer.OrdinalIgnoreCase)
            .ToList();
    }

    public static IReadOnlyList<WikiDatabaseProperty> VisibleProperties(
        IReadOnlyList<WikiDatabaseProperty> properties,
        WikiDatabaseViewConfig config)
    {
        var hidden = (config.HiddenPagePropertyIds ?? []).ToHashSet(StringComparer.Ordinal);
        return OrderProperties(properties, config)
            .Where(property => !hidden.Contains(property.Id.ToString()))
            .ToList();
    }
}

public sealed record WikiDatabaseTemplateProperty(
    Guid Id,
    string Name,
    string Type,
    int SortOrder,
    string ConfigJson);

public sealed record WikiDatabaseTemplateRow(
    Guid Id,
    int SortOrder,
    string PropertyValuesJson,
    string BlocksJson);

public sealed record WikiDatabaseTemplateView(
    Guid Id,
    string Name,
    string Type,
    int SortOrder,
    string ConfigJson);

public sealed record WikiDatabaseTemplateSnapshot(
    string Title,
    string? Icon,
    IReadOnlyList<WikiDatabaseTemplateProperty> Properties,
    IReadOnlyList<WikiDatabaseTemplateRow> Rows,
    IReadOnlyList<WikiDatabaseTemplateView> Views)
{
    public Guid? SourceDatabaseId { get; init; }
}

public static class WikiDatabaseViewConfigJson
{
    public static WikiDatabaseViewConfig Parse(string configJson)
    {
        if (string.IsNullOrWhiteSpace(configJson))
        {
            return WikiDatabaseViewConfig.Empty;
        }

        try
        {
            var parsed = JsonSerializer.Deserialize<WikiDatabaseViewConfig>(configJson, WikiPropertyValues.Options);
            return parsed is null
                ? WikiDatabaseViewConfig.Empty
                : new WikiDatabaseViewConfig(
                    parsed.Filters ?? [],
                    parsed.Sorts ?? [],
                    parsed.GroupByPropertyId,
                    parsed.OpenPageMode,
                    parsed.PagePropertyOrder ?? [],
                    parsed.HiddenPagePropertyIds ?? [],
                    parsed.Calculations ?? new Dictionary<string, string>(),
                    parsed.FilterGroup,
                    parsed.DependencyPropertyId,
                    parsed.ChartType,
                    parsed.SecondaryGroupByPropertyId,
                    parsed.FormSettings,
                    parsed.TimelineEndPropertyId,
                    parsed.ColorRules,
                    parsed.HideGridlines,
                    parsed.HideNewRowButton,
                    parsed.WrapCells,
                    parsed.FreezeFirstColumn,
                    parsed.EstimatePropertyId,
                    parsed.WorkloadCapacity,
                    parsed.EmbedUrl,
                    parsed.ChartValuePropertyId,
                    parsed.ChartPaletteName,
                    parsed.ChartSort,
                    parsed.DashboardWidgets,
                    parsed.IsLocked,
                    parsed.ManualRowIds,
                    parsed.HideMetadata,
                    parsed.HideAutomaticWidgets,
                    parsed.CardStyle,
                    parsed.AdditionalDatabaseIds,
                    parsed.BaselineStartPropertyId,
                    parsed.BaselineEndPropertyId);
        }
        catch (JsonException) { return WikiDatabaseViewConfig.Empty; }
    }

    public static string Serialize(WikiDatabaseViewConfig config) => JsonSerializer.Serialize(config, WikiPropertyValues.Options);
}

public sealed class WikiDatabasePropertyEditor
{
    public Guid? Id { get; set; }
    public string Name { get; set; } = string.Empty;
    public string Type { get; set; } = WikiDatabasePropertyTypes.Text;
    public IReadOnlyList<WikiDatabasePropertyOption> Options { get; set; } = [];
    public string? FormulaExpression { get; set; }
    public Guid? RelatedDatabaseId { get; set; }
    public Guid? ReciprocalPropertyId { get; set; }
    // Null preserves the current reciprocal setting; true creates/updates the paired
    // property; false removes both sides of the pairing. This command flag is not persisted.
    public bool? ReciprocalRelationEnabled { get; set; }
    public string? ReciprocalPropertyName { get; set; }
    public Guid? RelationPropertyId { get; set; }
    public Guid? RollupPropertyId { get; set; }
    public string? RollupAggregation { get; set; }
    public Guid? AutomationWorkflowId { get; set; }
    public string? ButtonLabel { get; set; }
    public string? UniqueIdPrefix { get; set; }
    public string? AiPromptTemplate { get; set; }
    public string? AiModel { get; set; }
    public bool IsRequired { get; set; }
    public decimal? MinValue { get; set; }
    public decimal? MaxValue { get; set; }
    public string? ValidationPattern { get; set; }
    public string? NumberFormat { get; set; }
    public IReadOnlyList<string>? VisibleTo { get; set; }
    public string? DefaultValue { get; set; }
    public string? AssigneeFormula { get; set; }
    public Guid? DoneStatusPropertyId { get; set; }
    public Guid? DoneAtPropertyId { get; set; }
    public string? TitleFormula { get; set; }
}

public sealed class WikiDatabaseRowEditor
{
    public Guid? Id { get; set; }
    // Unlike the nullable page-content fields below, null is an explicit value here: it makes
    // the row a root item. Callers editing an existing child must therefore carry its current
    // ParentRowId forward unless they deliberately want to promote it.
    public Guid? ParentRowId { get; set; }
    // Null means preserve the existing page body during a property-only edit.
    public string? BlocksJson { get; set; }
    // Same null-preserves convention as BlocksJson above - a property-only save (e.g.
    // AddInlineRowAsync's blank editor) should not clobber an already-set icon/cover.
    public string? Icon { get; set; }
    public string? CoverImageUrl { get; set; }
    // Keyed by property id (as string) - value shape matches WikiPropertyValues' per-type
    // getters/setters (string/decimal/bool/string[]/ISO-8601 date string).
    public Dictionary<string, JsonNode?> Values { get; set; } = new();
    // A save that only carries the page (body, icon, cover): the row's stored property values are
    // kept and Values is ignored. The row page (SentinelDatabaseRowPage) shows properties but never
    // edits them, yet its autosave used to resend the values it loaded on open - reverting any
    // property changed meanwhile (a table cell, a board drag, the board's card drawer).
    public bool KeepPropertyValues { get; set; }
    // Silent background autosave (SentinelDatabaseRowPage) sets this false so a debounced
    // save-per-keystroke-burst doesn't spam history the way an explicit "Save page" click
    // should. Defaults true so every other caller (property-only edits, tests, the explicit
    // save button) keeps today's "content save = new version" behavior unchanged.
    public bool CreateRevisionCheckpoint { get; set; } = true;
    // Optimistic-concurrency check against WikiDatabaseRow.ConcurrencyVersion, same
    // opt-in-by-nonzero-value convention as WikiPageEditorModel.ExpectedContentVersion. Left at
    // the default 0 (skip the check) by every caller except SentinelDatabaseRowPage's own
    // BlocksJson body editor - property-only/inline-cell edits and internal/automated callers
    // (rollup propagation, automation tool actions) never set this, so their existing behavior
    // is unchanged. Only checked when BlocksJson is actually being saved (non-null) - that's the
    // one editing surface two admins could realistically collide on for the same row.
    public long ExpectedVersion { get; set; }
}

// Reads/writes a WikiDatabaseRow.PropertyValuesJson object, one typed accessor pair per
// WikiDatabasePropertyTypes value. Callers always know a value's property Type before
// reading it (they're iterating WikiDatabaseProperty rows), so these don't defensively
// guard against reading the wrong CLR type for what's actually stored - same "trust
// internal data" stance the rest of this codebase takes for self-authored JSON.
public static class WikiPropertyValues
{
    public static JsonSerializerOptions Options { get; } = new() { PropertyNamingPolicy = JsonNamingPolicy.CamelCase };

    public static JsonObject ParseObject(string propertyValuesJson)
    {
        if (string.IsNullOrWhiteSpace(propertyValuesJson))
        {
            return new JsonObject();
        }

        try { return JsonNode.Parse(propertyValuesJson)?.AsObject() ?? new JsonObject(); }
        catch (JsonException) { return new JsonObject(); }
    }

    public static string Serialize(JsonObject values) => values.ToJsonString(Options);

    public static string? GetText(JsonObject values, Guid propertyId) =>
        values.TryGetPropertyValue(propertyId.ToString(), out var node) ? node?.GetValue<string>() : null;

    public static void SetText(JsonObject values, Guid propertyId, string? value) => values[propertyId.ToString()] = value;

    public static decimal? GetNumber(JsonObject values, Guid propertyId) =>
        values.TryGetPropertyValue(propertyId.ToString(), out var node) && node is not null ? node.GetValue<decimal>() : null;

    public static void SetNumber(JsonObject values, Guid propertyId, decimal? value) => values[propertyId.ToString()] = value;

    public static bool GetCheckbox(JsonObject values, Guid propertyId) =>
        values.TryGetPropertyValue(propertyId.ToString(), out var node) && node is not null && node.GetValue<bool>();

    public static void SetCheckbox(JsonObject values, Guid propertyId, bool value) => values[propertyId.ToString()] = value;

    public static DateTimeOffset? GetDate(JsonObject values, Guid propertyId) =>
        values.TryGetPropertyValue(propertyId.ToString(), out var node) && node is not null
            && DateTimeOffset.TryParse(node.GetValue<string>(), out var date)
            ? date
            : null;

    public static void SetDate(JsonObject values, Guid propertyId, DateTimeOffset? value) =>
        values[propertyId.ToString()] = value?.ToString("O");

    public static WikiVerificationState GetVerification(JsonObject values, Guid propertyId)
    {
        if (!values.TryGetPropertyValue(propertyId.ToString(), out var node) || node is null)
        {
            return WikiVerificationState.NotVerified;
        }
        try
        {
            return JsonSerializer.Deserialize<WikiVerificationState>(node.GetValue<string>(), Options) ?? WikiVerificationState.NotVerified;
        }
        catch (JsonException) { return WikiVerificationState.NotVerified; }
    }

    public static void SetVerification(JsonObject values, Guid propertyId, WikiVerificationState state) =>
        values[propertyId.ToString()] = JsonSerializer.Serialize(state, Options);

    public static IReadOnlyList<string> GetMultiSelect(JsonObject values, Guid propertyId) =>
        values.TryGetPropertyValue(propertyId.ToString(), out var node) && node is JsonArray array
            ? array.Select(item => item?.GetValue<string>() ?? string.Empty).ToList()
            : [];

    public static void SetMultiSelect(JsonObject values, Guid propertyId, IReadOnlyList<string> optionIds) =>
        values[propertyId.ToString()] = new JsonArray(optionIds.Select(id => (JsonNode)id).ToArray());

    // A single-line rendering of a value, used for Board cards / table cells outside of
    // edit mode. CreatedTime reads the row's own CreatedAt rather than PropertyValuesJson.
    public static string GetDisplayText(WikiDatabaseProperty property, JsonObject values, DateTimeOffset rowCreatedAt) =>
        GetDisplayText(property, values, rowCreatedAt, null, null, null);

    public static string GetDisplayText(
        WikiDatabaseProperty property,
        JsonObject values,
        DateTimeOffset rowCreatedAt,
        DateTimeOffset? rowUpdatedAt,
        string? rowCreatedBy,
        string? rowUpdatedBy) =>
        property.Type switch
        {
            WikiDatabasePropertyTypes.CreatedTime => rowCreatedAt.ToLocalTime().ToString("dd-MM-yy"),
            WikiDatabasePropertyTypes.LastEditedTime => (rowUpdatedAt ?? rowCreatedAt).ToLocalTime().ToString("dd-MM-yy"),
            WikiDatabasePropertyTypes.CreatedBy => rowCreatedBy ?? string.Empty,
            WikiDatabasePropertyTypes.LastEditedBy => rowUpdatedBy ?? rowCreatedBy ?? string.Empty,
            WikiDatabasePropertyTypes.Checkbox => GetCheckbox(values, property.Id) ? "✓" : string.Empty,
            WikiDatabasePropertyTypes.Number => GetNumber(values, property.Id) is { } number
                ? WikiNumberFormats.Format(number, WikiDatabasePropertyConfig.Parse(property).NumberFormat)
                : string.Empty,
            WikiDatabasePropertyTypes.Date => GetDate(values, property.Id)?.ToLocalTime().ToString("dd-MM-yy") ?? string.Empty,
            // Uploaded files show by name rather than as their stored "sentinel-file:..." reference.
            WikiDatabasePropertyTypes.Files =>
                string.Join(", ", GetMultiSelect(values, property.Id).Select(value => WikiFileValues.Parse(value)?.FileName ?? value)),
            WikiDatabasePropertyTypes.MultiSelect or WikiDatabasePropertyTypes.Person or WikiDatabasePropertyTypes.Relation =>
                string.Join(", ", WikiDatabasePropertyConfig.GetOptions(property).Count > 0
                    ? ResolveOptionLabels(property, GetMultiSelect(values, property.Id))
                    : GetMultiSelect(values, property.Id)),
            WikiDatabasePropertyTypes.Select or WikiDatabasePropertyTypes.Status => GetText(values, property.Id) is { } optionId
                ? ResolveOptionLabels(property, [optionId]).FirstOrDefault() ?? string.Empty
                : string.Empty,
            WikiDatabasePropertyTypes.Formula or WikiDatabasePropertyTypes.Rollup => GetComputedDisplayText(values, property.Id),
            WikiDatabasePropertyTypes.Button => string.IsNullOrWhiteSpace(WikiDatabasePropertyConfig.Parse(property).ButtonLabel)
                ? property.Name
                : WikiDatabasePropertyConfig.Parse(property).ButtonLabel!,
            WikiDatabasePropertyTypes.UniqueId => GetNumber(values, property.Id) is { } uniqueIdNumber
                ? $"{WikiDatabasePropertyConfig.Parse(property).UniqueIdPrefix}{uniqueIdNumber:0}"
                : string.Empty,
            WikiDatabasePropertyTypes.Verification => GetVerification(values, property.Id) is { Status: WikiVerificationState.Verified } verified
                ? $"✓ Verified{(string.IsNullOrWhiteSpace(verified.VerifiedBy) ? "" : $" by {verified.VerifiedBy}")}"
                : "Not verified",
            _ => GetText(values, property.Id) ?? string.Empty
        };

    public static object? GetComputedValue(JsonObject values, Guid propertyId)
    {
        if (!values.TryGetPropertyValue(propertyId.ToString(), out var node) || node is not JsonValue value)
        {
            return null;
        }

        if (value.TryGetValue<decimal>(out var number)) return number;
        if (value.TryGetValue<bool>(out var boolean)) return boolean;
        if (value.TryGetValue<string>(out var text)) return text;
        return value.ToJsonString();
    }

    private static string GetComputedDisplayText(JsonObject values, Guid propertyId) =>
        GetComputedValue(values, propertyId) switch
        {
            null => string.Empty,
            bool boolean => boolean ? "True" : "False",
            decimal number => number.ToString("0.############################", System.Globalization.CultureInfo.InvariantCulture),
            object value => value.ToString() ?? string.Empty
        };

    private static IReadOnlyList<string> ResolveOptionLabels(WikiDatabaseProperty property, IReadOnlyList<string> optionIds)
    {
        var options = WikiDatabasePropertyConfig.GetOptions(property).ToDictionary(o => o.Id);
        return optionIds.Select(id => options.TryGetValue(id, out var option) ? option.Label : id).ToList();
    }
}

public static class WikiDatabasePropertyConfig
{
    public static WikiDatabasePropertyConfiguration Parse(WikiDatabaseProperty property) => Parse(property.ConfigJson);

    public static WikiDatabasePropertyConfiguration Parse(string configJson)
    {
        if (string.IsNullOrWhiteSpace(configJson))
        {
            return WikiDatabasePropertyConfiguration.Empty;
        }

        try
        {
            var parsed = JsonSerializer.Deserialize<PropertyConfigDto>(configJson, WikiPropertyValues.Options);
            return parsed is null
                ? WikiDatabasePropertyConfiguration.Empty
                : new WikiDatabasePropertyConfiguration(
                    parsed.Options ?? [], parsed.FormulaExpression, parsed.RelatedDatabaseId,
                    parsed.ReciprocalPropertyId, parsed.RelationPropertyId,
                    parsed.RollupPropertyId, parsed.RollupAggregation,
                    parsed.AutomationWorkflowId, parsed.ButtonLabel, parsed.UniqueIdPrefix,
                    parsed.AiPromptTemplate, parsed.AiModel,
                    parsed.IsRequired, parsed.MinValue, parsed.MaxValue, parsed.ValidationPattern, parsed.NumberFormat, parsed.VisibleTo,
                    parsed.DefaultValue, parsed.AssigneeFormula,
                    parsed.DoneStatusPropertyId, parsed.DoneAtPropertyId, parsed.TitleFormula);
        }
        catch (JsonException) { return WikiDatabasePropertyConfiguration.Empty; }
    }

    public static IReadOnlyList<WikiDatabasePropertyOption> GetOptions(WikiDatabaseProperty property)
        => Parse(property).Options;

    public static string Serialize(IReadOnlyList<WikiDatabasePropertyOption> options) =>
        Serialize(new WikiDatabasePropertyConfiguration(options, null, null, null, null, null, null));

    public static string Serialize(WikiDatabasePropertyConfiguration configuration) =>
        JsonSerializer.Serialize(new PropertyConfigDto(
            configuration.Options,
            configuration.FormulaExpression,
            configuration.RelatedDatabaseId,
            configuration.ReciprocalPropertyId,
            configuration.RelationPropertyId,
            configuration.RollupPropertyId,
            configuration.RollupAggregation,
            configuration.AutomationWorkflowId,
            configuration.ButtonLabel,
            configuration.UniqueIdPrefix,
            configuration.AiPromptTemplate,
            configuration.AiModel,
            configuration.IsRequired,
            configuration.MinValue,
            configuration.MaxValue,
            configuration.ValidationPattern,
            configuration.NumberFormat,
            configuration.VisibleTo is { Count: > 0 } visibleTo ? visibleTo : null,
            string.IsNullOrWhiteSpace(configuration.DefaultValue) ? null : configuration.DefaultValue.Trim(),
            string.IsNullOrWhiteSpace(configuration.AssigneeFormula) ? null : configuration.AssigneeFormula.Trim(),
            configuration.DoneStatusPropertyId,
            configuration.DoneAtPropertyId,
            string.IsNullOrWhiteSpace(configuration.TitleFormula) ? null : configuration.TitleFormula.Trim()), WikiPropertyValues.Options);

    private sealed record PropertyConfigDto(
        IReadOnlyList<WikiDatabasePropertyOption>? Options,
        string? FormulaExpression = null,
        Guid? RelatedDatabaseId = null,
        Guid? ReciprocalPropertyId = null,
        Guid? RelationPropertyId = null,
        Guid? RollupPropertyId = null,
        string? RollupAggregation = null,
        Guid? AutomationWorkflowId = null,
        string? ButtonLabel = null,
        string? UniqueIdPrefix = null,
        string? AiPromptTemplate = null,
        string? AiModel = null,
        bool IsRequired = false,
        decimal? MinValue = null,
        decimal? MaxValue = null,
        string? ValidationPattern = null,
        string? NumberFormat = null,
        IReadOnlyList<string>? VisibleTo = null,
        string? DefaultValue = null,
        string? AssigneeFormula = null,
        Guid? DoneStatusPropertyId = null,
        Guid? DoneAtPropertyId = null,
        string? TitleFormula = null);
}

// F-053 property defaults (15-12-26): fills blank writable properties on new rows from each
// property's DefaultValue configuration before validation runs.
public static class WikiDatabasePropertyDefaults
{
    public static readonly HashSet<string> EligibleTypes =
    [
        WikiDatabasePropertyTypes.Text, WikiDatabasePropertyTypes.Number, WikiDatabasePropertyTypes.Checkbox,
        WikiDatabasePropertyTypes.Select, WikiDatabasePropertyTypes.Status, WikiDatabasePropertyTypes.MultiSelect,
        WikiDatabasePropertyTypes.Date, WikiDatabasePropertyTypes.Url, WikiDatabasePropertyTypes.Email,
        WikiDatabasePropertyTypes.Phone, WikiDatabasePropertyTypes.Person
    ];

    public static void ApplyDefaults(
        IReadOnlyList<WikiDatabaseProperty> properties,
        JsonObject values,
        string performedBy,
        DateTimeOffset now)
    {
        foreach (var property in properties)
        {
            if (!EligibleTypes.Contains(property.Type)) continue;
            var config = WikiDatabasePropertyConfig.Parse(property);
            if (string.IsNullOrWhiteSpace(config.DefaultValue)) continue;
            if (!IsBlank(values, property.Id)) continue;

            var raw = config.DefaultValue.Trim();
            switch (property.Type)
            {
                case WikiDatabasePropertyTypes.Text:
                case WikiDatabasePropertyTypes.Url:
                case WikiDatabasePropertyTypes.Email:
                case WikiDatabasePropertyTypes.Phone:
                    WikiPropertyValues.SetText(values, property.Id, raw);
                    break;
                case WikiDatabasePropertyTypes.Number:
                    if (decimal.TryParse(raw, System.Globalization.NumberStyles.Number, System.Globalization.CultureInfo.InvariantCulture, out var num))
                        WikiPropertyValues.SetNumber(values, property.Id, num);
                    break;
                case WikiDatabasePropertyTypes.Checkbox:
                    if (bool.TryParse(raw, out var flag))
                        WikiPropertyValues.SetCheckbox(values, property.Id, flag);
                    break;
                case WikiDatabasePropertyTypes.Select:
                case WikiDatabasePropertyTypes.Status:
                {
                    var match = config.Options.FirstOrDefault(o =>
                        string.Equals(o.Id, raw, StringComparison.OrdinalIgnoreCase)
                        || string.Equals(o.Label, raw, StringComparison.OrdinalIgnoreCase));
                    WikiPropertyValues.SetText(values, property.Id, match?.Id ?? raw);
                    break;
                }
                case WikiDatabasePropertyTypes.MultiSelect:
                {
                    var picks = raw.Split(',', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries)
                        .Select(token => config.Options.FirstOrDefault(o =>
                            string.Equals(o.Id, token, StringComparison.OrdinalIgnoreCase)
                            || string.Equals(o.Label, token, StringComparison.OrdinalIgnoreCase))?.Id ?? token)
                        .Distinct(StringComparer.OrdinalIgnoreCase)
                        .ToList();
                    if (picks.Count > 0) WikiPropertyValues.SetMultiSelect(values, property.Id, picks);
                    break;
                }
                case WikiDatabasePropertyTypes.Person:
                {
                    var people = raw.Split(',', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries)
                        .Select(token => token.Equals("@me", StringComparison.OrdinalIgnoreCase) ? performedBy : token)
                        .Where(name => !string.IsNullOrWhiteSpace(name))
                        .Distinct(StringComparer.OrdinalIgnoreCase)
                        .ToList();
                    if (people.Count > 0) WikiPropertyValues.SetMultiSelect(values, property.Id, people);
                    break;
                }
                case WikiDatabasePropertyTypes.Date:
                {
                    var resolved = ResolveDateDefault(raw, now);
                    if (resolved is not null) WikiPropertyValues.SetText(values, property.Id, resolved);
                    break;
                }
            }
        }
    }

    private static string? ResolveDateDefault(string raw, DateTimeOffset now)
    {
        if (raw.Equals("today", StringComparison.OrdinalIgnoreCase) || raw.Equals("now", StringComparison.OrdinalIgnoreCase))
            return now.ToString("yyyy-MM-dd", System.Globalization.CultureInfo.InvariantCulture);

        if ((raw.StartsWith('+') || raw.StartsWith('-')) && raw.EndsWith("d", StringComparison.OrdinalIgnoreCase)
            && int.TryParse(raw[..^1], System.Globalization.NumberStyles.Integer, System.Globalization.CultureInfo.InvariantCulture, out var deltaDays))
        {
            return now.AddDays(deltaDays).ToString("yyyy-MM-dd", System.Globalization.CultureInfo.InvariantCulture);
        }

        if (DateOnly.TryParse(raw, System.Globalization.CultureInfo.InvariantCulture, System.Globalization.DateTimeStyles.None, out var date))
            return date.ToString("yyyy-MM-dd", System.Globalization.CultureInfo.InvariantCulture);

        return null;
    }

    private static bool IsBlank(JsonObject values, Guid propertyId)
    {
        if (!values.TryGetPropertyValue(propertyId.ToString(), out var node) || node is null) return true;
        if (node is JsonArray array) return array.Count == 0;
        if (node is JsonValue value && value.TryGetValue<string>(out var text)) return string.IsNullOrWhiteSpace(text);
        return false;
    }
}

// F-057 manual collections (15-12-26): explicit curated row lists in user-chosen order.
public static class WikiDatabaseManualCollections
{
    public static IReadOnlyList<WikiDatabaseRow> Apply(
        IReadOnlyList<WikiDatabaseRow> rows,
        WikiDatabaseViewConfig config)
    {
        if (config.ManualRowIds is not { Count: > 0 } manualIds)
            return rows;

        var byId = rows.ToDictionary(row => row.Id);
        var curated = new List<WikiDatabaseRow>(manualIds.Count);
        var seen = new HashSet<Guid>();
        foreach (var id in manualIds)
        {
            if (seen.Add(id) && byId.TryGetValue(id, out var row))
                curated.Add(row);
        }
        return curated;
    }

    public static WikiDatabaseViewConfig AddRow(WikiDatabaseViewConfig config, Guid rowId)
    {
        var list = (config.ManualRowIds ?? []).ToList();
        if (!list.Contains(rowId)) list.Add(rowId);
        return config with { ManualRowIds = list };
    }

    public static WikiDatabaseViewConfig RemoveRow(WikiDatabaseViewConfig config, Guid rowId)
    {
        var list = (config.ManualRowIds ?? []).Where(id => id != rowId).ToList();
        return config with { ManualRowIds = list.Count == 0 ? null : list };
    }

    public static WikiDatabaseViewConfig MoveRow(WikiDatabaseViewConfig config, Guid rowId, int offset)
    {
        var list = (config.ManualRowIds ?? []).ToList();
        var index = list.IndexOf(rowId);
        var target = index + offset;
        if (index < 0 || target < 0 || target >= list.Count) return config;
        (list[index], list[target]) = (list[target], list[index]);
        return config with { ManualRowIds = list };
    }
}

// F-297 column permissions (03-12-26): what a person may see of a database. Restricted properties
// (WikiDatabasePropertyConfiguration.VisibleTo) and their values are taken out of what reaches
// anyone not listed, and changes they send to those properties are dropped. The database owner
// always sees everything; a null person (a public link) sees no restricted property.
public static class WikiDatabaseColumnAccess
{
    public static IReadOnlyList<string> VisibleTo(WikiDatabaseProperty property) =>
        WikiDatabasePropertyConfig.Parse(property).VisibleTo ?? [];

    public static bool CanSee(WikiDatabaseProperty property, string? username, string? owner)
    {
        var allowed = VisibleTo(property);
        if (allowed.Count == 0) return true;
        if (string.IsNullOrWhiteSpace(username)) return false;
        return string.Equals(username, owner, StringComparison.OrdinalIgnoreCase) || allowed.Contains(username, StringComparer.OrdinalIgnoreCase);
    }

    // The ids of the properties this person can't see.
    public static HashSet<string> Hidden(IEnumerable<WikiDatabaseProperty> properties, string? username, string? owner) =>
        properties.Where(property => !CanSee(property, username, owner)).Select(property => property.Id.ToString()).ToHashSet(StringComparer.OrdinalIgnoreCase);

    // Redacts a database loaded without tracking (it is changed in place and returned).
    public static WikiDatabase Redact(WikiDatabase database, string? username, string? owner)
    {
        var hidden = Hidden(database.Properties, username, owner);
        if (hidden.Count == 0) return database;
        database.Properties = database.Properties.Where(property => !hidden.Contains(property.Id.ToString())).ToList();
        foreach (var row in database.Rows) row.PropertyValuesJson = Strip(row.PropertyValuesJson, hidden);
        return database;
    }

    public static WikiInlineDatabaseSnapshot Redact(WikiInlineDatabaseSnapshot snapshot, IReadOnlySet<string> hidden)
    {
        if (hidden.Count == 0) return snapshot;
        return snapshot with
        {
            Properties = snapshot.Properties.Where(property => !hidden.Contains(property.Id.ToString())).ToList(),
            Rows = snapshot.Rows.Select(row => row with { Cells = row.Cells.Where(cell => !hidden.Contains(cell.PropertyId.ToString())).ToList() }).ToList()
        };
    }

    public static string Strip(string propertyValuesJson, IReadOnlySet<string> hidden)
    {
        if (hidden.Count == 0) return propertyValuesJson;
        var values = WikiPropertyValues.ParseObject(propertyValuesJson);
        foreach (var key in values.Select(pair => pair.Key).Where(hidden.Contains).ToList()) values.Remove(key);
        return values.ToJsonString();
    }
}

// F-260 number formats (03-12-26). Written out by hand, never through a culture's currency
// format: CI and the container run with the invariant culture, where "C" prints "¤".
public static class WikiNumberFormats
{
    public const string Plain = "number";
    public const string Commas = "commas";
    public const string Percent = "percent";
    public const string Dollar = "dollar";
    public const string Euro = "euro";
    public const string Pound = "pound";
    public const string Yen = "yen";

    public static readonly IReadOnlyList<(string Key, string Label)> All =
    [
        (Plain, "Number"), (Commas, "Number with commas"), (Percent, "Percent"),
        (Dollar, "US dollar"), (Euro, "Euro"), (Pound, "Pound"), (Yen, "Yen")
    ];

    public static bool IsKnown(string? format) => format is not null && All.Any(item => item.Key == format);

    public static string Format(decimal value, string? format)
    {
        var invariant = System.Globalization.CultureInfo.InvariantCulture;
        string Money(string symbol, string pattern) =>
            (value < 0 ? "-" : string.Empty) + symbol + Math.Abs(value).ToString(pattern, invariant);
        return format switch
        {
            Commas => value.ToString("#,##0.##########", invariant),
            Percent => value.ToString("0.##", invariant) + "%",
            Dollar => Money("$", "#,##0.00"),
            Euro => Money("€", "#,##0.00"),
            Pound => Money("£", "#,##0.00"),
            Yen => Money("¥", "#,##0"),
            _ => value.ToString(invariant)
        };
    }
}

// Property-level validation (Required, Number min/max, a regex pattern for text-shaped
// properties), applied on every row save (WikiDatabaseService.SaveRowAsync). Pure and DB-free,
// same split as WikiDatabaseViewLogic - takes an already-loaded property list and the row's
// already-resolved values, returns human-readable error strings rather than throwing itself,
// so the caller decides how failures are reported (currently: joined into one
// InvalidOperationException, surfaced to the editor's ErrorMessage banner).
public static class WikiDatabasePropertyValidation
{
    // Every type whose value a user could never "leave blank" by choice, or that isn't
    // user-writable at all - a Required check on a Formula/Rollup/Button/etc. would be a
    // config error that has nothing to do with what the person filling out the row did.
    // Public for the same reason PatternEligibleTypes is - the property editor UI hides the
    // Required checkbox for these types rather than showing a control that would silently do
    // nothing, and it should read this list rather than keep its own copy.
    public static readonly HashSet<string> NotRequirable =
    [
        WikiDatabasePropertyTypes.Title, WikiDatabasePropertyTypes.Formula, WikiDatabasePropertyTypes.Rollup,
        WikiDatabasePropertyTypes.CreatedTime, WikiDatabasePropertyTypes.LastEditedTime,
        WikiDatabasePropertyTypes.LastEditedBy, WikiDatabasePropertyTypes.CreatedBy,
        WikiDatabasePropertyTypes.Button, WikiDatabasePropertyTypes.UniqueId, WikiDatabasePropertyTypes.AiField
    ];

    // Text-shaped: the property types ValidationPattern is offered for and actually checked
    // against. A pattern configured on any other type is ignored, same "typo can't lock the
    // property" tolerance as an invalid pattern itself gets. Public so WikiDatabaseService's
    // SavePropertyAsync can gate what it writes to ConfigJson against the exact same set,
    // rather than keeping a second list here and there to drift out of sync.
    public static readonly HashSet<string> PatternEligibleTypes =
    [
        WikiDatabasePropertyTypes.Text, WikiDatabasePropertyTypes.Url,
        WikiDatabasePropertyTypes.Email, WikiDatabasePropertyTypes.Phone
    ];

    public static IReadOnlyList<string> Validate(IReadOnlyList<WikiDatabaseProperty> properties, JsonObject values)
    {
        var errors = new List<string>();
        foreach (var property in properties)
        {
            var config = WikiDatabasePropertyConfig.Parse(property);
            var isBlank = IsBlank(values, property.Id);

            if (config.IsRequired && !NotRequirable.Contains(property.Type) && isBlank)
            {
                errors.Add($"{property.Name} is required.");
                // Min/max/pattern on a value that isn't there yet would just restate
                // "required" in a more confusing way - one error per property per save.
                continue;
            }

            if (isBlank)
            {
                continue;
            }

            if (property.Type == WikiDatabasePropertyTypes.Number
                && (config.MinValue is not null || config.MaxValue is not null))
            {
                var number = WikiPropertyValues.GetNumber(values, property.Id);
                if (number is { } value)
                {
                    if (config.MinValue is { } min && value < min)
                    {
                        errors.Add($"{property.Name} must be at least {min}.");
                    }
                    else if (config.MaxValue is { } max && value > max)
                    {
                        errors.Add($"{property.Name} must be at most {max}.");
                    }
                }
            }

            if (PatternEligibleTypes.Contains(property.Type) && !string.IsNullOrWhiteSpace(config.ValidationPattern))
            {
                var text = WikiPropertyValues.GetText(values, property.Id);
                // null (not false) means "pattern doesn't compile" - treated as "don't reject
                // this value" (see ValidationPattern's own comment), so only an explicit false
                // (a valid pattern that genuinely didn't match) is an error.
                if (text is not null && TryMatch(config.ValidationPattern, text) == false)
                {
                    errors.Add($"{property.Name} doesn't match the required format.");
                }
            }
        }
        return errors;
    }

    private static bool IsBlank(JsonObject values, Guid propertyId)
    {
        if (!values.TryGetPropertyValue(propertyId.ToString(), out var node) || node is null)
        {
            return true;
        }

        return node switch
        {
            JsonArray array => array.Count == 0,
            JsonValue value when value.TryGetValue<string>(out var text) => string.IsNullOrWhiteSpace(text),
            _ => false
        };
    }

    // null means "the pattern itself doesn't compile" - a config typo must not turn into
    // every save failing, so an invalid pattern is treated the same as no pattern at all
    // (see ValidationPattern's own comment).
    private static bool? TryMatch(string pattern, string text)
    {
        try { return System.Text.RegularExpressions.Regex.IsMatch(text, pattern); }
        catch (ArgumentException) { return null; }
    }
}

// Pure, DB-free filter/sort/group logic over an already-loaded row list - same split as
// WikiBlockHtmlRenderer vs. WikiService: this is the unit-testable half, WikiDatabaseService
// owns loading rows from the database.
public static class WikiDatabaseViewLogic
{
    public static IReadOnlyList<WikiDatabaseRow> ApplyFilters(
        IReadOnlyList<WikiDatabaseRow> rows,
        IReadOnlyList<WikiDatabaseProperty> properties,
        IReadOnlyList<WikiDatabaseFilter> filters,
        WikiDatabaseFilterGroup? filterGroup = null)
    {
        var propertiesById = properties.ToDictionary(p => p.Id);

        if (filterGroup is { IsEmpty: false } group)
        {
            return rows.Where(row => MatchesGroup(row, propertiesById, group)).ToList();
        }

        if (filters.Count == 0)
        {
            return rows;
        }

        return rows.Where(row => filters.All(filter => MatchesFilter(row, propertiesById, filter))).ToList();
    }

    private static bool MatchesGroup(WikiDatabaseRow row, IReadOnlyDictionary<Guid, WikiDatabaseProperty> propertiesById, WikiDatabaseFilterGroup group)
    {
        var results = group.Conditions.Select(condition => MatchesFilter(row, propertiesById, condition))
            .Concat(group.Groups.Select(nested => MatchesGroup(row, propertiesById, nested)));
        return group.Combinator == WikiDatabaseFilterGroup.Or ? results.Any(matched => matched) : results.All(matched => matched);
    }

    // F-268 quick filters and F-434 Me mode (03-12-26): a person's own narrowing of a view, never
    // saved to it. Picks are property -> option id (select, status, multi-select), "true"/"false"
    // (checkbox) or a username (person). Me keeps rows that name the person in any Person
    // property, or, in a database with none, the rows they created.
    public static IReadOnlyList<WikiDatabaseRow> ApplyQuickFilters(IReadOnlyList<WikiDatabaseRow> rows, IReadOnlyList<WikiDatabaseProperty> properties,
        IReadOnlyDictionary<Guid, string> picks, string? me)
    {
        var byId = properties.ToDictionary(property => property.Id);
        var people = properties.Where(property => property.Type == WikiDatabasePropertyTypes.Person).Select(property => property.Id).ToList();
        return rows.Where(row =>
        {
            var values = WikiPropertyValues.ParseObject(row.PropertyValuesJson);
            foreach (var (propertyId, pick) in picks)
            {
                if (string.IsNullOrEmpty(pick) || !byId.TryGetValue(propertyId, out var property)) continue;
                var matches = property.Type switch
                {
                    WikiDatabasePropertyTypes.Select or WikiDatabasePropertyTypes.Status => string.Equals(WikiPropertyValues.GetText(values, propertyId), pick, StringComparison.Ordinal),
                    WikiDatabasePropertyTypes.MultiSelect => WikiPropertyValues.GetMultiSelect(values, propertyId).Contains(pick, StringComparer.Ordinal),
                    WikiDatabasePropertyTypes.Person => WikiPropertyValues.GetMultiSelect(values, propertyId).Contains(pick, StringComparer.OrdinalIgnoreCase),
                    WikiDatabasePropertyTypes.Checkbox => WikiPropertyValues.GetCheckbox(values, propertyId) == (pick == "true"),
                    _ => true
                };
                if (!matches) return false;
            }
            if (string.IsNullOrWhiteSpace(me)) return true;
            return people.Count > 0
                ? people.Any(id => WikiPropertyValues.GetMultiSelect(values, id).Contains(me, StringComparer.OrdinalIgnoreCase))
                : string.Equals(row.CreatedBy, me, StringComparison.OrdinalIgnoreCase);
        }).ToList();
    }

    // F-146 database search (03-12-26): rows whose shown values (any property) contain every word.
    public static IReadOnlyList<WikiDatabaseRow> ApplySearch(IReadOnlyList<WikiDatabaseRow> rows, IReadOnlyList<WikiDatabaseProperty> properties, string? query)
    {
        var words = (query ?? string.Empty).Split(' ', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries);
        if (words.Length == 0) return rows;
        return rows.Where(row =>
        {
            var values = WikiPropertyValues.ParseObject(row.PropertyValuesJson);
            var text = string.Join(' ', properties.Select(property => property.Type == WikiDatabasePropertyTypes.Select || property.Type == WikiDatabasePropertyTypes.Status || property.Type == WikiDatabasePropertyTypes.MultiSelect
                ? string.Join(' ', WikiDatabasePropertyConfig.GetOptions(property)
                    .Where(option => WikiPropertyValues.GetText(values, property.Id) == option.Id || WikiPropertyValues.GetMultiSelect(values, property.Id).Contains(option.Id)).Select(option => option.Label))
                : WikiPropertyValues.GetDisplayText(property, values, row.CreatedAt, row.UpdatedAt, row.CreatedBy, row.UpdatedBy)));
            return words.All(word => text.Contains(word, StringComparison.OrdinalIgnoreCase));
        }).ToList();
    }

    public static bool IsQuickFilterable(WikiDatabaseProperty property) => property.Type is WikiDatabasePropertyTypes.Select
        or WikiDatabasePropertyTypes.Status or WikiDatabasePropertyTypes.MultiSelect or WikiDatabasePropertyTypes.Person or WikiDatabasePropertyTypes.Checkbox;

    // F-261: the colour of the first rule this row matches, or null. A rule whose property is gone
    // or whose colour isn't one Sentinel knows is skipped rather than colouring every row.
    public static string? RowColor(WikiDatabaseRow row, IReadOnlyList<WikiDatabaseProperty> properties, IReadOnlyList<WikiDatabaseColorRule>? rules)
    {
        if (rules is null || rules.Count == 0) return null;
        var byId = properties.ToDictionary(property => property.Id);
        foreach (var rule in rules)
        {
            if (!WikiRichTextColors.TryNormalize(rule.Color, out var color)) continue;
            if (!Guid.TryParse(rule.Condition.PropertyId, out var id) || !byId.ContainsKey(id)) continue;
            if (MatchesFilter(row, byId, rule.Condition)) return color;
        }
        return null;
    }

    private static bool MatchesFilter(WikiDatabaseRow row, IReadOnlyDictionary<Guid, WikiDatabaseProperty> propertiesById, WikiDatabaseFilter filter)
    {
        if (!Guid.TryParse(filter.PropertyId, out var propertyId) || !propertiesById.TryGetValue(propertyId, out var property))
        {
            return true;
        }

        var values = WikiPropertyValues.ParseObject(row.PropertyValuesJson);
        return property.Type switch
        {
            WikiDatabasePropertyTypes.Text or WikiDatabasePropertyTypes.Title or WikiDatabasePropertyTypes.Url => filter.Operator switch
            {
                "equals" => string.Equals(WikiPropertyValues.GetText(values, propertyId), filter.Value, StringComparison.OrdinalIgnoreCase),
                "contains" => (WikiPropertyValues.GetText(values, propertyId) ?? string.Empty).Contains(filter.Value, StringComparison.OrdinalIgnoreCase),
                _ => true
            },
            WikiDatabasePropertyTypes.Number => WikiPropertyValues.GetNumber(values, propertyId) is { } number && decimal.TryParse(filter.Value, out var target)
                ? filter.Operator switch
                {
                    "equals" => number == target,
                    "greaterThan" => number > target,
                    "lessThan" => number < target,
                    _ => true
                }
                : false,
            WikiDatabasePropertyTypes.Select or WikiDatabasePropertyTypes.Status =>
                string.Equals(WikiPropertyValues.GetText(values, propertyId), filter.Value, StringComparison.Ordinal),
            WikiDatabasePropertyTypes.Checkbox => WikiPropertyValues.GetCheckbox(values, propertyId) == (filter.Operator == "isChecked"),
            WikiDatabasePropertyTypes.Date => WikiPropertyValues.GetDate(values, propertyId) is { } date && DateTimeOffset.TryParse(filter.Value, out var targetDate)
                ? filter.Operator switch
                {
                    "before" => date < targetDate,
                    "after" => date > targetDate,
                    "equals" => date.Date == targetDate.Date,
                    _ => true
                }
                : false,
            WikiDatabasePropertyTypes.Formula or WikiDatabasePropertyTypes.Rollup =>
                MatchesComputedFilter(WikiPropertyValues.GetComputedValue(values, propertyId), filter),
            _ => true
        };
    }

    private static bool MatchesComputedFilter(object? value, WikiDatabaseFilter filter) => value switch
    {
        decimal number when decimal.TryParse(filter.Value, out var target) => filter.Operator switch
        {
            "equals" => number == target,
            "greaterThan" => number > target,
            "lessThan" => number < target,
            _ => true
        },
        bool boolean => filter.Operator switch
        {
            "isChecked" => boolean,
            "isNotChecked" => !boolean,
            "equals" => bool.TryParse(filter.Value, out var target) && boolean == target,
            _ => true
        },
        string text => filter.Operator switch
        {
            "equals" => string.Equals(text, filter.Value, StringComparison.OrdinalIgnoreCase),
            "contains" => text.Contains(filter.Value, StringComparison.OrdinalIgnoreCase),
            _ => true
        },
        _ => false
    };

    public static IReadOnlyList<WikiDatabaseRow> ApplySort(
        IReadOnlyList<WikiDatabaseRow> rows,
        IReadOnlyList<WikiDatabaseProperty> properties,
        IReadOnlyList<WikiDatabaseSort> sorts)
    {
        if (sorts.Count == 0)
        {
            return rows.OrderBy(row => row.SortOrder).ToList();
        }

        var propertiesById = properties.ToDictionary(p => p.Id);
        IOrderedEnumerable<WikiDatabaseRow>? ordered = null;
        foreach (var sort in sorts)
        {
            if (!Guid.TryParse(sort.PropertyId, out var propertyId) || !propertiesById.TryGetValue(propertyId, out var property))
            {
                continue;
            }

            WikiDatabaseSortValue KeySelector(WikiDatabaseRow row)
            {
                var values = WikiPropertyValues.ParseObject(row.PropertyValuesJson);
                var value = property.Type switch
                {
                    WikiDatabasePropertyTypes.Number => (object?)WikiPropertyValues.GetNumber(values, propertyId),
                    WikiDatabasePropertyTypes.Date => WikiPropertyValues.GetDate(values, propertyId),
                    WikiDatabasePropertyTypes.Checkbox => WikiPropertyValues.GetCheckbox(values, propertyId),
                    WikiDatabasePropertyTypes.CreatedTime => row.CreatedAt,
                    WikiDatabasePropertyTypes.Formula or WikiDatabasePropertyTypes.Rollup => WikiPropertyValues.GetComputedValue(values, propertyId),
                    _ => WikiPropertyValues.GetText(values, propertyId)
                };
                return WikiDatabaseSortValue.From(value);
            }

            var descending = sort.Direction == "descending";
            ordered = ordered is null
                ? (descending ? rows.OrderByDescending(KeySelector) : rows.OrderBy(KeySelector))
                : (descending ? ordered.ThenByDescending(KeySelector) : ordered.ThenBy(KeySelector));
        }

        return ordered?.ToList() ?? rows.OrderBy(row => row.SortOrder).ToList();
    }

    private readonly record struct WikiDatabaseSortValue(int TypeOrder, decimal Number, long Ticks, string Text)
        : IComparable<WikiDatabaseSortValue>
    {
        public static WikiDatabaseSortValue From(object? value) => value switch
        {
            decimal number => new(1, number, 0, string.Empty),
            bool boolean => new(2, boolean ? 1 : 0, 0, string.Empty),
            DateTimeOffset date => new(3, 0, date.UtcTicks, string.Empty),
            null => new(0, 0, 0, string.Empty),
            _ => new(4, 0, 0, value.ToString() ?? string.Empty)
        };

        public int CompareTo(WikiDatabaseSortValue other)
        {
            var typeComparison = TypeOrder.CompareTo(other.TypeOrder);
            if (typeComparison != 0) return typeComparison;
            return TypeOrder switch
            {
                1 or 2 => Number.CompareTo(other.Number),
                3 => Ticks.CompareTo(other.Ticks),
                _ => string.Compare(Text, other.Text, StringComparison.OrdinalIgnoreCase)
            };
        }
    }

    public static IReadOnlyList<WikiDatabaseBoardGroup> GroupForBoard(
        IReadOnlyList<WikiDatabaseRow> rows,
        WikiDatabaseProperty groupByProperty)
    {
        var options = BoardColumnOrder(groupByProperty);
        var byOption = rows
            .Select(row => (Row: row, OptionId: WikiPropertyValues.GetText(WikiPropertyValues.ParseObject(row.PropertyValuesJson), groupByProperty.Id) ?? string.Empty))
            .ToLookup(entry => entry.OptionId);

        var groups = options
            .Select(option => new WikiDatabaseBoardGroup(
                option.Id,
                option.Label,
                byOption[option.Id].Select(entry => entry.Row).OrderBy(row => row.SortOrder).ToList()))
            .ToList();

        groups.Add(new WikiDatabaseBoardGroup(
            string.Empty,
            "No status",
            byOption[string.Empty].Select(entry => entry.Row).OrderBy(row => row.SortOrder).ToList()));

        return groups;
    }

    // The properties a Board can group by (columns or swimlanes).
    public static bool CanGroupBoard(WikiDatabaseProperty property) =>
        property.Type is WikiDatabasePropertyTypes.Select or WikiDatabasePropertyTypes.Status;

    // A Status board reads left to right through its groups (To-do, In progress, Complete) - the
    // order the work flows - keeping each group's own option order; Select keeps its option order.
    private static IReadOnlyList<WikiDatabasePropertyOption> BoardColumnOrder(WikiDatabaseProperty property)
    {
        var options = WikiDatabasePropertyConfig.GetOptions(property);
        if (property.Type != WikiDatabasePropertyTypes.Status) return options;
        return options
            .Select((option, index) => (Option: option, Index: index))
            .OrderBy(entry => entry.Option.Group is { } group && WikiDatabaseStatusGroups.All.Contains(group)
                ? WikiDatabaseStatusGroups.All.ToList().IndexOf(group)
                : WikiDatabaseStatusGroups.All.Count)
            .ThenBy(entry => entry.Index)
            .Select(entry => entry.Option)
            .ToList();
    }

    // A Board view with a second grouping property becomes a swimlane matrix: the same column
    // set GroupForBoard already computes (one row of columns per secondary-property option, plus
    // "No status"), each holding only the rows that also match that swimlane. Every swimlane
    // shares an identical, identically-ordered set of column ids/labels - built once via
    // GroupForBoard(rows, primaryProperty) so the UI can render one shared header row and then
    // zip each swimlane's own Columns against it by index without a second lookup.
    public static WikiDatabaseBoardMatrix GroupForBoardMatrix(
        IReadOnlyList<WikiDatabaseRow> rows,
        WikiDatabaseProperty primaryProperty,
        WikiDatabaseProperty secondaryProperty)
    {
        var columnHeaders = GroupForBoard(rows, primaryProperty)
            .Select(group => new WikiDatabaseBoardGroup(group.OptionId, group.Label, []))
            .ToList();

        var secondaryOptions = BoardColumnOrder(secondaryProperty);
        var bySecondaryOption = rows
            .Select(row => (
                Row: row,
                SecondaryOptionId: WikiPropertyValues.GetText(WikiPropertyValues.ParseObject(row.PropertyValuesJson), secondaryProperty.Id) ?? string.Empty))
            .ToLookup(entry => entry.SecondaryOptionId);

        WikiDatabaseBoardMatrixRow BuildSwimlane(string secondaryOptionId, string secondaryLabel)
        {
            var laneRows = bySecondaryOption[secondaryOptionId].Select(entry => entry.Row).ToList();
            var columns = GroupForBoard(laneRows, primaryProperty);
            return new WikiDatabaseBoardMatrixRow(secondaryOptionId, secondaryLabel, columns);
        }

        var swimlanes = secondaryOptions.Select(option => BuildSwimlane(option.Id, option.Label)).ToList();
        swimlanes.Add(BuildSwimlane(string.Empty, "No status"));

        return new WikiDatabaseBoardMatrix(columnHeaders, swimlanes);
    }

    public static WikiDatabaseCalendarMonth BuildCalendarMonth(
        IReadOnlyList<WikiDatabaseRow> rows,
        WikiDatabaseProperty dateProperty,
        DateOnly month)
    {
        if (dateProperty.Type != WikiDatabasePropertyTypes.Date)
        {
            throw new ArgumentException("Calendar views require a Date property.", nameof(dateProperty));
        }

        var firstOfMonth = new DateOnly(month.Year, month.Month, 1);
        var leadingDays = (int)firstOfMonth.DayOfWeek;
        var gridStart = firstOfMonth.AddDays(-leadingDays);
        var datedRows = rows
            .Select(row => (
                Row: row,
                Date: WikiPropertyValues.GetDate(WikiPropertyValues.ParseObject(row.PropertyValuesJson), dateProperty.Id)))
            .ToList();
        var rowsByDate = datedRows
            .Where(item => item.Date.HasValue)
            .ToLookup(item => DateOnly.FromDateTime(item.Date!.Value.ToLocalTime().DateTime), item => item.Row);
        var days = Enumerable.Range(0, 42)
            .Select(offset =>
            {
                var date = gridStart.AddDays(offset);
                return new WikiDatabaseCalendarDay(
                    date,
                    date.Month == firstOfMonth.Month,
                    rowsByDate[date].ToList());
            })
            .ToList();
        var undated = datedRows
            .Where(item => !item.Date.HasValue)
            .Select(item => item.Row)
            .ToList();

        return new WikiDatabaseCalendarMonth(firstOfMonth, days, undated);
    }

    // F-574..F-577 (03-12-26): a calendar that isn't a month - a week (Sunday first, like the month
    // grid), three days or one day, from `start`.
    public static IReadOnlyList<WikiDatabaseCalendarDay> BuildCalendarRange(IReadOnlyList<WikiDatabaseRow> rows, WikiDatabaseProperty dateProperty, DateOnly start, int days)
    {
        var rowsByDate = rows
            .Select(row => (Row: row, Date: WikiPropertyValues.GetDate(WikiPropertyValues.ParseObject(row.PropertyValuesJson), dateProperty.Id)))
            .Where(item => item.Date.HasValue)
            .ToLookup(item => DateOnly.FromDateTime(item.Date!.Value.ToLocalTime().DateTime), item => item.Row);
        return Enumerable.Range(0, Math.Clamp(days, 1, 7)).Select(offset => start.AddDays(offset))
            .Select(date => new WikiDatabaseCalendarDay(date, true, rowsByDate[date].ToList()))
            .ToList();
    }

    public static DateOnly CalendarRangeStart(DateOnly anchor, string mode) =>
        mode == WikiDatabaseCalendarModes.Week ? anchor.AddDays(-(int)anchor.DayOfWeek) : anchor;

    public static IReadOnlyList<WikiDatabaseTimelineGroup> BuildTimeline(
        IReadOnlyList<WikiDatabaseRow> rows,
        WikiDatabaseProperty dateProperty)
    {
        if (dateProperty.Type != WikiDatabasePropertyTypes.Date)
        {
            throw new ArgumentException("Timeline views require a Date property.", nameof(dateProperty));
        }

        return rows
            .Select(row => (Row: row, Date: WikiPropertyValues.GetDate(
                WikiPropertyValues.ParseObject(row.PropertyValuesJson), dateProperty.Id)))
            .GroupBy(item => item.Date is { } date
                ? new DateOnly?(DateOnly.FromDateTime(date.ToLocalTime().DateTime))
                : null)
            .OrderBy(group => group.Key is null)
            .ThenBy(group => group.Key)
            .Select(group => new WikiDatabaseTimelineGroup(
                group.Key,
                group.Select(item => item.Row).ToList()))
            .ToList();
    }

    public static WikiDatabaseTimelineSchedule BuildTimelineSchedule(
        IReadOnlyList<WikiDatabaseRow> rows,
        WikiDatabaseProperty dateProperty,
        WikiDatabaseProperty? dependencyProperty = null,
        WikiDatabaseProperty? endProperty = null)
    {
        if (dateProperty.Type != WikiDatabasePropertyTypes.Date)
        {
            throw new ArgumentException("Timeline views require a Date property.", nameof(dateProperty));
        }
        if (endProperty is not null && endProperty.Type != WikiDatabasePropertyTypes.Date)
        {
            throw new ArgumentException("A Timeline's end must be a Date property.", nameof(endProperty));
        }
        if (dependencyProperty is not null && dependencyProperty.Type != WikiDatabasePropertyTypes.Relation)
        {
            throw new ArgumentException("Timeline dependencies require a Relation property.", nameof(dependencyProperty));
        }

        var items = rows
            .Select(row =>
            {
                var values = WikiPropertyValues.ParseObject(row.PropertyValuesJson);
                var date = WikiPropertyValues.GetDate(values, dateProperty.Id) is { } storedDate
                    ? new DateOnly?(DateOnly.FromDateTime(storedDate.ToLocalTime().DateTime))
                    : null;
                var end = endProperty is not null && date is { } start && WikiPropertyValues.GetDate(values, endProperty.Id) is { } storedEnd
                    && DateOnly.FromDateTime(storedEnd.ToLocalTime().DateTime) is var endDate && endDate >= start
                        ? new DateOnly?(endDate)
                        : null;
                IReadOnlyList<Guid> dependencies = dependencyProperty is null
                    ? Array.Empty<Guid>()
                    : WikiPropertyValues.GetMultiSelect(values, dependencyProperty.Id)
                        .Select(value => Guid.TryParse(value, out var rowId) ? new Guid?(rowId) : null)
                        .Where(rowId => rowId.HasValue)
                        .Select(rowId => rowId!.Value)
                        .Distinct()
                        .ToList();
                return new WikiDatabaseTimelineItem(row, date, dependencies, end);
            })
            .OrderBy(item => item.Date is null)
            .ThenBy(item => item.Date)
            .ThenBy(item => item.Row.SortOrder)
            .ToList();
        var datedItems = items.Where(item => item.Date.HasValue).ToList();

        return new WikiDatabaseTimelineSchedule(
            datedItems.FirstOrDefault()?.Date,
            datedItems.Count == 0 ? null : datedItems.Max(item => item.EndDate ?? item.Date),
            datedItems,
            items.Where(item => item.Date is null).ToList());
    }

    // F-426 mind map view (03-12-26): the database in the middle; a branch per option of the group
    // property (when there is one, plus one for rows without a value), then each row, with its
    // sub-items under it.
    public static WikiDatabaseMindNode BuildMindMap(string databaseTitle, IReadOnlyList<WikiDatabaseRow> rows, WikiDatabaseProperty titleProperty, WikiDatabaseProperty? groupProperty)
    {
        var ids = rows.Select(row => row.Id).ToHashSet();
        var children = rows.Where(row => row.ParentRowId is { } parent && ids.Contains(parent)).ToLookup(row => row.ParentRowId!.Value);
        WikiDatabaseMindNode Node(WikiDatabaseRow row, HashSet<Guid> path)
        {
            var title = WikiPropertyValues.GetText(WikiPropertyValues.ParseObject(row.PropertyValuesJson), titleProperty.Id);
            var kids = path.Add(row.Id) ? children[row.Id].Select(child => Node(child, path)).ToList() : [];
            path.Remove(row.Id);
            return new WikiDatabaseMindNode(row.Id, string.IsNullOrWhiteSpace(title) ? "Untitled" : title, null, kids);
        }
        var roots = rows.Where(row => row.ParentRowId is null || !ids.Contains(row.ParentRowId.Value)).ToList();
        if (groupProperty is null)
            return new WikiDatabaseMindNode(null, databaseTitle, null, roots.Select(row => Node(row, [])).ToList());
        var options = WikiDatabasePropertyConfig.GetOptions(groupProperty);
        var byOption = roots.ToLookup(row => WikiPropertyValues.GetText(WikiPropertyValues.ParseObject(row.PropertyValuesJson), groupProperty.Id) ?? string.Empty);
        var branches = options.Select(option => new WikiDatabaseMindNode(null, option.Label, option.Color, byOption[option.Id].Select(row => Node(row, [])).ToList())).ToList();
        var none = byOption.Where(group => options.All(option => option.Id != group.Key)).SelectMany(group => group).ToList();
        if (none.Count > 0) branches.Add(new WikiDatabaseMindNode(null, $"No {groupProperty.Name}", null, none.Select(row => Node(row, [])).ToList()));
        return new WikiDatabaseMindNode(null, databaseTitle, null, branches);
    }

    // F-427..F-429 workload (03-12-26): for each person named in the Person property, their items
    // on each day from `from` (an item spans its start to end date), and the estimate summed per
    // day (each item counts 1 without an estimate property). Over capacity is flagged.
    public static WikiDatabaseWorkload BuildWorkload(IReadOnlyList<WikiDatabaseRow> rows, WikiDatabaseProperty personProperty, WikiDatabaseProperty dateProperty,
        WikiDatabaseProperty? endProperty, WikiDatabaseProperty? estimateProperty, DateOnly from, int days, decimal? capacity)
    {
        var dayList = Enumerable.Range(0, Math.Clamp(days, 1, 62)).Select(from.AddDays).ToList();
        var load = new Dictionary<string, Dictionary<DateOnly, (int Count, decimal Points)>>(StringComparer.OrdinalIgnoreCase);
        var unassigned = 0;
        foreach (var row in rows)
        {
            var values = WikiPropertyValues.ParseObject(row.PropertyValuesJson);
            if (WikiPropertyValues.GetDate(values, dateProperty.Id) is not { } startValue) continue;
            var start = DateOnly.FromDateTime(startValue.UtcDateTime);
            var end = endProperty is not null && WikiPropertyValues.GetDate(values, endProperty.Id) is { } endValue && DateOnly.FromDateTime(endValue.UtcDateTime) >= start
                ? DateOnly.FromDateTime(endValue.UtcDateTime) : start;
            var points = estimateProperty is null ? 1m : WikiPropertyValues.GetNumber(values, estimateProperty.Id) ?? 0m;
            var spanDays = end.DayNumber - start.DayNumber + 1;
            var people = WikiPropertyValues.GetMultiSelect(values, personProperty.Id).Where(name => !string.IsNullOrWhiteSpace(name)).ToList();
            if (people.Count == 0) { unassigned++; continue; }
            foreach (var person in people)
            {
                if (!load.TryGetValue(person, out var byDay)) load[person] = byDay = [];
                foreach (var day in dayList.Where(day => day >= start && day <= end))
                {
                    var (count, sum) = byDay.GetValueOrDefault(day);
                    // An estimate spread over several days counts a share on each.
                    byDay[day] = (count + 1, sum + points / spanDays);
                }
            }
        }
        var people2 = load.OrderBy(pair => pair.Key, StringComparer.OrdinalIgnoreCase)
            .Select(pair => new WikiDatabaseWorkloadPerson(pair.Key, dayList.Select(day =>
            {
                var (count, sum) = pair.Value.GetValueOrDefault(day);
                return new WikiDatabaseWorkloadCell(day, count, Math.Round(sum, 2), capacity is { } limit && sum > limit);
            }).ToList()))
            .ToList();
        return new WikiDatabaseWorkload(dayList, people2, unassigned);
    }

    // F-424 hourly timeline (03-12-26): one day's items by time of day, in the viewer's time zone.
    // A date picked without a time (stored at midnight UTC) is an all-day item. An item running
    // past midnight is cut to the part on this day; one without an end lasts an hour.
    public static IReadOnlyList<WikiDatabaseHourlyItem> BuildHourlySchedule(
        IReadOnlyList<WikiDatabaseRow> rows, WikiDatabaseProperty dateProperty, WikiDatabaseProperty? endProperty, DateOnly day, TimeZoneInfo zone)
    {
        var result = new List<WikiDatabaseHourlyItem>();
        foreach (var row in rows)
        {
            var values = WikiPropertyValues.ParseObject(row.PropertyValuesJson);
            if (WikiPropertyValues.GetDate(values, dateProperty.Id) is not { } start) continue;
            var end = endProperty is null ? null : WikiPropertyValues.GetDate(values, endProperty.Id);
            var allDay = start.UtcDateTime.TimeOfDay == TimeSpan.Zero && (end is null || end.Value.UtcDateTime.TimeOfDay == TimeSpan.Zero);
            if (allDay)
            {
                var first = DateOnly.FromDateTime(start.UtcDateTime);
                var last = end is { } e ? DateOnly.FromDateTime(e.UtcDateTime) : first;
                if (day >= first && day <= (last < first ? first : last)) result.Add(new WikiDatabaseHourlyItem(row, 0, 24 * 60, true));
                continue;
            }
            var localStart = TimeZoneInfo.ConvertTime(start, zone);
            var localEnd = end is { } endValue && endValue > start ? TimeZoneInfo.ConvertTime(endValue, zone) : localStart.AddHours(1);
            var dayStart = new DateTimeOffset(day.ToDateTime(TimeOnly.MinValue), zone.GetUtcOffset(day.ToDateTime(TimeOnly.MinValue)));
            var dayEnd = dayStart.AddDays(1);
            if (localEnd <= dayStart || localStart >= dayEnd) continue;
            var from = localStart < dayStart ? 0 : (int)(localStart - dayStart).TotalMinutes;
            var to = localEnd > dayEnd ? 24 * 60 : (int)Math.Ceiling((localEnd - dayStart).TotalMinutes);
            result.Add(new WikiDatabaseHourlyItem(row, from, Math.Max(to, from + 15), false));
        }
        return result.OrderBy(item => !item.AllDay).ThenBy(item => item.StartMinute).ThenBy(item => item.Row.SortOrder).ToList();
    }

    // F-104 milestones (03-12-26): a row with a ticked Checkbox property called "Milestone".
    public static bool IsMilestone(WikiDatabaseRow row, IEnumerable<WikiDatabaseProperty> properties) =>
        properties.FirstOrDefault(property => property.Type == WikiDatabasePropertyTypes.Checkbox
            && string.Equals(property.Name.Trim(), "Milestone", StringComparison.OrdinalIgnoreCase)) is { } milestone
        && WikiPropertyValues.GetCheckbox(WikiPropertyValues.ParseObject(row.PropertyValuesJson), milestone.Id);

    // F-420 critical path and F-421 slack (03-12-26), from the schedule's own dates. Slack is how
    // many days an item can finish later without pushing back anything that waits on it, or the
    // end of the whole plan; items with none are on the critical path. Only meaningful when the
    // timeline has dependencies; a dependency loop (refused on save) just gives zero.
    public static IReadOnlyDictionary<Guid, WikiDatabaseTimelineFloat> TimelineFloat(WikiDatabaseTimelineSchedule schedule)
    {
        var items = schedule.DatedItems.ToDictionary(item => item.Row.Id);
        if (items.Count == 0 || items.Values.All(item => item.DependsOnRowIds.Count == 0)) return new Dictionary<Guid, WikiDatabaseTimelineFloat>();
        var finish = items.ToDictionary(pair => pair.Key, pair => pair.Value.EndDate ?? pair.Value.Date!.Value);
        var planEnd = finish.Values.Max();
        var successors = items.Values
            .SelectMany(item => item.DependsOnRowIds.Where(items.ContainsKey).Select(dependency => (dependency, successor: item.Row.Id)))
            .ToLookup(pair => pair.dependency, pair => pair.successor);
        var latestFinish = new Dictionary<Guid, DateOnly>();
        DateOnly LatestFinish(Guid id, HashSet<Guid> path)
        {
            if (latestFinish.TryGetValue(id, out var known)) return known;
            if (!path.Add(id)) return finish[id];
            var latest = planEnd;
            foreach (var successor in successors[id])
            {
                // A successor can start no earlier than the day after this finishes; it may itself
                // have room to slip, which this item inherits.
                var successorSlack = LatestFinish(successor, path).DayNumber - finish[successor].DayNumber;
                var limit = items[successor].Date!.Value.AddDays(successorSlack - 1);
                if (limit < latest) latest = limit;
            }
            path.Remove(id);
            latestFinish[id] = latest;
            return latest;
        }
        return items.Keys.ToDictionary(id => id, id =>
        {
            var slack = Math.Max(0, LatestFinish(id, []).DayNumber - finish[id].DayNumber);
            return new WikiDatabaseTimelineFloat(slack, slack == 0);
        });
    }

    public static void EnsureAcyclicTimelineDependencies(
        Guid changedRowId,
        IReadOnlyDictionary<Guid, IReadOnlyList<Guid>> dependenciesByRow)
    {
        var visiting = new HashSet<Guid>();
        var visited = new HashSet<Guid>();

        void Visit(Guid rowId)
        {
            if (!visiting.Add(rowId))
            {
                throw new InvalidOperationException("Timeline dependencies cannot contain a cycle.");
            }
            if (visited.Contains(rowId))
            {
                visiting.Remove(rowId);
                return;
            }

            if (dependenciesByRow.TryGetValue(rowId, out var dependencies))
            {
                foreach (var dependencyRowId in dependencies)
                {
                    Visit(dependencyRowId);
                }
            }

            visiting.Remove(rowId);
            visited.Add(rowId);
        }

        Visit(changedRowId);
    }

    public static IReadOnlyList<WikiDatabaseChartBucket> BuildChart(
        IReadOnlyList<WikiDatabaseRow> rows,
        WikiDatabaseProperty property)
    {
        var configuredOptions = WikiDatabasePropertyConfig.GetOptions(property);
        var labels = configuredOptions.ToDictionary(option => option.Id, option => option.Label);
        var buckets = rows
            .SelectMany(row => property.Type == WikiDatabasePropertyTypes.MultiSelect
                ? WikiPropertyValues.GetMultiSelect(WikiPropertyValues.ParseObject(row.PropertyValuesJson), property.Id)
                : [WikiPropertyValues.GetDisplayText(property, WikiPropertyValues.ParseObject(row.PropertyValuesJson), row.CreatedAt)])
            .Select(value => labels.GetValueOrDefault(value, value))
            .Select(value => string.IsNullOrWhiteSpace(value) ? "Empty" : value)
            .GroupBy(value => value, StringComparer.OrdinalIgnoreCase)
            .Select(group => new WikiDatabaseChartBucket(group.Key, group.Count()))
            .OrderByDescending(bucket => bucket.Count)
            .ThenBy(bucket => bucket.Label, StringComparer.OrdinalIgnoreCase)
            .ToList();

        return buckets;
    }

    // The labels a row counts under for a property (several for a multi-select), "Empty" for none.
    public static IReadOnlyList<string> ChartLabels(WikiDatabaseRow row, WikiDatabaseProperty property)
    {
        var labels = WikiDatabasePropertyConfig.GetOptions(property).ToDictionary(option => option.Id, option => option.Label);
        var values = WikiPropertyValues.ParseObject(row.PropertyValuesJson);
        IEnumerable<string> raw = property.Type == WikiDatabasePropertyTypes.MultiSelect
            ? WikiPropertyValues.GetMultiSelect(values, property.Id)
            : [WikiPropertyValues.GetDisplayText(property, values, row.CreatedAt)];
        var result = raw.Select(value => labels.GetValueOrDefault(value, value)).Select(value => string.IsNullOrWhiteSpace(value) ? "Empty" : value).Distinct(StringComparer.OrdinalIgnoreCase).ToList();
        return result.Count == 0 ? ["Empty"] : result;
    }

    // F-278 / F-279: counts by category (the group property) and series (the second property).
    public static WikiDatabaseChartMatrix BuildChartMatrix(IReadOnlyList<WikiDatabaseRow> rows, WikiDatabaseProperty groupProperty, WikiDatabaseProperty seriesProperty, bool sortByLabel = false)
    {
        var pairs = rows.SelectMany(row => ChartLabels(row, groupProperty).SelectMany(category => ChartLabels(row, seriesProperty).Select(series => (category, series)))).ToList();
        var categories = pairs.GroupBy(pair => pair.category, StringComparer.OrdinalIgnoreCase)
            .OrderBy(group => sortByLabel ? 0 : -group.Count()).ThenBy(group => group.Key, StringComparer.OrdinalIgnoreCase).Select(group => group.Key).ToList();
        var series = pairs.GroupBy(pair => pair.series, StringComparer.OrdinalIgnoreCase)
            .OrderByDescending(group => group.Count()).ThenBy(group => group.Key, StringComparer.OrdinalIgnoreCase).Select(group => group.Key).ToList();
        var counts = categories.Select(category => (IReadOnlyList<int>)series
            .Select(name => pairs.Count(pair => string.Equals(pair.category, category, StringComparison.OrdinalIgnoreCase) && string.Equals(pair.series, name, StringComparison.OrdinalIgnoreCase)))
            .ToList()).ToList();
        return new WikiDatabaseChartMatrix(categories, series, counts);
    }

    // F-074: the KPI number - how many rows, or the total of a Number property.
    public static decimal ChartTotal(IReadOnlyList<WikiDatabaseRow> rows, WikiDatabaseProperty? valueProperty) =>
        valueProperty is null ? rows.Count : rows.Sum(row => WikiPropertyValues.GetNumber(WikiPropertyValues.ParseObject(row.PropertyValuesJson), valueProperty.Id) ?? 0m);

    public static readonly IReadOnlyList<string> ChartPalette = WikiDatabaseChartPalettes.All["default"];

    // A flat 0..100 viewBox regardless of bucket count/values - the consuming <svg>'s own
    // width/height does the scaling, so this never needs to know the rendered pixel size.
    public static string LinePoints(IReadOnlyList<WikiDatabaseChartBucket> buckets, int maximum)
    {
        if (buckets.Count == 0)
        {
            return string.Empty;
        }

        var stepX = buckets.Count == 1 ? 0 : 100d / (buckets.Count - 1);
        return string.Join(' ', buckets.Select((bucket, index) =>
        {
            var x = buckets.Count == 1 ? 50 : index * stepX;
            var y = 100 - (bucket.Count * 100d / maximum);
            return FormattableString.Invariant($"{x:0.##},{y:0.##}");
        }));
    }

    // Classic stroke-dasharray/stroke-dashoffset donut technique: each bucket becomes one arc of
    // a circle whose circumference is 2*pi*40 (r=40, matching a <circle r="40"> in the consuming
    // markup), with dashoffset accumulating so each arc starts where the previous one ended.
    public static IReadOnlyList<WikiDatabaseDonutSegment> DonutSegments(IReadOnlyList<WikiDatabaseChartBucket> buckets)
    {
        const double circumference = 251.327;
        var total = Math.Max(1, buckets.Sum(bucket => bucket.Count));
        var offset = 0d;
        var segments = new List<WikiDatabaseDonutSegment>();
        for (var index = 0; index < buckets.Count; index++)
        {
            var length = buckets[index].Count / (double)total * circumference;
            segments.Add(new WikiDatabaseDonutSegment(ChartPalette[index % ChartPalette.Count], length, -offset));
            offset += length;
        }

        return segments;
    }
}

public readonly record struct WikiDatabaseDonutSegment(string Color, double DashArrayValue, double DashOffset);

public sealed record WikiDatabaseBoardGroup(string OptionId, string Label, IReadOnlyList<WikiDatabaseRow> Rows);

// Applies one property value to many rows in a single request from the table view's row
// checkboxes. Deliberately best-effort per row (one row's own failure - a Required property
// left blank by this exact bulk value, a row deleted by someone else mid-batch - is reported,
// not allowed to silently discard every other row's update) rather than all-or-nothing, since
// a bulk edit is normally a large batch and "27 of 30 succeeded, here is why the other 3 didn't"
// is far more useful than losing all 30 over one bad row.
public sealed record WikiDatabaseBulkUpdateFailure(Guid RowId, string Error);

public sealed record WikiDatabaseBulkUpdateResult(int SucceededCount, IReadOnlyList<WikiDatabaseBulkUpdateFailure> Failures);

// ColumnHeaders carries the shared, ordered (OptionId, Label) pairs every swimlane's own Columns
// list follows (its own Rows are always empty - it exists purely to drive the header row, so the
// UI never needs a second GroupForBoard call just to know the column order). Swimlanes is one
// row per secondary-property option, "No status" last - same convention as GroupForBoard.
public sealed record WikiDatabaseBoardMatrix(
    IReadOnlyList<WikiDatabaseBoardGroup> ColumnHeaders,
    IReadOnlyList<WikiDatabaseBoardMatrixRow> Swimlanes);

public sealed record WikiDatabaseBoardMatrixRow(
    string SecondaryOptionId,
    string SecondaryLabel,
    IReadOnlyList<WikiDatabaseBoardGroup> Columns);

public static class WikiDatabaseCalendarModes
{
    public const string Month = "month";
    public const string Week = "week";
    public const string ThreeDays = "3day";
    public const string Day = "day";

    public static int Days(string mode) => mode switch { Week => 7, ThreeDays => 3, Day => 1, _ => 0 };
}

public sealed record WikiDatabaseCalendarDay(DateOnly Date, bool IsCurrentMonth, IReadOnlyList<WikiDatabaseRow> Rows);

public sealed record WikiDatabaseCalendarMonth(
    DateOnly Month,
    IReadOnlyList<WikiDatabaseCalendarDay> Days,
    IReadOnlyList<WikiDatabaseRow> UndatedRows);

public sealed record WikiDatabaseTimelineGroup(DateOnly? Date, IReadOnlyList<WikiDatabaseRow> Rows);

// Date is the start; EndDate (inclusive) is set only when the view has an end property and the
// row's end isn't before its start.
public sealed record WikiDatabaseTimelineItem(
    WikiDatabaseRow Row,
    DateOnly? Date,
    IReadOnlyList<Guid> DependsOnRowIds,
    DateOnly? EndDate = null);

public sealed record WikiDatabaseTimelineFloat(int SlackDays, bool IsCritical);

public sealed record WikiDatabaseMindNode(Guid? RowId, string Label, string? Color, IReadOnlyList<WikiDatabaseMindNode> Children);

public sealed record WikiDatabaseWorkloadCell(DateOnly Day, int Count, decimal Points, bool OverCapacity);

public sealed record WikiDatabaseWorkloadPerson(string Username, IReadOnlyList<WikiDatabaseWorkloadCell> Days);

public sealed record WikiDatabaseWorkload(IReadOnlyList<DateOnly> Days, IReadOnlyList<WikiDatabaseWorkloadPerson> People, int UnassignedItems);

public sealed record WikiDatabaseHourlyItem(WikiDatabaseRow Row, int StartMinute, int EndMinute, bool AllDay);

public sealed record WikiDatabaseTimelineSchedule(
    DateOnly? StartDate,
    DateOnly? EndDate,
    IReadOnlyList<WikiDatabaseTimelineItem> DatedItems,
    IReadOnlyList<WikiDatabaseTimelineItem> UndatedItems);

public sealed record WikiDatabaseChartBucket(string Label, int Count);

public sealed record WikiInlineDatabaseProperty(
    Guid Id,
    string Name,
    string Type,
    bool IsReadOnly,
    IReadOnlyList<WikiDatabasePropertyOption> Options);

public sealed record WikiInlineDatabaseCell(Guid PropertyId, string Value);

public sealed record WikiInlineDatabaseRow(Guid Id, IReadOnlyList<WikiInlineDatabaseCell> Cells);

public sealed record WikiInlineDatabaseView(
    Guid Id,
    string Name,
    string Type,
    string? GroupByPropertyId);

public sealed record WikiInlineDatabaseSnapshot(
    Guid Id,
    string Title,
    string Icon,
    IReadOnlyList<WikiInlineDatabaseProperty> Properties,
    IReadOnlyList<WikiInlineDatabaseRow> Rows)
{
    public IReadOnlyList<WikiInlineDatabaseView> Views { get; init; } = [];
    public bool CanEdit { get; init; } = true;
}

// Sentinel item 25: one AI field filled across many rows.
public sealed record WikiAiFieldJobRow(Guid RowId, string RowTitle, string Prompt);

public sealed record WikiAiFieldJob(string PropertyName, string Model, IReadOnlyList<WikiAiFieldJobRow> Rows);

public static class WikiAiFields
{
    public const string SystemPrompt =
        "You generate the value of a single database field from the given prompt and referenced " +
        "row data. Respond with ONLY the field's value - no preamble, no markdown formatting, no " +
        "surrounding quotes.";

    public const int MaxRowsPerJob = 500;
}
