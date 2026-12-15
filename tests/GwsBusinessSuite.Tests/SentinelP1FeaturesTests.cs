using System.Text.Json.Nodes;
using FluentAssertions;
using GwsBusinessSuite.Application.AdminPortal;
using GwsBusinessSuite.Application.Wiki;
using GwsBusinessSuite.Domain.Entities;
using GwsBusinessSuite.Infrastructure.Data;
using GwsBusinessSuite.Infrastructure.Services;
using Microsoft.Data.Sqlite;
using Microsoft.EntityFrameworkCore;

namespace GwsBusinessSuite.Tests;

/// <summary>
/// Verification for all 21 Sentinel Redesign P1 cards completed 15-12-26:
/// - Batch A: F-053 Property defaults, F-057 Manual collections, F-571 Optional automatic widgets, F-573 Metadata visibility
/// - Batch B: F-512 Canvas formulas, F-514 Button formulas, F-515 Automation formulas, F-516 Formula builder, F-517 Formula-based assignee
/// - Batch C: F-535 Document dependency map, F-536 Table refs, F-537 Automation refs, F-538 Control refs, F-539 Formula refs
/// - Batch D: F-568 Query templates, F-569 Collection templates, F-588 Backlink filters, F-593 Suggested queries,
///            F-606 Scoped node search, F-607 Descendant search, F-608 Search node template
/// </summary>
public sealed class SentinelP1FeaturesTests
{
    private sealed class TestDb : IAsyncDisposable
    {
        public SqliteConnection Connection { get; }
        public ApplicationDbContext Context { get; }

        public TestDb(SqliteConnection connection, ApplicationDbContext context)
        {
            Connection = connection;
            Context = context;
        }

        public async ValueTask DisposeAsync()
        {
            await Context.DisposeAsync();
            await Connection.DisposeAsync();
        }
    }

    private static async Task<TestDb> CreateDbAsync()
    {
        var connection = new SqliteConnection("Data Source=:memory:");
        await connection.OpenAsync();
        var options = new DbContextOptionsBuilder<ApplicationDbContext>()
            .UseSqlite(connection)
            .Options;
        var db = new ApplicationDbContext(options);
        await db.Database.EnsureCreatedAsync();
        return new TestDb(connection, db);
    }

    // F-053 Property defaults + IsRequired satisfaction
    [Fact]
    public async Task SaveRowAsync_ShouldApplyPropertyDefaults_ForNewRowsAndSatisfyRequired()
    {
        await using var db = await CreateDbAsync();
        var service = new WikiDatabaseService(db.Context);
        var database = await service.CreateDatabaseAsync("Tasks", null, "grant");

        var priority = await service.SavePropertyAsync(database.Id, new WikiDatabasePropertyEditor
        {
            Name = "Priority",
            Type = WikiDatabasePropertyTypes.Select,
            Options = [new("low", "Low", "#6c757d"), new("high", "High", "#dc3545")],
            IsRequired = true,
            DefaultValue = "High"
        }, "grant");

        var due = await service.SavePropertyAsync(database.Id, new WikiDatabasePropertyEditor
        {
            Name = "Due",
            Type = WikiDatabasePropertyTypes.Date,
            DefaultValue = "+7d"
        }, "grant");

        var owner = await service.SavePropertyAsync(database.Id, new WikiDatabasePropertyEditor
        {
            Name = "Owner",
            Type = WikiDatabasePropertyTypes.Person,
            DefaultValue = "@me"
        }, "grant");

        var titleProp = database.Properties.Single(p => p.Type == WikiDatabasePropertyTypes.Title);
        var row = await service.SaveRowAsync(database.Id, new WikiDatabaseRowEditor
        {
            Values = new Dictionary<string, JsonNode?> { [titleProp.Id.ToString()] = JsonValue.Create("Draft spec") }
        }, "grant");

        var values = WikiPropertyValues.ParseObject(row.PropertyValuesJson);
        WikiPropertyValues.GetText(values, priority.Id).Should().Be("high");
        WikiPropertyValues.GetText(values, due.Id).Should().Be(DateTimeOffset.UtcNow.AddDays(7).ToString("yyyy-MM-dd"));
        WikiPropertyValues.GetMultiSelect(values, owner.Id).Should().Equal("grant");
    }

