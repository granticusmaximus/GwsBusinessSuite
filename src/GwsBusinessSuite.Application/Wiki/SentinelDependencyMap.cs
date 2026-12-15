using System.Text.RegularExpressions;
using GwsBusinessSuite.Domain.Entities;

namespace GwsBusinessSuite.Application.Wiki;

/// <summary>
/// Unified dependency and reference analyzer for Sentinel pages and databases:
/// - F-535 Document dependency map (outbound &amp; inbound nodes/edges)
/// - F-536 Table references (linked/inline databases and cross-database relations)
/// - F-537 Automation references (button workflows and database automation rules)
/// - F-538 Control references (buttons, search blocks, live business blocks, synced blocks)
/// - F-539 Formula references (Formula columns, AssigneeFormula columns, and {{= ...}} canvas formulas)
/// </summary>
public sealed record SentinelReferenceItem(
    string Kind,
    string SourceLabel,
    string TargetLabel,
    Guid? TargetId = null,
    string? Detail = null);

public sealed record SentinelDependencyEdge(
    string FromId,
    string ToId,
    string Relationship,
    string Label);

public sealed record SentinelDocumentDependencyMap(
    Guid RootId,
    string RootTitle,
    IReadOnlyList<SentinelReferenceItem> TableReferences,
    IReadOnlyList<SentinelReferenceItem> AutomationReferences,
    IReadOnlyList<SentinelReferenceItem> ControlReferences,
    IReadOnlyList<SentinelReferenceItem> FormulaReferences,
    IReadOnlyList<SentinelReferenceItem> PageReferences,
    IReadOnlyList<SentinelDependencyEdge> Edges)
{
    public int TotalReferences =>
        TableReferences.Count + AutomationReferences.Count + ControlReferences.Count + FormulaReferences.Count + PageReferences.Count;
}

