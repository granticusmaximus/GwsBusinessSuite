using System.IO.Compression;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using FluentAssertions;
using GwsBusinessSuite.Application.AdminPortal;
using GwsBusinessSuite.Application.SentinelAgent;
using GwsBusinessSuite.Application.Users;
using GwsBusinessSuite.Application.Wiki;
using GwsBusinessSuite.Domain.Entities;
using GwsBusinessSuite.Infrastructure.Data;
using GwsBusinessSuite.Infrastructure.Services;
using GwsBusinessSuite.Infrastructure.Services.SentinelAgent;
using GwsBusinessSuite.SentinelAgentKit;
using Microsoft.Data.Sqlite;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Logging.Abstractions;

namespace GwsBusinessSuite.Tests;

// Comprehensive tests covering all 76 P2/P3 Sentinel Redesign backlog cards across Batches 1-6 (15-12-26).
public sealed class SentinelP2P3FeaturesTests
{
    private static readonly DateTimeOffset FixedNow = new(2026, 12, 15, 14, 30, 0, TimeSpan.Zero);

    private static WikiBlock Block(string type, string text, Dictionary<string, string>? props = null, IReadOnlyList<WikiRichTextSpan>? spans = null) =>
        new(Guid.NewGuid(), type, 0, spans ?? (text.Length == 0 ? [] : [new WikiRichTextSpan(text)]), props ?? new Dictionary<string, string>());

    private static async Task<(SqliteConnection Connection, ApplicationDbContext Db)> CreateDbAsync()
    {
        var connection = new SqliteConnection("Data Source=:memory:");
        await connection.OpenAsync();
        var db = new ApplicationDbContext(new DbContextOptionsBuilder<ApplicationDbContext>().UseSqlite(connection).Options);
        await db.Database.EnsureCreatedAsync();
        return (connection, db);
    }

    private sealed class FixedTimeProvider(DateTimeOffset utcNow) : TimeProvider
    {
        public override DateTimeOffset GetUtcNow() => utcNow;
    }

    // -------------------------------------------------------------------------
    // BATCH 1: Editor, Notes, Done Metadata & Visual Knowledge (17 cards)
    // -------------------------------------------------------------------------

    [Fact]
    public void Batch1_CustomEmojiAudioFootnotesMergeSplitCardStyleVaultRandomUnique_ShouldWork()
    {
        // F-010 Custom emoji registry
        var emojis = SentinelCustomEmojiRegistry.Add([], ":ship-it:", "🚢", "https://example.com/ship.png");
        emojis = SentinelCustomEmojiRegistry.Add(emojis, "bad_url", "⚡", "javascript:alert(1)");
        var reparsed = SentinelCustomEmojiRegistry.Parse(SentinelCustomEmojiRegistry.Serialize(emojis));
        reparsed.Should().HaveCount(2);
        reparsed[0].Shortcode.Should().Be("ship-it");
        reparsed[0].ImageUrl.Should().Be("https://example.com/ship.png");
        reparsed[1].ImageUrl.Should().BeNull("unsafe URLs must be stripped");
        SentinelCustomEmojiRegistry.MergeWithBuiltIn(reparsed).First().Emoji.Should().Be("🚢");
        SentinelCustomEmojiRegistry.Remove(reparsed, "ship-it").Should().ContainSingle();

        // F-039 Audio recording block
        var audio = SentinelAudioRecording.CreateAudioBlock("/admin/sentinel/files/voice.webm", "Standup memo", 95);
        audio.Type.Should().Be(WikiBlockTypes.Audio);
        audio.Props["recorded"].Should().Be("true");
        audio.Props["url"].Should().Be("/admin/sentinel/files/voice.webm");

        // F-040 Footnotes panel
        var footnoteBlocks = new[]
        {
            Block(WikiBlockTypes.Paragraph, "Sentinel supports footnotes[^1] and named notes[^arch] plus repeat[^1]."),
            Block(WikiBlockTypes.Paragraph, "[^1]: Primary source citation."),
            Block(WikiBlockTypes.Paragraph, "[^arch]: Architecture decision record.")
        };
        var footnotes = SentinelFootnotes.Extract(footnoteBlocks);
        footnotes.Should().HaveCount(2);
        footnotes[0].Should().Match<SentinelFootnote>(f => f.Number == 1 && f.Key == "1" && f.ReferenceCount == 2 && f.Text == "Primary source citation.");
        footnotes[1].Should().Match<SentinelFootnote>(f => f.Number == 2 && f.Key == "arch" && f.ReferenceCount == 1);

        // F-041 Merge and split notes
        var a = new[] { Block(WikiBlockTypes.Paragraph, "Part A") };
        var b = new[] { Block(WikiBlockTypes.Paragraph, "Part B") };
        var merged = SentinelNoteOperations.MergeBlocks(a, b, "Second Note");
        merged.Select(x => x.Type).Should().ContainInOrder(WikiBlockTypes.Paragraph, WikiBlockTypes.Divider, WikiBlockTypes.Heading2, WikiBlockTypes.Paragraph);
        var split = SentinelNoteOperations.SplitBlocksAt(merged, 2);
        split.RemainingBlocks.Should().HaveCount(2);
        split.ExtractedBlocks.Should().HaveCount(2);
        split.SuggestedNewTitle.Should().Be("Second Note");

        // F-043 Card styling
        var style = SentinelCardStyle.Normalize(new SentinelCardStyle("ELEVATED", "#3b82f6", Compact: true, ShowCover: false));
        style.Theme.Should().Be("elevated");
        var cfg = WikiDatabaseViewConfig.Empty with { CardStyle = style };
        WikiDatabaseViewConfigJson.Parse(WikiDatabaseViewConfigJson.Serialize(cfg)).CardStyle.Should().Be(style);

        // F-504 All vault properties
        var dbModel = new WikiDatabase
        {
            Title = "Tasks",
            Properties = [new WikiDatabaseProperty { Name = "Priority", Type = WikiDatabasePropertyTypes.Select }]
        };
        var pageType = new SentinelPageType
        {
            Name = "Bug",
            NormalizedName = "bug",
            FieldsJson = SentinelPageTypes.SerializeFields([new SentinelTypeField("f1", "Priority", SentinelPageTypes.Kinds.Select, [])])
        };
        var vaultProps = SentinelVaultProperties.Summarize([dbModel], [pageType]);
        vaultProps.Should().ContainSingle(p => p.Name == "Priority" && p.UsageCount == 2 && p.Sources.Count == 2);

        // F-506 Random note
        var p1 = Guid.NewGuid();
        var p2 = Guid.NewGuid();
        SentinelRandomNote.Pick([p1, p2], excludePageId: p1, new Random(42)).Should().Be(p2);

        // F-509 Unique note creator
        var uniqueTitle = SentinelUniqueNote.CreateTitle("Distributed Systems", FixedNow);
        uniqueTitle.Should().Contain("Distributed Systems").And.MatchRegex(@"^\d{14} · ");
        SentinelUniqueNote.CreateTitle(now: FixedNow).Should().MatchRegex(@"\(\d{2}-\d{2}-\d{2} \d{2}:\d{2}\)$");
    }

