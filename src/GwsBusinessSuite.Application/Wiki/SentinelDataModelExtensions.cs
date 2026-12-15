using System.Text.Json;
using System.Text.Json.Nodes;
using GwsBusinessSuite.Domain.Entities;

namespace GwsBusinessSuite.Application.Wiki;

/// <summary>
/// Data model, supertags, smart folders, and process template P2 capabilities (15-12-26):
/// - F-051 Formula autocomplete
/// - F-055 Multi-source database view merging
/// - F-562 Object blocks &amp; F-563 Object type keys
/// - F-564 Shared widgets &amp; F-565 Private widgets
/// - F-566 Type trash restore &amp; F-567 Property trash restore
/// - F-594 Object type templates, F-600 Supertag content template, F-602 Supertag search nodes, F-603 Supertag command buttons
/// - F-595 Atomic notes
/// - F-664 Smart folders, F-665 Filtered smart folders, F-666 Sorted smart folders
/// - F-668 Process templates
/// </summary>
public sealed record FormulaSuggestion(string Kind, string Label, string InsertText, string Description);

public static class SentinelFormulaAutocomplete
{
    // F-051: suggests matching [Property] references and built-in functions for the token at the end of expression.
    public static IReadOnlyList<FormulaSuggestion> Suggest(
        string? expression,
        IReadOnlyList<string> propertyNames,
        int maxResults = 12)
    {
        var raw = expression ?? string.Empty;
        var results = new List<FormulaSuggestion>();

        // Detect an unclosed '[' property token at the end, e.g. "[Hou"
        var lastOpenBracket = raw.LastIndexOf('[');
        var lastCloseBracket = raw.LastIndexOf(']');
        if (lastOpenBracket > lastCloseBracket)
        {
            var prefix = raw[(lastOpenBracket + 1)..].Trim();
            foreach (var prop in propertyNames.Where(p => prefix.Length == 0 || p.Contains(prefix, StringComparison.OrdinalIgnoreCase)))
            {
                results.Add(new FormulaSuggestion("property", $"[{prop}]", $"[{prop}]", "Database property"));
                if (results.Count >= maxResults) return results;
            }
            return results;
        }

        // Otherwise match the trailing identifier prefix against functions and properties.
        var tokenStart = raw.Length;
        while (tokenStart > 0 && (char.IsLetterOrDigit(raw[tokenStart - 1]) || raw[tokenStart - 1] == '_'))
            tokenStart--;
        var token = raw[tokenStart..];

        foreach (var fn in WikiDatabaseComputation.FunctionCatalog)
        {
            if (token.Length == 0 || fn.Name.Contains(token, StringComparison.OrdinalIgnoreCase))
            {
                results.Add(new FormulaSuggestion("function", fn.Signature, $"{fn.Name}()", fn.Description));
                if (results.Count >= maxResults) return results;
            }
        }

        foreach (var prop in propertyNames)
        {
            if (token.Length == 0 || prop.Contains(token, StringComparison.OrdinalIgnoreCase))
            {
                results.Add(new FormulaSuggestion("property", $"[{prop}]", $"[{prop}]", "Database property"));
                if (results.Count >= maxResults) return results;
            }
        }

        return results;
    }
}

// F-055: Multi-source database row projection across accessible databases.
public sealed record SentinelMultiSourceRow(Guid SourceDatabaseId, string SourceDatabaseTitle, WikiDatabaseRow Row);

public static class SentinelMultiSourceDatabase
{
    public static IReadOnlyList<SentinelMultiSourceRow> MergeRows(
        WikiDatabase primary,
        IReadOnlyList<WikiDatabase> additionalDatabases,
        WikiDatabaseViewConfig? viewConfig = null)
    {
        var allowedExtras = viewConfig?.AdditionalDatabaseIds is { Count: > 0 } ids
            ? additionalDatabases.Where(db => db.Id != primary.Id && ids.Contains(db.Id)).ToList()
            : additionalDatabases.Where(db => db.Id != primary.Id).ToList();

        var combined = new List<SentinelMultiSourceRow>();
        foreach (var row in primary.Rows.Where(r => r.TrashedAt == null).OrderBy(r => r.SortOrder))
        {
            combined.Add(new SentinelMultiSourceRow(primary.Id, primary.Title, row));
        }
        foreach (var extra in allowedExtras)
        {
            foreach (var row in extra.Rows.Where(r => r.TrashedAt == null).OrderBy(r => r.SortOrder))
            {
                combined.Add(new SentinelMultiSourceRow(extra.Id, extra.Title, row));
            }
        }
        return combined;
    }
}

