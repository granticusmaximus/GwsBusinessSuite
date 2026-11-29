using System.Text.Json.Nodes;
using FluentAssertions;
using GwsBusinessSuite.Application.GovernmentIntelligence;
using GwsBusinessSuite.Application.NewsIntelligence;
using GwsBusinessSuite.Application.SentinelAgent;
using GwsBusinessSuite.Domain.Entities;
using GwsBusinessSuite.Infrastructure.Data;
using GwsBusinessSuite.Infrastructure.Services.SentinelAgent;
using GwsBusinessSuite.Web.Services;
using Microsoft.Data.Sqlite;
using Microsoft.EntityFrameworkCore;

namespace GwsBusinessSuite.Tests;

// SentinelGPT's commands (29-11-26, Grant: "more command options for me to run within the app").
public sealed class SentinelCommandsTests : IAsyncLifetime
{
    private readonly SqliteConnection _connection = new("Data Source=:memory:");
    private ApplicationDbContext _db = null!;

    public async Task InitializeAsync()
    {
        await _connection.OpenAsync();
        _db = new ApplicationDbContext(new DbContextOptionsBuilder<ApplicationDbContext>().UseSqlite(_connection).Options);
        await _db.Database.EnsureCreatedAsync();
    }

    public async Task DisposeAsync()
    {
        await _db.DisposeAsync();
        await _connection.DisposeAsync();
    }

    [Theory]
    [InlineData("/brief", "brief", "")]
    [InlineData("  /Events this weekend Perry ", "events", "this weekend Perry")]
    [InlineData("/q4-report numbers", "q4-report", "numbers")]
    public void TryParse_ShouldReadACommandAndWhatFollowsIt(string message, string name, string input)
    {
        SentinelCommands.TryParse(message, out var parsedName, out var parsedInput).Should().BeTrue();
        parsedName.Should().Be(name);
        parsedInput.Should().Be(input);
    }

    [Theory]
    [InlineData("/app/data is full, what should I prune?")]
    [InlineData("what's /brief")]
    [InlineData("/")]
    [InlineData("/2fast")]
    public void TryParse_ShouldLeaveOrdinaryMessagesAlone(string message) =>
        SentinelCommands.TryParse(message, out _, out _).Should().BeFalse();

    [Fact]
    public void Commands_ShouldExpandToTheirRecipe_WithTheDateAndTheWordsAfterThem()
    {
        var now = new DateTimeOffset(2026, 11, 29, 9, 0, 0, TimeSpan.FromHours(-5));
        var events = SentinelCommands.Find("events")!;
        events.Areas.Should().Equal("civic");
        SentinelCommands.Expand(events, "this weekend in Perry", now).Should().Contain("Find local events: this weekend in Perry.")
            .And.Contain("Today is Sunday 29-11-26 (2026-11-29)").And.Contain("find_local_events");
        SentinelCommands.Expand(SentinelCommands.Find("brief")!, "", now).Should().Contain("daily_brief").And.Contain("list_mail");

        var mine = new SentinelCommand("standup", "/standup", "My stand-up", ["boards"], "Write my stand-up from my cards.", Custom: true);
        SentinelCommands.Expand(mine, "keep it short", now).Should().Be("Write my stand-up from my cards.\n\nkeep it short",
            "your own instructions without {input} get the words after the command added at the end");
        SentinelCommands.Find("standup", [mine]).Should().Be(mine);
        SentinelCommands.Find("help", [mine with { Name = "help" }])!.Custom.Should().BeFalse("a built-in command wins its name");
    }

    [Fact]
    public void Matching_ShouldListWhatTheTypingCouldBe_BuiltInFirst()
    {
        var mine = new SentinelCommand("research-client", "/research-client <name>", "Mine", [], "x", Custom: true);
        SentinelCommands.Matching("/re", [mine]).Select(c => c.Name).Should().Equal("research", "research-client");
        SentinelCommands.Matching("/", []).Should().HaveCount(SentinelCommands.BuiltIn.Count);
    }

    [Fact]
    public void HelpAndUnknown_ShouldGuideThePerson()
    {
        var help = SentinelCommands.HelpText([new SentinelCommand("standup", "/standup", "My stand-up", [], "x", Custom: true)]);
        help.Should().Contain("`/events [when] [town] [kind]`").And.Contain("**Your commands:**").And.Contain("`/standup`: My stand-up")
            .And.Contain(SentinelCommands.CommandsPage).And.Contain("/skills");
        SentinelCommands.UnknownText("brif", []).Should().Contain("Did you mean `/brief`?", "a near miss is pointed at the real one");
        SentinelCommands.UnknownText("zzz", []).Should().Contain("Type /help");
    }