    [Fact]
    public async Task Batch1_DoneStateMapping_DoneTimeMetadata_AndDerivedTitle_ShouldRunOnDatabaseSave()
    {
        // F-611 Done time metadata, F-612 Map done state to field, F-613 Derived node title
        var (conn, db) = await CreateDbAsync();
        await using var _ = conn;
        await using var __ = db;

        var service = new WikiDatabaseService(db);
        var database = await service.CreateDatabaseAsync("Sprint Tasks", null, "grant");

        var titleProp = database.Properties.Single(p => p.Type == WikiDatabasePropertyTypes.Title);
        var statusProp = await service.SavePropertyAsync(database.Id, new WikiDatabasePropertyEditor
        {
            Name = "Status",
            Type = WikiDatabasePropertyTypes.Status,
            Options =
            [
                new("todo", "To Do", "gray", WikiDatabaseStatusGroups.ToDo),
                new("done", "Done", "green", WikiDatabaseStatusGroups.Complete)
            ]
        }, "grant");

        var doneAtProp = await service.SavePropertyAsync(database.Id, new WikiDatabasePropertyEditor
        {
            Name = "Completed On",
            Type = WikiDatabasePropertyTypes.Date
        }, "grant");

        var doneCheckbox = await service.SavePropertyAsync(database.Id, new WikiDatabasePropertyEditor
        {
            Name = "Done",
            Type = WikiDatabasePropertyTypes.Checkbox,
            DoneStatusPropertyId = statusProp.Id,
            DoneAtPropertyId = doneAtProp.Id
        }, "grant");

        var codeProp = await service.SavePropertyAsync(database.Id, new WikiDatabasePropertyEditor
        {
            Name = "Code",
            Type = WikiDatabasePropertyTypes.Text
        }, "grant");

        // Configure F-613 derived title on the Title property
        await service.SavePropertyAsync(database.Id, new WikiDatabasePropertyEditor
        {
            Id = titleProp.Id,
            Name = titleProp.Name,
            Type = WikiDatabasePropertyTypes.Title,
            TitleFormula = "concat(\"TASK-\", [Code])"
        }, "grant");

        // Save row with blank title and Done=true -> expects derived title, status mapped to Done, Completed On stamped
        var row = await service.SaveRowAsync(database.Id, new WikiDatabaseRowEditor
        {
            Values = new Dictionary<string, JsonNode?>
            {
                [titleProp.Id.ToString()] = JsonValue.Create(""),
                [codeProp.Id.ToString()] = JsonValue.Create("404"),
                [doneCheckbox.Id.ToString()] = JsonValue.Create(true)
            }
        }, "grant");

        var savedValues = WikiPropertyValues.ParseObject(row.PropertyValuesJson);
        WikiPropertyValues.GetText(savedValues, titleProp.Id).Should().Be("TASK-404", "F-613 derived title computes blank titles");
        WikiPropertyValues.GetText(savedValues, statusProp.Id).Should().Be("done", "F-612 checkbox maps done state to status field");
        WikiPropertyValues.GetText(savedValues, doneAtProp.Id).Should().NotBeNullOrWhiteSpace("F-611 done timestamp is automatically recorded");
    }

    [Fact]
    public void Batch1_VisualKnowledge_DocumentCanvasCardLibraryPdfHighlightsOutgoingLinksAndEntityHighlights()
    {
        // F-091 Document <-> Canvas lossless toggle
        var originalBlocks = new[]
        {
            Block(WikiBlockTypes.Heading1, "Architecture"),
            Block(WikiBlockTypes.Paragraph, "Services depend inward only.")
        };
        var asCanvas = SentinelDocumentCanvasMode.SwitchToCanvasMode(originalBlocks);
        SentinelDocumentCanvasMode.IsCanvasMode(asCanvas).Should().BeTrue();
        var restored = SentinelDocumentCanvasMode.SwitchToDocumentMode(asCanvas);
        restored.Select(b => b.PlainText).Should().Equal("Architecture", "Services depend inward only.");

        // F-092 Card library across multiple whiteboards
        var boardA = Guid.NewGuid();
        var boardB = Guid.NewGuid();
        var sharedCanvasDoc = """{"v":1,"items":[{"id":"c1","cardId":"shared-card-1","type":"card","x":10,"y":10,"w":200,"h":100,"text":"North Star Metric"}]}""";
        var cards = SentinelCardLibrary.CollectCards([
            (boardA, [Block(WikiBlockTypes.Canvas, "", new() { ["doc"] = sharedCanvasDoc })]),
            (boardB, [Block(WikiBlockTypes.Canvas, "", new() { ["doc"] = sharedCanvasDoc })])
        ]);
        cards.Should().ContainSingle(c => c.CardId == "shared-card-1" && c.BoardPageIds.Count == 2);

        // F-093 PDF highlights as cards
        var pdfHighlight = new SentinelPdfHighlight("h1", "/admin/sentinel/files/spec.pdf", 4, "Zero warnings enforced.", "Clean build rule");
        var pdfBlock = SentinelPdfHighlightCards.ToCalloutBlock(pdfHighlight);
        pdfBlock.PlainText.Should().Contain("Zero warnings enforced.");
        pdfBlock.Props["pdfPage"].Should().Be("4");

        // F-096 Outgoing links
        var targetPageId = Guid.NewGuid();
        var pageBlocks = new[]
        {
            Block(WikiBlockTypes.Paragraph, "", spans: [new WikiRichTextSpan("See "), new WikiRichTextSpan("Runbook", Link: $"wikilink:{targetPageId}")])
        };
        var outgoing = SentinelOutgoingLinks.Extract(pageBlocks, new Dictionary<Guid, string> { [targetPageId] = "Production Runbook" });
        outgoing.Should().ContainSingle(l => l.TargetPageId == targetPageId && l.TargetTitle == "Production Runbook");

        // F-097 Entity-linked highlights & F-674 Find highlights
        var dbId = Guid.NewGuid();
        var rowId = Guid.NewGuid();
        var highlightSpan = SentinelEntityHighlights.CreateHighlightSpan("Critical SLA target", dbId, rowId, "yellow");
        var highlightPageId = Guid.NewGuid();
        var highlightBlocks = new[] { Block(WikiBlockTypes.Paragraph, "", spans: [highlightSpan]) };
        var found = SentinelEntityHighlights.FindHighlights([(highlightPageId, "Contract Review", highlightBlocks)], query: "SLA", databaseId: dbId);
        found.Should().ContainSingle(h => h.RowId == rowId && h.Quote == "Critical SLA target");
    }