// F-562 Object blocks & F-563 Object type keys.
public sealed record SentinelObjectBlockData(string TypeKey, string Title, IReadOnlyDictionary<string, string> Fields);

public static class SentinelObjectTypes
{
    public const string ObjectTypeKeyProp = "objectTypeKey";
    public const string ObjectFieldsProp = "objectFieldsJson";

    public static string NormalizeTypeKey(string? raw)
    {
        if (string.IsNullOrWhiteSpace(raw)) return string.Empty;
        var clean = raw.Trim().ToLowerInvariant().Replace(' ', '-');
        var chars = clean.Where(ch => char.IsLetterOrDigit(ch) || ch is '-' or '_').Take(48).ToArray();
        return new string(chars).Trim('-', '_');
    }

    public static WikiBlock CreateObjectBlock(string typeKey, string title, IReadOnlyDictionary<string, string>? fields = null)
    {
        var key = NormalizeTypeKey(typeKey);
        if (key.Length == 0) throw new ArgumentException("An object block requires a non-empty object type key.");
        var props = new Dictionary<string, string>
        {
            ["icon"] = "🧩",
            [ObjectTypeKeyProp] = key,
            [ObjectFieldsProp] = JsonSerializer.Serialize(fields ?? new Dictionary<string, string>())
        };
        return new WikiBlock(Guid.NewGuid(), WikiBlockTypes.Callout, 0, [new WikiRichTextSpan((title ?? key).Trim())], props);
    }

    public static SentinelObjectBlockData? TryReadObjectBlock(WikiBlock block)
    {
        if (!block.Props.TryGetValue(ObjectTypeKeyProp, out var key) || string.IsNullOrWhiteSpace(key))
            return null;
        Dictionary<string, string>? fields = null;
        if (block.Props.TryGetValue(ObjectFieldsProp, out var json) && !string.IsNullOrWhiteSpace(json))
        {
            try { fields = JsonSerializer.Deserialize<Dictionary<string, string>>(json); }
            catch (JsonException) { }
        }
        return new SentinelObjectBlockData(NormalizeTypeKey(key), block.PlainText.Trim(), fields ?? new Dictionary<string, string>());
    }
}

// F-564 Shared widgets & F-565 Private widgets (strictly respecting owner-only access on private widgets).
public sealed record SentinelCustomWidget(
    string Id,
    string Title,
    string Kind,
    string Scope,
    string OwnerUsername,
    string ConfigJson);

public static class SentinelWidgetLibrary
{
    public const string SharedScope = "shared";
    public const string PrivateScope = "private";

    public static IReadOnlyList<SentinelCustomWidget> Parse(string? json)
    {
        if (string.IsNullOrWhiteSpace(json)) return [];
        try
        {
            if (JsonNode.Parse(json) is not JsonObject root || root["widgets"] is not JsonArray arr) return [];
            var result = new List<SentinelCustomWidget>();
            foreach (var item in arr.OfType<JsonObject>())
            {
                var id = item["id"]?.GetValue<string>() ?? Guid.NewGuid().ToString("N");
                var title = item["title"]?.GetValue<string>()?.Trim() ?? string.Empty;
                var kind = item["kind"]?.GetValue<string>()?.Trim() ?? "metric";
                var scope = string.Equals(item["scope"]?.GetValue<string>(), SharedScope, StringComparison.OrdinalIgnoreCase)
                    ? SharedScope
                    : PrivateScope;
                var owner = item["owner"]?.GetValue<string>()?.Trim() ?? string.Empty;
                var cfg = item["configJson"]?.GetValue<string>() ?? "{}";
                if (title.Length > 0 && owner.Length > 0)
                    result.Add(new SentinelCustomWidget(id, title, kind, scope, owner, cfg));
            }
            return result;
        }
        catch (JsonException) { return []; }
    }