    // F-057 Manual collections
    [Fact]
    public void ManualCollections_ShouldCurateReorderAndIgnoreDeletedRows()
    {
        var r1 = new WikiDatabaseRow { Id = Guid.NewGuid(), SortOrder = 0 };
        var r2 = new WikiDatabaseRow { Id = Guid.NewGuid(), SortOrder = 1 };
        var r3 = new WikiDatabaseRow { Id = Guid.NewGuid(), SortOrder = 2 };
        var deletedId = Guid.NewGuid();

        var config = WikiDatabaseViewConfig.Empty;
        config = WikiDatabaseManualCollections.AddRow(config, r3.Id);
        config = WikiDatabaseManualCollections.AddRow(config, deletedId);
        config = WikiDatabaseManualCollections.AddRow(config, r1.Id);
        config = WikiDatabaseManualCollections.MoveRow(config, r1.Id, -1); // [r3, r1, deleted]
        config = WikiDatabaseManualCollections.MoveRow(config, r1.Id, -1); // [r1, r3, deleted]

        var applied = WikiDatabaseManualCollections.Apply([r1, r2, r3], config);
        applied.Select(r => r.Id).Should().Equal(r1.Id, r3.Id);

        var removed = WikiDatabaseManualCollections.RemoveRow(config, r1.Id);
        removed = WikiDatabaseManualCollections.RemoveRow(removed, r3.Id);
        removed = WikiDatabaseManualCollections.RemoveRow(removed, deletedId);
        removed.ManualRowIds.Should().BeNull();
        WikiDatabaseManualCollections.Apply([r1, r2, r3], removed).Should().HaveCount(3);
    }

    // F-571 Optional automatic widgets & F-573 Metadata visibility
    [Fact]
    public void PageWidgetSettings_ShouldRoundTripAndPassPreferenceValidation()
    {
        var settings = new SentinelPageWidgetSettings(
            ShowMetadata: false,
            ShowAutomaticWidgets: true,
            ShowBacklinks: true,
            ShowConnections: false,
            ShowDependencies: true);

        var json = SentinelPageWidgetSettings.Serialize(settings);
        UserPreferenceRules.IsAllowed(UserPreferenceRules.SentinelPageWidgets, json).Should().BeTrue();
        SentinelPageWidgetSettings.Parse(json).Should().Be(settings);
        SentinelPageWidgetSettings.Parse(null).Should().Be(SentinelPageWidgetSettings.Default);
    }

    // F-512 Canvas formulas
    [Fact]
    public void CanvasFormulas_ShouldEvaluateInHtmlRenderer_AndSkipInlineCode()
    {
        var blocks = new List<WikiBlock>
        {
            new(Guid.NewGuid(), WikiBlockTypes.Paragraph, 0, [
                new WikiRichTextSpan("Total: {{= 6 * 7 }} for {{= [PageTitle] }} "),
                new WikiRichTextSpan("{{= 1 + 1 }}", Code: true)
            ], new Dictionary<string, string>())
        };

        var html = WikiBlockHtmlRenderer.RenderPage(blocks, canvasContext: new Dictionary<string, object?>
        {
            ["PageTitle"] = "Q4 Plan"
        });

        html.Should().Contain("Total: 42 for Q4 Plan ");
        html.Should().Contain("<code>{{= 1 + 1 }}</code>");
        SentinelCanvasFormulas.ExtractCanvasFormulas(blocks).Select(x => x.Expression)
            .Should().Equal("6 * 7", "[PageTitle]");
    }

    // F-514 Button formulas & F-515 Automation formulas
    [Fact]
    public void ButtonAndAutomationFormulas_ShouldEvaluateFormulaPrefixedValues()
    {
        var args = new Dictionary<string, string>
        {
            ["label"] = "Escalate",
            ["formula"] = "=concat(\"Urgent: \", [PageTitle])",
            ["score"] = "=10 + 5"
        };
        var evaluated = SentinelCanvasFormulas.EvaluateButtonArguments(args, new Dictionary<string, object?>
        {
            ["PageTitle"] = "Outage"
        });
        evaluated["label"].Should().Be("Escalate");
        evaluated["formula"].Should().Be("Urgent: Outage");
        evaluated["score"].Should().Be("15");

        var hoursProp = new WikiDatabaseProperty { Id = Guid.NewGuid(), Name = "Hours", Type = WikiDatabasePropertyTypes.Number };
        var rateProp = new WikiDatabaseProperty { Id = Guid.NewGuid(), Name = "Rate", Type = WikiDatabasePropertyTypes.Number };
        var rowValues = new JsonObject();
        WikiPropertyValues.SetNumber(rowValues, hoursProp.Id, 4m);
        WikiPropertyValues.SetNumber(rowValues, rateProp.Id, 125m);
        SentinelCanvasFormulas.EvaluateAutomationValue("=[Hours] * [Rate]", [hoursProp, rateProp], rowValues, "grant")
            .Should().Be("500");
        SentinelCanvasFormulas.EvaluateAutomationValue("plain literal", [hoursProp, rateProp], rowValues, "grant")
            .Should().Be("plain literal");
    }