    // -------------------------------------------------------------------------
    // BATCH 2: Data Model, Supertags, Smart Folders & Views (19 cards)
    // -------------------------------------------------------------------------

    [Fact]
    public void Batch2_DataModelSupertagsSmartFoldersAndViews_ShouldAllWork()
    {
        // F-051 Formula autocomplete
        var propSuggestions = SentinelFormulaAutocomplete.Suggest("sum([Ho", ["Hours", "Rate", "Owner"]);
        propSuggestions.Should().ContainSingle(s => s.InsertText == "[Hours]");
        var fnSuggestions = SentinelFormulaAutocomplete.Suggest("con", ["Hours"]);
        fnSuggestions.Should().Contain(s => s.Kind == "function" && s.InsertText.StartsWith("concat", StringComparison.OrdinalIgnoreCase));

        // F-055 Multi-source database
        var db1 = new WikiDatabase { Title = "Alpha", Rows = [new WikiDatabaseRow { SortOrder = 0, PropertyValuesJson = "{}" }] };
        var db2 = new WikiDatabase { Title = "Beta", Rows = [new WikiDatabaseRow { SortOrder = 0, PropertyValuesJson = "{}" }] };
        var mergedRows = SentinelMultiSourceDatabase.MergeRows(db1, [db2], WikiDatabaseViewConfig.Empty with { AdditionalDatabaseIds = [db2.Id] });
        mergedRows.Should().HaveCount(2);
        mergedRows.Select(r => r.SourceDatabaseTitle).Should().Equal("Alpha", "Beta");

        // F-562 Object blocks & F-563 Object type keys
        SentinelObjectTypes.NormalizeTypeKey("  Client Account! ").Should().Be("client-account");
        var objBlock = SentinelObjectTypes.CreateObjectBlock("Client Account", "Acme Corp", new Dictionary<string, string> { ["tier"] = "Enterprise" });
        var parsedObj = SentinelObjectTypes.TryReadObjectBlock(objBlock);
        parsedObj.Should().NotBeNull();
        parsedObj!.TypeKey.Should().Be("client-account");
        parsedObj.Fields["tier"].Should().Be("Enterprise");

        // F-564 Shared widgets & F-565 Private widgets (owner-only isolation)
        var widgets = new[]
        {
            new SentinelCustomWidget("w1", "Team KPI", "metric", SentinelWidgetLibrary.SharedScope, "grant", "{}"),
            new SentinelCustomWidget("w2", "Private Notes", "metric", SentinelWidgetLibrary.PrivateScope, "grant", "{}")
        };
        var serializedWidgets = SentinelWidgetLibrary.Parse(SentinelWidgetLibrary.Serialize(widgets));
        SentinelWidgetLibrary.VisibleTo(serializedWidgets, "grant").Should().HaveCount(2);
        SentinelWidgetLibrary.VisibleTo(serializedWidgets, "sam").Should().ContainSingle(w => w.Id == "w1", "private widgets are visible only to their owner");

        // F-566 Type trash restore & F-567 Property trash restore
        var trashedProp = new WikiDatabaseProperty { Name = "Estimate", Type = WikiDatabasePropertyTypes.Number, ConfigJson = """{"numberFormat":"currency"}""" };
        var trashedType = new SentinelPageType { Name = "Decision", NormalizedName = "decision", FieldsJson = "[]" };
        var trash = SentinelSchemaTrash.ArchiveProperty([], trashedProp, "grant", FixedNow);
        trash = SentinelSchemaTrash.ArchivePageType(trash, trashedType, "grant", FixedNow);
        var roundTrippedTrash = SentinelSchemaTrash.Parse(SentinelSchemaTrash.Serialize(trash));
        var (restoredProp, afterProp) = SentinelSchemaTrash.RestoreProperty(roundTrippedTrash, trashedProp.Id);
        restoredProp!.Name.Should().Be("Estimate");
        restoredProp.NumberFormat.Should().Be("currency");
        var (restoredType, afterType) = SentinelSchemaTrash.RestorePageType(afterProp, trashedType.Id);
        restoredType!.Name.Should().Be("Decision");
        afterType.Should().BeEmpty();

        // F-594, F-600, F-602, F-603 Supertag templates, search nodes & command buttons
        var projectTag = SentinelSupertags.BuiltIn.First(t => t.Key == "project");
        var supertagBlocks = SentinelSupertags.InstantiateBlocks(projectTag);
        supertagBlocks.Should().Contain(b => SentinelObjectTypes.TryReadObjectBlock(b) != null);
        supertagBlocks.Should().Contain(b => b.Type == WikiBlockTypes.Heading2 && b.PlainText == "Milestones");
        supertagBlocks.Should().Contain(b => b.Type == WikiBlockTypes.Button);

        // F-595 Atomic notes
        var originId = Guid.NewGuid();
        var atomic = SentinelAtomicNotes.CreateFromSelection("Clean Architecture Rule", "Dependencies flow inward only.", originId, "Engineering Guide");
        atomic.Blocks.Should().Contain(b => b.RichText.Any(s => s.Link == $"wikilink:{originId}"));

        // F-664, F-665, F-666 Smart folders (filtering + sorting + serialization)
        var folder = new SentinelSmartFolder("sf1", "Verified Runbooks", TagFilter: "ops", VerificationStateFilter: SentinelVerificationStates.Verified, SortBy: "titleAsc");
        var reparsedFolder = SentinelSmartFolders.Parse(SentinelSmartFolders.Serialize([folder])).Single();
        var candidates = new[]
        {
            new SmartFolderPageItem(Guid.NewGuid(), "Zebra Runbook", "grant", FixedNow, FixedNow, SentinelVerificationStates.Verified, ["ops"]),
            new SmartFolderPageItem(Guid.NewGuid(), "Alpha Runbook", "grant", FixedNow, FixedNow, SentinelVerificationStates.Verified, ["ops"]),
            new SmartFolderPageItem(Guid.NewGuid(), "Draft Idea", "grant", FixedNow, FixedNow, SentinelVerificationStates.Unverified, ["ops"])
        };
        SentinelSmartFolders.Evaluate(reparsedFolder, candidates).Select(c => c.Title).Should().Equal("Alpha Runbook", "Zebra Runbook");

        // F-668 Process templates
        var processBlocks = SentinelProcessTemplates.InstantiateBlocks("release-process", "v2.0 Release");
        processBlocks.First().PlainText.Should().Be("v2.0 Release");
        processBlocks.Count(b => b.Type == WikiBlockTypes.ToDo).Should().BeGreaterThanOrEqualTo(4);

        // F-076 Custom interface designer
        var layout = SentinelInterfaceLayout.Empty("Executive Cockpit");
        layout = SentinelInterfaceDesigner.AddPanel(layout, new SentinelInterfacePanel("p1", "kpi", "ARR", 4));
        layout = SentinelInterfaceDesigner.AddPanel(layout, new SentinelInterfacePanel("p2", "table", "Deals", 8));
        layout = SentinelInterfaceDesigner.MovePanel(layout, "p2", -1);
        var roundTripLayout = SentinelInterfaceDesigner.Parse(SentinelInterfaceDesigner.Serialize(layout));
        roundTripLayout.Panels.Select(p => p.Id).Should().Equal("p2", "p1");

        // F-086 Gantt baseline variance
        var delayed = SentinelGanttBaseline.Compute(Guid.NewGuid(), new DateOnly(2026, 12, 1), new DateOnly(2026, 12, 10), new DateOnly(2026, 12, 2), new DateOnly(2026, 12, 14));
        delayed.Status.Should().Be(SentinelGanttBaseline.Delayed);
        delayed.EndVarianceDays.Should().Be(4);
        var ahead = SentinelGanttBaseline.Compute(Guid.NewGuid(), new DateOnly(2026, 12, 1), new DateOnly(2026, 12, 10), new DateOnly(2026, 12, 1), new DateOnly(2026, 12, 8));
        ahead.Status.Should().Be(SentinelGanttBaseline.Ahead);
        ahead.EndVarianceDays.Should().Be(-2);
    }