    public static string Serialize(IEnumerable<SentinelCustomWidget> widgets)
    {
        var arr = new JsonArray();
        foreach (var w in widgets)
        {
            arr.Add(new JsonObject
            {
                ["id"] = w.Id,
                ["title"] = w.Title,
                ["kind"] = w.Kind,
                ["scope"] = w.Scope == SharedScope ? SharedScope : PrivateScope,
                ["owner"] = w.OwnerUsername,
                ["configJson"] = w.ConfigJson
            });
        }
        return new JsonObject { ["widgets"] = arr }.ToJsonString();
    }

    // Shared widgets are visible to workspace collaborators; private widgets are visible ONLY to their owner.
    public static IReadOnlyList<SentinelCustomWidget> VisibleTo(
        IReadOnlyList<SentinelCustomWidget> widgets,
        string username,
        IReadOnlySet<string>? sharedWithOwners = null) =>
        widgets.Where(w =>
            string.Equals(w.OwnerUsername, username, StringComparison.OrdinalIgnoreCase)
            || (w.Scope == SharedScope && (sharedWithOwners is null || sharedWithOwners.Contains(w.OwnerUsername))))
            .ToList();
}

// F-566 Type trash restore & F-567 Property trash restore.
public sealed record TrashedSchemaItem(
    Guid Id,
    string Kind,
    string Name,
    Guid? DatabaseId,
    string PayloadJson,
    DateTimeOffset TrashedAt,
    string TrashedBy);

public static class SentinelSchemaTrash
{
    public const string PageTypeKind = "page-type";
    public const string PropertyKind = "property";

    public static IReadOnlyList<TrashedSchemaItem> Parse(string? json)
    {
        if (string.IsNullOrWhiteSpace(json)) return [];
        try
        {
            if (JsonNode.Parse(json) is not JsonObject root || root["items"] is not JsonArray arr) return [];
            return arr.OfType<JsonObject>()
                .Select(o => new TrashedSchemaItem(
                    Guid.TryParse(o["id"]?.GetValue<string>(), out var id) ? id : Guid.NewGuid(),
                    o["kind"]?.GetValue<string>() ?? PropertyKind,
                    o["name"]?.GetValue<string>() ?? "Untitled",
                    Guid.TryParse(o["databaseId"]?.GetValue<string>(), out var dbId) ? dbId : null,
                    o["payloadJson"]?.GetValue<string>() ?? "{}",
                    DateTimeOffset.TryParse(o["trashedAt"]?.GetValue<string>(), out var ts) ? ts : DateTimeOffset.UtcNow,
                    o["trashedBy"]?.GetValue<string>() ?? string.Empty))
                .ToList();
        }
        catch (JsonException) { return []; }
    }

    public static string Serialize(IEnumerable<TrashedSchemaItem> items)
    {
        var arr = new JsonArray();
        foreach (var item in items.Take(100))
        {
            var obj = new JsonObject
            {
                ["id"] = item.Id.ToString(),
                ["kind"] = item.Kind,
                ["name"] = item.Name,
                ["payloadJson"] = item.PayloadJson,
                ["trashedAt"] = item.TrashedAt.ToString("O"),
                ["trashedBy"] = item.TrashedBy
            };
            if (item.DatabaseId is { } dbId) obj["databaseId"] = dbId.ToString();
            arr.Add(obj);
        }
        return new JsonObject { ["items"] = arr }.ToJsonString();
    }