public static partial class SentinelDependencyAnalyzer
{
    public static SentinelDocumentDependencyMap AnalyzePage(
        Guid pageId,
        string pageTitle,
        IReadOnlyList<WikiBlock> blocks,
        IReadOnlyDictionary<Guid, string>? databaseTitles = null,
        IReadOnlyDictionary<Guid, string>? workflowNames = null,
        IReadOnlyDictionary<Guid, string>? pageTitles = null)
    {
        var tables = new List<SentinelReferenceItem>();
        var automations = new List<SentinelReferenceItem>();
        var controls = new List<SentinelReferenceItem>();
        var formulas = new List<SentinelReferenceItem>();
        var pages = new List<SentinelReferenceItem>();
        var edges = new List<SentinelDependencyEdge>();
        var rootKey = $"page:{pageId}";

        foreach (var block in blocks)
        {
            // F-536: Table references (linked/inline databases)
            if (block.Type is WikiBlockTypes.LinkedDatabase or WikiBlockTypes.InlineDatabase)
            {
                Guid.TryParse(block.Props.GetValueOrDefault("databaseId"), out var dbId);
                var dbTitle = (dbId != Guid.Empty && databaseTitles?.TryGetValue(dbId, out var known) == true)
                    ? known
                    : block.Props.GetValueOrDefault("databaseTitle") ?? block.PlainText;
                if (string.IsNullOrWhiteSpace(dbTitle)) dbTitle = "Database";
                tables.Add(new SentinelReferenceItem("table", pageTitle, dbTitle, dbId == Guid.Empty ? null : dbId, block.Type));
                if (dbId != Guid.Empty)
                {
                    edges.Add(new SentinelDependencyEdge(rootKey, $"db:{dbId}", "table", dbTitle));
                }
            }

            // F-537 & F-538: Control & Automation references (buttons, search blocks, synced blocks, business blocks)
            if (block.Type == WikiBlockTypes.Button)
            {
                var label = string.IsNullOrWhiteSpace(block.PlainText) ? "Button" : block.PlainText.Trim();
                var action = block.Props.GetValueOrDefault("action") ?? "action";
                Guid.TryParse(block.Props.GetValueOrDefault("workflowId"), out var workflowId);
                controls.Add(new SentinelReferenceItem("control", pageTitle, label, block.Id, $"button ({action})"));
                if (workflowId != Guid.Empty)
                {
                    var wfName = workflowNames?.TryGetValue(workflowId, out var name) == true ? name : $"Workflow {workflowId.ToString()[..8]}";
                    automations.Add(new SentinelReferenceItem("automation", label, wfName, workflowId, "Button trigger"));
                    edges.Add(new SentinelDependencyEdge(rootKey, $"workflow:{workflowId}", "automation", wfName));
                }
            }
            else if (block.Type == WikiBlockTypes.Search)
            {
                var query = block.Props.GetValueOrDefault("query") ?? string.Empty;
                controls.Add(new SentinelReferenceItem("control", pageTitle, string.IsNullOrWhiteSpace(query) ? "Search block" : $"Search: {query}", block.Id, "search"));
            }
            else if (block.Type == WikiBlockTypes.SyncedBlock)
            {
                Guid.TryParse(block.Props.GetValueOrDefault("syncedBlockId"), out var syncId);
                controls.Add(new SentinelReferenceItem("control", pageTitle, "Synced block", syncId == Guid.Empty ? block.Id : syncId, "synced_block"));
            }
            else if (block.Type == WikiBlockTypes.Business)
            {
                var kind = block.Props.GetValueOrDefault("kind") ?? "record";
                controls.Add(new SentinelReferenceItem("control", pageTitle, $"Live {kind} block", block.Id, "business"));
            }

            // F-535: Page references (PageLink blocks and wikilink: spans)
            if (block.Type == WikiBlockTypes.PageLink && Guid.TryParse(block.Props.GetValueOrDefault("pageId"), out var linkedPageId))
            {
                var targetTitle = pageTitles?.TryGetValue(linkedPageId, out var known) == true
                    ? known
                    : block.Props.GetValueOrDefault("pageTitle") ?? block.PlainText;
                pages.Add(new SentinelReferenceItem("page", pageTitle, targetTitle, linkedPageId, "Page link"));
                edges.Add(new SentinelDependencyEdge(rootKey, $"page:{linkedPageId}", "page", targetTitle));
            }
            foreach (var span in block.RichText)
            {
                if (span.Link is { } href && href.StartsWith("wikilink:", StringComparison.OrdinalIgnoreCase)
                    && Guid.TryParse(href["wikilink:".Length..], out var targetPageId))
                {
                    var targetTitle = pageTitles?.TryGetValue(targetPageId, out var known) == true ? known : span.Text;
                    if (!pages.Any(p => p.TargetId == targetPageId))
                    {
                        pages.Add(new SentinelReferenceItem("page", pageTitle, targetTitle, targetPageId, "Inline link"));
                        edges.Add(new SentinelDependencyEdge(rootKey, $"page:{targetPageId}", "page", targetTitle));
                    }
                }
            }

            // F-539: Canvas formula references ({{= ... }})
            foreach (var (_, expression) in SentinelCanvasFormulas.ExtractCanvasFormulas([block]))
            {
                var refs = WikiDatabaseComputation.ExtractPropertyReferences(expression);
                var detail = refs.Count == 0 ? expression : $"{expression} (refs: {string.Join(", ", refs)})";
                formulas.Add(new SentinelReferenceItem("formula", pageTitle, expression, block.Id, detail));
                foreach (var propRef in refs)
                {
                    edges.Add(new SentinelDependencyEdge(rootKey, $"prop:{propRef}", "formula", propRef));
                }
            }
        }

        return new SentinelDocumentDependencyMap(pageId, pageTitle, tables, automations, controls, formulas, pages, edges);
    }

