using FluentAssertions;
using GwsBusinessSuite.Application.Boards;
using GwsBusinessSuite.Application.Wiki;
using GwsBusinessSuite.Infrastructure.Data;
using GwsBusinessSuite.Infrastructure.Services;
using Microsoft.Data.Sqlite;
using Microsoft.EntityFrameworkCore;

namespace GwsBusinessSuite.Tests;

// Boards: Import cards from a file (28-11-26).
public sealed class KanbanCardImportTests : IAsyncLifetime
{
    private readonly SqliteConnection _connection = new("Data Source=:memory:");
    private ApplicationDbContext _db = null!;
    private WikiDatabaseService _databases = null!;
    private KanbanBoardService _boards = null!;

    public async Task InitializeAsync()
    {
        await _connection.OpenAsync();
        _db = new ApplicationDbContext(new DbContextOptionsBuilder<ApplicationDbContext>().UseSqlite(_connection).Options);
        await _db.Database.EnsureCreatedAsync();
        _databases = new WikiDatabaseService(_db);
        _boards = new KanbanBoardService(_db, _databases);
    }

    public async Task DisposeAsync()
    {
        await _db.DisposeAsync();
        await _connection.DisposeAsync();
    }

    [Fact]
    public void Parse_ShouldReadAListOrACardsObject_AndRejectABadFileWhole()
    {
        var cards = KanbanCardImport.Parse("""
            { "cards": [
              { "title": " E-001 — Isolation ", "column": "To do", "priority": "P0", "assignees": ["me"], "estimate": 5,
                "epic": "Architecture", "body": "## Done when\n- [ ] It works", "subItems": ["Build", " ", "Test"] },
              { "title": "Second", "due": "2026-12-01" },
            ] }
            """);
        cards.Should().HaveCount(2);
        cards[0].Title.Should().Be("E-001 — Isolation");
        cards[0].SubItems.Should().Equal("Build", "Test");
        cards[0].Estimate.Should().Be(5m);
        cards[1].Due.Should().Be(new DateOnly(2026, 12, 1));
        KanbanCardImport.Parse("""[ { "title": "Just one" } ]""").Should().ContainSingle();

        ((Action)(() => KanbanCardImport.Parse("not json"))).Should().Throw<ArgumentException>().WithMessage("*valid JSON*");
        ((Action)(() => KanbanCardImport.Parse("""{ "title": "x" }"""))).Should().Throw<ArgumentException>().WithMessage("*list of cards*");
        ((Action)(() => KanbanCardImport.Parse("""[ { "title": "ok" }, { "column": "To do" } ]"""))).Should().Throw<ArgumentException>().WithMessage("Card 2 has no title*");
        ((Action)(() => KanbanCardImport.Parse("""[ { "title": "ok", "due": "01-12-26" } ]"""))).Should().Throw<ArgumentException>().WithMessage("*yyyy-MM-dd*");
        ((Action)(() => KanbanCardImport.Parse("""[ { "title": "ok", "estimate": -1 } ]"""))).Should().Throw<ArgumentException>().WithMessage("*negative*");
    }

    [Fact]
    public void ResolvePriority_ShouldReadP0ToP3AsTheBoardsLabels()
    {
        var options = new[] { new KanbanOption("u", "Urgent", "#b91c1c"), new KanbanOption("h", "High", "#d97706"), new KanbanOption("m", "Medium", "#2563eb"), new KanbanOption("l", "Low", "#78716c") };
        KanbanCardImport.ResolvePriority("P0", options)!.Id.Should().Be("u");
        KanbanCardImport.ResolvePriority("p2", options)!.Id.Should().Be("m");
        KanbanCardImport.ResolvePriority("high", options)!.Id.Should().Be("h");
        KanbanCardImport.ResolvePriority("Critical", options).Should().BeNull();
        KanbanCardImport.ResolvePriority(null, options).Should().BeNull();
    }

    [Fact]
    public async Task ImportCards_ShouldAddEachCardWithItsFieldsPageAndSubItems_AndSkipTitlesAlreadyThere()
    {
        var boardId = await _boards.CreateBoardAsync("Sentinel Redesign", "personal", "grant");
        await _boards.AddCardAsync(boardId, null, "F-001 — Workspace creation", "grant");
        var cards = KanbanCardImport.Parse("""
            [
              { "title": "E-001 — Tenant isolation", "column": "To do", "priority": "P0", "assignees": ["me"], "estimate": 8,
                "epic": "Architecture", "body": "## Acceptance criteria\n- [ ] Cross-workspace requests are refused\n\n## Definition of done\nTests pass.",
                "subItems": ["Design the boundary", "Write the tests"] },
              { "title": "F-001 — Workspace creation", "column": "To do" },
              { "title": "D-01 — Workspace shell", "column": "Nowhere", "priority": "Critical", "epic": "Architecture" }
            ]
            """);
        var reported = new List<int>();

        var result = await _boards.ImportCardsAsync(boardId, cards, "grant", new SyncProgress(reported.Add));

        result.Added.Should().Be(2);
        result.Skipped.Should().Be(1, "F-001 was already on the board");
        result.SubItems.Should().Be(2);
        result.Warnings.Should().Contain(w => w.Contains("Nowhere")).And.Contain(w => w.Contains("Critical"));
        reported.Should().Equal(1, 2, 3);

        var board = (await _boards.GetBoardAsync(boardId))!;
        var todo = board.Columns.Single(column => column.Label == "To do").Cards;
        var card = todo.Single(c => c.Title == "E-001 — Tenant isolation");
        card.Priority!.Label.Should().Be("Urgent");
        card.Assignees.Should().Equal("grant");
        card.Estimate.Should().Be(8m);
        card.Due.Should().BeNull();
        card.Epic!.Label.Should().Be("Architecture");
        card.SubItemCount.Should().Be(2);
        (await _boards.ListSubItemsAsync(boardId, card.RowId)).Select(item => item.Title).Should().Equal("Design the boundary", "Write the tests");
        var page = WikiBlockJson.ParseBlocks((await _db.WikiDatabaseRows.AsNoTracking().SingleAsync(row => row.Id == card.RowId)).BlocksJson);
        page.Select(block => block.Type).Should().Contain([WikiBlockTypes.Heading2, WikiBlockTypes.ToDo, WikiBlockTypes.Paragraph]);

        // An unknown column lands in the first one; the epic made for the first card is reused.
        var shell = board.Columns.Single(column => column.Label == "Backlog").Cards.Single(c => c.Title == "D-01 — Workspace shell");
        shell.Epic!.Label.Should().Be("Architecture");
        board.EpicOptions.Should().ContainSingle();

        // The same file again adds nothing.
        (await _boards.ImportCardsAsync(boardId, cards, "grant")).Added.Should().Be(0);
    }

    private sealed class SyncProgress(Action<int> report) : IProgress<int>
    {
        public void Report(int value) => report(value);
    }
}