    public static IReadOnlyList<TrashedSchemaItem> ArchiveProperty(
        IReadOnlyList<TrashedSchemaItem> trash,
        WikiDatabaseProperty property,
        string username,
        DateTimeOffset? now = null)
    {
        var payload = JsonSerializer.Serialize(new
        {
            property.Name,
            property.Type,
            property.ConfigJson,
            property.SortOrder
        });
        var item = new TrashedSchemaItem(property.Id, PropertyKind, property.Name, property.WikiDatabaseId, payload, now ?? DateTimeOffset.UtcNow, username);
        return [item, .. trash.Where(t => t.Id != property.Id)];
    }

    public static IReadOnlyList<TrashedSchemaItem> ArchivePageType(
        IReadOnlyList<TrashedSchemaItem> trash,
        SentinelPageType pageType,
        string username,
        DateTimeOffset? now = null)
    {
        var payload = JsonSerializer.Serialize(pageType);
        var item = new TrashedSchemaItem(pageType.Id, PageTypeKind, pageType.Name, null, payload, now ?? DateTimeOffset.UtcNow, username);
        return [item, .. trash.Where(t => t.Id != pageType.Id)];
    }

    public static (WikiDatabasePropertyEditor? Restored, IReadOnlyList<TrashedSchemaItem> Remaining) RestoreProperty(
        IReadOnlyList<TrashedSchemaItem> trash,
        Guid propertyId)
    {
        var target = trash.FirstOrDefault(t => t.Id == propertyId && t.Kind == PropertyKind);
        if (target is null) return (null, trash);
        try
        {
            var obj = JsonNode.Parse(target.PayloadJson) as JsonObject;
            var config = WikiDatabasePropertyConfig.Parse(obj?["ConfigJson"]?.GetValue<string>() ?? string.Empty);
            var editor = new WikiDatabasePropertyEditor
            {
                Name = obj?["Name"]?.GetValue<string>() ?? target.Name,
                Type = obj?["Type"]?.GetValue<string>() ?? WikiDatabasePropertyTypes.Text,
                Options = config.Options,
                FormulaExpression = config.FormulaExpression,
                DefaultValue = config.DefaultValue,
                AssigneeFormula = config.AssigneeFormula,
                IsRequired = config.IsRequired,
                MinValue = config.MinValue,
                MaxValue = config.MaxValue,
                ValidationPattern = config.ValidationPattern,
                NumberFormat = config.NumberFormat,
                VisibleTo = config.VisibleTo
            };
            return (editor, trash.Where(t => t.Id != propertyId).ToList());
        }
        catch (JsonException) { return (null, trash); }
    }

    public static (SentinelPageType? Restored, IReadOnlyList<TrashedSchemaItem> Remaining) RestorePageType(
        IReadOnlyList<TrashedSchemaItem> trash,
        Guid typeId)
    {
        var target = trash.FirstOrDefault(t => t.Id == typeId && t.Kind == PageTypeKind);
        if (target is null) return (null, trash);
        try
        {
            var restored = JsonSerializer.Deserialize<SentinelPageType>(target.PayloadJson);
            return (restored, trash.Where(t => t.Id != typeId).ToList());
        }
        catch (JsonException) { return (null, trash); }
    }
}

// F-594 Object type templates, F-600 Supertag content template, F-602 Supertag search nodes, F-603 Supertag command buttons.
public sealed record SupertagCommandButton(string Label, string Action, Guid? WorkflowId = null, string? Formula = null);

public sealed record SentinelSupertagDefinition(
    string Key,
    string Name,
    string Icon,
    IReadOnlyList<string> DefaultSectionHeadings,
    string? EmbeddedSearchQuery,
    IReadOnlyList<SupertagCommandButton> Commands);