    // -------------------------------------------------------------------------
    // BATCH 3: Portability & Forms (4 cards)
    // -------------------------------------------------------------------------

    [Fact]
    public async Task Batch3_DocxImport_HtmlExport_WorkspaceZipExport_AndFormAlerts_ShouldWork()
    {
        // F-353 Word (.docx) round-trip import
        var exportDoc = new SentinelExportDocument(
            "Onboarding Guide",
            FixedNow,
            "grant",
            [
                new SentinelExportPage(Guid.NewGuid(), "Onboarding Guide", "📘", 0,
                [
                    Block(WikiBlockTypes.Heading1, "Welcome"),
                    Block(WikiBlockTypes.Paragraph, "Read this guide on day one."),
                    Block(WikiBlockTypes.Table, "Step | Owner\n--- | ---\nSetup | IT")
                ])
            ],
            new Dictionary<string, SentinelExportImage>());
        var docxBytes = SentinelExportWriters.RenderDocx(exportDoc);
        var importedBlocks = SentinelDocxImporter.Import(docxBytes);
        importedBlocks.Should().NotBeEmpty();
        string.Join(" ", importedBlocks.Select(b => b.PlainText)).Should().Contain("Welcome").And.Contain("Read this guide on day one.");
        importedBlocks.Should().Contain(b => b.Type == WikiBlockTypes.Table);

        // F-357 Page HTML export & F-355 Workspace ZIP export with strict privacy filtering
        var (conn, db) = await CreateDbAsync();
        await using var _ = conn;
        await using var __ = db;

        db.AppUsers.AddRange(new AppUser { Username = "grant", Role = AppRoles.Admin }, new AppUser { Username = "sam", Role = AppRoles.Author });
        var samPage = new WikiPage
        {
            Title = "Sam Notes",
            Slug = "sam-notes",
            CreatedBy = "sam",
            BlocksJson = WikiBlockJson.Serialize([Block(WikiBlockTypes.Paragraph, "Visible to Sam")])
        };
        var grantPrivate = new WikiPage
        {
            Title = "Grant Private",
            Slug = "grant-private",
            CreatedBy = "grant",
            BlocksJson = WikiBlockJson.Serialize([Block(WikiBlockTypes.Paragraph, "Top secret")])
        };
        var grantDb = new WikiDatabase { Title = "Grant Vault", CreatedBy = "grant" };
        var samDb = new WikiDatabase
        {
            Title = "Sam Tasks",
            CreatedBy = "sam",
            Properties = [new WikiDatabaseProperty { Name = "Name", Type = WikiDatabasePropertyTypes.Title }]
        };
        db.WikiPages.AddRange(samPage, grantPrivate);
        db.WikiDatabases.AddRange(grantDb, samDb);
        await db.SaveChangesAsync();

        var exportService = new SentinelPageExportService(db, new FixedTimeProvider(FixedNow), NullLogger<SentinelPageExportService>.Instance, accessService: new SentinelAccessService(db));

        var htmlFile = await exportService.ExportAsync(samPage.Id, "sam", SentinelExportFormat.Html, includeSubPages: false);
        htmlFile.Should().NotBeNull();
        htmlFile!.ContentType.Should().Contain("text/html");
        Encoding.UTF8.GetString(htmlFile.Content).Should().Contain("<!DOCTYPE html>").And.Contain("Visible to Sam");

        var samZip = await exportService.ExportWorkspaceZipAsync("sam");
        using (var ms = new MemoryStream(samZip.Content))
        using (var zip = new ZipArchive(ms, ZipArchiveMode.Read))
        {
            var entries = zip.Entries.Select(e => e.FullName).ToList();
            entries.Should().Contain("manifest.json");
            entries.Should().Contain("pages/sam-notes.md");
            entries.Should().Contain("pages/sam-notes.html");
            entries.Should().Contain("databases/sam-tasks.csv");
            entries.Should().NotContain(e => e.Contains("grant-private", StringComparison.OrdinalIgnoreCase), "owner privacy must hold in ZIP exports");
            entries.Should().NotContain(e => e.Contains("grant-vault", StringComparison.OrdinalIgnoreCase));
        }

        // F-138 Form alerts flag serialization in WikiDatabaseFormSettings
        var formSettings = new WikiDatabaseFormSettings(
            Title: "Intake Form",
            Description: "Intake",
            ThankYouMessage: "Thanks!",
            NotifyOwnerOnSubmit: true);
        var viewConfig = WikiDatabaseViewConfig.Empty with { FormSettings = formSettings };
        WikiDatabaseViewConfigJson.Parse(WikiDatabaseViewConfigJson.Serialize(viewConfig)).FormSettings!.NotifyOwnerOnSubmit.Should().BeTrue();
    }