    [Fact]
    public void Open_ShouldFindThePageByItsName_FromTheAppsOwnRoutes()
    {
        var pages = new SentinelPageDirectory().Pages;
        pages.Should().Contain(p => p.Href == "/admin/billing" && p.Title == "Money: Billing" && p.About == "Draft and send invoices");
        pages.Should().NotContain(p => p.Href.Contains('{'), "a page that needs an id can't be opened by name");
        SentinelCommands.FindPages(pages, "billing")[0].Href.Should().Be("/admin/billing");
        SentinelCommands.FindPages(pages, "world news")[0].Href.Should().StartWith("/admin/world-news");
        SentinelCommands.OpenText(pages, "commands").Should().StartWith("[**SentinelGPT activity: Commands**](/admin/sentinelgpt/commands)");
        SentinelCommands.OpenText(pages, "zzqq").Should().Contain("couldn't find");
        SentinelCommands.OpenText(pages, " ").Should().StartWith("Which page?");
    }

    [Fact]
    public async Task Library_ShouldKeepEachPersonsCommands_AndCheckTheirNames()
    {
        var library = new SentinelCommandLibrary(_db);
        var saved = await library.SaveAsync("Grant", null, "/Standup", "My stand-up", "Write my stand-up from my cards. {input}", ["boards", "Boards"]);
        saved.Name.Should().Be("standup");
        saved.OwnerUsername.Should().Be("grant");
        saved.Areas.Should().Be("boards");

        var mine = await library.ListAsync("grant");
        mine.Should().ContainSingle().Which.Should().Match<SentinelCommand>(c => c.Usage == "/standup <…>" && c.Custom && c.Areas.Single() == "boards");
        (await library.ListAsync("someone-else")).Should().BeEmpty("your commands are yours");

        var bad = new Func<Task>[]
        {
            () => library.SaveAsync("grant", null, "two words", "", "x", []),
            () => library.SaveAsync("grant", null, "brief", "", "x", []),
            () => library.SaveAsync("grant", null, "standup", "", "x", []),
            () => library.SaveAsync("grant", null, "notes", "", "   ", [])
        };
        foreach (var attempt in bad) await attempt.Should().ThrowAsync<ArgumentException>();

        await library.SaveAsync("grant", saved.Id, "standup", "Shorter", "Two lines only.", []);
        (await library.DefinitionsAsync("grant")).Single().Instructions.Should().Be("Two lines only.");
        await library.DeleteAsync("someone-else", saved.Id);
        (await library.DefinitionsAsync("grant")).Should().ContainSingle("only its owner can delete it");
        await library.DeleteAsync("grant", saved.Id);
        (await library.DefinitionsAsync("grant")).Should().BeEmpty();
    }

    [Fact]
    public async Task FindLocalEvents_ShouldReadTheDatesKindAndTown_AndLinkTheEventsDesk()
    {
        var events = new RecordingEvents();
        var tools = new CivicAgentTools(events, null!, null!, new FixedTime(new DateTimeOffset(2026, 11, 29, 14, 0, 0, TimeSpan.Zero)));
        var find = tools.Tools.Single(t => t.Name == "find_local_events");
        var context = new SentinelAgentToolContext(new SentinelAgentUser("grant", [AppRoles.Admin]), Guid.NewGuid());

        var result = await find.RunAsync(new JsonObject { ["from"] = "2026-12-05", ["to"] = "2026-12-06", ["kind"] = "Music", ["town"] = "Perry" }, context, default);

        events.Asked.Should().Be(new LocalEventQuery(new DateOnly(2026, 12, 5), new DateOnly(2026, 12, 6), LocalEventKinds.Music, "Perry"));
        result.ForModel.Replace("\\u0026", "&").Should().Contain("Perry Presents: Vinyl Revival")
            .And.Contain("desk=events&when=range&from=2026-12-05&to=2026-12-06&type=music&town=Perry");

        await find.RunAsync(new JsonObject(), context, default);
        events.Asked.Should().Be(new LocalEventQuery(new DateOnly(2026, 11, 29), new DateOnly(2026, 12, 6)), "no dates means the next 7 days");
    }

    private sealed class RecordingEvents : ILocalEventsService
    {
        public LocalEventQuery? Asked { get; private set; }

        public Task<IReadOnlyList<CivicEvent>> FindAsync(LocalEventQuery query, CancellationToken cancellationToken = default)
        {
            Asked = query;
            IReadOnlyList<CivicEvent> found =
            [
                new("Perry Presents: Vinyl Revival", "https://example.com/vinyl", new DateTimeOffset(2026, 12, 5, 23, 0, 0, TimeSpan.Zero), null,
                    "Heritage Oaks Park", "Perry special events", null, CivicPlaces.Perry, Kind: LocalEventKinds.Music)
            ];
            return Task.FromResult(found);
        }

        public Task<IReadOnlyList<LocalEventSourceStatus>> SourcesAsync(CancellationToken cancellationToken = default) =>
            Task.FromResult<IReadOnlyList<LocalEventSourceStatus>>([]);
    }

    private sealed class FixedTime(DateTimeOffset now) : TimeProvider
    {
        public override DateTimeOffset GetUtcNow() => now;
    }
}