public static class SentinelSupertags
{
    public static readonly IReadOnlyList<SentinelSupertagDefinition> BuiltIn =
    [
        new("project", "Project", "🚀", ["Overview", "Milestones", "Risks & Blockers"], "risk",
            [new("Log status update", "workflow", Formula: "=concat(\"Status update: \", [PageTitle])")]),
        new("meeting", "Meeting", "🗓️", ["Agenda", "Notes", "Decisions", "Action Items"], "to-do",
            [new("Extract action items", "workflow", Formula: "=concat(\"Follow-up: \", [PageTitle])")]),
        new("person", "Person", "👤", ["Role & Context", "Recent Conversations", "Open Commitments"], "commitment",
            [new("Schedule 1:1", "workflow", Formula: "=[PageTitle]")]),
        new("spec", "Technical Spec", "📐", ["Problem Statement", "Proposed Architecture", "Security & Privacy", "Rollout Plan"], "decision",
            [new("Request review", "workflow", Formula: "=concat(\"Review requested: \", [PageTitle])")])
    ];

    public static IReadOnlyList<WikiBlock> InstantiateBlocks(SentinelSupertagDefinition tag, Guid? scopePageId = null)
    {
        var blocks = new List<WikiBlock>
        {
            SentinelObjectTypes.CreateObjectBlock(tag.Key, $"{tag.Icon} {tag.Name}", new Dictionary<string, string> { ["supertag"] = tag.Key })
        };

        // F-600: Supertag content template sections.
        foreach (var heading in tag.DefaultSectionHeadings)
        {
            blocks.Add(new WikiBlock(Guid.NewGuid(), WikiBlockTypes.Heading2, 0, [new WikiRichTextSpan(heading)], new Dictionary<string, string>()));
            blocks.Add(new WikiBlock(Guid.NewGuid(), WikiBlockTypes.Paragraph, 0, [], new Dictionary<string, string>()));
        }

        // F-602: Supertag embedded search node.
        if (!string.IsNullOrWhiteSpace(tag.EmbeddedSearchQuery))
        {
            blocks.Add(SentinelQueryTemplates.CreateSearchBlock(tag.EmbeddedSearchQuery, scopePageId, $"supertag:{tag.Key}"));
        }

        // F-603: Supertag command buttons.
        foreach (var cmd in tag.Commands)
        {
            var props = new Dictionary<string, string>
            {
                ["action"] = cmd.Action,
                ["supertag"] = tag.Key
            };
            if (cmd.WorkflowId is { } wfId) props["workflowId"] = wfId.ToString();
            if (!string.IsNullOrWhiteSpace(cmd.Formula)) props["formula"] = cmd.Formula;
            blocks.Add(new WikiBlock(Guid.NewGuid(), WikiBlockTypes.Button, 0, [new WikiRichTextSpan(cmd.Label)], props));
        }

        return blocks;
    }
}

// F-595: Atomic notes extracted from selected text with a backlink to the origin note.
public static class SentinelAtomicNotes
{
    public sealed record AtomicNoteDraft(string Title, IReadOnlyList<WikiBlock> Blocks);

    public static AtomicNoteDraft CreateFromSelection(string title, string selectionText, Guid? sourcePageId = null, string? sourcePageTitle = null)
    {
        var cleanTitle = string.IsNullOrWhiteSpace(title) ? SentinelUniqueNote.CreateTitle("Atomic note") : title.Trim();
        var blocks = new List<WikiBlock>();
        foreach (var line in (selectionText ?? string.Empty).Replace("\r\n", "\n").Split('\n'))
        {
            var trimmed = line.Trim();
            if (trimmed.Length == 0) continue;
            blocks.Add(new WikiBlock(Guid.NewGuid(), WikiBlockTypes.Paragraph, 0, [new WikiRichTextSpan(trimmed)], new Dictionary<string, string>()));
        }
        if (sourcePageId is { } originId)
        {
            blocks.Add(new WikiBlock(Guid.NewGuid(), WikiBlockTypes.Paragraph, 0,
            [
                new WikiRichTextSpan("Extracted from "),
                new WikiRichTextSpan(string.IsNullOrWhiteSpace(sourcePageTitle) ? "source page" : sourcePageTitle.Trim(), Link: $"wikilink:{originId}")
            ], new Dictionary<string, string>()));
        }
        return new AtomicNoteDraft(cleanTitle, blocks);
    }
}