    public static SentinelDocumentDependencyMap AnalyzeDatabase(
        WikiDatabase database,
        IReadOnlyDictionary<Guid, string>? relatedDatabaseTitles = null,
        IReadOnlyDictionary<Guid, string>? workflowNames = null,
        IReadOnlyList<SentinelDatabaseRuleView>? rules = null)
    {
        var tables = new List<SentinelReferenceItem>();
        var automations = new List<SentinelReferenceItem>();
        var controls = new List<SentinelReferenceItem>();
        var formulas = new List<SentinelReferenceItem>();
        var edges = new List<SentinelDependencyEdge>();
        var rootKey = $"db:{database.Id}";

        foreach (var property in database.Properties)
        {
            var config = WikiDatabasePropertyConfig.Parse(property);

            // F-536: Relation -> Table reference
            if (property.Type == WikiDatabasePropertyTypes.Relation && config.RelatedDatabaseId is { } relatedId)
            {
                var targetName = relatedDatabaseTitles?.TryGetValue(relatedId, out var known) == true
                    ? known
                    : $"Database {relatedId.ToString()[..8]}";
                tables.Add(new SentinelReferenceItem("table", property.Name, targetName, relatedId, "Relation"));
                edges.Add(new SentinelDependencyEdge(rootKey, $"db:{relatedId}", "relation", property.Name));
            }

            // F-537 & F-538: Button property -> Control + Automation reference
            if (property.Type == WikiDatabasePropertyTypes.Button)
            {
                var label = string.IsNullOrWhiteSpace(config.ButtonLabel) ? property.Name : config.ButtonLabel!;
                controls.Add(new SentinelReferenceItem("control", database.Title, label, property.Id, "Button column"));
                if (config.AutomationWorkflowId is { } wfId)
                {
                    var wfName = workflowNames?.TryGetValue(wfId, out var name) == true ? name : $"Workflow {wfId.ToString()[..8]}";
                    automations.Add(new SentinelReferenceItem("automation", label, wfName, wfId, "Button column trigger"));
                    edges.Add(new SentinelDependencyEdge(rootKey, $"workflow:{wfId}", "automation", wfName));
                }
            }

            // F-539: Formula & Formula-based Assignee references
            if (property.Type == WikiDatabasePropertyTypes.Formula && !string.IsNullOrWhiteSpace(config.FormulaExpression))
            {
                var refs = WikiDatabaseComputation.ExtractPropertyReferences(config.FormulaExpression);
                formulas.Add(new SentinelReferenceItem(
                    "formula", property.Name,
                    refs.Count == 0 ? config.FormulaExpression : string.Join(", ", refs),
                    property.Id, config.FormulaExpression));
                foreach (var propRef in refs)
                {
                    edges.Add(new SentinelDependencyEdge($"prop:{propRef}", $"prop:{property.Name}", "formula", property.Name));
                }
            }

            if (property.Type == WikiDatabasePropertyTypes.Person && !string.IsNullOrWhiteSpace(config.AssigneeFormula))
            {
                var refs = WikiDatabaseComputation.ExtractPropertyReferences(config.AssigneeFormula);
                formulas.Add(new SentinelReferenceItem(
                    "formula", $"{property.Name} (assignee)",
                    refs.Count == 0 ? config.AssigneeFormula : string.Join(", ", refs),
                    property.Id, config.AssigneeFormula));
                foreach (var propRef in refs)
                {
                    edges.Add(new SentinelDependencyEdge($"prop:{propRef}", $"prop:{property.Name}", "assignee-formula", property.Name));
                }
            }
        }

        // F-537: Database automation rules
        foreach (var rule in rules ?? [])
        {
            automations.Add(new SentinelReferenceItem("automation", database.Title, rule.Summary, rule.WorkflowId, rule.Status));
            edges.Add(new SentinelDependencyEdge(rootKey, $"workflow:{rule.WorkflowId}", "rule", rule.Summary));
        }

        return new SentinelDocumentDependencyMap(database.Id, database.Title, tables, automations, controls, formulas, [], edges);
    }
}
