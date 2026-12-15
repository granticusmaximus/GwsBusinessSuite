using GwsBusinessSuite.Application.Abstractions;
using GwsBusinessSuite.Application.Automation;
using GwsBusinessSuite.Application.Wiki;
using GwsBusinessSuite.Domain.Entities;
using Microsoft.EntityFrameworkCore;
using System.Globalization;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using System.Text.RegularExpressions;

namespace GwsBusinessSuite.Infrastructure.Services;

// automationTriggerService and ollama are optional (default to null, treated as no-op/
// unavailable below) purely so the three dozen existing WikiDatabaseServiceTests/
// SentinelWorkspaceServiceTests/SentinelTemplateServiceTests call sites that construct this
// service directly - none of which exercise database automations or AI fields - don't all
// need a fake dependency graph wired through them. Production DI always resolves the real
// registered instances.
public sealed class WikiDatabaseService(
    IAppDbContext dbContext,
    IAutomationTriggerService? automationTriggerService = null,
    IOllamaService? ollama = null,
    IServiceProvider? services = null,
    // E-001: the workspace a new top-level database lands in (null = the creator's personal one).
    SentinelWorkspaceScope? workspaceScope = null) : IWikiDatabaseService
{
    // Resolved on use, not injected: a handler (the board service) depends on this service.
    private async Task NotifyRowChangedAsync(Guid wikiDatabaseId, Guid rowId, JsonObject before, JsonObject after, string performedBy, CancellationToken cancellationToken)
    {
        if (services?.GetService(typeof(IEnumerable<IWikiDatabaseRowsChangedHandler>)) is not IEnumerable<IWikiDatabaseRowsChangedHandler> handlers) return;
        foreach (var handler in handlers)
            await handler.RowChangedAsync(wikiDatabaseId, rowId, before, after, performedBy, cancellationToken);
    }

    // Same bound as WikiService.MaxRevisionsPerPage - kept as an independent constant rather
    // than shared so each history table can be tuned separately later if needed.
    private const int MaxRevisionsPerRow = 20;
    private const int MaxCsvHeaderCharacters = 120;
    private const int MaxCsvFieldCharacters = 128 * 1024;
    private const int MaxCsvWarnings = 200;

    // A real cap on a database's total size, distinct from WikiDatabaseCsvImportLimits.MaxRows
    // (which only ever bounded a single CSV import). Matches that figure so the two limits read
    // as one number rather than two different ones. GetDatabaseAsync loads every non-trashed row
    // into memory on every open - this is the backstop until row virtualization/paging exists.
    private const int MaxRowsPerDatabase = 10_000;

    public async Task<IReadOnlyList<WikiDatabase>> ListDatabasesAsync(bool includeTrashed = false, CancellationToken cancellationToken = default)
    {
        var query = dbContext.WikiDatabases.AsNoTracking();
        if (!includeTrashed)
        {
            query = query.Where(database => database.TrashedAt == null);
        }
        return await query.ToListAsync(cancellationToken);
    }

    public async Task<IReadOnlyList<WikiDatabase>> ListTrashedDatabasesAsync(CancellationToken cancellationToken = default)
    {
        var databases = await dbContext.WikiDatabases
            .AsNoTracking()
            .Where(database => database.TrashedAt != null)
            .ToListAsync(cancellationToken);

        // SQLite can't translate ORDER BY on a DateTimeOffset column - order client-side
        // after materializing (same pattern used throughout this app).
        return databases.OrderByDescending(database => database.TrashedAt).ToList();
    }

    public async Task<WikiDatabase?> GetDatabaseAsync(Guid wikiDatabaseId, CancellationToken cancellationToken = default)
    {
        // Split: in one query every row came back once per property x view, page body and all
        // (a 782-card board: ~125,000 result rows, 1.4 s; 28-11-26).
        var database = await dbContext.WikiDatabases.AsNoTracking()
            .Include(item => item.Properties)
            .Include(item => item.Rows.Where(row => row.TrashedAt == null))
            .Include(item => item.Views)
            .AsSplitQuery()
            .FirstOrDefaultAsync(item => item.Id == wikiDatabaseId && item.TrashedAt == null, cancellationToken);
        if (database is null)
        {
            return null;
        }

        var relatedDatabases = await LoadRelatedDatabasesTransitivelyAsync(database, cancellationToken);

        WikiDatabaseComputation.Materialize(database, relatedDatabases);
        return database;
    }

    // A rollup can aggregate another database's own Rollup property (rollup-of-a-rollup), which
    // needs THAT database's own related databases resolved too - so this has to keep following
    // Relation properties transitively, not stop at directly-related databases, or a two-hop
    // chain fails to resolve with "#REF! Related database missing". visitedDatabaseIds also
    // protects against a relation cycle (A relates to B, B relates back to A) turning this into
    // an infinite fetch loop.
    private async Task<Dictionary<Guid, WikiDatabase>> LoadRelatedDatabasesTransitivelyAsync(
        WikiDatabase database, CancellationToken cancellationToken)
    {
        var visitedDatabaseIds = new HashSet<Guid> { database.Id };
        var relatedDatabases = new Dictionary<Guid, WikiDatabase>();
        var frontier = RelatedDatabaseIds(database, visitedDatabaseIds);

        while (frontier.Count > 0)
        {
            var batch = await dbContext.WikiDatabases.AsNoTracking()
                .Where(item => frontier.Contains(item.Id) && item.TrashedAt == null)
                .Include(item => item.Properties)
                .Include(item => item.Rows.Where(row => row.TrashedAt == null))
                .AsSplitQuery()
                .ToListAsync(cancellationToken);
            foreach (var related in batch)
            {
                relatedDatabases[related.Id] = related;
            }

            frontier = batch
                .SelectMany(related => RelatedDatabaseIds(related, visitedDatabaseIds))
                .Distinct()
                .ToList();
        }

        return relatedDatabases;
    }

    private static List<Guid> RelatedDatabaseIds(WikiDatabase database, HashSet<Guid> visitedDatabaseIds) =>
        database.Properties
            .Where(property => property.Type == WikiDatabasePropertyTypes.Relation)
            .Select(property => WikiDatabasePropertyConfig.Parse(property).RelatedDatabaseId)
            .Where(id => id.HasValue && visitedDatabaseIds.Add(id.Value))
            .Select(id => id!.Value)
            .ToList();

    public async Task<WikiDatabase> CreateDatabaseAsync(
        string title,
        Guid? parentWikiPageId,
        string performedBy,
        CancellationToken cancellationToken = default)
    {
        var now = DateTimeOffset.UtcNow;
        var siblingOrders = await dbContext.WikiDatabases
            .Where(item => item.ParentWikiPageId == parentWikiPageId)
            .Select(item => item.SortOrder)
            .ToListAsync(cancellationToken);

        var database = new WikiDatabase
        {
            Title = string.IsNullOrWhiteSpace(title) ? "Untitled Database" : title.Trim(),
            ParentWikiPageId = parentWikiPageId,
            WorkspaceId = parentWikiPageId is null ? workspaceScope?.CreateIn : null,
            SortOrder = siblingOrders.Count == 0 ? 0 : siblingOrders.Max() + 1,
            CreatedAt = now,
            CreatedBy = performedBy
        };

        // Every database starts with a Title property (the primary label column) and one
        // default Table view - matches Notion's own "every database has a Name column and
        // starts in table view" default.
        var titleProperty = new WikiDatabaseProperty
        {
            WikiDatabase = database,
            Name = "Name",
            Type = WikiDatabasePropertyTypes.Title,
            SortOrder = 0,
            CreatedAt = now,
            CreatedBy = performedBy
        };
        database.Properties.Add(titleProperty);
        database.Views.Add(new WikiDatabaseView
        {
            WikiDatabase = database,
            Name = "Table",
            Type = WikiDatabaseViewTypes.Table,
            SortOrder = 0,
            CreatedAt = now,
            CreatedBy = performedBy
        });

        await dbContext.WikiDatabases.AddAsync(database, cancellationToken);
        await dbContext.SaveChangesAsync(cancellationToken);
        return database;
    }

    public async Task<WikiDatabase> CreateDatabaseFromDesignAsync(
        SentinelDatabaseDesign design, Guid? parentWikiPageId, string performedBy, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(design);
        if (design.Properties.Count > 12 || design.Views.Count > 5 || design.StarterRows.Count > 8)
            throw new ArgumentException("The proposed database is larger than the supported preview limits.", nameof(design));

        var database = await CreateDatabaseAsync(design.Title, parentWikiPageId, performedBy, cancellationToken);
        var propertiesByName = database.Properties.ToDictionary(property => property.Name, StringComparer.OrdinalIgnoreCase);
        foreach (var proposed in design.Properties)
        {
            var options = proposed.Options.Select((label, index) => new WikiDatabasePropertyOption(
                Guid.NewGuid().ToString(), label.Trim(), "#6c757d",
                proposed.Type == WikiDatabasePropertyTypes.Status
                    ? index == proposed.Options.Count - 1 ? WikiDatabaseStatusGroups.Complete : index == 0 ? WikiDatabaseStatusGroups.ToDo : WikiDatabaseStatusGroups.InProgress
                    : null)).ToList();
            var property = await SavePropertyAsync(database.Id, new WikiDatabasePropertyEditor
            {
                Name = proposed.Name,
                Type = proposed.Type,
                Options = options
            }, performedBy, cancellationToken);
            propertiesByName[property.Name] = property;
        }

        var defaultView = database.Views.Single();
        var proposedViews = design.Views.Count == 0 ? [new SentinelDatabaseDesignView("Table", WikiDatabaseViewTypes.Table)] : design.Views;
        for (var index = 0; index < proposedViews.Count; index++)
        {
            var proposed = proposedViews[index];
            var groupProperty = proposed.GroupByPropertyName is not null && propertiesByName.TryGetValue(proposed.GroupByPropertyName, out var found) ? found : null;
            await SaveViewAsync(database.Id, index == 0 ? defaultView.Id : null, proposed.Name, proposed.Type,
                WikiDatabaseViewConfig.Empty with { GroupByPropertyId = groupProperty?.Id.ToString() }, performedBy, cancellationToken);
        }

        foreach (var proposedRow in design.StarterRows)
        {
            var values = new JsonObject();
            foreach (var (name, raw) in proposedRow.Values)
            {
                if (!propertiesByName.TryGetValue(name, out var property)) continue;
                switch (property.Type)
                {
                    case WikiDatabasePropertyTypes.Number when decimal.TryParse(raw, NumberStyles.Number, CultureInfo.InvariantCulture, out var number): WikiPropertyValues.SetNumber(values, property.Id, number); break;
                    case WikiDatabasePropertyTypes.Checkbox when bool.TryParse(raw, out var flag): WikiPropertyValues.SetCheckbox(values, property.Id, flag); break;
                    case WikiDatabasePropertyTypes.Date when DateTimeOffset.TryParse(raw, CultureInfo.InvariantCulture, DateTimeStyles.AssumeLocal, out var date): WikiPropertyValues.SetDate(values, property.Id, date); break;
                    case WikiDatabasePropertyTypes.Select or WikiDatabasePropertyTypes.Status:
                        var option = WikiDatabasePropertyConfig.GetOptions(property).FirstOrDefault(candidate => string.Equals(candidate.Label, raw, StringComparison.OrdinalIgnoreCase));
                        if (option is not null) WikiPropertyValues.SetText(values, property.Id, option.Id);
                        break;
                    case WikiDatabasePropertyTypes.MultiSelect:
                        var labels = raw.Split(',', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries);
                        var ids = WikiDatabasePropertyConfig.GetOptions(property).Where(option => labels.Contains(option.Label, StringComparer.OrdinalIgnoreCase)).Select(option => option.Id).ToList();
                        WikiPropertyValues.SetMultiSelect(values, property.Id, ids);
                        break;
                    default: WikiPropertyValues.SetText(values, property.Id, raw); break;
                }
            }
            await SaveRowAsync(database.Id, new WikiDatabaseRowEditor { Values = values.ToDictionary(pair => pair.Key, pair => pair.Value) }, performedBy, cancellationToken);
        }
        return await GetDatabaseAsync(database.Id, cancellationToken) ?? database;
    }

    public async Task<WikiDatabase> DuplicateDatabaseAsync(
        Guid wikiDatabaseId,
        string performedBy,
        CancellationToken cancellationToken = default)
    {
        var source = await GetDatabaseAsync(wikiDatabaseId, cancellationToken)
            ?? throw new KeyNotFoundException("The database no longer exists.");
        var now = DateTimeOffset.UtcNow;
        var propertyIds = source.Properties.ToDictionary(property => property.Id, _ => Guid.NewGuid());
        var rowIds = source.Rows.ToDictionary(row => row.Id, _ => Guid.NewGuid());
        var sourceRowTemplates = await dbContext.WikiDatabaseRowTemplates.AsNoTracking()
            .Where(template => template.WikiDatabaseId == source.Id)
            .ToListAsync(cancellationToken);

        var duplicate = new WikiDatabase
        {
            Id = Guid.NewGuid(),
            Title = $"{source.Title} Copy",
            Icon = source.Icon,
            ParentWikiPageId = source.ParentWikiPageId,
            WorkspaceId = source.WorkspaceId,
            SortOrder = source.SortOrder + 1,
            CreatedAt = now,
            CreatedBy = performedBy
        };

        foreach (var property in source.Properties.OrderBy(property => property.SortOrder))
        {
            duplicate.Properties.Add(new WikiDatabaseProperty
            {
                Id = propertyIds[property.Id],
                WikiDatabaseId = duplicate.Id,
                Name = property.Name,
                Type = property.Type,
                SortOrder = property.SortOrder,
                ConfigJson = RemapPropertyConfig(property.ConfigJson, property.Type, propertyIds, source.Id, duplicate.Id),
                CreatedAt = now,
                CreatedBy = performedBy
            });
        }

        foreach (var row in source.Rows.OrderBy(row => row.SortOrder))
        {
            var remappedValues = RemapPropertyValues(
                WikiPropertyValues.ParseObject(row.PropertyValuesJson), source.Properties, propertyIds, rowIds, source.Id);

            var blocks = WikiBlockJson.ParseBlocks(row.BlocksJson)
                .Select(block => block with { Id = Guid.NewGuid() })
                .ToList();
            duplicate.Rows.Add(new WikiDatabaseRow
            {
                Id = rowIds[row.Id],
                WikiDatabaseId = duplicate.Id,
                ParentRowId = row.ParentRowId is { } parentRowId && rowIds.TryGetValue(parentRowId, out var remappedParentRowId)
                    ? remappedParentRowId
                    : null,
                SortOrder = row.SortOrder,
                PropertyValuesJson = WikiPropertyValues.Serialize(remappedValues),
                BlocksJson = WikiBlockJson.Serialize(blocks),
                CreatedAt = now,
                CreatedBy = performedBy
            });
        }

        foreach (var template in sourceRowTemplates)
        {
            var remappedDefaults = RemapPropertyValues(
                WikiPropertyValues.ParseObject(template.DefaultPropertyValuesJson),
                source.Properties,
                propertyIds,
                rowIds,
                source.Id);
            var blocks = WikiBlockJson.ParseBlocks(template.BlocksJson)
                .Select(block => block with { Id = Guid.NewGuid() })
                .ToList();
            duplicate.RowTemplates.Add(new WikiDatabaseRowTemplate
            {
                Id = Guid.NewGuid(),
                WikiDatabaseId = duplicate.Id,
                Name = template.Name,
                NormalizedName = template.NormalizedName,
                BlocksJson = WikiBlockJson.Serialize(blocks),
                DefaultPropertyValuesJson = WikiPropertyValues.Serialize(remappedDefaults),
                Icon = template.Icon,
                CoverImageUrl = template.CoverImageUrl,
                CreatedAt = now,
                CreatedBy = performedBy
            });
        }

        foreach (var view in source.Views.OrderBy(view => view.SortOrder))
        {
            var config = WikiDatabaseViewConfigJson.Parse(view.ConfigJson);
            duplicate.Views.Add(new WikiDatabaseView
            {
                Id = Guid.NewGuid(),
                WikiDatabaseId = duplicate.Id,
                Name = view.Name,
                Type = view.Type,
                SortOrder = view.SortOrder,
                ConfigJson = WikiDatabaseViewConfigJson.Serialize(new WikiDatabaseViewConfig(
                    config.Filters.Select(filter => filter with { PropertyId = RemapPropertyId(filter.PropertyId, propertyIds) }).ToList(),
                    config.Sorts.Select(sort => sort with { PropertyId = RemapPropertyId(sort.PropertyId, propertyIds) }).ToList(),
                    config.GroupByPropertyId is null ? null : RemapPropertyId(config.GroupByPropertyId, propertyIds),
                    config.OpenPageMode,
                    (config.PagePropertyOrder ?? []).Select(propertyId => RemapPropertyId(propertyId, propertyIds)).ToList(),
                    (config.HiddenPagePropertyIds ?? []).Select(propertyId => RemapPropertyId(propertyId, propertyIds)).ToList(),
                    (config.Calculations ?? new Dictionary<string, string>())
                        .ToDictionary(item => RemapPropertyId(item.Key, propertyIds), item => item.Value),
                    FilterGroup: RemapFilterGroup(config.FilterGroup, propertyIds),
                    DependencyPropertyId: config.DependencyPropertyId is null
                        ? null
                        : RemapPropertyId(config.DependencyPropertyId, propertyIds),
                    ChartType: config.ChartType,
                    SecondaryGroupByPropertyId: config.SecondaryGroupByPropertyId is null
                        ? null
                        : RemapPropertyId(config.SecondaryGroupByPropertyId, propertyIds),
                    TimelineEndPropertyId: config.TimelineEndPropertyId is null
                        ? null
                        : RemapPropertyId(config.TimelineEndPropertyId, propertyIds),
                    FormSettings: RemapFormSettings(config.FormSettings, propertyIds))),
                CreatedAt = now,
                CreatedBy = performedBy
            });
        }

        var followingSiblings = await dbContext.WikiDatabases
            .Where(database => database.ParentWikiPageId == source.ParentWikiPageId && database.SortOrder > source.SortOrder)
            .ToListAsync(cancellationToken);
        foreach (var sibling in followingSiblings)
        {
            sibling.SortOrder++;
            sibling.UpdatedAt = now;
            sibling.UpdatedBy = performedBy;
        }

        await dbContext.WikiDatabases.AddAsync(duplicate, cancellationToken);
        await dbContext.SaveChangesAsync(cancellationToken);
        return duplicate;
    }

    private static string RemapPropertyId(string propertyId, IReadOnlyDictionary<Guid, Guid> propertyIds) =>
        Guid.TryParse(propertyId, out var parsed) && propertyIds.TryGetValue(parsed, out var remapped)
            ? remapped.ToString()
            : propertyId;

    // A form's questions, required answers and conditions name properties; a condition's Value is
    // an option id (or text), which copies keep, so only the property ids move.
    private static WikiDatabaseFormSettings? RemapFormSettings(
        WikiDatabaseFormSettings? settings,
        IReadOnlyDictionary<Guid, Guid> propertyIds) => settings is null
            ? null
            : settings with
            {
                HiddenPropertyIds = settings.HiddenPropertyIds?.Select(id => RemapPropertyId(id, propertyIds)).ToList(),
                RequiredPropertyIds = settings.RequiredPropertyIds?.Select(id => RemapPropertyId(id, propertyIds)).ToList(),
                Conditions = settings.Conditions?.Select(condition => condition with
                {
                    PropertyId = RemapPropertyId(condition.PropertyId, propertyIds),
                    WhenPropertyId = RemapPropertyId(condition.WhenPropertyId, propertyIds)
                }).ToList()
            };

    private static WikiDatabaseFilterGroup? RemapFilterGroup(
        WikiDatabaseFilterGroup? group,
        IReadOnlyDictionary<Guid, Guid> propertyIds) => group is null
            ? null
            : new WikiDatabaseFilterGroup(
                group.Combinator,
                group.Conditions.Select(condition => condition with
                {
                    PropertyId = RemapPropertyId(condition.PropertyId, propertyIds)
                }).ToList(),
                group.Groups.Select(child => RemapFilterGroup(child, propertyIds)!).ToList());

    private static string RemapPropertyConfig(
        string configJson,
        string propertyType,
        IReadOnlyDictionary<Guid, Guid> propertyIds,
        Guid sourceDatabaseId,
        Guid targetDatabaseId)
    {
        if (propertyType is not (WikiDatabasePropertyTypes.Relation or WikiDatabasePropertyTypes.Rollup))
        {
            return configJson;
        }
        var config = WikiDatabasePropertyConfig.Parse(configJson);
        if (propertyType == WikiDatabasePropertyTypes.Relation)
        {
            config = config with
            {
                Options = [],
                RelatedDatabaseId = config.RelatedDatabaseId == sourceDatabaseId ? targetDatabaseId : config.RelatedDatabaseId,
                ReciprocalPropertyId = config.RelatedDatabaseId == sourceDatabaseId
                    && config.ReciprocalPropertyId is { } reciprocalId
                    && propertyIds.TryGetValue(reciprocalId, out var remappedReciprocalId)
                        ? remappedReciprocalId
                        : null
            };
        }
        else if (propertyType == WikiDatabasePropertyTypes.Rollup)
        {
            config = config with
            {
                RelationPropertyId = config.RelationPropertyId is { } relationId && propertyIds.TryGetValue(relationId, out var remappedRelationId)
                    ? remappedRelationId : config.RelationPropertyId,
                RollupPropertyId = config.RollupPropertyId is { } rollupId && propertyIds.TryGetValue(rollupId, out var remappedRollupId)
                    ? remappedRollupId : config.RollupPropertyId
            };
        }
        return WikiDatabasePropertyConfig.Serialize(config);
    }

    private static JsonObject RemapPropertyValues(
        JsonObject values,
        IEnumerable<WikiDatabaseProperty> properties,
        IReadOnlyDictionary<Guid, Guid> propertyIds,
        IReadOnlyDictionary<Guid, Guid> rowIds,
        Guid sourceDatabaseId)
    {
        var remappedValues = new JsonObject();
        foreach (var property in properties)
        {
            if (!propertyIds.TryGetValue(property.Id, out var newPropertyId)
                || property.Type is WikiDatabasePropertyTypes.Formula or WikiDatabasePropertyTypes.Rollup
                || values[property.Id.ToString()] is not { } value)
            {
                continue;
            }

            if (property.Type == WikiDatabasePropertyTypes.Relation
                && WikiDatabasePropertyConfig.Parse(property).RelatedDatabaseId == sourceDatabaseId
                && value is JsonArray relationIds)
            {
                remappedValues[newPropertyId.ToString()] = new JsonArray(relationIds
                    .Select(item => Guid.TryParse(item?.GetValue<string>(), out var rowId) && rowIds.TryGetValue(rowId, out var remappedRowId)
                        ? (JsonNode)remappedRowId.ToString()
                        : item?.DeepClone())
                    .Where(item => item is not null)
                    .ToArray());
            }
            else
            {
                remappedValues[newPropertyId.ToString()] = value.DeepClone();
            }
        }
        return remappedValues;
    }

    public async Task<WikiDatabaseTemplateSnapshot> CreateTemplateSnapshotAsync(
        Guid wikiDatabaseId,
        CancellationToken cancellationToken = default)
    {
        var source = await GetDatabaseAsync(wikiDatabaseId, cancellationToken)
            ?? throw new KeyNotFoundException("The database no longer exists.");

        return new WikiDatabaseTemplateSnapshot(
            source.Title,
            source.Icon,
            source.Properties.OrderBy(item => item.SortOrder)
                .Select(item => new WikiDatabaseTemplateProperty(
                    item.Id, item.Name, item.Type, item.SortOrder, item.ConfigJson))
                .ToList(),
            source.Rows.OrderBy(item => item.SortOrder)
                .Select(item => new WikiDatabaseTemplateRow(
                    item.Id, item.SortOrder, item.PropertyValuesJson, item.BlocksJson))
                .ToList(),
            source.Views.OrderBy(item => item.SortOrder)
                .Select(item => new WikiDatabaseTemplateView(
                    item.Id, item.Name, item.Type, item.SortOrder, item.ConfigJson))
                .ToList())
        {
            SourceDatabaseId = source.Id
        };
    }

    public async Task<WikiDatabase> CreateDatabaseFromTemplateAsync(
        WikiDatabaseTemplateSnapshot snapshot,
        Guid? parentWikiPageId,
        string performedBy,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(snapshot);
        if (snapshot.Properties.Count(property => property.Type == WikiDatabasePropertyTypes.Title) != 1)
        {
            throw new InvalidOperationException("A database template must contain exactly one title property.");
        }
        if (snapshot.Views.Count == 0)
        {
            throw new InvalidOperationException("A database template must contain at least one view.");
        }

        var siblingOrders = await dbContext.WikiDatabases
            .Where(item => item.ParentWikiPageId == parentWikiPageId)
            .Select(item => item.SortOrder)
            .ToListAsync(cancellationToken);
        var now = DateTimeOffset.UtcNow;
        var propertyIds = snapshot.Properties.ToDictionary(property => property.Id, _ => Guid.NewGuid());
        var rowIds = snapshot.Rows.ToDictionary(row => row.Id, _ => Guid.NewGuid());
        var database = new WikiDatabase
        {
            Id = Guid.NewGuid(),
            Title = string.IsNullOrWhiteSpace(snapshot.Title) ? "Untitled Database" : snapshot.Title.Trim(),
            Icon = snapshot.Icon,
            ParentWikiPageId = parentWikiPageId,
            WorkspaceId = parentWikiPageId is null ? workspaceScope?.CreateIn : null,
            SortOrder = siblingOrders.Count == 0 ? 0 : siblingOrders.Max() + 1,
            CreatedAt = now,
            CreatedBy = performedBy
        };

        foreach (var property in snapshot.Properties.OrderBy(item => item.SortOrder))
        {
            database.Properties.Add(new WikiDatabaseProperty
            {
                Id = propertyIds[property.Id],
                WikiDatabaseId = database.Id,
                Name = property.Name,
                Type = property.Type,
                SortOrder = property.SortOrder,
                ConfigJson = RemapPropertyConfig(
                    property.ConfigJson, property.Type, propertyIds, snapshot.SourceDatabaseId ?? Guid.Empty, database.Id),
                CreatedAt = now,
                CreatedBy = performedBy
            });
        }

        foreach (var row in snapshot.Rows.OrderBy(item => item.SortOrder))
        {
            var remappedValues = new JsonObject();
            var values = WikiPropertyValues.ParseObject(row.PropertyValuesJson);
            foreach (var property in snapshot.Properties)
            {
                if (property.Type is WikiDatabasePropertyTypes.Formula or WikiDatabasePropertyTypes.Rollup
                    || values[property.Id.ToString()] is not { } value)
                {
                    continue;
                }
                var newPropertyId = propertyIds[property.Id];
                var config = WikiDatabasePropertyConfig.Parse(property.ConfigJson);
                if (property.Type == WikiDatabasePropertyTypes.Relation
                    && value is JsonArray relationIds
                    && config.RelatedDatabaseId == snapshot.SourceDatabaseId)
                {
                    remappedValues[newPropertyId.ToString()] = new JsonArray(relationIds
                        .Select(item => (JsonNode)rowIds[Guid.Parse(item!.GetValue<string>())].ToString())
                        .ToArray());
                }
                else
                {
                    remappedValues[newPropertyId.ToString()] = value.DeepClone();
                }
            }

            var blocks = WikiBlockJson.ParseBlocks(row.BlocksJson)
                .Select(block => block with { Id = Guid.NewGuid() })
                .ToList();
            database.Rows.Add(new WikiDatabaseRow
            {
                Id = rowIds[row.Id],
                WikiDatabaseId = database.Id,
                SortOrder = row.SortOrder,
                PropertyValuesJson = WikiPropertyValues.Serialize(remappedValues),
                BlocksJson = WikiBlockJson.Serialize(blocks),
                CreatedAt = now,
                CreatedBy = performedBy
            });
        }

        foreach (var view in snapshot.Views.OrderBy(item => item.SortOrder))
        {
            var config = WikiDatabaseViewConfigJson.Parse(view.ConfigJson);
            database.Views.Add(new WikiDatabaseView
            {
                Id = Guid.NewGuid(),
                WikiDatabaseId = database.Id,
                Name = view.Name,
                Type = view.Type,
                SortOrder = view.SortOrder,
                ConfigJson = WikiDatabaseViewConfigJson.Serialize(new WikiDatabaseViewConfig(
                    config.Filters.Select(filter => filter with
                    {
                        PropertyId = RemapPropertyId(filter.PropertyId, propertyIds)
                    }).ToList(),
                    config.Sorts.Select(sort => sort with
                    {
                        PropertyId = RemapPropertyId(sort.PropertyId, propertyIds)
                    }).ToList(),
                    config.GroupByPropertyId is null
                        ? null
                        : RemapPropertyId(config.GroupByPropertyId, propertyIds),
                    config.OpenPageMode,
                    (config.PagePropertyOrder ?? []).Select(propertyId => RemapPropertyId(propertyId, propertyIds)).ToList(),
                    (config.HiddenPagePropertyIds ?? []).Select(propertyId => RemapPropertyId(propertyId, propertyIds)).ToList(),
                    (config.Calculations ?? new Dictionary<string, string>())
                        .ToDictionary(item => RemapPropertyId(item.Key, propertyIds), item => item.Value),
                    FilterGroup: RemapFilterGroup(config.FilterGroup, propertyIds),
                    DependencyPropertyId: config.DependencyPropertyId is null
                        ? null
                        : RemapPropertyId(config.DependencyPropertyId, propertyIds),
                    ChartType: config.ChartType,
                    SecondaryGroupByPropertyId: config.SecondaryGroupByPropertyId is null
                        ? null
                        : RemapPropertyId(config.SecondaryGroupByPropertyId, propertyIds),
                    TimelineEndPropertyId: config.TimelineEndPropertyId is null
                        ? null
                        : RemapPropertyId(config.TimelineEndPropertyId, propertyIds),
                    FormSettings: RemapFormSettings(config.FormSettings, propertyIds))),
                CreatedAt = now,
                CreatedBy = performedBy
            });
        }

        await dbContext.WikiDatabases.AddAsync(database, cancellationToken);
        await dbContext.SaveChangesAsync(cancellationToken);
        return database;
    }

    public async Task<WikiDatabase> RenameDatabaseAsync(
        Guid wikiDatabaseId,
        string title,
        string? icon,
        string performedBy,
        CancellationToken cancellationToken = default)
    {
        var database = await dbContext.WikiDatabases.FirstOrDefaultAsync(item => item.Id == wikiDatabaseId, cancellationToken)
            ?? throw new KeyNotFoundException("The database no longer exists.");
        EnsureDatabaseUnlocked(database);

        database.Title = string.IsNullOrWhiteSpace(title) ? database.Title : title.Trim();
        database.Icon = string.IsNullOrWhiteSpace(icon) ? null : icon.Trim();
        database.UpdatedAt = DateTimeOffset.UtcNow;
        database.UpdatedBy = performedBy;
        await dbContext.SaveChangesAsync(cancellationToken);
        return database;
    }

    public async Task<WikiDatabase> SetDatabaseLockAsync(
        Guid wikiDatabaseId,
        bool isLocked,
        string performedBy,
        CancellationToken cancellationToken = default)
    {
        var database = await dbContext.WikiDatabases.FirstOrDefaultAsync(
            item => item.Id == wikiDatabaseId && item.TrashedAt == null,
            cancellationToken)
            ?? throw new KeyNotFoundException("The database no longer exists.");
        if (database.IsLocked == isLocked)
        {
            return database;
        }

        database.IsLocked = isLocked;
        database.UpdatedAt = DateTimeOffset.UtcNow;
        database.UpdatedBy = performedBy;
        await dbContext.SaveChangesAsync(cancellationToken);
        return database;
    }

    private static void EnsureDatabaseUnlocked(WikiDatabase database)
    {
        if (database.IsLocked)
        {
            throw new InvalidOperationException(
                "Database structure is locked. Unlock it before changing metadata, properties, shared views, or row templates.");
        }
    }

    private async Task EnsureDatabaseUnlockedAsync(Guid wikiDatabaseId, CancellationToken cancellationToken)
    {
        var database = await dbContext.WikiDatabases.AsNoTracking()
            .FirstOrDefaultAsync(item => item.Id == wikiDatabaseId && item.TrashedAt == null, cancellationToken)
            ?? throw new KeyNotFoundException("The database no longer exists.");
        EnsureDatabaseUnlocked(database);
    }

    public async Task TrashDatabaseAsync(Guid wikiDatabaseId, string performedBy, CancellationToken cancellationToken = default)
    {
        var database = await dbContext.WikiDatabases.FirstOrDefaultAsync(item => item.Id == wikiDatabaseId, cancellationToken);
        if (database is null || database.TrashedAt is not null)
        {
            return;
        }

        // Deliberately does not touch rows, reciprocal relation properties, or Sentinel access
        // rows the way permanent delete does below - trash is reversible, so nothing else in
        // the schema should be disturbed by it.
        database.TrashedAt = DateTimeOffset.UtcNow;
        database.UpdatedAt = database.TrashedAt;
        database.UpdatedBy = performedBy;
        await dbContext.SaveChangesAsync(cancellationToken);
    }

    public async Task RestoreDatabaseAsync(Guid wikiDatabaseId, string performedBy, CancellationToken cancellationToken = default)
    {
        var database = await dbContext.WikiDatabases.FirstOrDefaultAsync(item => item.Id == wikiDatabaseId, cancellationToken);
        if (database is null || database.TrashedAt is null)
        {
            return;
        }

        // Same reparent-to-root safety net as WikiService.RestorePageAsync, so a database
        // whose parent page is still trashed (or gone) doesn't come back invisible.
        if (database.ParentWikiPageId is { } parentId)
        {
            var parentIsAvailable = await dbContext.WikiPages.AsNoTracking()
                .AnyAsync(item => item.Id == parentId && item.TrashedAt == null, cancellationToken);
            if (!parentIsAvailable)
            {
                database.WorkspaceId = await SentinelWorkspacePlacement.RootWorkspaceAsync(dbContext, parentId, cancellationToken);
                database.ParentWikiPageId = null;
            }
        }

        database.TrashedAt = null;
        database.UpdatedAt = DateTimeOffset.UtcNow;
        database.UpdatedBy = performedBy;
        await dbContext.SaveChangesAsync(cancellationToken);
    }

    public async Task DeleteDatabasePermanentlyAsync(Guid wikiDatabaseId, string performedBy, CancellationToken cancellationToken = default)
    {
        var database = await dbContext.WikiDatabases.FirstOrDefaultAsync(item => item.Id == wikiDatabaseId, cancellationToken);
        if (database is null)
        {
            return;
        }

        var now = DateTimeOffset.UtcNow;
        var relationProperties = await dbContext.WikiDatabaseProperties
            .Where(property => property.WikiDatabaseId == wikiDatabaseId
                && property.Type == WikiDatabasePropertyTypes.Relation)
            .ToListAsync(cancellationToken);
        foreach (var relationProperty in relationProperties)
        {
            var relationConfig = WikiDatabasePropertyConfig.Parse(relationProperty);
            if (relationConfig.RelatedDatabaseId == wikiDatabaseId)
            {
                continue;
            }
            await RemoveReciprocalPropertyAsync(
                relationConfig.ReciprocalPropertyId,
                relationProperty.Id, now, performedBy, cancellationToken);
        }

        // Properties/Rows/Views cascade-delete via the FKs configured in ApplicationDbContext.
        // SentinelResourcePermissions/SentinelPublicShares reference this database
        // polymorphically via TargetId+IsDatabase (see WikiService.DeletePageAsync's own
        // version of this same cleanup for a WikiPage), so a real FK isn't possible here either.
        await RemoveSentinelAccessRowsAsync(wikiDatabaseId, isDatabase: true, cancellationToken);

        dbContext.WikiDatabases.Remove(database);
        await dbContext.SaveChangesAsync(cancellationToken);
    }

    private async Task RemoveSentinelAccessRowsAsync(Guid targetId, bool isDatabase, CancellationToken cancellationToken)
    {
        var permissions = await dbContext.SentinelResourcePermissions
            .Where(item => item.TargetId == targetId && item.IsDatabase == isDatabase)
            .ToListAsync(cancellationToken);
        if (permissions.Count > 0)
        {
            dbContext.SentinelResourcePermissions.RemoveRange(permissions);
        }

        var shares = await dbContext.SentinelPublicShares
            .Where(item => item.TargetId == targetId && item.IsDatabase == isDatabase)
            .ToListAsync(cancellationToken);
        if (shares.Count > 0)
        {
            dbContext.SentinelPublicShares.RemoveRange(shares);
        }
    }

    public async Task ReorderDatabaseAsync(
        Guid wikiDatabaseId,
        Guid? newParentWikiPageId,
        int newSortOrder,
        string performedBy,
        CancellationToken cancellationToken = default)
    {
        var database = await dbContext.WikiDatabases.FirstOrDefaultAsync(item => item.Id == wikiDatabaseId, cancellationToken)
            ?? throw new InvalidOperationException("The database no longer exists.");

        var siblings = await dbContext.WikiDatabases
            .Where(item => item.ParentWikiPageId == newParentWikiPageId && item.Id != wikiDatabaseId)
            .OrderBy(item => item.SortOrder)
            .ToListAsync(cancellationToken);
        siblings.Insert(Math.Clamp(newSortOrder, 0, siblings.Count), database);

        var now = DateTimeOffset.UtcNow;
        if (newParentWikiPageId is null && database.ParentWikiPageId is { } oldParent)
            database.WorkspaceId = await SentinelWorkspacePlacement.RootWorkspaceAsync(dbContext, oldParent, cancellationToken);
        database.ParentWikiPageId = newParentWikiPageId;
        for (var index = 0; index < siblings.Count; index++)
        {
            siblings[index].SortOrder = index;
            siblings[index].UpdatedAt = now;
            siblings[index].UpdatedBy = performedBy;
        }

        await dbContext.SaveChangesAsync(cancellationToken);
    }

    public async Task<WikiDatabaseProperty> SavePropertyAsync(
        Guid wikiDatabaseId,
        WikiDatabasePropertyEditor editor,
        string performedBy,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(editor);
        await EnsureDatabaseUnlockedAsync(wikiDatabaseId, cancellationToken);
        if (string.IsNullOrWhiteSpace(editor.Name))
        {
            throw new ArgumentException("Property name is required.", nameof(editor));
        }

        var now = DateTimeOffset.UtcNow;
        var property = editor.Id is { } propertyId
            ? await dbContext.WikiDatabaseProperties.FirstOrDefaultAsync(item => item.Id == propertyId && item.WikiDatabaseId == wikiDatabaseId, cancellationToken)
                ?? throw new KeyNotFoundException("The property no longer exists.")
            : null;
        var previousConfiguration = property is null
            ? WikiDatabasePropertyConfiguration.Empty
            : WikiDatabasePropertyConfig.Parse(property);
        var previousName = property?.Name;

        // Exactly one Title property per database - it's the primary label every row,
        // Board card, and Gallery card is keyed on.
        if (property?.Type != WikiDatabasePropertyTypes.Title && editor.Type == WikiDatabasePropertyTypes.Title)
        {
            var alreadyHasTitle = await dbContext.WikiDatabaseProperties.AnyAsync(
                item => item.WikiDatabaseId == wikiDatabaseId && item.Type == WikiDatabasePropertyTypes.Title, cancellationToken);
            if (alreadyHasTitle)
            {
                throw new InvalidOperationException("This database already has a Title property.");
            }
        }

        var isNew = property is null;
        property ??= new WikiDatabaseProperty
        {
            WikiDatabaseId = wikiDatabaseId,
            Name = editor.Name.Trim(),
            Type = editor.Type,
            CreatedAt = now,
            CreatedBy = performedBy,
            SortOrder = await NextPropertySortOrderAsync(wikiDatabaseId, cancellationToken)
        };

        property.Name = editor.Name.Trim();
        // Type is immutable once created - changing it would strand PropertyValuesJson
        // entries authored under the old type's shape (a select's option-id string vs. a
        // number's decimal, for example) with no safe reinterpretation.
        if (!isNew && property.Type != editor.Type)
        {
            throw new InvalidOperationException("A property's type can't be changed after creation - delete and re-add it instead.");
        }
        var configuration = new WikiDatabasePropertyConfiguration(
            editor.Type is WikiDatabasePropertyTypes.Select or WikiDatabasePropertyTypes.MultiSelect or WikiDatabasePropertyTypes.Status
                ? editor.Options : [],
            string.IsNullOrWhiteSpace(editor.FormulaExpression) ? null : editor.FormulaExpression.Trim(),
            editor.RelatedDatabaseId,
            editor.ReciprocalPropertyId,
            editor.RelationPropertyId,
            editor.RollupPropertyId,
            string.IsNullOrWhiteSpace(editor.RollupAggregation) ? null : editor.RollupAggregation,
            editor.Type == WikiDatabasePropertyTypes.Button ? editor.AutomationWorkflowId : null,
            editor.Type == WikiDatabasePropertyTypes.Button && !string.IsNullOrWhiteSpace(editor.ButtonLabel) ? editor.ButtonLabel.Trim() : null,
            editor.Type == WikiDatabasePropertyTypes.UniqueId && !string.IsNullOrWhiteSpace(editor.UniqueIdPrefix) ? editor.UniqueIdPrefix.Trim() : null,
            editor.Type == WikiDatabasePropertyTypes.AiField && !string.IsNullOrWhiteSpace(editor.AiPromptTemplate) ? editor.AiPromptTemplate.Trim() : null,
            editor.Type == WikiDatabasePropertyTypes.AiField && !string.IsNullOrWhiteSpace(editor.AiModel) ? editor.AiModel.Trim() : null,
            editor.IsRequired,
            editor.Type == WikiDatabasePropertyTypes.Number ? editor.MinValue : null,
            editor.Type == WikiDatabasePropertyTypes.Number ? editor.MaxValue : null,
            WikiDatabasePropertyValidation.PatternEligibleTypes.Contains(editor.Type) && !string.IsNullOrWhiteSpace(editor.ValidationPattern) ? editor.ValidationPattern.Trim() : null,
            editor.Type == WikiDatabasePropertyTypes.Number && WikiNumberFormats.IsKnown(editor.NumberFormat) && editor.NumberFormat != WikiNumberFormats.Plain ? editor.NumberFormat : null,
            editor.Type == WikiDatabasePropertyTypes.Title ? null
                : (editor.VisibleTo ?? []).Select(name => name.Trim()).Where(name => name.Length > 0).Distinct(StringComparer.OrdinalIgnoreCase).Take(50).ToList(),
            WikiDatabasePropertyDefaults.EligibleTypes.Contains(editor.Type) && !string.IsNullOrWhiteSpace(editor.DefaultValue)
                ? editor.DefaultValue.Trim()
                : null,
            editor.Type == WikiDatabasePropertyTypes.Person && !string.IsNullOrWhiteSpace(editor.AssigneeFormula)
                ? editor.AssigneeFormula.Trim()
                : null,
            editor.Type == WikiDatabasePropertyTypes.Checkbox ? editor.DoneStatusPropertyId : null,
            editor.Type is WikiDatabasePropertyTypes.Checkbox or WikiDatabasePropertyTypes.Status ? editor.DoneAtPropertyId : null,
            editor.Type == WikiDatabasePropertyTypes.Title && !string.IsNullOrWhiteSpace(editor.TitleFormula)
                ? editor.TitleFormula.Trim()
                : null);
        // F-297: a restricted property is changed only by someone who can see it, and who sees it is
        // changed only by the database's owner or someone already allowed.
        var previousVisibleTo = isNew ? [] : previousConfiguration.VisibleTo ?? [];
        var nextVisibleTo = configuration.VisibleTo ?? [];
        var hiddenFromPerformer = isNew ? new HashSet<string>() : await HiddenPropertyKeysAsync(wikiDatabaseId, performedBy, cancellationToken);
        if (hiddenFromPerformer.Contains(property.Id.ToString())) throw new InvalidOperationException("That property is restricted to particular people.");
        if (!previousVisibleTo.ToHashSet(StringComparer.OrdinalIgnoreCase).SetEquals(nextVisibleTo) && previousVisibleTo.Count > 0
            && !previousVisibleTo.Contains(performedBy, StringComparer.OrdinalIgnoreCase)
            && !string.Equals(await dbContext.WikiDatabases.Where(item => item.Id == wikiDatabaseId).Select(item => item.CreatedBy).FirstOrDefaultAsync(cancellationToken), performedBy, StringComparison.OrdinalIgnoreCase))
            throw new InvalidOperationException("Only the database's owner or someone allowed can change who sees this property.");
        await ValidatePropertyConfigurationAsync(wikiDatabaseId, property.Id, editor.Type, configuration, cancellationToken);
        if (!isNew && editor.Type == WikiDatabasePropertyTypes.Relation
            && previousConfiguration.RelatedDatabaseId != configuration.RelatedDatabaseId)
        {
            await RemoveReciprocalPropertyAsync(
                previousConfiguration.ReciprocalPropertyId, property.Id, now, performedBy, cancellationToken);
            configuration = configuration with { ReciprocalPropertyId = null };
            var rows = await dbContext.WikiDatabaseRows.Where(row => row.WikiDatabaseId == wikiDatabaseId).ToListAsync(cancellationToken);
            foreach (var row in rows)
            {
                var values = WikiPropertyValues.ParseObject(row.PropertyValuesJson);
                values.Remove(property.Id.ToString());
                row.PropertyValuesJson = WikiPropertyValues.Serialize(values);
                row.UpdatedAt = now;
                row.UpdatedBy = performedBy;
            }
        }
        property.UpdatedAt = now;
        property.UpdatedBy = performedBy;

        if (!isNew && !string.Equals(previousName, property.Name, StringComparison.Ordinal)
            && !string.IsNullOrWhiteSpace(previousName))
        {
            var formulaProperties = await dbContext.WikiDatabaseProperties
                .Where(item => item.WikiDatabaseId == wikiDatabaseId && item.Type == WikiDatabasePropertyTypes.Formula)
                .ToListAsync(cancellationToken);
            foreach (var formulaProperty in formulaProperties)
            {
                var formulaConfig = WikiDatabasePropertyConfig.Parse(formulaProperty);
                if (string.IsNullOrWhiteSpace(formulaConfig.FormulaExpression)) continue;
                var updatedExpression = Regex.Replace(
                    formulaConfig.FormulaExpression,
                    $@"\[{Regex.Escape(previousName)}\]",
                    $"[{property.Name}]",
                    RegexOptions.IgnoreCase | RegexOptions.CultureInvariant);
                if (updatedExpression == formulaConfig.FormulaExpression) continue;
                formulaProperty.ConfigJson = WikiDatabasePropertyConfig.Serialize(formulaConfig with { FormulaExpression = updatedExpression });
                formulaProperty.UpdatedAt = now;
                formulaProperty.UpdatedBy = performedBy;
            }

            // Same rename propagation as Formula expressions above, since AiPromptTemplate
            // reuses the identical "[Property Name]" bracket-reference syntax - otherwise a
            // rename would silently break every AI field prompt that referenced the old name.
            var aiProperties = await dbContext.WikiDatabaseProperties
                .Where(item => item.WikiDatabaseId == wikiDatabaseId && item.Type == WikiDatabasePropertyTypes.AiField)
                .ToListAsync(cancellationToken);
            foreach (var aiProperty in aiProperties)
            {
                var aiConfig = WikiDatabasePropertyConfig.Parse(aiProperty);
                if (string.IsNullOrWhiteSpace(aiConfig.AiPromptTemplate)) continue;
                var updatedTemplate = Regex.Replace(
                    aiConfig.AiPromptTemplate,
                    $@"\[{Regex.Escape(previousName)}\]",
                    $"[{property.Name}]",
                    RegexOptions.IgnoreCase | RegexOptions.CultureInvariant);
                if (updatedTemplate == aiConfig.AiPromptTemplate) continue;
                aiProperty.ConfigJson = WikiDatabasePropertyConfig.Serialize(aiConfig with { AiPromptTemplate = updatedTemplate });
                aiProperty.UpdatedAt = now;
                aiProperty.UpdatedBy = performedBy;
            }
        }

        if (isNew)
        {
            await dbContext.WikiDatabaseProperties.AddAsync(property, cancellationToken);
        }

        if (editor.Type == WikiDatabasePropertyTypes.Relation)
        {
            if (editor.ReciprocalRelationEnabled == false)
            {
                await RemoveReciprocalPropertyAsync(
                    previousConfiguration.ReciprocalPropertyId ?? configuration.ReciprocalPropertyId,
                    property.Id, now, performedBy, cancellationToken);
                configuration = configuration with { ReciprocalPropertyId = null };
            }
            else if (editor.ReciprocalRelationEnabled == true)
            {
                var reciprocalId = await EnsureReciprocalPropertyAsync(
                    wikiDatabaseId, property, configuration, editor.ReciprocalPropertyName,
                    now, performedBy, cancellationToken);
                configuration = configuration with { ReciprocalPropertyId = reciprocalId };
            }
        }

        // Every field on `configuration` is already type-gated at construction above (null
        // unless the matching property type applies), so serializing it unconditionally is
        // safe for every type - it used to be gated to a specific type allowlist here, which
        // silently discarded ConfigJson for any type not on that list. That allowlist predated
        // Required/MinValue/MaxValue/ValidationPattern (validation rules meaningful on plain
        // Text/Number/Url/Email/Phone properties, none of which were ever on the list) and was
        // a real bug once those fields existed: SavePropertyAsync accepted them, and every
        // save silently threw them away for exactly the types they matter most on. A property
        // with nothing configured serializes to the same effective empty shape either way (see
        // WikiDatabasePropertyConfig.Parse's null-coalescing), so this changes nothing for any
        // property that was already relying on the old "{}" behavior.
        property.ConfigJson = WikiDatabasePropertyConfig.Serialize(configuration);

        await dbContext.SaveChangesAsync(cancellationToken);
        return property;
    }

    private async Task<Guid> EnsureReciprocalPropertyAsync(
        Guid sourceDatabaseId,
        WikiDatabaseProperty sourceProperty,
        WikiDatabasePropertyConfiguration sourceConfiguration,
        string? requestedName,
        DateTimeOffset now,
        string performedBy,
        CancellationToken cancellationToken)
    {
        var targetDatabaseId = sourceConfiguration.RelatedDatabaseId
            ?? throw new ArgumentException("A reciprocal relation requires a related database.");
        var reciprocal = sourceConfiguration.ReciprocalPropertyId is { } reciprocalId
            ? await dbContext.WikiDatabaseProperties.FirstOrDefaultAsync(item =>
                item.Id == reciprocalId && item.WikiDatabaseId == targetDatabaseId
                    && item.Type == WikiDatabasePropertyTypes.Relation, cancellationToken)
            : null;

        if (reciprocal is null)
        {
            var sourceDatabaseTitle = await dbContext.WikiDatabases
                .Where(item => item.Id == sourceDatabaseId)
                .Select(item => item.Title)
                .SingleAsync(cancellationToken);
            reciprocal = new WikiDatabaseProperty
            {
                WikiDatabaseId = targetDatabaseId,
                Name = string.IsNullOrWhiteSpace(requestedName) ? sourceDatabaseTitle : requestedName.Trim(),
                Type = WikiDatabasePropertyTypes.Relation,
                SortOrder = targetDatabaseId == sourceDatabaseId
                    ? sourceProperty.SortOrder + 1
                    : await NextPropertySortOrderAsync(targetDatabaseId, cancellationToken),
                CreatedAt = now,
                CreatedBy = performedBy
            };
            await dbContext.WikiDatabaseProperties.AddAsync(reciprocal, cancellationToken);
        }
        else if (!string.IsNullOrWhiteSpace(requestedName))
        {
            reciprocal.Name = requestedName.Trim();
            reciprocal.UpdatedAt = now;
            reciprocal.UpdatedBy = performedBy;
        }

        reciprocal.ConfigJson = WikiDatabasePropertyConfig.Serialize(
            WikiDatabasePropertyConfiguration.Empty with
            {
                RelatedDatabaseId = sourceDatabaseId,
                ReciprocalPropertyId = sourceProperty.Id
            });
        return reciprocal.Id;
    }

    private async Task RemoveReciprocalPropertyAsync(
        Guid? reciprocalPropertyId,
        Guid sourcePropertyId,
        DateTimeOffset now,
        string performedBy,
        CancellationToken cancellationToken)
    {
        if (reciprocalPropertyId is not { } reciprocalId)
        {
            return;
        }

        var reciprocal = await dbContext.WikiDatabaseProperties.FirstOrDefaultAsync(
            item => item.Id == reciprocalId && item.Type == WikiDatabasePropertyTypes.Relation, cancellationToken);
        if (reciprocal is null
            || WikiDatabasePropertyConfig.Parse(reciprocal).ReciprocalPropertyId != sourcePropertyId)
        {
            return;
        }

        var rows = await dbContext.WikiDatabaseRows
            .Where(row => row.WikiDatabaseId == reciprocal.WikiDatabaseId)
            .ToListAsync(cancellationToken);
        foreach (var row in rows)
        {
            var values = WikiPropertyValues.ParseObject(row.PropertyValuesJson);
            if (!values.Remove(reciprocal.Id.ToString())) continue;
            row.PropertyValuesJson = WikiPropertyValues.Serialize(values);
            row.UpdatedAt = now;
            row.UpdatedBy = performedBy;
        }
        dbContext.WikiDatabaseProperties.Remove(reciprocal);
    }

    public async Task DeletePropertyAsync(Guid wikiDatabaseId, Guid propertyId, string performedBy, CancellationToken cancellationToken = default)
    {
        await EnsureDatabaseUnlockedAsync(wikiDatabaseId, cancellationToken);
        var property = await dbContext.WikiDatabaseProperties.FirstOrDefaultAsync(
            item => item.Id == propertyId && item.WikiDatabaseId == wikiDatabaseId, cancellationToken);
        if (property is null)
        {
            return;
        }

        if (property.Type == WikiDatabasePropertyTypes.Title)
        {
            throw new InvalidOperationException("The Title property can't be deleted.");
        }

        var now = DateTimeOffset.UtcNow;
        if (property.Type == WikiDatabasePropertyTypes.Relation)
        {
            await RemoveReciprocalPropertyAsync(
                WikiDatabasePropertyConfig.Parse(property).ReciprocalPropertyId,
                property.Id, now, performedBy, cancellationToken);
        }
        var rows = await dbContext.WikiDatabaseRows
            .Where(row => row.WikiDatabaseId == wikiDatabaseId)
            .ToListAsync(cancellationToken);
        foreach (var row in rows)
        {
            var values = WikiPropertyValues.ParseObject(row.PropertyValuesJson);
            if (!values.Remove(property.Id.ToString())) continue;
            row.PropertyValuesJson = WikiPropertyValues.Serialize(values);
            row.UpdatedAt = now;
            row.UpdatedBy = performedBy;
        }
        var rowTemplates = await dbContext.WikiDatabaseRowTemplates
            .Where(template => template.WikiDatabaseId == wikiDatabaseId)
            .ToListAsync(cancellationToken);
        foreach (var template in rowTemplates)
        {
            var defaults = WikiPropertyValues.ParseObject(template.DefaultPropertyValuesJson);
            if (!defaults.Remove(property.Id.ToString())) continue;
            template.DefaultPropertyValuesJson = WikiPropertyValues.Serialize(defaults);
            template.UpdatedAt = now;
            template.UpdatedBy = performedBy;
        }
        dbContext.WikiDatabaseProperties.Remove(property);
        await dbContext.SaveChangesAsync(cancellationToken);
    }

    public async Task<string> StorePropertyFileAsync(
        Guid wikiDatabaseId,
        Guid propertyId,
        string fileName,
        byte[] content,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(content);
        if (content.Length == 0) throw new InvalidOperationException("The file is empty.");
        if (content.Length > WikiFileValues.MaxBytes)
        {
            throw new InvalidOperationException($"Files can be up to {WikiFileValues.MaxBytes / 1024 / 1024} MB.");
        }

        var isFilesProperty = await dbContext.WikiDatabaseProperties.AsNoTracking()
            .AnyAsync(property => property.Id == propertyId && property.WikiDatabaseId == wikiDatabaseId
                && property.Type == WikiDatabasePropertyTypes.Files, cancellationToken);
        if (!isFilesProperty) throw new KeyNotFoundException("That Files property no longer exists.");

        var name = WikiFileValues.CleanFileName(fileName);
        var file = new SentinelImportedFile
        {
            // Not from a Notion import: records which property the upload belongs to instead. The
            // column is unique, so each upload gets its own suffix (80 characters exactly).
            NotionBlockId = $"files-property:{propertyId:N}:{Guid.NewGuid():N}",
            FileName = name,
            ContentType = WikiFileValues.ContentTypeFor(name),
            Content = content,
            SizeBytes = content.LongLength
        };
        await dbContext.SentinelImportedFiles.AddAsync(file, cancellationToken);
        await dbContext.SaveChangesAsync(cancellationToken);
        return WikiFileValues.Format(file.Id, name);
    }

    // F-297: the (lower-case) ids of properties restricted away from this person. The app's own
    // actors (automations, imports - not people) aren't restricted.
    public async Task<IReadOnlySet<string>> HiddenPropertyKeysAsync(Guid wikiDatabaseId, string? username, CancellationToken cancellationToken = default)
    {
        var properties = await dbContext.WikiDatabaseProperties.AsNoTracking().Where(property => property.WikiDatabaseId == wikiDatabaseId).ToListAsync(cancellationToken);
        if (!properties.Any(property => WikiDatabaseColumnAccess.VisibleTo(property).Count > 0)) return new HashSet<string>();
        if (!string.IsNullOrWhiteSpace(username))
        {
            var normalized = username.Trim().ToLowerInvariant();
            if (!await dbContext.AppUsers.AnyAsync(user => user.Username.ToLower() == normalized, cancellationToken)) return new HashSet<string>();
        }
        var owner = await dbContext.WikiDatabases.AsNoTracking().Where(item => item.Id == wikiDatabaseId).Select(item => item.CreatedBy).FirstOrDefaultAsync(cancellationToken);
        return WikiDatabaseColumnAccess.Hidden(properties, username, owner).Select(key => key.ToLowerInvariant()).ToHashSet(StringComparer.OrdinalIgnoreCase);
    }

    public async Task<WikiDatabase?> GetDatabaseForAsync(Guid wikiDatabaseId, string? username, CancellationToken cancellationToken = default)
    {
        var database = await GetDatabaseAsync(wikiDatabaseId, cancellationToken);
        if (database is null) return null;
        var hidden = await HiddenPropertyKeysAsync(wikiDatabaseId, username, cancellationToken);
        if (hidden.Count == 0) return database;
        database.Properties = database.Properties.Where(property => !hidden.Contains(property.Id.ToString())).ToList();
        foreach (var row in database.Rows) row.PropertyValuesJson = WikiDatabaseColumnAccess.Strip(row.PropertyValuesJson, hidden);
        return database;
    }

    public async Task<WikiInlineDatabaseSnapshot?> RedactSnapshotAsync(WikiInlineDatabaseSnapshot? snapshot, string? username, CancellationToken cancellationToken = default) =>
        snapshot is null ? null : WikiDatabaseColumnAccess.Redact(snapshot, await HiddenPropertyKeysAsync(snapshot.Id, username, cancellationToken));

    private static readonly HashSet<string> NotCopiedOnDuplicate =
    [
        WikiDatabasePropertyTypes.Formula, WikiDatabasePropertyTypes.Rollup, WikiDatabasePropertyTypes.UniqueId,
        WikiDatabasePropertyTypes.CreatedTime, WikiDatabasePropertyTypes.CreatedBy,
        WikiDatabasePropertyTypes.LastEditedTime, WikiDatabasePropertyTypes.LastEditedBy, WikiDatabasePropertyTypes.Button
    ];

    public async Task<int> DuplicateRowsAsync(Guid wikiDatabaseId, IReadOnlyCollection<Guid> rowIds, string performedBy, CancellationToken cancellationToken = default)
    {
        if (rowIds.Count == 0) return 0;
        var properties = await dbContext.WikiDatabaseProperties.AsNoTracking()
            .Where(property => property.WikiDatabaseId == wikiDatabaseId)
            .Select(property => new { property.Id, property.Type })
            .ToListAsync(cancellationToken);
        var copied = properties.Where(property => !NotCopiedOnDuplicate.Contains(property.Type)).Select(property => property.Id.ToString()).ToHashSet(StringComparer.OrdinalIgnoreCase);
        var rows = await dbContext.WikiDatabaseRows.AsNoTracking()
            .Where(row => row.WikiDatabaseId == wikiDatabaseId && rowIds.Contains(row.Id) && row.TrashedAt == null)
            .OrderBy(row => row.SortOrder)
            .ToListAsync(cancellationToken);
        foreach (var row in rows)
        {
            var values = new Dictionary<string, JsonNode?>(StringComparer.OrdinalIgnoreCase);
            foreach (var (key, value) in WikiPropertyValues.ParseObject(row.PropertyValuesJson))
                if (copied.Contains(key)) values[key] = value?.DeepClone();
            await SaveRowAsync(wikiDatabaseId, new WikiDatabaseRowEditor
            {
                ParentRowId = row.ParentRowId, BlocksJson = row.BlocksJson, Icon = row.Icon, CoverImageUrl = row.CoverImageUrl, Values = values
            }, performedBy, cancellationToken);
        }
        return rows.Count;
    }

    public async Task<WikiDatabaseRow> SaveRowAsync(
        Guid wikiDatabaseId,
        WikiDatabaseRowEditor editor,
        string performedBy,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(editor);

        var now = DateTimeOffset.UtcNow;
        var row = editor.Id is { } rowId
            ? await dbContext.WikiDatabaseRows.FirstOrDefaultAsync(item => item.Id == rowId && item.WikiDatabaseId == wikiDatabaseId, cancellationToken)
                ?? throw new KeyNotFoundException("The row no longer exists.")
            : null;
        if (row is { TrashedAt: not null })
        {
            // A stale editor tab (opened before the row was trashed elsewhere) shouldn't be
            // able to silently keep editing a trashed row - restore it first.
            throw new InvalidOperationException("This row has been moved to Trash. Restore it before saving changes.");
        }
        var previousValues = row is null
            ? new JsonObject()
            : WikiPropertyValues.ParseObject(row.PropertyValuesJson);

        var isNew = row is null;
        if (isNew)
        {
            // Verified finding: nothing previously stopped a database from growing without
            // bound - GetDatabaseAsync loads every row into memory on every open, and the
            // editor renders them all at once. WikiDatabaseCsvImportLimits.MaxRows (10,000)
            // only ever bounded a single CSV import, not the database's total size, so a
            // database could sail past it one row-by-row create at a time. This is the actual
            // ceiling; MaxRowsPerDatabase intentionally matches the CSV import figure so the
            // two limits read as one consistent number, not two different ones.
            var existingRowCount = await dbContext.WikiDatabaseRows
                .CountAsync(item => item.WikiDatabaseId == wikiDatabaseId && item.TrashedAt == null, cancellationToken);
            if (existingRowCount >= MaxRowsPerDatabase)
            {
                throw new InvalidOperationException(
                    $"This database has reached its {MaxRowsPerDatabase:N0}-row limit. Move older rows to a separate database or trash ones you no longer need before adding more.");
            }
        }
        row ??= new WikiDatabaseRow
        {
            WikiDatabaseId = wikiDatabaseId,
            CreatedAt = now,
            CreatedBy = performedBy,
            SortOrder = await NextRowSortOrderAsync(wikiDatabaseId, cancellationToken)
        };

        await ValidateParentRowAsync(wikiDatabaseId, row.Id, editor.ParentRowId, cancellationToken);
        row.ParentRowId = editor.ParentRowId;

        // .ToLower() matters here, not just style - SQLite's CAST(blob AS TEXT) (what EF
        // translates property.Id.ToString() to) renders a GUID's hex digits UPPERCASE, while
        // every in-memory JSON key derived from Guid.ToString() (WikiPropertyValues.SetText
        // and friends) is lowercase. Without normalizing, the membership/lookup checks below
        // never match - silently breaking the "carry the previous value of a computed property
        // forward on an edit" behavior for every computed type (UniqueId, Formula, Button, the
        // new AiField, etc.), not just failing to reject a client-submitted override.
        var computedPropertyIds = await dbContext.WikiDatabaseProperties
            .Where(property => property.WikiDatabaseId == wikiDatabaseId
                && (property.Type == WikiDatabasePropertyTypes.Formula || property.Type == WikiDatabasePropertyTypes.Rollup
                    || property.Type == WikiDatabasePropertyTypes.LastEditedTime || property.Type == WikiDatabasePropertyTypes.LastEditedBy
                    || property.Type == WikiDatabasePropertyTypes.CreatedBy || property.Type == WikiDatabasePropertyTypes.Button
                    || property.Type == WikiDatabasePropertyTypes.UniqueId || property.Type == WikiDatabasePropertyTypes.AiField))
            .Select(property => property.Id.ToString().ToLower())
            .ToListAsync(cancellationToken);
        var values = new System.Text.Json.Nodes.JsonObject();
        foreach (var (key, value) in editor.Values)
        {
            if (!computedPropertyIds.Contains(key))
            {
                values[key] = value?.DeepClone();
            }
        }
        // F-297: a property hidden from this person keeps what it had; they can't set it.
        foreach (var hiddenKey in await HiddenPropertyKeysAsync(wikiDatabaseId, performedBy, cancellationToken))
        {
            values.Remove(hiddenKey);
            if (previousValues.TryGetPropertyValue(hiddenKey, out var kept)) values[hiddenKey] = kept?.DeepClone();
        }
        if (isNew)
        {
            // UniqueId is assigned exactly once, here, and never re-assigned on edit - the
            // number is the max already used by any sibling row (including trashed ones, so
            // numbers are never reused) plus one, mirroring Notion's auto-increment behavior.
            var uniqueIdProperties = await dbContext.WikiDatabaseProperties
                .Where(property => property.WikiDatabaseId == wikiDatabaseId && property.Type == WikiDatabasePropertyTypes.UniqueId)
                .ToListAsync(cancellationToken);
            if (uniqueIdProperties.Count > 0)
            {
                var siblingValuesJson = await dbContext.WikiDatabaseRows
                    .Where(sibling => sibling.WikiDatabaseId == wikiDatabaseId)
                    .Select(sibling => sibling.PropertyValuesJson)
                    .ToListAsync(cancellationToken);
                foreach (var uniqueIdProperty in uniqueIdProperties)
                {
                    var nextId = siblingValuesJson
                        .Select(json => WikiPropertyValues.GetNumber(WikiPropertyValues.ParseObject(json), uniqueIdProperty.Id))
                        .Where(number => number.HasValue)
                        .Select(number => number!.Value)
                        .DefaultIfEmpty(0m)
                        .Max() + 1;
                    WikiPropertyValues.SetNumber(values, uniqueIdProperty.Id, nextId);
                }
            }
        }
        else
        {
            // UniqueId is excluded from editor.Values above (it's never client-writable), but
            // editor.Values is the *complete* replacement set for this row - without carrying
            // the already-assigned number forward here, every subsequent edit of the row would
            // silently wipe it back to empty.
            foreach (var propertyId in computedPropertyIds)
            {
                if (previousValues.TryGetPropertyValue(propertyId, out var previousValue) && previousValue is not null)
                {
                    values[propertyId] = previousValue.DeepClone();
                }
            }
        }
        var keepValues = !isNew && editor.KeepPropertyValues;
        if (keepValues)
        {
            // Unchanged by this save, so not re-validated either: a page save mustn't fail over a
            // property rule added since the values were set.
            values = (System.Text.Json.Nodes.JsonObject)previousValues.DeepClone();
        }
        else
        {
            var properties = await dbContext.WikiDatabaseProperties
                .Where(property => property.WikiDatabaseId == wikiDatabaseId)
                .ToListAsync(cancellationToken);
            if (isNew)
            {
                // F-053 property defaults: fill blank eligible properties before validation.
                WikiDatabasePropertyDefaults.ApplyDefaults(properties, values, performedBy, now);
            }
            // F-611 done time metadata & F-612 map done state to field.
            SentinelDoneMetadata.Apply(properties, values, isNew ? null : previousValues, now);
            // F-613 derived node title: compute blank Title from TitleFormula when configured.
            SentinelDerivedTitle.Apply(properties, values, performedBy);
            // F-517 formula-based assignee: evaluate AssigneeFormula for blank Person properties.
            ApplyFormulaAssignees(properties, values, performedBy);
            var validationErrors = WikiDatabasePropertyValidation.Validate(properties, values);
            if (validationErrors.Count > 0)
            {
                throw new InvalidOperationException(string.Join(" ", validationErrors));
            }

            await ValidateTimelineDependenciesAsync(wikiDatabaseId, row.Id, values, cancellationToken);
        }
        row.PropertyValuesJson = WikiPropertyValues.Serialize(values);
        var propertyValuesChanged = isNew || !string.Equals(WikiPropertyValues.Serialize(previousValues), row.PropertyValuesJson, StringComparison.Ordinal);
        // Content-affecting fields, mirroring WikiPage's null-preserves convention: a
        // property-only save (e.g. AddInlineRowAsync's blank editor, or a board drag) leaves
        // the row's page body/icon/cover untouched rather than clearing them.
        var contentChanged = editor.BlocksJson is not null;
        if (contentChanged)
        {
            // Optimistic concurrency, opt-in only (ExpectedVersion default 0 skips this) - see
            // WikiDatabaseRowEditor.ExpectedVersion's own comment on why only the interactive
            // page-body editor supplies a nonzero value here. Two admins opening the same row as
            // a page could otherwise silently overwrite each other's edits with no warning, the
            // same risk WikiPage.ContentVersion already closes for wiki pages.
            if (!isNew && editor.ExpectedVersion > 0 && row.ConcurrencyVersion != editor.ExpectedVersion)
            {
                throw new InvalidOperationException(
                    "This row's content was changed by someone else since you loaded it. Reload the page and reapply your changes.");
            }
            row.BlocksJson = string.IsNullOrWhiteSpace(editor.BlocksJson) ? "[]" : editor.BlocksJson;
            if (!isNew)
            {
                row.ConcurrencyVersion++;
            }
        }
        if (editor.Icon is not null)
        {
            row.Icon = string.IsNullOrWhiteSpace(editor.Icon) ? null : editor.Icon.Trim();
        }
        if (editor.CoverImageUrl is not null)
        {
            row.CoverImageUrl = string.IsNullOrWhiteSpace(editor.CoverImageUrl) ? null : editor.CoverImageUrl.Trim();
        }
        row.UpdatedAt = now;
        row.UpdatedBy = performedBy;

        if (isNew)
        {
            await dbContext.WikiDatabaseRows.AddAsync(row, cancellationToken);
        }

        await SynchronizeReciprocalRelationsAsync(
            wikiDatabaseId, row.Id, previousValues, values, now, performedBy, cancellationToken);

        await dbContext.SaveChangesAsync(cancellationToken);

        // Snapshot history tracks the row's page body, not every property/cell edit - a
        // revision is only worth creating when the body itself was part of this save (i.e.
        // opened as a page and saved), same as why SaveInlineCellAsync never calls SaveRowAsync.
        // CreateRevisionCheckpoint additionally lets a silent background autosave persist
        // content without minting a new version on every debounced keystroke burst.
        if (contentChanged && editor.CreateRevisionCheckpoint)
        {
            await CreateRowRevisionAsync(row, performedBy, cancellationToken);
        }

        // Property-only edits (inline cell edits, board drags) and new rows both count as a
        // "row changed" event; a save that only touched the page body/icon/cover does not,
        // since nothing an automation could condition on (property values) actually moved.
        // The automation engine's own write-back node (database.setRowProperty) always saves
        // as this exact actor string specifically so this check can skip re-firing the trigger -
        // without it, a workflow whose write-back targets the database its own
        // database.rowChangedTrigger watches would re-trigger itself forever. This blocks all
        // automation chaining through this trigger, not just self-loops; a bounded, safe
        // default over building real recursion-depth tracking for a narrower guarantee.
        if (propertyValuesChanged && automationTriggerService is not null && performedBy != "automation-engine")
        {
            var triggerPayload = JsonSerializer.Serialize(new { wikiDatabaseId, rowId = row.Id, isNew, values, previousValues, parentRowId = row.ParentRowId });
            await automationTriggerService.TriggerDatabaseRowChangedAsync(wikiDatabaseId, triggerPayload, cancellationToken);
        }
        if (propertyValuesChanged) await NotifyRowChangedAsync(wikiDatabaseId, row.Id, previousValues, values, performedBy, cancellationToken);

        return row;
    }

    private async Task ValidateTimelineDependenciesAsync(
        Guid wikiDatabaseId,
        Guid changedRowId,
        JsonObject proposedValues,
        CancellationToken cancellationToken)
    {
        var timelineConfigJson = await dbContext.WikiDatabaseViews.AsNoTracking()
            .Where(view => view.WikiDatabaseId == wikiDatabaseId && view.Type == WikiDatabaseViewTypes.Timeline)
            .Select(view => view.ConfigJson)
            .ToListAsync(cancellationToken);
        var dependencyPropertyIds = timelineConfigJson
            .Select(configJson => WikiDatabaseViewConfigJson.Parse(configJson).DependencyPropertyId)
            .Where(value => Guid.TryParse(value, out _))
            .Select(value => Guid.Parse(value!))
            .Distinct()
            .ToList();
        if (dependencyPropertyIds.Count == 0)
        {
            return;
        }

        var dependencyProperties = await dbContext.WikiDatabaseProperties.AsNoTracking()
            .Where(property => property.WikiDatabaseId == wikiDatabaseId
                && dependencyPropertyIds.Contains(property.Id)
                && property.Type == WikiDatabasePropertyTypes.Relation)
            .ToListAsync(cancellationToken);
        var rows = await dbContext.WikiDatabaseRows.AsNoTracking()
            .Where(row => row.WikiDatabaseId == wikiDatabaseId)
            .Select(row => new { row.Id, row.PropertyValuesJson })
            .ToListAsync(cancellationToken);
        var validRowIds = rows.Select(row => row.Id).Append(changedRowId).ToHashSet();

        foreach (var dependencyProperty in dependencyProperties)
        {
            if (WikiDatabasePropertyConfig.Parse(dependencyProperty).RelatedDatabaseId != wikiDatabaseId)
            {
                continue;
            }

            var proposedDependencies = WikiPropertyValues.GetMultiSelect(proposedValues, dependencyProperty.Id)
                .Select(value => Guid.TryParse(value, out var rowId) ? new Guid?(rowId) : null)
                .Where(rowId => rowId.HasValue)
                .Select(rowId => rowId!.Value)
                .Distinct()
                .ToList();
            if (proposedDependencies.Any(dependencyRowId => !validRowIds.Contains(dependencyRowId)))
            {
                throw new InvalidOperationException("Timeline dependencies must reference rows in the same database.");
            }

            IReadOnlyDictionary<Guid, IReadOnlyList<Guid>> graph = rows.ToDictionary(
                row => row.Id,
                row => (IReadOnlyList<Guid>)WikiPropertyValues.GetMultiSelect(
                        WikiPropertyValues.ParseObject(row.PropertyValuesJson), dependencyProperty.Id)
                    .Select(value => Guid.TryParse(value, out var dependencyRowId) ? new Guid?(dependencyRowId) : null)
                    .Where(dependencyRowId => dependencyRowId.HasValue)
                    .Select(dependencyRowId => dependencyRowId!.Value)
                    .Distinct()
                    .ToList());
            var mutableGraph = graph.ToDictionary(item => item.Key, item => item.Value);
            mutableGraph[changedRowId] = proposedDependencies;
            WikiDatabaseViewLogic.EnsureAcyclicTimelineDependencies(changedRowId, mutableGraph);
        }
    }

    private async Task ValidateParentRowAsync(
        Guid wikiDatabaseId,
        Guid rowId,
        Guid? proposedParentRowId,
        CancellationToken cancellationToken)
    {
        if (proposedParentRowId is null)
        {
            return;
        }
        if (proposedParentRowId == rowId)
        {
            throw new InvalidOperationException("A database row cannot be its own parent.");
        }

        var rowParents = await dbContext.WikiDatabaseRows
            .AsNoTracking()
            .Where(candidate => candidate.WikiDatabaseId == wikiDatabaseId)
            .Select(candidate => new { candidate.Id, candidate.ParentRowId })
            .ToDictionaryAsync(candidate => candidate.Id, candidate => candidate.ParentRowId, cancellationToken);
        if (!rowParents.ContainsKey(proposedParentRowId.Value))
        {
            throw new InvalidOperationException("A sub-item parent must belong to the same database.");
        }

        // Walk upward from the proposed parent. Reaching this row would create a cycle; a
        // repeated ancestor also rejects already-corrupt cyclic input instead of looping.
        var visited = new HashSet<Guid> { rowId };
        Guid? currentRowId = proposedParentRowId;
        while (currentRowId is { } current)
        {
            if (!visited.Add(current))
            {
                throw new InvalidOperationException("A database row cannot be nested beneath one of its own descendants.");
            }
            if (!rowParents.TryGetValue(current, out currentRowId))
            {
                throw new InvalidOperationException("Every sub-item ancestor must belong to the same database.");
            }
        }
    }

    public async Task<WikiDatabaseBulkUpdateResult> BulkSetPropertyValueAsync(
        Guid wikiDatabaseId, IReadOnlyList<Guid> rowIds, Guid propertyId, JsonNode? value,
        string performedBy, CancellationToken cancellationToken = default)
    {
        var failures = new List<WikiDatabaseBulkUpdateFailure>();
        var succeeded = 0;
        // Sequential, not parallel - each iteration goes through the same SaveRowAsync as a
        // single-row edit (validation, computed-property carry-forward, trigger firing all
        // apply exactly as they would one row at a time), and this dbContext instance is not
        // safe for concurrent use.
        foreach (var rowId in rowIds.Distinct())
        {
            try
            {
                var row = await dbContext.WikiDatabaseRows.AsNoTracking()
                    .FirstOrDefaultAsync(item => item.Id == rowId && item.WikiDatabaseId == wikiDatabaseId, cancellationToken)
                    ?? throw new InvalidOperationException("This row no longer exists.");
                var values = WikiPropertyValues.ParseObject(row.PropertyValuesJson);
                values[propertyId.ToString()] = value?.DeepClone();
                await SaveRowAsync(wikiDatabaseId, new WikiDatabaseRowEditor
                {
                    Id = row.Id,
                    ParentRowId = row.ParentRowId,
                    Values = values.ToDictionary(item => item.Key, item => item.Value)
                }, performedBy, cancellationToken);
                succeeded++;
            }
            catch (Exception ex)
            {
                failures.Add(new WikiDatabaseBulkUpdateFailure(rowId, ex.Message));
            }
        }
        return new WikiDatabaseBulkUpdateResult(succeeded, failures);
    }

    public async Task<WikiDatabaseCsvImportResult> ImportCsvAsync(
        Guid wikiDatabaseId,
        string csv,
        string performedBy,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(csv);

        // Parse and validate the complete document before adding properties or rows. A bad
        // quote/header therefore cannot leave a half-created schema behind, while row-local
        // shape/value problems can be reported and safely skipped below.
        var records = ParseBoundedCsv(csv);
        if (records.Count == 0)
        {
            throw new ArgumentException("CSV must contain a header row.", nameof(csv));
        }

        var headers = records[0]
            .Select((header, index) => (index == 0 ? header.TrimStart('\uFEFF') : header).Trim())
            .ToList();
        for (var index = 0; index < headers.Count; index++)
        {
            if (headers[index].Length == 0)
            {
                throw new ArgumentException($"CSV header column {index + 1} is blank.", nameof(csv));
            }
            if (headers[index].Length > MaxCsvHeaderCharacters)
            {
                throw new ArgumentException(
                    $"CSV header column {index + 1} exceeds the {MaxCsvHeaderCharacters}-character limit.",
                    nameof(csv));
            }
        }
        var duplicateHeader = headers
            .GroupBy(header => header, StringComparer.OrdinalIgnoreCase)
            .FirstOrDefault(group => group.Count() > 1);
        if (duplicateHeader is not null)
        {
            throw new ArgumentException($"CSV contains duplicate header '{duplicateHeader.Key}'.", nameof(csv));
        }

        if (!await dbContext.WikiDatabases.AsNoTracking().AnyAsync(
                database => database.Id == wikiDatabaseId && database.TrashedAt == null,
                cancellationToken))
        {
            throw new KeyNotFoundException("The database no longer exists.");
        }

        var existingProperties = await dbContext.WikiDatabaseProperties.AsNoTracking()
            .Where(property => property.WikiDatabaseId == wikiDatabaseId)
            .OrderBy(property => property.SortOrder)
            .ToListAsync(cancellationToken);
        var titleProperties = existingProperties
            .Where(property => property.Type == WikiDatabasePropertyTypes.Title)
            .ToList();
        if (titleProperties.Count != 1)
        {
            throw new InvalidOperationException("The target database must have exactly one Title property before importing CSV.");
        }

        var warnings = new List<string>();
        var suppressedWarnings = 0;
        var mappings = new WikiDatabaseProperty?[headers.Count];
        mappings[0] = titleProperties[0];
        var propertiesToCreate = new List<(int ColumnIndex, string Name)>();
        var propertiesByName = existingProperties
            .GroupBy(property => property.Name, StringComparer.OrdinalIgnoreCase)
            .ToDictionary(group => group.Key, group => group.ToList(), StringComparer.OrdinalIgnoreCase);

        for (var index = 1; index < headers.Count; index++)
        {
            if (!propertiesByName.TryGetValue(headers[index], out var matchingProperties))
            {
                propertiesToCreate.Add((index, headers[index]));
                continue;
            }
            if (matchingProperties.Count != 1)
            {
                throw new InvalidOperationException(
                    $"The target database contains multiple properties named '{headers[index]}', so that CSV column is ambiguous.");
            }

            var property = matchingProperties[0];
            if (property.Id == titleProperties[0].Id)
            {
                throw new ArgumentException(
                    $"CSV column '{headers[index]}' maps to the Title property already assigned to the first column.",
                    nameof(csv));
            }
            if (IsCsvSystemManagedProperty(property.Type))
            {
                AddCsvWarning(
                    warnings,
                    ref suppressedWarnings,
                    $"CSV column '{headers[index]}' maps to read-only property '{property.Name}' and was ignored.");
                continue;
            }
            if (property.Type == WikiDatabasePropertyTypes.Relation)
            {
                AddCsvWarning(
                    warnings,
                    ref suppressedWarnings,
                    $"CSV column '{headers[index]}' maps to Relation property '{property.Name}', whose row links cannot be resolved safely from standalone CSV, and was ignored.");
                continue;
            }

            mappings[index] = property;
        }

        var rowsToImport = new List<(int SourceRowNumber, List<string> Fields)>();
        var rowsSkipped = 0;
        for (var recordIndex = 1; recordIndex < records.Count; recordIndex++)
        {
            var sourceRowNumber = recordIndex + 1;
            var fields = records[recordIndex];
            if (fields.All(string.IsNullOrWhiteSpace))
            {
                rowsSkipped++;
                AddCsvWarning(warnings, ref suppressedWarnings, $"Row {sourceRowNumber} is blank and was skipped.");
                continue;
            }
            if (fields.Count != headers.Count)
            {
                rowsSkipped++;
                AddCsvWarning(
                    warnings,
                    ref suppressedWarnings,
                    $"Row {sourceRowNumber} has {fields.Count} column(s); expected {headers.Count}. The row was skipped.");
                continue;
            }
            if (string.IsNullOrWhiteSpace(fields[0]))
            {
                rowsSkipped++;
                AddCsvWarning(warnings, ref suppressedWarnings, $"Row {sourceRowNumber} has no title and was skipped.");
                continue;
            }
            rowsToImport.Add((sourceRowNumber, fields));
        }

        // A header-only file (or one whose every data record was rejected) must not mutate
        // the target schema merely because it named columns that do not exist yet.
        if (rowsToImport.Count == 0)
        {
            if (suppressedWarnings > 0)
            {
                warnings.Add($"{suppressedWarnings:N0} additional CSV import warning(s) were omitted.");
            }
            return new WikiDatabaseCsvImportResult(0, rowsSkipped, 0, warnings);
        }

        foreach (var (columnIndex, name) in propertiesToCreate)
        {
            mappings[columnIndex] = await SavePropertyAsync(
                wikiDatabaseId,
                new WikiDatabasePropertyEditor { Name = name, Type = WikiDatabasePropertyTypes.Text },
                performedBy,
                cancellationToken);
        }

        var rowsImported = 0;
        foreach (var (sourceRowNumber, fields) in rowsToImport)
        {
            cancellationToken.ThrowIfCancellationRequested();
            var values = new JsonObject();
            for (var columnIndex = 0; columnIndex < mappings.Length; columnIndex++)
            {
                var property = mappings[columnIndex];
                if (property is null)
                {
                    continue;
                }
                SetCsvImportValue(
                    values,
                    property,
                    fields[columnIndex],
                    sourceRowNumber,
                    warnings,
                    ref suppressedWarnings);
            }

            await SaveRowAsync(
                wikiDatabaseId,
                new WikiDatabaseRowEditor
                {
                    ParentRowId = null,
                    Values = values.ToDictionary(item => item.Key, item => item.Value)
                },
                performedBy,
                cancellationToken);
            rowsImported++;
        }

        if (suppressedWarnings > 0)
        {
            warnings.Add($"{suppressedWarnings:N0} additional CSV import warning(s) were omitted.");
        }
        return new WikiDatabaseCsvImportResult(
            rowsImported,
            rowsSkipped,
            propertiesToCreate.Count,
            warnings);
    }

    private static bool IsCsvSystemManagedProperty(string propertyType) => propertyType is
        WikiDatabasePropertyTypes.Formula
        or WikiDatabasePropertyTypes.Rollup
        or WikiDatabasePropertyTypes.CreatedTime
        or WikiDatabasePropertyTypes.CreatedBy
        or WikiDatabasePropertyTypes.LastEditedTime
        or WikiDatabasePropertyTypes.LastEditedBy
        or WikiDatabasePropertyTypes.Button
        or WikiDatabasePropertyTypes.UniqueId
        or WikiDatabasePropertyTypes.Verification;

    private static void SetCsvImportValue(
        JsonObject values,
        WikiDatabaseProperty property,
        string rawValue,
        int sourceRowNumber,
        List<string> warnings,
        ref int suppressedWarnings)
    {
        if (property.Type == WikiDatabasePropertyTypes.Title)
        {
            WikiPropertyValues.SetText(values, property.Id, rawValue.Trim());
            return;
        }
        if (string.IsNullOrWhiteSpace(rawValue))
        {
            return;
        }

        var value = rawValue.Trim();
        switch (property.Type)
        {
            case WikiDatabasePropertyTypes.Number:
                if (decimal.TryParse(value, NumberStyles.Number, CultureInfo.InvariantCulture, out var number))
                {
                    WikiPropertyValues.SetNumber(values, property.Id, number);
                }
                else
                {
                    AddCsvWarning(
                        warnings,
                        ref suppressedWarnings,
                        $"Row {sourceRowNumber}: '{CsvWarningValue(value)}' is not a valid number for '{property.Name}'; the value was left empty.");
                }
                break;
            case WikiDatabasePropertyTypes.Checkbox:
                if (value.Equals("true", StringComparison.OrdinalIgnoreCase)
                    || value.Equals("yes", StringComparison.OrdinalIgnoreCase)
                    || value.Equals("y", StringComparison.OrdinalIgnoreCase)
                    || value.Equals("on", StringComparison.OrdinalIgnoreCase)
                    || value == "1")
                {
                    WikiPropertyValues.SetCheckbox(values, property.Id, true);
                }
                else if (value.Equals("false", StringComparison.OrdinalIgnoreCase)
                    || value.Equals("no", StringComparison.OrdinalIgnoreCase)
                    || value.Equals("n", StringComparison.OrdinalIgnoreCase)
                    || value.Equals("off", StringComparison.OrdinalIgnoreCase)
                    || value == "0")
                {
                    WikiPropertyValues.SetCheckbox(values, property.Id, false);
                }
                else
                {
                    AddCsvWarning(
                        warnings,
                        ref suppressedWarnings,
                        $"Row {sourceRowNumber}: '{CsvWarningValue(value)}' is not a valid checkbox value for '{property.Name}'; the value was left unchecked.");
                }
                break;
            case WikiDatabasePropertyTypes.Date:
                if (DateTimeOffset.TryParse(
                        value,
                        CultureInfo.InvariantCulture,
                        DateTimeStyles.AllowWhiteSpaces | DateTimeStyles.AssumeUniversal,
                        out var date))
                {
                    WikiPropertyValues.SetDate(values, property.Id, date);
                }
                else
                {
                    AddCsvWarning(
                        warnings,
                        ref suppressedWarnings,
                        $"Row {sourceRowNumber}: '{CsvWarningValue(value)}' is not a valid date for '{property.Name}'; the value was left empty.");
                }
                break;
            case WikiDatabasePropertyTypes.Select:
            case WikiDatabasePropertyTypes.Status:
                var optionId = ResolveCsvOptionId(property, value);
                if (optionId is null)
                {
                    AddCsvWarning(
                        warnings,
                        ref suppressedWarnings,
                        $"Row {sourceRowNumber}: '{CsvWarningValue(value)}' is not a configured option for '{property.Name}'; the value was left empty.");
                }
                else
                {
                    WikiPropertyValues.SetText(values, property.Id, optionId);
                }
                break;
            case WikiDatabasePropertyTypes.MultiSelect:
                var selectedOptionIds = new List<string>();
                var invalidOptions = new List<string>();
                foreach (var candidate in SplitCsvCollection(value))
                {
                    var selectedOptionId = ResolveCsvOptionId(property, candidate);
                    if (selectedOptionId is null)
                    {
                        invalidOptions.Add(candidate);
                    }
                    else if (!selectedOptionIds.Contains(selectedOptionId, StringComparer.Ordinal))
                    {
                        selectedOptionIds.Add(selectedOptionId);
                    }
                }
                if (invalidOptions.Count > 0)
                {
                    AddCsvWarning(
                        warnings,
                        ref suppressedWarnings,
                        $"Row {sourceRowNumber}: {invalidOptions.Count} unconfigured option(s) for '{property.Name}' were ignored ({string.Join(", ", invalidOptions.Take(3).Select(CsvWarningValue))}).");
                }
                WikiPropertyValues.SetMultiSelect(values, property.Id, selectedOptionIds);
                break;
            case WikiDatabasePropertyTypes.Person:
            case WikiDatabasePropertyTypes.Files:
                WikiPropertyValues.SetMultiSelect(values, property.Id, SplitCsvCollection(value));
                break;
            case WikiDatabasePropertyTypes.Text:
            case WikiDatabasePropertyTypes.Url:
            case WikiDatabasePropertyTypes.Email:
            case WikiDatabasePropertyTypes.Phone:
            case WikiDatabasePropertyTypes.Place:
                WikiPropertyValues.SetText(values, property.Id, rawValue);
                break;
            default:
                AddCsvWarning(
                    warnings,
                    ref suppressedWarnings,
                    $"Row {sourceRowNumber}: '{property.Name}' uses an unsupported property type and was ignored.");
                break;
        }
    }

    private static string? ResolveCsvOptionId(WikiDatabaseProperty property, string candidate)
    {
        var options = WikiDatabasePropertyConfig.GetOptions(property);
        var exactIdMatches = options
            .Where(item => string.Equals(item.Id, candidate, StringComparison.Ordinal))
            .ToList();
        if (exactIdMatches.Count == 1)
        {
            return exactIdMatches[0].Id;
        }
        var labelMatches = options
            .Where(item => string.Equals(item.Label, candidate, StringComparison.OrdinalIgnoreCase))
            .ToList();
        return labelMatches.Count == 1 ? labelMatches[0].Id : null;
    }

    private static IReadOnlyList<string> SplitCsvCollection(string value) => value
        .Split([',', ';'], StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries)
        .Distinct(StringComparer.OrdinalIgnoreCase)
        .ToList();

    private static string CsvWarningValue(string value)
    {
        var singleLine = value.Replace('\r', ' ').Replace('\n', ' ');
        return singleLine.Length <= 80 ? singleLine : $"{singleLine[..77]}...";
    }

    private static void AddCsvWarning(List<string> warnings, ref int suppressedWarnings, string warning)
    {
        if (warnings.Count < MaxCsvWarnings)
        {
            warnings.Add(warning);
        }
        else
        {
            suppressedWarnings++;
        }
    }

    private static List<List<string>> ParseBoundedCsv(string csv)
    {
        if (Encoding.UTF8.GetByteCount(csv) > WikiDatabaseCsvImportLimits.MaxFileBytes)
        {
            throw new ArgumentException(
                $"CSV exceeds the {WikiDatabaseCsvImportLimits.MaxFileBytes / 1024 / 1024} MB import limit.",
                nameof(csv));
        }

        var records = new List<List<string>>();
        var record = new List<string>();
        var field = new StringBuilder();
        var quoted = false;
        var quoteClosed = false;
        var recordStarted = false;

        void AppendCharacter(char character)
        {
            if (field.Length >= MaxCsvFieldCharacters)
            {
                throw new ArgumentException(
                    $"CSV row {records.Count + 1} contains a field longer than {MaxCsvFieldCharacters:N0} characters.",
                    nameof(csv));
            }
            field.Append(character);
            recordStarted = true;
        }

        void CompleteField()
        {
            record.Add(field.ToString());
            if (record.Count > WikiDatabaseCsvImportLimits.MaxColumns)
            {
                throw new ArgumentException(
                    $"CSV row {records.Count + 1} exceeds the {WikiDatabaseCsvImportLimits.MaxColumns}-column limit.",
                    nameof(csv));
            }
            field.Clear();
            quoteClosed = false;
            recordStarted = true;
        }

        void CompleteRecord()
        {
            CompleteField();
            records.Add(record);
            if (records.Count > WikiDatabaseCsvImportLimits.MaxRows + 1)
            {
                throw new ArgumentException(
                    $"CSV exceeds the {WikiDatabaseCsvImportLimits.MaxRows:N0}-row import limit.",
                    nameof(csv));
            }
            record = [];
            recordStarted = false;
        }

        for (var index = 0; index < csv.Length; index++)
        {
            var character = csv[index];
            if (character == '\0')
            {
                throw new ArgumentException(
                    $"CSV row {records.Count + 1} contains a null character.",
                    nameof(csv));
            }
            if (quoted)
            {
                if (character == '"')
                {
                    if (index + 1 < csv.Length && csv[index + 1] == '"')
                    {
                        AppendCharacter('"');
                        index++;
                    }
                    else
                    {
                        quoted = false;
                        quoteClosed = true;
                    }
                }
                else
                {
                    AppendCharacter(character);
                }
                continue;
            }

            if (quoteClosed)
            {
                if (character is ' ' or '\t')
                {
                    continue;
                }
                if (character == ',')
                {
                    CompleteField();
                    continue;
                }
                if (character is '\r' or '\n')
                {
                    if (character == '\r' && index + 1 < csv.Length && csv[index + 1] == '\n')
                    {
                        index++;
                    }
                    CompleteRecord();
                    continue;
                }
                throw new ArgumentException(
                    $"CSV row {records.Count + 1} contains an unexpected character after a closing quote.",
                    nameof(csv));
            }

            if (character == '"')
            {
                if (field.Length != 0)
                {
                    throw new ArgumentException(
                        $"CSV row {records.Count + 1} contains an unexpected quote in an unquoted field.",
                        nameof(csv));
                }
                quoted = true;
                recordStarted = true;
            }
            else if (character == ',')
            {
                CompleteField();
            }
            else if (character is '\r' or '\n')
            {
                if (character == '\r' && index + 1 < csv.Length && csv[index + 1] == '\n')
                {
                    index++;
                }
                CompleteRecord();
            }
            else
            {
                AppendCharacter(character);
            }
        }

        if (quoted)
        {
            throw new ArgumentException($"CSV row {records.Count + 1} has an unterminated quoted field.", nameof(csv));
        }
        if (recordStarted || record.Count > 0 || field.Length > 0 || quoteClosed)
        {
            CompleteRecord();
        }
        return records;
    }

    public async Task<IReadOnlyList<WikiDatabaseRowTemplate>> ListRowTemplatesAsync(
        Guid wikiDatabaseId,
        CancellationToken cancellationToken = default) =>
        await dbContext.WikiDatabaseRowTemplates
            .AsNoTracking()
            .Where(template => template.WikiDatabaseId == wikiDatabaseId)
            .OrderBy(template => template.Name)
            .ToListAsync(cancellationToken);

    public async Task<WikiDatabaseRowTemplate> CreateRowTemplateFromRowAsync(
        Guid wikiDatabaseId,
        Guid sourceRowId,
        string name,
        string performedBy,
        CancellationToken cancellationToken = default)
    {
        await EnsureDatabaseUnlockedAsync(wikiDatabaseId, cancellationToken);
        var normalizedName = NormalizeRowTemplateName(name);
        if (await dbContext.WikiDatabaseRowTemplates.AnyAsync(
                template => template.WikiDatabaseId == wikiDatabaseId && template.NormalizedName == normalizedName,
                cancellationToken))
        {
            throw new InvalidOperationException("A row template with that name already exists in this database.");
        }

        var sourceRow = await dbContext.WikiDatabaseRows.AsNoTracking()
            .FirstOrDefaultAsync(
                row => row.Id == sourceRowId && row.WikiDatabaseId == wikiDatabaseId && row.TrashedAt == null,
                cancellationToken)
            ?? throw new InvalidOperationException("Choose an active row from this database as the template source.");
        var reusablePropertyIds = (await dbContext.WikiDatabaseProperties.AsNoTracking()
                .Where(property => property.WikiDatabaseId == wikiDatabaseId)
                .Select(property => new { property.Id, property.Type })
                .ToListAsync(cancellationToken))
            .Where(property => IsReusableTemplateProperty(property.Type))
            .Select(property => property.Id.ToString())
            .ToHashSet(StringComparer.Ordinal);
        var sourceValues = WikiPropertyValues.ParseObject(sourceRow.PropertyValuesJson);
        var defaults = new JsonObject();
        foreach (var (propertyId, value) in sourceValues)
        {
            if (value is not null && reusablePropertyIds.Contains(propertyId))
            {
                defaults[propertyId] = value.DeepClone();
            }
        }

        var template = new WikiDatabaseRowTemplate
        {
            WikiDatabaseId = wikiDatabaseId,
            Name = name.Trim(),
            NormalizedName = normalizedName,
            BlocksJson = sourceRow.BlocksJson,
            DefaultPropertyValuesJson = WikiPropertyValues.Serialize(defaults),
            Icon = sourceRow.Icon,
            CoverImageUrl = sourceRow.CoverImageUrl,
            CreatedAt = DateTimeOffset.UtcNow,
            CreatedBy = performedBy
        };
        await dbContext.WikiDatabaseRowTemplates.AddAsync(template, cancellationToken);
        await dbContext.SaveChangesAsync(cancellationToken);
        return template;
    }

    public async Task<WikiDatabaseRow> CreateRowFromTemplateAsync(
        Guid wikiDatabaseId,
        Guid templateId,
        Guid? parentRowId,
        string performedBy,
        string? title = null,
        CancellationToken cancellationToken = default)
    {
        var template = await dbContext.WikiDatabaseRowTemplates.AsNoTracking()
            .FirstOrDefaultAsync(
                item => item.Id == templateId && item.WikiDatabaseId == wikiDatabaseId,
                cancellationToken)
            ?? throw new InvalidOperationException("The selected row template no longer exists in this database.");
        var properties = await dbContext.WikiDatabaseProperties.AsNoTracking()
            .Where(property => property.WikiDatabaseId == wikiDatabaseId)
            .Select(property => new { property.Id, property.Type })
            .ToListAsync(cancellationToken);
        var reusablePropertyIds = properties
            .Where(property => IsReusableTemplateProperty(property.Type))
            .Select(property => property.Id.ToString())
            .ToHashSet(StringComparer.Ordinal);
        var storedDefaults = WikiPropertyValues.ParseObject(template.DefaultPropertyValuesJson);
        var values = new JsonObject();
        foreach (var (propertyId, value) in storedDefaults)
        {
            if (value is not null && reusablePropertyIds.Contains(propertyId))
            {
                values[propertyId] = value.DeepClone();
            }
        }
        if (!string.IsNullOrWhiteSpace(title) && properties.FirstOrDefault(property => property.Type == WikiDatabasePropertyTypes.Title) is { } titleProperty)
        {
            WikiPropertyValues.SetText(values, titleProperty.Id, title.Trim());
        }
        var blocks = WikiBlockJson.ParseBlocks(template.BlocksJson)
            .Select(block => block with { Id = Guid.NewGuid() })
            .ToList();

        return await SaveRowAsync(wikiDatabaseId, new WikiDatabaseRowEditor
        {
            ParentRowId = parentRowId,
            BlocksJson = WikiBlockJson.Serialize(blocks),
            Icon = template.Icon ?? string.Empty,
            CoverImageUrl = template.CoverImageUrl ?? string.Empty,
            Values = values.ToDictionary(item => item.Key, item => item.Value)
        }, performedBy, cancellationToken);
    }

    public async Task DeleteRowTemplateAsync(
        Guid wikiDatabaseId,
        Guid templateId,
        CancellationToken cancellationToken = default)
    {
        await EnsureDatabaseUnlockedAsync(wikiDatabaseId, cancellationToken);
        var template = await dbContext.WikiDatabaseRowTemplates.FirstOrDefaultAsync(
            item => item.Id == templateId && item.WikiDatabaseId == wikiDatabaseId,
            cancellationToken);
        if (template is null)
        {
            return;
        }
        dbContext.WikiDatabaseRowTemplates.Remove(template);
        await dbContext.SaveChangesAsync(cancellationToken);
    }

    private static bool IsReusableTemplateProperty(string propertyType) => propertyType is not (
        WikiDatabasePropertyTypes.Title
        or WikiDatabasePropertyTypes.Formula
        or WikiDatabasePropertyTypes.Rollup
        or WikiDatabasePropertyTypes.CreatedTime
        or WikiDatabasePropertyTypes.CreatedBy
        or WikiDatabasePropertyTypes.LastEditedTime
        or WikiDatabasePropertyTypes.LastEditedBy
        or WikiDatabasePropertyTypes.Button
        or WikiDatabasePropertyTypes.UniqueId
        or WikiDatabasePropertyTypes.Verification);

    private static string NormalizeRowTemplateName(string name)
    {
        var trimmed = name?.Trim() ?? string.Empty;
        if (trimmed.Length == 0)
        {
            throw new ArgumentException("A row template name is required.", nameof(name));
        }
        if (trimmed.Length > 120)
        {
            throw new ArgumentException("Row template names cannot exceed 120 characters.", nameof(name));
        }
        return trimmed.ToUpperInvariant();
    }

    private async Task SynchronizeReciprocalRelationsAsync(
        Guid sourceDatabaseId,
        Guid sourceRowId,
        JsonObject previousValues,
        JsonObject currentValues,
        DateTimeOffset now,
        string performedBy,
        CancellationToken cancellationToken)
    {
        var relationProperties = await dbContext.WikiDatabaseProperties.AsNoTracking()
            .Where(property => property.WikiDatabaseId == sourceDatabaseId
                && property.Type == WikiDatabasePropertyTypes.Relation)
            .ToListAsync(cancellationToken);

        foreach (var relationProperty in relationProperties)
        {
            var config = WikiDatabasePropertyConfig.Parse(relationProperty);
            if (config.RelatedDatabaseId is not { } targetDatabaseId
                || config.ReciprocalPropertyId is not { } reciprocalPropertyId)
            {
                continue;
            }

            var reciprocalProperty = await dbContext.WikiDatabaseProperties.AsNoTracking().FirstOrDefaultAsync(property =>
                property.Id == reciprocalPropertyId
                    && property.WikiDatabaseId == targetDatabaseId
                    && property.Type == WikiDatabasePropertyTypes.Relation,
                cancellationToken);
            if (reciprocalProperty is null
                || WikiDatabasePropertyConfig.Parse(reciprocalProperty).ReciprocalPropertyId != relationProperty.Id)
            {
                continue;
            }

            var previousIds = WikiPropertyValues.GetMultiSelect(previousValues, relationProperty.Id)
                .Where(value => Guid.TryParse(value, out _))
                .ToHashSet(StringComparer.Ordinal);
            var currentIds = WikiPropertyValues.GetMultiSelect(currentValues, relationProperty.Id)
                .Where(value => Guid.TryParse(value, out _))
                .ToHashSet(StringComparer.Ordinal);
            var affectedIds = previousIds.Union(currentIds)
                .Select(Guid.Parse)
                .ToList();
            if (affectedIds.Count == 0)
            {
                continue;
            }

            var targetRows = await dbContext.WikiDatabaseRows
                .Where(row => row.WikiDatabaseId == targetDatabaseId && affectedIds.Contains(row.Id))
                .ToListAsync(cancellationToken);
            foreach (var targetRow in targetRows)
            {
                var targetValues = WikiPropertyValues.ParseObject(targetRow.PropertyValuesJson);
                var reverseIds = WikiPropertyValues.GetMultiSelect(targetValues, reciprocalPropertyId)
                    .ToHashSet(StringComparer.Ordinal);
                if (currentIds.Contains(targetRow.Id.ToString()))
                {
                    reverseIds.Add(sourceRowId.ToString());
                }
                else
                {
                    reverseIds.Remove(sourceRowId.ToString());
                }
                WikiPropertyValues.SetMultiSelect(targetValues, reciprocalPropertyId, reverseIds.ToList());
                targetRow.PropertyValuesJson = WikiPropertyValues.Serialize(targetValues);
                targetRow.UpdatedAt = now;
                targetRow.UpdatedBy = performedBy;
            }
        }
    }

    private async Task ValidatePropertyConfigurationAsync(
        Guid wikiDatabaseId,
        Guid propertyId,
        string propertyType,
        WikiDatabasePropertyConfiguration configuration,
        CancellationToken cancellationToken)
    {
        if (propertyType == WikiDatabasePropertyTypes.Formula)
        {
            var availablePropertyNames = await dbContext.WikiDatabaseProperties.AsNoTracking()
                .Where(property => property.WikiDatabaseId == wikiDatabaseId && property.Id != propertyId)
                .Select(property => property.Name)
                .ToListAsync(cancellationToken);
            WikiDatabaseComputation.ValidateFormula(configuration.FormulaExpression ?? string.Empty, availablePropertyNames);
            return;
        }

        if (propertyType == WikiDatabasePropertyTypes.Person && !string.IsNullOrWhiteSpace(configuration.AssigneeFormula))
        {
            var availablePropertyNames = await dbContext.WikiDatabaseProperties.AsNoTracking()
                .Where(property => property.WikiDatabaseId == wikiDatabaseId && property.Id != propertyId)
                .Select(property => property.Name)
                .ToListAsync(cancellationToken);
            availablePropertyNames.Add("CurrentUser");
            WikiDatabaseComputation.ValidateFormula(configuration.AssigneeFormula, availablePropertyNames);
            return;
        }

        if (propertyType == WikiDatabasePropertyTypes.Relation)
        {
            if (configuration.RelatedDatabaseId is not { } relatedDatabaseId
                || !await dbContext.WikiDatabases.AnyAsync(item => item.Id == relatedDatabaseId, cancellationToken))
            {
                throw new ArgumentException("A relation must target an existing Sentinel database.");
            }
            return;
        }

        // A Button with no workflow bound yet is allowed (an admin creating the property
        // before finishing Automation setup elsewhere) - only reject a workflow id that
        // doesn't actually exist.
        if (propertyType == WikiDatabasePropertyTypes.Button)
        {
            if (configuration.AutomationWorkflowId is { } workflowId
                && !await dbContext.AutomationWorkflows.AnyAsync(item => item.Id == workflowId, cancellationToken))
            {
                throw new ArgumentException("The selected automation workflow does not exist.");
            }
            return;
        }

        if (propertyType != WikiDatabasePropertyTypes.Rollup)
        {
            return;
        }

        if (configuration.RelationPropertyId is not { } relationPropertyId)
        {
            throw new ArgumentException("A rollup requires a relation property.");
        }
        var relationProperty = await dbContext.WikiDatabaseProperties.AsNoTracking()
            .FirstOrDefaultAsync(item => item.Id == relationPropertyId
                && item.WikiDatabaseId == wikiDatabaseId
                && item.Type == WikiDatabasePropertyTypes.Relation, cancellationToken)
            ?? throw new ArgumentException("The selected relation property does not exist in this database.");
        var relationConfig = WikiDatabasePropertyConfig.Parse(relationProperty);
        if (relationConfig.RelatedDatabaseId is not { } rollupRelatedDatabaseId
            || configuration.RollupPropertyId is not { } rollupPropertyId
            || !await dbContext.WikiDatabaseProperties.AnyAsync(item =>
                item.WikiDatabaseId == rollupRelatedDatabaseId && item.Id == rollupPropertyId, cancellationToken))
        {
            throw new ArgumentException("The selected rollup property does not exist in the related database.");
        }
        if (!WikiDatabaseRollupAggregations.All.Contains(configuration.RollupAggregation ?? string.Empty))
        {
            throw new ArgumentException("Choose a supported rollup calculation.");
        }
        if (relationProperty.Id == propertyId)
        {
            throw new ArgumentException("A rollup cannot use itself as its relation.");
        }
    }

    // F-517 formula-based assignee: evaluates AssigneeFormula on blank Person properties.
    private static void ApplyFormulaAssignees(
        IReadOnlyList<WikiDatabaseProperty> properties,
        System.Text.Json.Nodes.JsonObject values,
        string performedBy)
    {
        foreach (var property in properties.Where(p => p.Type == WikiDatabasePropertyTypes.Person))
        {
            if (WikiPropertyValues.GetMultiSelect(values, property.Id).Count > 0) continue;
            var formula = WikiDatabasePropertyConfig.Parse(property).AssigneeFormula;
            if (string.IsNullOrWhiteSpace(formula)) continue;

            var evaluated = WikiDatabaseComputation.EvaluateForRow(formula, properties, values, performedBy);
            if (string.IsNullOrWhiteSpace(evaluated) || evaluated.StartsWith('#')) continue;

            var assignees = evaluated
                .Split([',', ';'], StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries)
                .Select(token => token.Equals("@me", StringComparison.OrdinalIgnoreCase) ? performedBy : token)
                .Where(name => !string.IsNullOrWhiteSpace(name))
                .Distinct(StringComparer.OrdinalIgnoreCase)
                .ToList();
            if (assignees.Count > 0)
            {
                WikiPropertyValues.SetMultiSelect(values, property.Id, assignees);
            }
        }
    }

    public async Task<IReadOnlyList<WikiDatabaseRow>> ListTrashedRowsAsync(Guid wikiDatabaseId, CancellationToken cancellationToken = default)
    {
        var rows = await dbContext.WikiDatabaseRows
            .AsNoTracking()
            .Where(row => row.WikiDatabaseId == wikiDatabaseId && row.TrashedAt != null)
            .ToListAsync(cancellationToken);

        // SQLite can't translate ORDER BY on a DateTimeOffset column - order client-side
        // after materializing (same pattern used throughout this app).
        return rows.OrderByDescending(row => row.TrashedAt).ToList();
    }

    public async Task TrashRowAsync(Guid wikiDatabaseId, Guid rowId, string performedBy, CancellationToken cancellationToken = default)
    {
        var row = await dbContext.WikiDatabaseRows.FirstOrDefaultAsync(item => item.Id == rowId && item.WikiDatabaseId == wikiDatabaseId, cancellationToken);
        if (row is null || row.TrashedAt is not null)
        {
            return;
        }

        // Deliberately leaves other rows' Relation references and child ParentRowId values
        // alone - trash is reversible. Children remain active and normal views render them as
        // roots while their parent is hidden; restoring the parent restores the hierarchy.
        row.TrashedAt = DateTimeOffset.UtcNow;
        row.UpdatedAt = row.TrashedAt;
        row.UpdatedBy = performedBy;
        await dbContext.SaveChangesAsync(cancellationToken);
    }

    public async Task RestoreRowAsync(Guid wikiDatabaseId, Guid rowId, string performedBy, CancellationToken cancellationToken = default)
    {
        var row = await dbContext.WikiDatabaseRows.FirstOrDefaultAsync(item => item.Id == rowId && item.WikiDatabaseId == wikiDatabaseId, cancellationToken);
        if (row is null || row.TrashedAt is null)
        {
            return;
        }

        row.TrashedAt = null;
        row.UpdatedAt = DateTimeOffset.UtcNow;
        row.UpdatedBy = performedBy;
        await dbContext.SaveChangesAsync(cancellationToken);
    }

    public async Task DeleteRowPermanentlyAsync(Guid wikiDatabaseId, Guid rowId, string performedBy, CancellationToken cancellationToken = default)
    {
        var row = await dbContext.WikiDatabaseRows.FirstOrDefaultAsync(item => item.Id == rowId && item.WikiDatabaseId == wikiDatabaseId, cancellationToken);
        if (row is null)
        {
            return;
        }

        var now = DateTimeOffset.UtcNow;
        var inboundRelations = (await dbContext.WikiDatabaseProperties.AsNoTracking()
                .Where(property => property.Type == WikiDatabasePropertyTypes.Relation)
                .ToListAsync(cancellationToken))
            .Where(property => WikiDatabasePropertyConfig.Parse(property).RelatedDatabaseId == wikiDatabaseId)
            .ToList();
        foreach (var relation in inboundRelations)
        {
            var sourceRows = await dbContext.WikiDatabaseRows
                .Where(item => item.WikiDatabaseId == relation.WikiDatabaseId)
                .ToListAsync(cancellationToken);
            foreach (var sourceRow in sourceRows)
            {
                var values = WikiPropertyValues.ParseObject(sourceRow.PropertyValuesJson);
                var selected = WikiPropertyValues.GetMultiSelect(values, relation.Id).ToList();
                if (!selected.Remove(rowId.ToString())) continue;
                WikiPropertyValues.SetMultiSelect(values, relation.Id, selected);
                sourceRow.PropertyValuesJson = WikiPropertyValues.Serialize(values);
                sourceRow.UpdatedAt = now;
                sourceRow.UpdatedBy = performedBy;
            }
        }
        dbContext.WikiDatabaseRows.Remove(row);
        await dbContext.SaveChangesAsync(cancellationToken);
    }

    public async Task<WikiInlineDatabaseSnapshot?> GetInlineDatabaseAsync(
        Guid wikiDatabaseId,
        CancellationToken cancellationToken = default)
    {
        var database = await GetDatabaseAsync(wikiDatabaseId, cancellationToken);
        return database is null ? null : BuildInlineSnapshot(database);
    }

    public async Task<WikiInlineDatabaseSnapshot?> GetLinkedDatabaseAsync(
        Guid wikiDatabaseId,
        Guid? viewId,
        CancellationToken cancellationToken = default)
    {
        var database = await GetDatabaseAsync(wikiDatabaseId, cancellationToken);
        if (database is null)
        {
            return null;
        }

        var view = viewId is { } selectedViewId
            ? database.Views.FirstOrDefault(candidate => candidate.Id == selectedViewId)
            : database.Views.OrderBy(candidate => candidate.SortOrder).FirstOrDefault();
        if (view is null)
        {
            return null;
        }

        var config = WikiDatabaseViewConfigJson.Parse(view.ConfigJson);
        var rows = WikiDatabaseViewLogic.ApplyFilters(
            database.Rows.ToList(), database.Properties.ToList(), config.Filters, config.FilterGroup);
        rows = WikiDatabaseViewLogic.ApplySort(rows, database.Properties.ToList(), config.Sorts);
        return BuildInlineSnapshot(database, rows, [view]);
    }

    public async Task<WikiInlineDatabaseSnapshot> AddInlineRowAsync(
        Guid wikiDatabaseId,
        string performedBy,
        CancellationToken cancellationToken = default)
    {
        await SaveRowAsync(wikiDatabaseId, new WikiDatabaseRowEditor(), performedBy, cancellationToken);
        return await GetInlineDatabaseAsync(wikiDatabaseId, cancellationToken)
            ?? throw new KeyNotFoundException("The database no longer exists.");
    }

    public async Task<WikiInlineDatabaseSnapshot> AddInlineBoardRowAsync(
        Guid wikiDatabaseId,
        Guid groupByPropertyId,
        string? groupOptionId,
        string? title,
        string performedBy,
        CancellationToken cancellationToken = default)
    {
        var database = await GetDatabaseAsync(wikiDatabaseId, cancellationToken)
            ?? throw new KeyNotFoundException("The database no longer exists.");
        var groupProperty = database.Properties.FirstOrDefault(property =>
            property.Id == groupByPropertyId
            && property.Type is WikiDatabasePropertyTypes.Select or WikiDatabasePropertyTypes.Status)
            ?? throw new InvalidOperationException("The board grouping property is no longer available.");
        var normalizedOptionId = string.IsNullOrWhiteSpace(groupOptionId) ? null : groupOptionId;
        if (normalizedOptionId is not null
            && !WikiDatabasePropertyConfig.GetOptions(groupProperty).Any(option => option.Id == normalizedOptionId))
        {
            throw new InvalidOperationException("The board column is no longer available.");
        }

        var values = new JsonObject();
        WikiPropertyValues.SetText(values, groupByPropertyId, normalizedOptionId);
        var titleProperty = database.Properties.FirstOrDefault(
            property => property.Type == WikiDatabasePropertyTypes.Title);
        if (titleProperty is not null && !string.IsNullOrWhiteSpace(title))
        {
            WikiPropertyValues.SetText(values, titleProperty.Id, title.Trim());
        }
        await SaveRowAsync(
            wikiDatabaseId,
            new WikiDatabaseRowEditor
            {
                Values = values.ToDictionary(item => item.Key, item => item.Value)
            },
            performedBy,
            cancellationToken);
        return await GetInlineDatabaseAsync(wikiDatabaseId, cancellationToken)
            ?? throw new KeyNotFoundException("The database no longer exists.");
    }

    public async Task<WikiInlineDatabaseSnapshot> SaveInlineCellAsync(
        Guid wikiDatabaseId,
        Guid rowId,
        Guid propertyId,
        string? value,
        string performedBy,
        CancellationToken cancellationToken = default)
    {
        var database = await GetDatabaseAsync(wikiDatabaseId, cancellationToken)
            ?? throw new KeyNotFoundException("The database no longer exists.");
        var property = database.Properties.FirstOrDefault(item => item.Id == propertyId)
            ?? throw new KeyNotFoundException("The database property no longer exists.");
        var row = database.Rows.FirstOrDefault(item => item.Id == rowId)
            ?? throw new KeyNotFoundException("The database row no longer exists.");
        if ((await HiddenPropertyKeysAsync(wikiDatabaseId, performedBy, cancellationToken)).Contains(property.Id.ToString()))
            throw new InvalidOperationException("That property is restricted to particular people.");
        if (property.Type is WikiDatabasePropertyTypes.CreatedTime or WikiDatabasePropertyTypes.Formula or WikiDatabasePropertyTypes.Rollup
            or WikiDatabasePropertyTypes.LastEditedTime or WikiDatabasePropertyTypes.LastEditedBy or WikiDatabasePropertyTypes.CreatedBy
            or WikiDatabasePropertyTypes.Button or WikiDatabasePropertyTypes.UniqueId or WikiDatabasePropertyTypes.AiField)
        {
            throw new InvalidOperationException("Computed properties are read-only.");
        }
        // This method's `value` parameter is always a single string - fine for the scalar
        // types the switch below handles, but Relation/Person/Files are JSON-array-shaped
        // (see WikiPropertyValues.SetRelation/SetPerson/SetFiles) and every reader (dependent
        // rollups, reciprocal relation sync, the row detail panel) expects an array, not a
        // scalar. Silently falling through to the switch's `default: SetText(...)` branch used
        // to save a plain string here, which those readers then silently read back as empty -
        // no error, no visible sign the edit did nothing real. The inline embed's cell editor
        // (wiki-block-editor.js) no longer offers an editable control for these three types for
        // the same reason; this is the server-side half of that fix, in case anything else ever
        // calls this method directly. Person is the exception (board rules assign people, Boards
        // K6): its value is usernames, comma-separated, saved as the array it's read back as.
        if (property.Type is WikiDatabasePropertyTypes.Relation or WikiDatabasePropertyTypes.Files)
        {
            throw new InvalidOperationException(
                $"{property.Type} properties can't be edited from this inline view yet - open the row to edit it.");
        }

        var values = WikiPropertyValues.ParseObject(row.PropertyValuesJson);
        switch (property.Type)
        {
            case WikiDatabasePropertyTypes.Number:
                WikiPropertyValues.SetNumber(values, property.Id,
                    decimal.TryParse(value, NumberStyles.Number, CultureInfo.InvariantCulture, out var number) ? number : null);
                break;
            case WikiDatabasePropertyTypes.Checkbox:
                WikiPropertyValues.SetCheckbox(values, property.Id, bool.TryParse(value, out var isChecked) && isChecked);
                break;
            case WikiDatabasePropertyTypes.Date:
                WikiPropertyValues.SetDate(values, property.Id,
                    DateTimeOffset.TryParse(value, CultureInfo.InvariantCulture, DateTimeStyles.AssumeLocal, out var date) ? date : null);
                break;
            case WikiDatabasePropertyTypes.MultiSelect:
                var validOptionIds = WikiDatabasePropertyConfig.GetOptions(property).Select(option => option.Id).ToHashSet();
                var selectedIds = (value ?? string.Empty)
                    .Split(',', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries)
                    .Where(validOptionIds.Contains)
                    .Distinct()
                    .ToList();
                WikiPropertyValues.SetMultiSelect(values, property.Id, selectedIds);
                break;
            case WikiDatabasePropertyTypes.Select:
            case WikiDatabasePropertyTypes.Status:
                var selectedId = WikiDatabasePropertyConfig.GetOptions(property)
                    .Any(option => option.Id == value) ? value : null;
                WikiPropertyValues.SetText(values, property.Id, selectedId);
                break;
            case WikiDatabasePropertyTypes.Person:
                values[property.Id.ToString()] = new JsonArray((value ?? string.Empty)
                    .Split(',', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries)
                    .Distinct(StringComparer.OrdinalIgnoreCase)
                    .Select(name => (JsonNode)name)
                    .ToArray());
                break;
            case WikiDatabasePropertyTypes.Verification:
                WikiPropertyValues.SetVerification(values, property.Id, value == WikiVerificationState.Verified
                    ? new WikiVerificationState(WikiVerificationState.Verified, performedBy, DateTimeOffset.UtcNow)
                    : WikiVerificationState.NotVerified);
                break;
            default:
                WikiPropertyValues.SetText(values, property.Id, value);
                break;
        }

        await SaveRowAsync(wikiDatabaseId, new WikiDatabaseRowEditor
        {
            Id = rowId,
            ParentRowId = row.ParentRowId,
            Values = values.ToDictionary(item => item.Key, item => item.Value)
        }, performedBy, cancellationToken);

        return await GetInlineDatabaseAsync(wikiDatabaseId, cancellationToken)
            ?? throw new KeyNotFoundException("The database no longer exists.");
    }

    // Deliberately writes the generated value straight to the row rather than going through
    // SaveRowAsync (the way SaveInlineCellAsync does above) - SaveRowAsync's own
    // computedPropertyIds handling (now including AiField, see the guard in
    // SaveInlineCellAsync above) always carries the *previous* value of a computed property
    // forward on an edit, which would silently discard the freshly-generated value if this
    // went through that same path. UniqueId's one-time assignment is the only other computed
    // type with real write logic, and it's special-cased inside SaveRowAsync itself for the
    // same reason.
    public async Task<WikiInlineDatabaseSnapshot> GenerateAiFieldValueAsync(
        Guid wikiDatabaseId,
        Guid rowId,
        Guid propertyId,
        string performedBy,
        CancellationToken cancellationToken = default)
    {
        var ai = ollama ?? throw new InvalidOperationException("Ollama is not available to generate AI field values.");
        var database = await GetDatabaseAsync(wikiDatabaseId, cancellationToken)
            ?? throw new KeyNotFoundException("The database no longer exists.");
        var property = database.Properties.FirstOrDefault(item => item.Id == propertyId)
            ?? throw new KeyNotFoundException("The database property no longer exists.");
        if (property.Type != WikiDatabasePropertyTypes.AiField)
        {
            throw new InvalidOperationException("This property is not an AI field.");
        }
        var row = database.Rows.FirstOrDefault(item => item.Id == rowId)
            ?? throw new KeyNotFoundException("The database row no longer exists.");

        var config = WikiDatabasePropertyConfig.Parse(property);
        if (string.IsNullOrWhiteSpace(config.AiPromptTemplate))
        {
            throw new InvalidOperationException($"\"{property.Name}\" has no prompt configured yet.");
        }
        if (string.IsNullOrWhiteSpace(config.AiModel))
        {
            throw new InvalidOperationException($"\"{property.Name}\" has no Ollama model configured yet.");
        }

        var resolvedPrompt = ResolveAiPrompt(database, row, config.AiPromptTemplate);
        var generated = (await ai.GenerateAsync(config.AiModel, WikiAiFields.SystemPrompt, resolvedPrompt, cancellationToken)).Trim();

        var trackedRow = await dbContext.WikiDatabaseRows.FirstOrDefaultAsync(item => item.Id == rowId, cancellationToken)
            ?? throw new KeyNotFoundException("The database row no longer exists.");
        var values = WikiPropertyValues.ParseObject(trackedRow.PropertyValuesJson);
        var previousValues = (JsonObject)values.DeepClone();
        WikiPropertyValues.SetText(values, propertyId, generated);
        trackedRow.PropertyValuesJson = WikiPropertyValues.Serialize(values);
        var now = DateTimeOffset.UtcNow;
        trackedRow.UpdatedAt = now;
        trackedRow.UpdatedBy = performedBy;
        await dbContext.SaveChangesAsync(cancellationToken);

        // Same anti-recursion convention SaveRowAsync's own trigger firing already uses -
        // see its own comment on why "automation-engine" is excluded.
        if (automationTriggerService is not null && performedBy != "automation-engine")
        {
            var triggerPayload = JsonSerializer.Serialize(new { wikiDatabaseId, rowId, isNew = false, values, previousValues, parentRowId = trackedRow.ParentRowId });
            await automationTriggerService.TriggerDatabaseRowChangedAsync(wikiDatabaseId, triggerPayload, cancellationToken);
        }

        return await GetInlineDatabaseAsync(wikiDatabaseId, cancellationToken)
            ?? throw new KeyNotFoundException("The database no longer exists.");
    }

    // Same "[Property Name]" bracket-reference syntax WikiDatabaseComputation's formula engine
    // resolves (by case-insensitive name lookup) - one column-referencing convention across
    // Formula and AI fields.
    private static string ResolveAiPrompt(WikiDatabase database, WikiDatabaseRow row, string template)
    {
        var rowValues = WikiPropertyValues.ParseObject(row.PropertyValuesJson);
        return Regex.Replace(template, @"\[([^\[\]]+)\]", match =>
        {
            var referenced = database.Properties.FirstOrDefault(candidate =>
                string.Equals(candidate.Name, match.Groups[1].Value, StringComparison.OrdinalIgnoreCase));
            return referenced is null ? match.Value : WikiPropertyValues.GetDisplayText(referenced, rowValues, row.CreatedAt);
        });
    }

    public async Task<WikiAiFieldJob> PrepareAiFieldJobAsync(Guid wikiDatabaseId, Guid propertyId, bool onlyEmpty, CancellationToken cancellationToken = default)
    {
        var database = await GetDatabaseAsync(wikiDatabaseId, cancellationToken)
            ?? throw new KeyNotFoundException("The database no longer exists.");
        var property = database.Properties.FirstOrDefault(item => item.Id == propertyId && item.Type == WikiDatabasePropertyTypes.AiField)
            ?? throw new KeyNotFoundException("That AI field no longer exists.");
        var config = WikiDatabasePropertyConfig.Parse(property);
        if (string.IsNullOrWhiteSpace(config.AiPromptTemplate))
            throw new InvalidOperationException($"\"{property.Name}\" has no prompt configured yet.");
        var titleProperty = database.Properties.FirstOrDefault(p => p.Type == WikiDatabasePropertyTypes.Title);
        var rows = database.Rows
            .Where(row => row.TrashedAt == null)
            .Where(row => !onlyEmpty || string.IsNullOrWhiteSpace(WikiPropertyValues.GetDisplayText(property, WikiPropertyValues.ParseObject(row.PropertyValuesJson), row.CreatedAt)))
            .OrderBy(row => row.SortOrder)
            .Take(WikiAiFields.MaxRowsPerJob)
            .Select(row => new WikiAiFieldJobRow(row.Id,
                titleProperty is null ? "Row" : WikiPropertyValues.GetDisplayText(titleProperty, WikiPropertyValues.ParseObject(row.PropertyValuesJson), row.CreatedAt),
                ResolveAiPrompt(database, row, config.AiPromptTemplate)))
            .ToList();
        return new WikiAiFieldJob(property.Name, config.AiModel ?? string.Empty, rows);
    }

    public async Task<string> GenerateAiFieldTextAsync(string model, string prompt, CancellationToken cancellationToken = default)
    {
        var ai = ollama ?? throw new InvalidOperationException("Ollama is not available to generate AI field values.");
        if (string.IsNullOrWhiteSpace(model)) throw new InvalidOperationException("This AI field has no Ollama model configured yet.");
        return (await ai.GenerateAsync(model, WikiAiFields.SystemPrompt, prompt, cancellationToken)).Trim();
    }

    public async Task<int> WriteAiFieldValuesAsync(Guid wikiDatabaseId, Guid propertyId, IReadOnlyDictionary<Guid, string> values, string performedBy, CancellationToken cancellationToken = default)
    {
        if (values.Count == 0) return 0;
        var rowIds = values.Keys.ToList();
        var rows = await dbContext.WikiDatabaseRows.Where(row => row.WikiDatabaseId == wikiDatabaseId && rowIds.Contains(row.Id)).ToListAsync(cancellationToken);
        var now = DateTimeOffset.UtcNow;
        var previousByRow = new Dictionary<Guid, JsonObject>();
        foreach (var row in rows)
        {
            var cells = WikiPropertyValues.ParseObject(row.PropertyValuesJson);
            previousByRow[row.Id] = (JsonObject)cells.DeepClone();
            WikiPropertyValues.SetText(cells, propertyId, values[row.Id].Trim());
            row.PropertyValuesJson = WikiPropertyValues.Serialize(cells);
            row.UpdatedAt = now;
            row.UpdatedBy = performedBy;
        }
        await dbContext.SaveChangesAsync(cancellationToken);
        if (automationTriggerService is not null && performedBy != "automation-engine")
        {
            foreach (var row in rows)
            {
                var payload = JsonSerializer.Serialize(new
                {
                    wikiDatabaseId, rowId = row.Id, isNew = false, values = WikiPropertyValues.ParseObject(row.PropertyValuesJson),
                    previousValues = previousByRow[row.Id], parentRowId = row.ParentRowId
                });
                await automationTriggerService.TriggerDatabaseRowChangedAsync(wikiDatabaseId, payload, cancellationToken);
            }
        }
        return rows.Count;
    }

    public async Task MoveRowAsync(
        Guid wikiDatabaseId,
        Guid rowId,
        Guid groupByPropertyId,
        string? newGroupOptionId,
        int newSortOrder,
        string performedBy,
        CancellationToken cancellationToken = default)
    {
        // Unlike SaveInlineCellAsync's sibling validation, this used to trust groupByPropertyId
        // and newGroupOptionId outright - a malformed client call could overwrite an arbitrary
        // property (including Title or a Relation, neither of which is a valid Kanban column)
        // with a raw string, or set an option id that doesn't exist on the property at all.
        // Board views are only ever grouped by a Select or Status property (see
        // AddBoardViewAsync), so those are the only types this accepts.
        var groupByProperty = await dbContext.WikiDatabaseProperties.AsNoTracking()
            .FirstOrDefaultAsync(item => item.Id == groupByPropertyId && item.WikiDatabaseId == wikiDatabaseId, cancellationToken)
            ?? throw new KeyNotFoundException("The group-by property no longer exists.");
        if (groupByProperty.Type is not (WikiDatabasePropertyTypes.Select or WikiDatabasePropertyTypes.Status))
        {
            throw new InvalidOperationException("Rows can only be grouped and moved by a Select or Status property.");
        }
        if (newGroupOptionId is not null
            && !WikiDatabasePropertyConfig.GetOptions(groupByProperty).Any(option => option.Id == newGroupOptionId))
        {
            throw new InvalidOperationException("The target group option no longer exists.");
        }

        var row = await dbContext.WikiDatabaseRows.FirstOrDefaultAsync(item => item.Id == rowId && item.WikiDatabaseId == wikiDatabaseId, cancellationToken)
            ?? throw new InvalidOperationException("The row no longer exists.");

        var otherRows = await dbContext.WikiDatabaseRows
            .Where(item => item.WikiDatabaseId == wikiDatabaseId && item.Id != rowId)
            .ToListAsync(cancellationToken);
        var normalizedTarget = newGroupOptionId ?? string.Empty;
        var siblingsInTargetGroup = otherRows
            .Where(item => (WikiPropertyValues.GetText(WikiPropertyValues.ParseObject(item.PropertyValuesJson), groupByPropertyId) ?? string.Empty) == normalizedTarget)
            .OrderBy(item => item.SortOrder)
            .ToList();
        siblingsInTargetGroup.Insert(Math.Clamp(newSortOrder, 0, siblingsInTargetGroup.Count), row);

        var values = WikiPropertyValues.ParseObject(row.PropertyValuesJson);
        var previousValues = (JsonObject)values.DeepClone();
        var groupChanged = (WikiPropertyValues.GetText(values, groupByPropertyId) ?? string.Empty) != normalizedTarget;
        WikiPropertyValues.SetText(values, groupByPropertyId, newGroupOptionId);
        row.PropertyValuesJson = WikiPropertyValues.Serialize(values);

        var now = DateTimeOffset.UtcNow;
        for (var index = 0; index < siblingsInTargetGroup.Count; index++)
        {
            siblingsInTargetGroup[index].SortOrder = index;
            siblingsInTargetGroup[index].UpdatedAt = now;
            siblingsInTargetGroup[index].UpdatedBy = performedBy;
        }

        await dbContext.SaveChangesAsync(cancellationToken);

        // A drag into another column is a property change like any other, so database rules and
        // row-changed workflows hear about it (same automation-engine loop guard as SaveRowAsync).
        // Reordering within a column changes no value and fires nothing.
        if (groupChanged && automationTriggerService is not null && performedBy != "automation-engine")
        {
            var triggerPayload = JsonSerializer.Serialize(new { wikiDatabaseId, rowId, isNew = false, values, previousValues, parentRowId = row.ParentRowId });
            await automationTriggerService.TriggerDatabaseRowChangedAsync(wikiDatabaseId, triggerPayload, cancellationToken);
        }
        if (groupChanged) await NotifyRowChangedAsync(wikiDatabaseId, rowId, previousValues, values, performedBy, cancellationToken);
    }

    public async Task<WikiDatabaseView> SaveViewAsync(
        Guid wikiDatabaseId,
        Guid? viewId,
        string name,
        string type,
        WikiDatabaseViewConfig config,
        string performedBy,
        CancellationToken cancellationToken = default)
    {
        await EnsureDatabaseUnlockedAsync(wikiDatabaseId, cancellationToken);
        // F-403: a locked view's set-up is the database owner's to change.
        if (viewId is { } existingViewId)
        {
            var existingJson = await dbContext.WikiDatabaseViews.AsNoTracking()
                .Where(view => view.Id == existingViewId && view.WikiDatabaseId == wikiDatabaseId).Select(view => view.ConfigJson).FirstOrDefaultAsync(cancellationToken);
            if (existingJson is not null)
            {
                var normalized = performedBy.Trim().ToLowerInvariant();
                var isPerson = await dbContext.AppUsers.AnyAsync(user => user.Username.ToLower() == normalized, cancellationToken);
                var owner = await dbContext.WikiDatabases.AsNoTracking().Where(item => item.Id == wikiDatabaseId).Select(item => item.CreatedBy).FirstOrDefaultAsync(cancellationToken);
                var isOwner = !isPerson || string.Equals(owner, performedBy.Trim(), StringComparison.OrdinalIgnoreCase);
                if (!WikiDatabaseViewLock.MayChange(WikiDatabaseViewConfigJson.Parse(existingJson), config, isOwner))
                    throw new InvalidOperationException("This view is locked. Only the database's owner can change how it's set up.");
            }
        }
        if (type == WikiDatabaseViewTypes.Timeline)
        {
            if (!Guid.TryParse(config.GroupByPropertyId, out var datePropertyId)
                || !await dbContext.WikiDatabaseProperties.AsNoTracking().AnyAsync(property =>
                    property.Id == datePropertyId
                    && property.WikiDatabaseId == wikiDatabaseId
                    && property.Type == WikiDatabasePropertyTypes.Date,
                    cancellationToken))
            {
                throw new InvalidOperationException("A Timeline view requires a Date property from this database.");
            }
            if (config.DependencyPropertyId is { Length: > 0 } dependencyPropertyValue
                && (!Guid.TryParse(dependencyPropertyValue, out var dependencyPropertyId)
                    || !await dbContext.WikiDatabaseProperties.AsNoTracking().AnyAsync(property =>
                        property.Id == dependencyPropertyId
                        && property.WikiDatabaseId == wikiDatabaseId
                        && property.Type == WikiDatabasePropertyTypes.Relation,
                        cancellationToken)))
            {
                throw new InvalidOperationException("Timeline dependencies require a Relation property from this database.");
            }
        }
        var now = DateTimeOffset.UtcNow;
        var view = viewId is { } id
            ? await dbContext.WikiDatabaseViews.FirstOrDefaultAsync(item => item.Id == id && item.WikiDatabaseId == wikiDatabaseId, cancellationToken)
                ?? throw new KeyNotFoundException("The view no longer exists.")
            : null;

        var isNew = view is null;
        view ??= new WikiDatabaseView
        {
            WikiDatabaseId = wikiDatabaseId,
            Name = name,
            Type = type,
            CreatedAt = now,
            CreatedBy = performedBy,
            SortOrder = await NextViewSortOrderAsync(wikiDatabaseId, cancellationToken)
        };

        view.Name = string.IsNullOrWhiteSpace(name) ? view.Name : name.Trim();
        view.ConfigJson = WikiDatabaseViewConfigJson.Serialize(config);
        view.UpdatedAt = now;
        view.UpdatedBy = performedBy;

        if (isNew)
        {
            await dbContext.WikiDatabaseViews.AddAsync(view, cancellationToken);
        }

        await dbContext.SaveChangesAsync(cancellationToken);
        return view;
    }

    public async Task DeleteViewAsync(Guid wikiDatabaseId, Guid viewId, string performedBy, CancellationToken cancellationToken = default)
    {
        await EnsureDatabaseUnlockedAsync(wikiDatabaseId, cancellationToken);
        var remainingCount = await dbContext.WikiDatabaseViews.CountAsync(item => item.WikiDatabaseId == wikiDatabaseId, cancellationToken);
        if (remainingCount <= 1)
        {
            throw new InvalidOperationException("A database needs at least one view.");
        }

        var view = await dbContext.WikiDatabaseViews.FirstOrDefaultAsync(item => item.Id == viewId && item.WikiDatabaseId == wikiDatabaseId, cancellationToken);
        if (view is null)
        {
            return;
        }

        dbContext.WikiDatabaseViews.Remove(view);
        await dbContext.SaveChangesAsync(cancellationToken);
    }

    public async Task<WikiDatabaseViewConfig?> GetPersonalViewOverrideAsync(Guid viewId, string username, CancellationToken cancellationToken = default)
    {
        var personalization = await dbContext.WikiDatabaseViewPersonalizations.AsNoTracking()
            .FirstOrDefaultAsync(item => item.WikiDatabaseViewId == viewId && item.Username == username, cancellationToken);
        return personalization is null ? null : WikiDatabaseViewConfigJson.Parse(personalization.ConfigJson);
    }

    public async Task<WikiDatabaseViewConfig> SavePersonalViewOverrideAsync(
        Guid viewId, WikiDatabaseViewConfig overrideConfig, string username, CancellationToken cancellationToken = default)
    {
        var now = DateTimeOffset.UtcNow;
        var personalization = await dbContext.WikiDatabaseViewPersonalizations
            .FirstOrDefaultAsync(item => item.WikiDatabaseViewId == viewId && item.Username == username, cancellationToken);
        // Only Filters/Sorts/FilterGroup are ever read back out via GetPersonalViewOverrideAsync -
        // storing the full config here (rather than a narrower shape) just reuses the existing
        // WikiDatabaseViewConfigJson serializer instead of inventing a second one.
        var storedConfig = new WikiDatabaseViewConfig(overrideConfig.Filters, overrideConfig.Sorts, null, FilterGroup: overrideConfig.FilterGroup);
        if (personalization is null)
        {
            personalization = new WikiDatabaseViewPersonalization
            {
                WikiDatabaseViewId = viewId,
                Username = username,
                ConfigJson = WikiDatabaseViewConfigJson.Serialize(storedConfig),
                CreatedAt = now,
                CreatedBy = username
            };
            await dbContext.WikiDatabaseViewPersonalizations.AddAsync(personalization, cancellationToken);
        }
        else
        {
            personalization.ConfigJson = WikiDatabaseViewConfigJson.Serialize(storedConfig);
            personalization.UpdatedAt = now;
            personalization.UpdatedBy = username;
        }

        await dbContext.SaveChangesAsync(cancellationToken);
        return storedConfig;
    }

    public async Task ClearPersonalViewOverrideAsync(Guid viewId, string username, CancellationToken cancellationToken = default)
    {
        var personalization = await dbContext.WikiDatabaseViewPersonalizations
            .FirstOrDefaultAsync(item => item.WikiDatabaseViewId == viewId && item.Username == username, cancellationToken);
        if (personalization is null)
        {
            return;
        }

        dbContext.WikiDatabaseViewPersonalizations.Remove(personalization);
        await dbContext.SaveChangesAsync(cancellationToken);
    }

    private async Task<int> NextPropertySortOrderAsync(Guid wikiDatabaseId, CancellationToken cancellationToken)
    {
        var orders = await dbContext.WikiDatabaseProperties.Where(item => item.WikiDatabaseId == wikiDatabaseId).Select(item => item.SortOrder).ToListAsync(cancellationToken);
        return orders.Count == 0 ? 0 : orders.Max() + 1;
    }

    private async Task<int> NextRowSortOrderAsync(Guid wikiDatabaseId, CancellationToken cancellationToken)
    {
        var orders = await dbContext.WikiDatabaseRows.Where(item => item.WikiDatabaseId == wikiDatabaseId).Select(item => item.SortOrder).ToListAsync(cancellationToken);
        return orders.Count == 0 ? 0 : orders.Max() + 1;
    }

    private static WikiInlineDatabaseSnapshot BuildInlineSnapshot(
        WikiDatabase database,
        IReadOnlyList<WikiDatabaseRow>? sourceRows = null,
        IReadOnlyList<WikiDatabaseView>? sourceViews = null)
    {
        var properties = database.Properties
            .OrderBy(property => property.SortOrder)
            .Select(property => new WikiInlineDatabaseProperty(
                property.Id,
                property.Name,
                property.Type,
                property.Type is WikiDatabasePropertyTypes.CreatedTime or WikiDatabasePropertyTypes.Formula or WikiDatabasePropertyTypes.Rollup
                    or WikiDatabasePropertyTypes.LastEditedTime or WikiDatabasePropertyTypes.LastEditedBy
                    or WikiDatabasePropertyTypes.CreatedBy or WikiDatabasePropertyTypes.Button or WikiDatabasePropertyTypes.UniqueId
                    or WikiDatabasePropertyTypes.AiField,
                WikiDatabasePropertyConfig.GetOptions(property)))
            .ToList();

        var rows = (sourceRows ?? database.Rows.OrderBy(row => row.SortOrder).ToList())
            .Select(row =>
            {
                var values = WikiPropertyValues.ParseObject(row.PropertyValuesJson);
                var cells = database.Properties
                    .OrderBy(property => property.SortOrder)
                    .Select(property => new WikiInlineDatabaseCell(
                        property.Id,
                        GetInlineValue(property, values, row.CreatedAt, row.UpdatedAt, row.CreatedBy, row.UpdatedBy)))
                    .ToList();
                return new WikiInlineDatabaseRow(row.Id, cells);
            })
            .ToList();

        return new WikiInlineDatabaseSnapshot(
            database.Id,
            database.Title,
            string.IsNullOrWhiteSpace(database.Icon) ? "▦" : database.Icon,
            properties,
            rows)
        {
            Views = (sourceViews ?? database.Views.OrderBy(view => view.SortOrder).ToList())
                .OrderByDescending(view => view.NotionId is not null)
                .ThenBy(view => view.SortOrder)
                .Select(view =>
                {
                    var config = WikiDatabaseViewConfigJson.Parse(view.ConfigJson);
                    return new WikiInlineDatabaseView(
                        view.Id,
                        view.Name,
                        view.Type,
                        config.GroupByPropertyId);
                })
                .ToList()
        };
    }

    private static string GetInlineValue(
        WikiDatabaseProperty property,
        System.Text.Json.Nodes.JsonObject values,
        DateTimeOffset createdAt,
        DateTimeOffset? updatedAt,
        string? createdBy,
        string? updatedBy) => property.Type switch
        {
            WikiDatabasePropertyTypes.Number => WikiPropertyValues.GetNumber(values, property.Id)?.ToString(CultureInfo.InvariantCulture) ?? string.Empty,
            WikiDatabasePropertyTypes.Checkbox => WikiPropertyValues.GetCheckbox(values, property.Id).ToString().ToLowerInvariant(),
            WikiDatabasePropertyTypes.Date => WikiPropertyValues.GetDate(values, property.Id)?.ToString("yyyy-MM-dd", CultureInfo.InvariantCulture) ?? string.Empty,
            WikiDatabasePropertyTypes.MultiSelect or WikiDatabasePropertyTypes.Person or WikiDatabasePropertyTypes.Files or WikiDatabasePropertyTypes.Relation =>
                string.Join(',', WikiPropertyValues.GetMultiSelect(values, property.Id)),
            WikiDatabasePropertyTypes.CreatedTime => createdAt.ToLocalTime().ToString("yyyy-MM-dd", CultureInfo.InvariantCulture),
            WikiDatabasePropertyTypes.LastEditedTime => (updatedAt ?? createdAt).ToLocalTime().ToString("yyyy-MM-dd", CultureInfo.InvariantCulture),
            WikiDatabasePropertyTypes.CreatedBy => createdBy ?? string.Empty,
            WikiDatabasePropertyTypes.LastEditedBy => updatedBy ?? createdBy ?? string.Empty,
            WikiDatabasePropertyTypes.Formula or WikiDatabasePropertyTypes.Rollup or WikiDatabasePropertyTypes.Button
                or WikiDatabasePropertyTypes.UniqueId or WikiDatabasePropertyTypes.Verification =>
                WikiPropertyValues.GetDisplayText(property, values, createdAt, updatedAt, createdBy, updatedBy),
            _ => WikiPropertyValues.GetText(values, property.Id) ?? string.Empty
        };

    private async Task<int> NextViewSortOrderAsync(Guid wikiDatabaseId, CancellationToken cancellationToken)
    {
        var orders = await dbContext.WikiDatabaseViews.Where(item => item.WikiDatabaseId == wikiDatabaseId).Select(item => item.SortOrder).ToListAsync(cancellationToken);
        return orders.Count == 0 ? 0 : orders.Max() + 1;
    }

    public async Task<IReadOnlyList<WikiRevisionView>> GetRowHistoryAsync(Guid rowId, CancellationToken cancellationToken = default)
    {
        var revisions = await dbContext.WikiDatabaseRowRevisions
            .AsNoTracking()
            .Where(revision => revision.WikiDatabaseRowId == rowId)
            .OrderByDescending(revision => revision.RevisionNumber)
            .ToListAsync(cancellationToken);

        return revisions
            .Select(revision => new WikiRevisionView
            {
                Id = revision.Id,
                RevisionNumber = revision.RevisionNumber,
                Label = revision.Label,
                AuthorName = revision.CreatedBy,
                When = revision.CreatedAt
            })
            .ToList();
    }

    public async Task<string?> GetRowStructuralDiffAsync(
        Guid rowId,
        Guid fromRevisionId,
        Guid toRevisionId,
        CancellationToken cancellationToken = default)
    {
        var revisions = await dbContext.WikiDatabaseRowRevisions
            .AsNoTracking()
            .Where(revision => revision.WikiDatabaseRowId == rowId && (revision.Id == fromRevisionId || revision.Id == toRevisionId))
            .ToListAsync(cancellationToken);

        var from = revisions.FirstOrDefault(revision => revision.Id == fromRevisionId);
        var to = revisions.FirstOrDefault(revision => revision.Id == toRevisionId);
        if (from is null || to is null)
        {
            return null;
        }

        return BuildStructuralDiff(WikiBlockJson.ParseBlocks(from.BlocksJson), WikiBlockJson.ParseBlocks(to.BlocksJson));
    }

    public async Task<WikiDatabaseRow> RevertRowToRevisionAsync(
        Guid wikiDatabaseId,
        Guid rowId,
        Guid revisionId,
        string performedBy,
        CancellationToken cancellationToken = default)
    {
        var revision = await dbContext.WikiDatabaseRowRevisions.AsNoTracking()
            .FirstOrDefaultAsync(item => item.Id == revisionId && item.WikiDatabaseRowId == rowId, cancellationToken)
            ?? throw new InvalidOperationException("That revision no longer exists.");
        var parentRowId = await dbContext.WikiDatabaseRows.AsNoTracking()
            .Where(row => row.Id == rowId && row.WikiDatabaseId == wikiDatabaseId)
            .Select(row => row.ParentRowId)
            .FirstOrDefaultAsync(cancellationToken);

        // Revert only restores the page body, matching WikiService.RevertToRevisionAsync -
        // icon/cover are left as null (preserve current) rather than pulled from the revision.
        return await SaveRowAsync(wikiDatabaseId, new WikiDatabaseRowEditor
        {
            Id = rowId,
            ParentRowId = parentRowId,
            BlocksJson = revision.BlocksJson
        }, performedBy, cancellationToken);
    }

    // Mirrors WikiService.BuildStructuralDiff exactly - a dictionary-by-block-id diff over
    // two WikiBlock snapshots, independent of whether the page is a WikiPage or a row.
    private static string BuildStructuralDiff(IReadOnlyList<WikiBlock> from, IReadOnlyList<WikiBlock> to)
    {
        var fromById = from.ToDictionary(block => block.Id);
        var toById = to.ToDictionary(block => block.Id);
        var lines = new List<string>();

        foreach (var block in from)
        {
            if (!toById.ContainsKey(block.Id))
            {
                lines.Add($"- [{block.Type}] {WikiBlockHtmlRenderer.PlainTextPreview(block)}");
            }
        }

        foreach (var block in to)
        {
            if (!fromById.TryGetValue(block.Id, out var previous))
            {
                lines.Add($"+ [{block.Type}] {WikiBlockHtmlRenderer.PlainTextPreview(block)}");
            }
            else if (!string.Equals(WikiBlockJson.Serialize([previous]), WikiBlockJson.Serialize([block]), StringComparison.Ordinal))
            {
                lines.Add($"~ [{block.Type}] {WikiBlockHtmlRenderer.PlainTextPreview(block)}");
            }
        }

        return string.Join('\n', lines);
    }

    private async Task CreateRowRevisionAsync(WikiDatabaseRow row, string performedBy, CancellationToken cancellationToken)
    {
        var nextNumber = await dbContext.WikiDatabaseRowRevisions
            .Where(revision => revision.WikiDatabaseRowId == row.Id)
            .Select(revision => revision.RevisionNumber)
            .ToListAsync(cancellationToken) is { Count: > 0 } numbers
                ? numbers.Max() + 1
                : 1;

        await dbContext.WikiDatabaseRowRevisions.AddAsync(new WikiDatabaseRowRevision
        {
            WikiDatabaseRowId = row.Id,
            RevisionNumber = nextNumber,
            BlocksJson = row.BlocksJson,
            Icon = row.Icon,
            CoverImageUrl = row.CoverImageUrl,
            CreatedBy = performedBy
        }, cancellationToken);
        await dbContext.SaveChangesAsync(cancellationToken);

        await TrimOldRowRevisionsAsync(row.Id, cancellationToken);
    }

    private async Task TrimOldRowRevisionsAsync(Guid rowId, CancellationToken cancellationToken)
    {
        var revisions = await dbContext.WikiDatabaseRowRevisions
            .Where(revision => revision.WikiDatabaseRowId == rowId)
            .OrderByDescending(revision => revision.RevisionNumber)
            .ToListAsync(cancellationToken);

        if (revisions.Count <= MaxRevisionsPerRow)
        {
            return;
        }

        var toDelete = revisions.Skip(MaxRevisionsPerRow).ToList();
        dbContext.WikiDatabaseRowRevisions.RemoveRange(toDelete);
        await dbContext.SaveChangesAsync(cancellationToken);
    }
}