    // -------------------------------------------------------------------------
    // BATCH 4: Goals, Planner, Calendar, Sites & Knowledge Health (15 cards)
    // -------------------------------------------------------------------------

    [Fact]
    public void Batch4_GoalsMultiProjectPlannerCalendarVideoSiteAndFeedback_ShouldWork()
    {
        // F-105 Goals & Portfolios
        var parentId = Guid.NewGuid();
        var parentGoal = new SentinelGoal(parentId, "Grow ARR", "grant", null, [new("kr1", "Reach 100k", 50, 100)], []);
        var childGoal = new SentinelGoal(Guid.NewGuid(), "Close Q4", "grant", parentId, [new("kr2", "10 deals", 10, 10)], []);
        SentinelGoalsAndPortfolios.ComputeGoalProgress(parentGoal, [childGoal]).Should().Be(75m);

        var statusProp = new WikiDatabaseProperty
        {
            Name = "Status",
            Type = WikiDatabasePropertyTypes.Status,
            ConfigJson = WikiDatabasePropertyConfig.Serialize(WikiDatabasePropertyConfiguration.Empty with
            {
                Options = [new("done", "Done", "green", WikiDatabaseStatusGroups.Complete), new("open", "Open", "blue", WikiDatabaseStatusGroups.InProgress)]
            })
        };
        var dueProp = new WikiDatabaseProperty { Name = "Due", Type = WikiDatabasePropertyTypes.Date };
        var projectDb = new WikiDatabase
        {
            Title = "Q4 Launch",
            Properties = [statusProp, dueProp],
            Rows =
            [
                new WikiDatabaseRow { PropertyValuesJson = JsonSerializer.Serialize(new Dictionary<string, string> { [statusProp.Id.ToString()] = "done" }) },
                new WikiDatabaseRow { PropertyValuesJson = JsonSerializer.Serialize(new Dictionary<string, string> { [statusProp.Id.ToString()] = "open", [dueProp.Id.ToString()] = "2026-12-01" }) }
            ]
        };
        var summary = SentinelGoalsAndPortfolios.SummarizeProject(projectDb, new DateOnly(2026, 12, 15));
        summary.CompletedItems.Should().Be(1);
        summary.OverdueItems.Should().Be(1);
        summary.HealthStatus.Should().Be("at-risk");

        // F-106 Multi-project task membership
        var boardA = Guid.NewGuid();
        var boardB = Guid.NewGuid();
        var taskRow = new WikiDatabaseRow { WikiDatabaseId = boardA, PropertyValuesJson = SentinelMultiProjectTasks.AddBoardMembership("{}", boardB) };
        SentinelMultiProjectTasks.CollectRowsForBoard(boardB, [taskRow]).Should().ContainSingle();
        taskRow.PropertyValuesJson = SentinelMultiProjectTasks.RemoveBoardMembership(taskRow.PropertyValuesJson, boardB);
        SentinelMultiProjectTasks.CollectRowsForBoard(boardB, [taskRow]).Should().BeEmpty();

        // F-110 Time-block planner & conflict detection
        var blocks = SentinelTimeBlockPlanner.Schedule([], new SentinelTimeBlock("b1", "Deep work", FixedNow, FixedNow.AddHours(2)));
        blocks = SentinelTimeBlockPlanner.Schedule(blocks, new SentinelTimeBlock("b2", "Overlap call", FixedNow.AddHours(1), FixedNow.AddHours(2)));
        SentinelTimeBlockPlanner.DetectConflicts(blocks).Should().ContainSingle();

        // F-393 Calendar command menu
        SentinelCalendarCommands.Parse("today", new DateOnly(2026, 12, 15))!.JumpToDate.Should().Be(new DateOnly(2026, 12, 15));
        SentinelCalendarCommands.Parse("view week")!.ViewMode.Should().Be("week");
        SentinelCalendarCommands.Parse("tz America/New_York")!.TimeZoneId.Should().Be("America/New_York");
        SentinelCalendarCommands.Parse("new Architecture Review")!.NewEventTitle.Should().Be("Architecture Review");

        // F-397 Calendar event notifications
        var dueReminders = SentinelCalendarNotifications.BuildDueReminders(
            [new SentinelUpcomingCalendarEvent(Guid.NewGuid(), "Standup", FixedNow.AddMinutes(10), "grant", "/admin/calendar", "https://meet.google.com/abc-defg-hij")],
            FixedNow,
            leadMinutes: 15);
        dueReminders.Should().ContainSingle(r => r.Title.Contains("Standup") && r.Message.Contains("Join link ready"));

        // F-399 Video meeting join links
        SentinelVideoMeetings.ExtractJoinLink("Join at https://meet.google.com/abc-defg-hij.")!.Provider.Should().Be("Google Meet");
        SentinelVideoMeetings.ExtractJoinLink("https://us05web.zoom.us/j/123456789")!.Provider.Should().Be("Zoom");
        SentinelVideoMeetings.ExtractJoinLink("http://zoom.us/j/insecure").Should().BeNull("only HTTPS join URLs are accepted");

        // F-124, F-327, F-328 Published site customization, themes & SEO metadata
        var siteCfg = SentinelPublishedSiteCustomizer.Normalize(new SentinelPublishedSiteCustomization(
            Theme: "editorial",
            SeoTitle: "GWS Handbook",
            SeoDescription: "Engineering standards & operations",
            CustomCss: "body { color: red; } </style><script>alert(1)</script>"));
        siteCfg.Theme.Should().Be("editorial");
        siteCfg.CustomCss.Should().BeNull("unsafe CSS with closing tags must be rejected");
        var metaTags = SentinelPublishedSiteCustomizer.RenderSeoMetaTags(siteCfg, "Fallback");
        metaTags.Should().Contain("og:title").And.Contain("GWS Handbook").And.Contain("Engineering standards");

        // F-641 Incorrect answer feedback
        var fb = new SentinelIncorrectAnswerFeedback(Guid.NewGuid(), "What is SLA?", "sam", "Outdated number", [Guid.NewGuid()], FixedNow);
        SentinelAskFeedbackRules.BuildOwnerAlert(fb, fb.CitedPageIds[0], "SLA Policy").Message.Should().Contain("Outdated number");
    }