// F-664 Smart folders, F-665 Filtered smart folders, F-666 Sorted smart folders.
public sealed record SmartFolderPageItem(
    Guid Id,
    string Title,
    string CreatedBy,
    DateTimeOffset CreatedAt,
    DateTimeOffset UpdatedAt,
    string VerificationState,
    IReadOnlyList<string> Tags,
    string? PageTypeKey = null);

public sealed record SentinelSmartFolder(
    string Id,
    string Name,
    string? QueryText = null,
    string? TagFilter = null,
    string? OwnerFilter = null,
    string? VerificationStateFilter = null,
    string? PageTypeKeyFilter = null,
    string SortBy = "updatedDesc");

public static class SentinelSmartFolders
{
    public static IReadOnlyList<SmartFolderPageItem> Evaluate(
        SentinelSmartFolder folder,
        IReadOnlyList<SmartFolderPageItem> accessiblePages)
    {
        IEnumerable<SmartFolderPageItem> query = accessiblePages;

        if (!string.IsNullOrWhiteSpace(folder.QueryText))
        {
            var q = folder.QueryText.Trim();
            query = query.Where(p => p.Title.Contains(q, StringComparison.OrdinalIgnoreCase));
        }
        if (!string.IsNullOrWhiteSpace(folder.TagFilter))
        {
            var tag = folder.TagFilter.Trim().TrimStart('#');
            query = query.Where(p => p.Tags.Any(t => t.Equals(tag, StringComparison.OrdinalIgnoreCase)));
        }
        if (!string.IsNullOrWhiteSpace(folder.OwnerFilter))
        {
            var owner = folder.OwnerFilter.Trim();
            query = query.Where(p => string.Equals(p.CreatedBy, owner, StringComparison.OrdinalIgnoreCase));
        }
        if (!string.IsNullOrWhiteSpace(folder.VerificationStateFilter))
        {
            var state = folder.VerificationStateFilter.Trim();
            query = query.Where(p => string.Equals(p.VerificationState, state, StringComparison.OrdinalIgnoreCase));
        }
        if (!string.IsNullOrWhiteSpace(folder.PageTypeKeyFilter))
        {
            var key = SentinelObjectTypes.NormalizeTypeKey(folder.PageTypeKeyFilter);
            query = query.Where(p => string.Equals(SentinelObjectTypes.NormalizeTypeKey(p.PageTypeKey), key, StringComparison.OrdinalIgnoreCase));
        }

        return (folder.SortBy ?? "updatedDesc") switch
        {
            "titleAsc" => query.OrderBy(p => p.Title, StringComparer.OrdinalIgnoreCase).ToList(),
            "titleDesc" => query.OrderByDescending(p => p.Title, StringComparer.OrdinalIgnoreCase).ToList(),
            "createdDesc" => query.OrderByDescending(p => p.CreatedAt).ToList(),
            "createdAsc" => query.OrderBy(p => p.CreatedAt).ToList(),
            "updatedAsc" => query.OrderBy(p => p.UpdatedAt).ToList(),
            _ => query.OrderByDescending(p => p.UpdatedAt).ToList()
        };
    }

    public static IReadOnlyList<SentinelSmartFolder> Parse(string? json)
    {
        if (string.IsNullOrWhiteSpace(json)) return [];
        try
        {
            if (JsonNode.Parse(json) is not JsonObject root || root["folders"] is not JsonArray arr) return [];
            return arr.OfType<JsonObject>()
                .Select(o => new SentinelSmartFolder(
                    o["id"]?.GetValue<string>() ?? Guid.NewGuid().ToString("N"),
                    o["name"]?.GetValue<string>() ?? "Smart folder",
                    o["queryText"]?.GetValue<string>(),
                    o["tagFilter"]?.GetValue<string>(),
                    o["ownerFilter"]?.GetValue<string>(),
                    o["verificationStateFilter"]?.GetValue<string>(),
                    o["pageTypeKeyFilter"]?.GetValue<string>(),
                    o["sortBy"]?.GetValue<string>() ?? "updatedDesc"))
                .ToList();
        }
        catch (JsonException) { return []; }
    }