    // F-516 Formula builder preview & function catalog
    [Fact]
    public void FormulaBuilder_ShouldProvideFunctionCatalogAndLivePreview()
    {
        WikiDatabaseComputation.FunctionCatalog.Should().NotBeEmpty();
        var valid = SentinelCanvasFormulas.PreviewFormula(
            "[Hours] * [Rate]",
            ["Hours", "Rate"],
            new Dictionary<string, object?> { ["Hours"] = 3m, ["Rate"] = 80m });
        valid.IsValid.Should().BeTrue();
        valid.Result.Should().Be("240");
        valid.ReferencedProperties.Should().Equal("Hours", "Rate");

        var invalid = SentinelCanvasFormulas.PreviewFormula("[MissingProp] + 1", ["Hours"]);
        invalid.IsValid.Should().BeFalse();
        invalid.Error.Should().NotBeNullOrWhiteSpace();
    }

    // F-517 Formula-based assignee
    [Fact]
    public async Task SaveRowAsync_ShouldComputeFormulaAssignee_WhenPersonIsBlank_AndPreserveExplicitAssignee()
    {
        await using var db = await CreateDbAsync();
        var service = new WikiDatabaseService(db.Context);
        var database = await service.CreateDatabaseAsync("Incidents", null, "grant");

        var severity = await service.SavePropertyAsync(database.Id, new WikiDatabasePropertyEditor
        {
            Name = "Severity",
            Type = WikiDatabasePropertyTypes.Text
        }, "grant");

        var assignee = await service.SavePropertyAsync(database.Id, new WikiDatabasePropertyEditor
        {
            Name = "Assignee",
            Type = WikiDatabasePropertyTypes.Person,
            AssigneeFormula = "if([Severity] == \"Critical\", \"grant\", \"alex\")"
        }, "grant");

        var titleProp = database.Properties.Single(p => p.Type == WikiDatabasePropertyTypes.Title);

        var criticalRow = await service.SaveRowAsync(database.Id, new WikiDatabaseRowEditor
        {
            Values = new Dictionary<string, JsonNode?>
            {
                [titleProp.Id.ToString()] = JsonValue.Create("DB down"),
                [severity.Id.ToString()] = JsonValue.Create("Critical")
            }
        }, "sam");
        WikiPropertyValues.GetMultiSelect(WikiPropertyValues.ParseObject(criticalRow.PropertyValuesJson), assignee.Id)
            .Should().Equal("grant");

        var explicitRow = await service.SaveRowAsync(database.Id, new WikiDatabaseRowEditor
        {
            Values = new Dictionary<string, JsonNode?>
            {
                [titleProp.Id.ToString()] = JsonValue.Create("Manual override"),
                [severity.Id.ToString()] = JsonValue.Create("Critical"),
                [assignee.Id.ToString()] = new JsonArray("morgan")
            }
        }, "sam");
        WikiPropertyValues.GetMultiSelect(WikiPropertyValues.ParseObject(explicitRow.PropertyValuesJson), assignee.Id)
            .Should().Equal("morgan");
    }