    [Fact]
    public async Task Batch4_ExpiredSearchDeprioritization_AndBulkKnowledgeHealthOps_ShouldRespectOwnerPrivacy()
    {
        // F-633 Expired document deprioritization + F-636..F-639 Health filters & bulk verify/owner/archive
        var (conn, db) = await CreateDbAsync();
        await using var _ = conn;
        await using var __ = db;

        db.AppUsers.AddRange(
            new AppUser { Username = "grant", Role = AppRoles.Admin, IsActive = true },
            new AppUser { Username = "sam", Role = AppRoles.Author, IsActive = true });

        var verifiedPage = new WikiPage
        {
            Title = "Refund Policy Guide",
            Slug = "refund-verified",
            CreatedBy = "grant",
            OwnerUsername = "grant",
            VerifiedBy = "grant",
            VerifiedUntilUnix = FixedNow.AddDays(30).ToUnixTimeSeconds(),
            BlocksJson = WikiBlockJson.Serialize([Block(WikiBlockTypes.Paragraph, "Refund policy details.")])
        };
        var unverifiedPage = new WikiPage
        {
            Title = "Refund Policy Guide",
            Slug = "refund-unverified",
            CreatedBy = "grant",
            OwnerUsername = "grant",
            BlocksJson = WikiBlockJson.Serialize([Block(WikiBlockTypes.Paragraph, "Refund policy details.")])
        };
        var expiredPage = new WikiPage
        {
            Title = "Refund Policy Guide",
            Slug = "refund-expired",
            CreatedBy = "grant",
            OwnerUsername = "grant",
            VerifiedBy = "grant",
            VerifiedUntilUnix = FixedNow.AddDays(-5).ToUnixTimeSeconds(),
            BlocksJson = WikiBlockJson.Serialize([Block(WikiBlockTypes.Paragraph, "Refund policy details.")])
        };
        var samPrivatePage = new WikiPage
        {
            Title = "Sam Private Draft",
            Slug = "sam-private",
            CreatedBy = "sam",
            OwnerUsername = "sam",
            BlocksJson = WikiBlockJson.Serialize([Block(WikiBlockTypes.Paragraph, "Private")])
        };
        db.WikiPages.AddRange(verifiedPage, unverifiedPage, expiredPage, samPrivatePage);
        await db.SaveChangesAsync();

        var clock = new FixedTimeProvider(FixedNow);
        var access = new SentinelAccessService(db);

        // F-633: Search ranking order must be verified > unverified > expired
        var workspaceService = new SentinelWorkspaceService(db, clock, accessService: access);
        var searchResults = await workspaceService.SearchAsync("Refund Policy Guide", "grant", 10);
        searchResults.Select(r => r.Id).Should().Equal(verifiedPage.Id, unverifiedPage.Id, expiredPage.Id);
        searchResults.Last().MatchKind.Should().Contain("expired");

        // F-636 Health filters
        var verificationService = new SentinelPageVerificationService(db, clock, access);
        var expiredOnly = await verificationService.ListHealthAsync("grant", stateFilter: SentinelVerificationStates.Expired);
        expiredOnly.Should().ContainSingle(i => i.PageId == expiredPage.Id);

        // F-637 Bulk verify: Admin 'grant' CANNOT bulk-verify Sam's private page (no Admin bypass!)
        var verifiedCount = await verificationService.BulkVerifyAsync([expiredPage.Id, samPrivatePage.Id], 90, "grant");
        verifiedCount.Should().Be(1, "grant has edit access only to expiredPage, never to Sam's private page");
        (await db.WikiPages.AsNoTracking().FirstAsync(p => p.Id == samPrivatePage.Id)).VerifiedBy.Should().BeNull();

        // F-638 Bulk owner reassignment
        var ownerCount = await verificationService.BulkSetOwnerAsync([unverifiedPage.Id, expiredPage.Id], "sam", "grant");
        ownerCount.Should().Be(2);
        (await db.WikiPages.AsNoTracking().FirstAsync(p => p.Id == unverifiedPage.Id)).OwnerUsername.Should().Be("sam");

        // F-639 Bulk archive
        var archiveCount = await verificationService.BulkArchiveAsync([unverifiedPage.Id, samPrivatePage.Id], "grant");
        archiveCount.Should().Be(1);
        (await db.WikiPages.AsNoTracking().FirstAsync(p => p.Id == unverifiedPage.Id)).ArchivedAt.Should().NotBeNull();
        (await db.WikiPages.AsNoTracking().FirstAsync(p => p.Id == samPrivatePage.Id)).ArchivedAt.Should().BeNull();
    }

    // -------------------------------------------------------------------------
    // BATCH 5: AI Artifacts, Mentions, Views, Drift, Multilingual & Workload (15 cards)
    // -------------------------------------------------------------------------