    public static string Serialize(IEnumerable<SentinelSmartFolder> folders)
    {
        var arr = new JsonArray();
        foreach (var f in folders)
        {
            arr.Add(new JsonObject
            {
                ["id"] = f.Id,
                ["name"] = f.Name,
                ["queryText"] = f.QueryText,
                ["tagFilter"] = f.TagFilter,
                ["ownerFilter"] = f.OwnerFilter,
                ["verificationStateFilter"] = f.VerificationStateFilter,
                ["pageTypeKeyFilter"] = f.PageTypeKeyFilter,
                ["sortBy"] = f.SortBy
            });
        }
        return new JsonObject { ["folders"] = arr }.ToJsonString();
    }
}

// F-668: Process templates (structured multi-phase SOP & onboarding playbooks).
public sealed record SentinelProcessStep(string Phase, string Title, IReadOnlyList<string> ChecklistItems);

public sealed record SentinelProcessTemplate(
    string Key,
    string Name,
    string Description,
    IReadOnlyList<SentinelProcessStep> Steps);

public static class SentinelProcessTemplates
{
    public static readonly IReadOnlyList<SentinelProcessTemplate> BuiltIn =
    [
        new("release-process", "Software Release Process", "End-to-end release checklist from branch verification to post-deploy audit",
        [
            new("1. Verification", "Pre-release gate", ["Run verify-release.sh with 0 warnings", "Confirm migrations are backward-safe", "Update user guide documentation"]),
            new("2. Rollout", "Production deployment", ["Open dev -> main PR and confirm CI green", "Monitor readiness probe and live health", "Verify no new errors in /admin/logs"])
        ]),
        new("client-onboarding", "Client Onboarding", "Standard intake, kickoff, and handoff workflow for new accounts",
        [
            new("1. Intake", "Account setup", ["Create CRM contact & company record", "Send welcome & intake questionnaire", "Create shared project tracker"]),
            new("2. Kickoff", "Delivery alignment", ["Schedule kickoff call and capture meeting notes", "Confirm scope, timeline, and milestones"])
        ]),
        new("incident-response", "Incident Response", "Triage, mitigation, communications, and blameless postmortem",
        [
            new("1. Triage", "Stabilize service", ["Confirm blast radius and severity", "Assign incident commander", "Mitigate or roll back faulty deploy"]),
            new("2. Postmortem", "Root cause & follow-up", ["Document timeline and root cause", "Create permanent guard tests and action items"])
        ])
    ];

    public static IReadOnlyList<WikiBlock> InstantiateBlocks(string templateKey, string? instanceName = null)
    {
        var template = BuiltIn.FirstOrDefault(t => t.Key.Equals(templateKey, StringComparison.OrdinalIgnoreCase))
            ?? throw new ArgumentException($"Unknown process template '{templateKey}'.");

        var blocks = new List<WikiBlock>
        {
            new(Guid.NewGuid(), WikiBlockTypes.Heading1, 0,
                [new WikiRichTextSpan(string.IsNullOrWhiteSpace(instanceName) ? template.Name : instanceName.Trim())],
                new Dictionary<string, string>()),
            new(Guid.NewGuid(), WikiBlockTypes.Callout, 0,
                [new WikiRichTextSpan(template.Description)],
                new Dictionary<string, string> { ["icon"] = "📋" })
        };

        foreach (var step in template.Steps)
        {
            blocks.Add(new WikiBlock(Guid.NewGuid(), WikiBlockTypes.Heading2, 0,
                [new WikiRichTextSpan($"{step.Phase} — {step.Title}")],
                new Dictionary<string, string>()));
            foreach (var item in step.ChecklistItems)
            {
                blocks.Add(new WikiBlock(Guid.NewGuid(), WikiBlockTypes.ToDo, 0,
                    [new WikiRichTextSpan(item)],
                    new Dictionary<string, string> { ["checked"] = "false" }));
            }
        }
        return blocks;
    }
}