    // F-535..F-539 Document & Database Dependency Map
    [Fact]
    public void DependencyAnalyzer_ShouldCollectTableAutomationControlFormulaAndPageReferences()
    {
        var pageId = Guid.NewGuid();
        var linkedDbId = Guid.NewGuid();
        var workflowId = Guid.NewGuid();
        var linkedPageId = Guid.NewGuid();

        var blocks = new List<WikiBlock>
        {
            new(Guid.NewGuid(), WikiBlockTypes.LinkedDatabase, 0, [], new Dictionary<string, string> { ["databaseId"] = linkedDbId.ToString() }),
            new(Guid.NewGuid(), WikiBlockTypes.Button, 0, [new("Run triage")], new Dictionary<string, string> { ["action"] = "workflow", ["workflowId"] = workflowId.ToString() }),
            new(Guid.NewGuid(), WikiBlockTypes.Search, 0, [], new Dictionary<string, string> { ["query"] = "open" }),
            new(Guid.NewGuid(), WikiBlockTypes.Paragraph, 0, [
                new("See "),
                new("Runbook", Link: $"wikilink:{linkedPageId}"),
                new(" total {{= [Hours] * [Rate] }}")
            ], new Dictionary<string, string>())
        };

        var pageMap = SentinelDependencyAnalyzer.AnalyzePage(
            pageId, "Ops Hub", blocks,
            databaseTitles: new Dictionary<Guid, string> { [linkedDbId] = "Tickets" },
            workflowNames: new Dictionary<Guid, string> { [workflowId] = "Auto Triage" },
            pageTitles: new Dictionary<Guid, string> { [linkedPageId] = "On-call Runbook" });

        pageMap.TableReferences.Should().ContainSingle(r => r.TargetLabel == "Tickets");
        pageMap.AutomationReferences.Should().ContainSingle(r => r.TargetLabel == "Auto Triage");
        pageMap.ControlReferences.Should().HaveCount(2);
        pageMap.FormulaReferences.Should().ContainSingle(r => r.Detail!.Contains("Hours") && r.Detail.Contains("Rate"));
        pageMap.PageReferences.Should().ContainSingle(r => r.TargetLabel == "On-call Runbook");
        pageMap.Edges.Should().NotBeEmpty();

        var relatedDbId = Guid.NewGuid();
        var db = new WikiDatabase
        {
            Id = Guid.NewGuid(),
            Title = "Projects",
            Properties =
            [
                new WikiDatabaseProperty { Id = Guid.NewGuid(), Name = "Client", Type = WikiDatabasePropertyTypes.Relation, ConfigJson = $"{{\"relatedDatabaseId\":\"{relatedDbId}\"}}" },
                new WikiDatabaseProperty { Id = Guid.NewGuid(), Name = "Total", Type = WikiDatabasePropertyTypes.Formula, ConfigJson = "{\"formulaExpression\":\"[Hours] * [Rate]\"}" },
                new WikiDatabaseProperty { Id = Guid.NewGuid(), Name = "Owner", Type = WikiDatabasePropertyTypes.Person, ConfigJson = "{\"assigneeFormula\":\"if([Priority] == \\\"High\\\", \\\"grant\\\", \\\"alex\\\")\"}" },
                new WikiDatabaseProperty { Id = Guid.NewGuid(), Name = "Escalate", Type = WikiDatabasePropertyTypes.Button, ConfigJson = $"{{\"buttonLabel\":\"Escalate\",\"automationWorkflowId\":\"{workflowId}\"}}" }
            ]
        };

        var dbMap = SentinelDependencyAnalyzer.AnalyzeDatabase(
            db,
            relatedDatabaseTitles: new Dictionary<Guid, string> { [relatedDbId] = "Clients" },
            workflowNames: new Dictionary<Guid, string> { [workflowId] = "Auto Triage" });

        dbMap.TableReferences.Should().ContainSingle(r => r.TargetLabel == "Clients");
        dbMap.ControlReferences.Should().ContainSingle(r => r.TargetLabel == "Escalate");
        dbMap.AutomationReferences.Should().ContainSingle(r => r.TargetLabel == "Auto Triage");
        dbMap.FormulaReferences.Should().HaveCount(2);
    }

    // F-568, F-569, F-588, F-593, F-606, F-607, F-608
    [Fact]
    public void SearchQueries_ShouldSupportTemplatesBacklinkFilterSuggestionsAndCycleSafeScopedSearch()
    {
        SentinelQueryTemplates.All.Should().Contain(t => t.Kind == SentinelQueryTemplates.QueryKind);
        SentinelQueryTemplates.All.Should().Contain(t => t.Kind == SentinelQueryTemplates.CollectionKind);
        SentinelQueryTemplates.Find("open-todos").Should().NotBeNull();

        var rootId = Guid.NewGuid();
        var childId = Guid.NewGuid();
        var grandChildId = Guid.NewGuid();
        var outsideId = Guid.NewGuid();

        var searchBlock = SentinelQueryTemplates.CreateSearchBlock("decisions", rootId, "decisions");
        searchBlock.Type.Should().Be(WikiBlockTypes.Search);
        searchBlock.Props["scopePageId"].Should().Be(rootId.ToString());
        searchBlock.Props["templateKey"].Should().Be("decisions");

        var suggestions = SentinelQueryTemplates.SuggestQueries("Engineering", ["Architecture", "Roadmap"], hasSubPages: true);
        suggestions.Should().Contain("Engineering");
        suggestions.Should().Contain("in:Engineering");
        suggestions.Should().Contain("Architecture");

        var backlinks = new List<SentinelBacklink>
        {
            new(Guid.NewGuid(), "Weekly Ops", "Reviewed release checklist"),
            new(Guid.NewGuid(), "Design Notes", "Color tokens updated")
        };
        SentinelBacklinkFilter.Apply(backlinks, "release ops").Should().ContainSingle(b => b.SourcePageTitle == "Weekly Ops");

        // Intentional cycle (root -> child -> grandChild -> root) must terminate cleanly.
        var pages = new List<SentinelScopedSearchPage>
        {
            new(rootId, grandChildId, "Engineering", "Root hub"),
            new(childId, rootId, "Backend", "Release checklist"),
            new(grandChildId, childId, "API", "Checklist for release"),
            new(outsideId, null, "Marketing", "Release checklist")
        };

        var descendants = SentinelScopedSearch.DescendantIds(rootId, pages, includeRoot: false);
        descendants.Should().BeEquivalentTo([childId, grandChildId]);

        var hits = SentinelScopedSearch.SearchWithinSubtree(rootId, pages, "release checklist", includeRoot: true);
        hits.Select(h => h.Id).Should().BeEquivalentTo([childId, grandChildId]);
        hits.Should().NotContain(h => h.Id == outsideId);
    }
}