    [Fact]
    public async Task Batch5_AiArtifactsSkillsAmbientMentionsViewsRatingsDuplicatesDriftFlagsAndMultilingual_ShouldWork()
    {
        // F-173, F-453..F-456 AI Artifact Builder
        var artifact = SentinelArtifacts.CreateFromTemplate("kpi-card", "Q4 KPI", "grant", FixedNow);
        artifact.Version.Should().Be(1);
        var (coedited, patch) = SentinelArtifacts.ApplyCoedit(artifact, artifact.Content + "\n<p>Updated</p>", "sam", FixedNow.AddMinutes(5));
        coedited.Version.Should().Be(2);
        patch.LinesAdded.Should().Be(1);
        coedited.Collaborators.Should().Contain(["grant", "sam"]);

        var live = SentinelArtifacts.BindLiveData(coedited, "db:sales", """{"items":[{"name":"</script>safe"}]}""", FixedNow.AddMinutes(10));
        var srcDoc = SentinelArtifacts.BuildSandboxedSrcDoc(live);
        srcDoc.Should().Contain("Content-Security-Policy").And.Contain(@"<\/script>safe").And.NotContain("</script>safe");

        var remix = SentinelArtifacts.Remix(live, "Q1 KPI", "sam", FixedNow.AddMinutes(15));
        remix.RemixedFromId.Should().Be(live.Id);
        remix.Version.Should().Be(1);
        remix.OwnerUsername.Should().Be("sam");
        SentinelArtifactStore.Parse(SentinelArtifactStore.Serialize([remix])).Should().ContainSingle(a => a.Id == remix.Id);

        // F-381 Skill templates
        var tempSkillDir = Path.Combine(Path.GetTempPath(), "gws-skills-" + Guid.NewGuid().ToString("N")[..8]);
        try
        {
            var library = new SkillLibrary(tempSkillDir);
            SkillLibrary.StarterTemplates.Should().HaveCountGreaterThanOrEqualTo(5);
            var installedPath = library.InstallTemplate("meeting-notes");
            File.Exists(installedPath).Should().BeTrue();
            library.List().Should().Contain("meeting-notes");
            library.Load("meeting-notes").Should().Contain("Action Items");
        }
        finally
        {
            if (Directory.Exists(tempSkillDir)) Directory.Delete(tempSkillDir, recursive: true);
        }

        // F-459 Ambient answers
        SentinelAmbientAnswers.ShouldAutoAnswer("How do we rotate API keys?", hasHumanReply: false, FixedNow.AddMinutes(-15), FixedNow, TimeSpan.FromMinutes(10)).Should().BeTrue();
        SentinelAmbientAnswers.ShouldAutoAnswer("How do we rotate API keys?", hasHumanReply: true, FixedNow.AddMinutes(-15), FixedNow, TimeSpan.FromMinutes(10)).Should().BeFalse();
        SentinelAmbientAnswers.BuildGroundedPrompt("ops", "How to rotate keys?", [new(Guid.NewGuid(), "Security Runbook", "Run rotate-key.sh", true)]).Should().Contain("[Verified]");

        // F-463 AI mentions
        SentinelAiMentions.TryExtractMention("Hey @SentinelGPT: summarize this thread", out var aiPrompt).Should().BeTrue();
        aiPrompt.Should().Be("Hey summarize this thread");
        SentinelAiMentions.TryExtractMention("Ping @grant on Slack", out var ignoredPrompt).Should().BeFalse();
        ignoredPrompt.Should().BeEmpty();

        // F-467 AI view creation
        var schemaProps = new List<WikiDatabaseProperty>
        {
            new() { Name = "Title", Type = WikiDatabasePropertyTypes.Title },
            new() { Name = "Status", Type = WikiDatabasePropertyTypes.Status },
            new() { Name = "Priority", Type = WikiDatabasePropertyTypes.Select },
            new() { Name = "Due Date", Type = WikiDatabasePropertyTypes.Date }
        };
        var proposal = SentinelAiViewBuilder.BuildViewFromPrompt("Board grouped by Status sorted by Due Date desc where Priority is High", schemaProps);
        proposal.ViewType.Should().Be(WikiDatabaseViewTypes.Board);
        proposal.Config.GroupByPropertyId.Should().Be(schemaProps[1].Id.ToString());
        proposal.Config.Filters.Should().ContainSingle(f => f.PropertyId == schemaProps[2].Id.ToString() && f.Value == "High");
        proposal.Config.Sorts.Should().ContainSingle(s => s.PropertyId == schemaProps[3].Id.ToString() && s.Direction == "desc");

        // F-471 AI answer rating
        var ratings = SentinelAnswerRatingStore.Rate([], "How do I deploy?", true, null, "grant", FixedNow);
        ratings = SentinelAnswerRatingStore.Rate(ratings, "How do I deploy?", false, "Missing step", "sam", FixedNow);
        var ratingSummary = SentinelAnswerRatingStore.Summarize(SentinelAnswerRatingStore.Parse(SentinelAnswerRatingStore.Serialize(ratings)));
        ratingSummary.Helpful.Should().Be(1);
        ratingSummary.Unhelpful.Should().Be(1);
        ratingSummary.HelpfulRate.Should().Be(0.5);

        // F-479 Find duplicate items
        var duplicates = SentinelDuplicateDetector.FindDuplicates([
            new(Guid.NewGuid(), "Production Deploy Checklist", "Run verify release and inspect readiness logs.", "page"),
            new(Guid.NewGuid(), "Production Deployment Checklist", "Run verify release and inspect readiness logs.", "page"),
            new(Guid.NewGuid(), "Office Lunch Menu", "Sandwiches and tacos on Friday.", "page")
        ]);
        duplicates.Should().ContainSingle();
        duplicates[0].Similarity.Should().BeGreaterThan(0.6);

        // F-645 Content drift detection
        var drift = SentinelContentDrift.Detect(
            Guid.NewGuid(),
            "Q4 Overview",
            "Project Apollo is tracking well. Status: In Progress. Budget: $50k.",
            FixedNow.AddDays(-5),
            [
                new SentinelDriftSourceRecord(
                    Guid.NewGuid(),
                    "Projects",
                    Guid.NewGuid(),
                    "Project Apollo",
                    new Dictionary<string, string> { ["Status"] = "Blocked" },
                    FixedNow)
            ]);
        drift.Should().ContainSingle(d => d.FieldName == "Status" && d.PageValue == "In Progress" && d.LiveValue == "Blocked");

        // F-646 Reader outdated flag
        var outdatedNotice = SentinelOutdatedFlagRules.BuildNotification(Guid.NewGuid(), "API Docs", "grant", "grant", "sam", "Endpoint changed", FixedNow);
        outdatedNotice!.Username.Should().Be("grant");
        outdatedNotice.Kind.Should().Be(SentinelOutdatedFlagRules.NotificationKind);
        outdatedNotice.Message.Should().Contain("Endpoint changed");

        // F-647 Multilingual answers
        SentinelMultilingualAsk.DetectLanguage("¿Cómo funciona el despliegue de nuestro proyecto?").Should().Be("es");
        SentinelMultilingualAsk.DetectLanguage("デプロイの手順を教えてください").Should().Be("ja");
        SentinelMultilingualAsk.BuildPlan("Comment déployer notre projet?", "en").NeedsTranslation.Should().BeTrue();
        SentinelMultilingualAsk.BuildPlan("How do we deploy?", "en").NeedsTranslation.Should().BeFalse();

        // F-484 AI workload answers tool on real SQLite database
        var (conn, db) = await CreateDbAsync();
        await using var _ = conn;
        await using var __ = db;

        db.AppUsers.Add(new AppUser { Username = "grant", Role = AppRoles.Admin, IsActive = true });
        await db.SaveChangesAsync();

        var dbService = new WikiDatabaseService(db);
        var workloadDb = await dbService.CreateDatabaseAsync("Team Delivery", null, "grant");
        var personProp = await dbService.SavePropertyAsync(workloadDb.Id, new WikiDatabasePropertyEditor { Name = "Assignee", Type = WikiDatabasePropertyTypes.Person }, "grant");
        var dateProp = await dbService.SavePropertyAsync(workloadDb.Id, new WikiDatabasePropertyEditor { Name = "Start", Type = WikiDatabasePropertyTypes.Date }, "grant");
        var estProp = await dbService.SavePropertyAsync(workloadDb.Id, new WikiDatabasePropertyEditor { Name = "Points", Type = WikiDatabasePropertyTypes.Number }, "grant");

        await dbService.SaveRowAsync(workloadDb.Id, new WikiDatabaseRowEditor
        {
            Values = new Dictionary<string, JsonNode?>
            {
                [personProp.Id.ToString()] = new JsonArray("grant"),
                [dateProp.Id.ToString()] = JsonValue.Create("2026-12-16"),
                [estProp.Id.ToString()] = JsonValue.Create(5m)
            }
        }, "grant");

        var toolset = new SentinelDatabaseAgentTools(dbService, new SentinelAccessService(db), db);
        var workloadTool = toolset.Tools.Single(t => t.Name == "analyze_workload");
        var context = new SentinelAgentToolContext(new SentinelAgentUser("grant", [AppRoles.Admin]), Guid.NewGuid());
        var args = new JsonObject
        {
            ["databaseId"] = workloadDb.Id.ToString(),
            ["fromDate"] = "2026-12-15",
            ["days"] = "5",
            ["dailyCapacity"] = "3"
        };
        var result = await workloadTool.RunAsync(args, context, CancellationToken.None);
        result.ForModel.Should().Contain("grant").And.Contain("2026-12-16").And.Contain("overloadedDays");
    }

    // -------------------------------------------------------------------------
    // BATCH 6: Governance, MFA Enforcement & Ownership Transfer (6 cards)
    // -------------------------------------------------------------------------

    [Fact]
    public async Task Batch6_GovernanceRestrictions_MfaPolicy_AndAppOwnerOwnershipTransfer_ShouldWork()
    {
        // F-181 Export restrictions, F-182 Public sharing restrictions, F-183 Workspace creation controls
        var policy = SentinelGovernancePolicyJson.Parse(SentinelGovernancePolicyJson.Serialize(new SentinelGovernancePolicy(
            RestrictExportsToOwnerOrAdmin: true,
            DisablePublicSharing: true,
            RestrictWorkspaceCreationToAdmins: true,
            RequireMfaForAdmins: true,
            AllowedExportFormats: ["markdown", "html"])));

        SentinelGovernanceRules.CanExport(policy, AppRoles.Author, isOwner: false, "markdown").Allowed.Should().BeFalse();
        SentinelGovernanceRules.CanExport(policy, AppRoles.Author, isOwner: true, "markdown").Allowed.Should().BeTrue();
        SentinelGovernanceRules.CanExport(policy, AppRoles.Admin, isOwner: true, "pdf").Allowed.Should().BeFalse("pdf not in AllowedExportFormats");

        SentinelGovernanceRules.CanCreatePublicShare(policy, AppRoles.Admin, isOwner: true).Allowed.Should().BeFalse("public sharing disabled by policy");
        SentinelGovernanceRules.CanCreatePublicShare(SentinelGovernancePolicy.Default, AppRoles.Admin, isOwner: false).Allowed.Should().BeFalse("non-owner can never create public links");

        SentinelGovernanceRules.CanCreateWorkspace(policy, AppRoles.Author).Allowed.Should().BeFalse();
        SentinelGovernanceRules.CanCreateWorkspace(policy, AppRoles.Admin).Allowed.Should().BeTrue();

        // F-364 MFA enforcement & F-370 Two-step verification
        SentinelGovernanceRules.EvaluateMfa(policy, AppRoles.Admin, mfaEnabled: false).EnrollmentRequired.Should().BeTrue();
        SentinelGovernanceRules.EvaluateMfa(policy, AppRoles.Author, mfaEnabled: false).EnrollmentRequired.Should().BeFalse();
        SentinelGovernanceRules.EvaluateMfa(policy, AppRoles.Author, mfaEnabled: true).MfaRequiredForSignIn.Should().BeTrue();

        // F-369 Content ownership transfer (AppOwner only!)
        var (conn, db) = await CreateDbAsync();
        await using var _ = conn;
        await using var __ = db;

        db.AppUsers.AddRange(
            new AppUser { Username = "grant", Role = AppRoles.Admin, IsActive = true, CreatedAt = FixedNow.AddYears(-2) },
            new AppUser { Username = "otheradmin", Role = AppRoles.Admin, IsActive = true, CreatedAt = FixedNow.AddDays(-10) },
            new AppUser { Username = "departing", Role = AppRoles.Author, IsActive = false, CreatedAt = FixedNow.AddMonths(-6) },
            new AppUser { Username = "successor", Role = AppRoles.Author, IsActive = true, CreatedAt = FixedNow.AddMonths(-1) });

        db.WikiPages.Add(new WikiPage { Title = "Handoff", Slug = "handoff", CreatedBy = "departing", OwnerUsername = "departing" });
        db.WikiDatabases.Add(new WikiDatabase { Title = "Client Roster", CreatedBy = "departing" });
        db.SentinelWorkspaces.Add(new SentinelWorkspace { Name = "Operations", OwnerUsername = "departing", IsPersonal = false, CreatedBy = "departing" });
        db.AutomationWorkflows.Add(new AutomationWorkflow { Name = "Daily Sync", CreatedBy = "departing" });
        await db.SaveChangesAsync();

        var transferService = new SentinelOwnershipTransferService(db, new FixedTimeProvider(FixedNow), new AppOwnerSetting("grant"));

        // Non-AppOwner admin is rejected
        var unauthorized = () => transferService.TransferAllAsync("departing", "successor", "otheradmin");
        await unauthorized.Should().ThrowAsync<UnauthorizedAccessException>();

        // AppOwner transfers everything cleanly
        var transfer = await transferService.TransferAllAsync("departing", "successor", "grant");
        transfer.PagesTransferred.Should().Be(1);
        transfer.DatabasesTransferred.Should().Be(1);
        transfer.WorkspacesTransferred.Should().Be(1);
        transfer.WorkflowsTransferred.Should().Be(1);

        (await db.WikiPages.AsNoTracking().SingleAsync()).CreatedBy.Should().Be("successor");
        (await db.WikiDatabases.AsNoTracking().SingleAsync()).CreatedBy.Should().Be("successor");
        (await db.SentinelWorkspaces.AsNoTracking().SingleAsync()).OwnerUsername.Should().Be("successor");
        (await db.AutomationWorkflows.AsNoTracking().SingleAsync()).CreatedBy.Should().Be("successor");
    }
}
