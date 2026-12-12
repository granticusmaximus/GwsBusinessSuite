using FluentAssertions;
using GwsBusinessSuite.Application.Wiki;
using GwsBusinessSuite.Domain.Entities;
using GwsBusinessSuite.Infrastructure.Data;
using GwsBusinessSuite.Infrastructure.Services;
using Microsoft.Data.Sqlite;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Logging.Abstractions;

namespace GwsBusinessSuite.Tests;

// 12-12-26 (Grant): "if user B wants to see user A's data, user A has to explicitly state that this
// data can be viewed. And user A gets to see exactly what user B looks at from logs."
public sealed class SentinelAccessLogTests : IAsyncLifetime
{
    private static readonly string RepoRoot = Path.GetFullPath(Path.Combine(AppContext.BaseDirectory, "../../../../.."));
    private SqliteConnection _connection = null!;
    private DbContextOptions<ApplicationDbContext> _options = null!;
    private ApplicationDbContext _db = null!;
    private readonly Clock _time = new() { UtcNow = new DateTimeOffset(2026, 12, 12, 9, 0, 0, TimeSpan.Zero) };
    private SentinelAccessLogService _log = null!;

    private sealed class Clock : TimeProvider
    {
        public DateTimeOffset UtcNow { get; set; }
        public override DateTimeOffset GetUtcNow() => UtcNow;
        public void Advance(TimeSpan by) => UtcNow += by;
    }

    private sealed class Factory(DbContextOptions<ApplicationDbContext> options) : IDbContextFactory<ApplicationDbContext>
    {
        public ApplicationDbContext CreateDbContext() => new(options);
    }

    public async Task InitializeAsync()
    {
        _connection = new SqliteConnection("Data Source=:memory:");
        await _connection.OpenAsync();
        _options = new DbContextOptionsBuilder<ApplicationDbContext>().UseSqlite(_connection).Options;
        _db = new ApplicationDbContext(_options);
        await _db.Database.EnsureCreatedAsync();
        _db.AppUsers.AddRange(new AppUser { Username = "grant", Role = AppRoles.Admin, IsActive = true },
            new AppUser { Username = "ann", Role = AppRoles.Author, IsActive = true },
            new AppUser { Username = "bea", Role = AppRoles.Admin, IsActive = true });
        await _db.SaveChangesAsync();
        _log = new SentinelAccessLogService(new Factory(_options), NullLogger<SentinelAccessLogService>.Instance, timeProvider: _time);
    }

    public async Task DisposeAsync()
    {
        await _db.DisposeAsync();
        await _connection.DisposeAsync();
    }

    [Fact]
    public async Task AnotherPersonsLook_ShouldReachOnlyTheOwnersLog_AndNeverTheirOwnOrTheApps()
    {
        var page = await new WikiService(_db).SavePageAsync(new WikiPageEditorModel { Title = "Plans" }, "grant");
        var annsPage = await new WikiService(_db).SavePageAsync(new WikiPageEditorModel { Title = "Ann's notes" }, "ann");

        await _log.RecordAsync("grant", page.Id, false, SentinelAccessLogActions.Opened);
        await _log.RecordAsync("automation-engine", page.Id, false, SentinelAccessLogActions.Opened);
        await _log.RecordAsync("", page.Id, false, SentinelAccessLogActions.Opened);
        (await _log.ForOwnerAsync("grant")).Should().BeEmpty("your own looks and the app's own actors aren't recorded");

        await _log.RecordAsync("ANN", page.Id, false, SentinelAccessLogActions.Opened);
        await _log.RecordAsync("bea", page.Id, false, SentinelAccessLogActions.ReadBySentinelGpt);
        await _log.RecordAsync("grant", annsPage.Id, false, SentinelAccessLogActions.Previewed);

        var mine = await _log.ForOwnerAsync("grant");
        mine.Select(entry => (entry.Viewer, entry.Title, entry.Action)).Should().BeEquivalentTo(new[]
        {
            ("ANN", "Plans", SentinelAccessLogActions.Opened),
            ("bea", "Plans", SentinelAccessLogActions.ReadBySentinelGpt)
        }, "an Admin's look is recorded like anyone's");
        (await _log.ForOwnerAsync("ann")).Single().Should().Match<SentinelAccessLogView>(entry =>
            entry.Viewer == "grant" && entry.Title == "Ann's notes" && entry.ActionLabel == "Previewed");
        (await _log.ForOwnerAsync("bea")).Should().BeEmpty();
        (await _log.ForOwnerAsync("grant", new SentinelAccessTarget(annsPage.Id, false))).Should().BeEmpty();
    }

    [Fact]
    public async Task TheSameLookAgain_ShouldCountOncePerTenMinutes_AndGoAfterAYear()
    {
        var page = await new WikiService(_db).SavePageAsync(new WikiPageEditorModel { Title = "Plans" }, "grant");

        await _log.RecordAsync("ann", page.Id, false, SentinelAccessLogActions.Opened);
        await _log.RecordAsync("ann", page.Id, false, SentinelAccessLogActions.Opened);
        await _log.RecordAsync("ann", page.Id, false, SentinelAccessLogActions.Exported);
        (await _log.ForOwnerAsync("grant")).Should().HaveCount(2, "a board redraw isn't a second look, but an export is a different one");

        _time.Advance(SentinelAccessLogService.Repeat);
        await _log.RecordAsync("ann", page.Id, false, SentinelAccessLogActions.Opened);
        (await _log.ForOwnerAsync("grant")).Should().HaveCount(3);
        (await _log.ForOwnerAsync("grant")).First().At.Should().Be(_time.GetUtcNow(), "newest first");

        _time.Advance(SentinelAccessLogService.Kept + TimeSpan.FromDays(1));
        await _log.RecordAsync("bea", page.Id, false, SentinelAccessLogActions.Opened);
        (await _log.ForOwnerAsync("grant")).Select(entry => entry.Viewer).Should().Equal("bea");
    }

    // The read paths that hand a person content each record the look; a new one must too.
    [Fact]
    public void EveryPlaceThatShowsSomeoneContent_ShouldRecordTheLook()
    {
        string[] readers =
        [
            "src/GwsBusinessSuite.Web/Components/Pages/BusinessSuite/Wiki.razor",
            "src/GwsBusinessSuite.Web/Components/Pages/BusinessSuite/SentinelSidePane.razor",
            "src/GwsBusinessSuite.Web/Components/Pages/BusinessSuite/Board.razor",
            "src/GwsBusinessSuite.Web/Components/Pages/SentinelPresent.razor",
            "src/GwsBusinessSuite.Infrastructure/Services/SentinelPagePreviewService.cs",
            "src/GwsBusinessSuite.Infrastructure/Services/SentinelPageExportService.cs",
            "src/GwsBusinessSuite.Infrastructure/Services/SentinelOfflineService.cs",
            "src/GwsBusinessSuite.Infrastructure/Services/SentinelWorkspaceService.cs",
            "src/GwsBusinessSuite.Application/DeveloperApi/DeveloperApiSentinelReadService.cs",
            "src/GwsBusinessSuite.Application/Wiki/SentinelAiService.cs",
            "src/GwsBusinessSuite.Infrastructure/Services/SentinelAgent/SentinelPageAgentTools.cs",
            "src/GwsBusinessSuite.Infrastructure/Services/SentinelAgent/SentinelDatabaseAgentTools.cs",
            "src/GwsBusinessSuite.Infrastructure/Services/SentinelAgent/BoardAgentTools.cs"
        ];
        foreach (var reader in readers)
            File.ReadAllText(Path.Combine(RepoRoot, reader)).Should().Contain("RecordAsync(", reader);
        var program = File.ReadAllText(Path.Combine(RepoRoot, "src/GwsBusinessSuite.Web/Program.cs"));
        program.Split("SentinelAccessLogActions.Exported").Length.Should().Be(3, "the Markdown and CSV exports both record");
    }

    [Fact]
    public async Task AHoverPreviewAndASearch_ShouldBeRecordedForTheOwner()
    {
        var page = await new WikiService(_db).SavePageAsync(new WikiPageEditorModel { Title = "Launch plans" }, "grant");
        var access = new SentinelAccessService(_db);
        await access.SetPermissionAsync(page.Id, false, "ann", SentinelAccessLevels.View, "grant");

        await new SentinelPagePreviewService(_db, _time, access, _log).GetAsync(page.Id, "ann");
        await new SentinelWorkspaceService(_db, _time, access, accessLog: _log).SearchAsync("Launch", "ann");

        (await _log.ForOwnerAsync("grant")).Select(entry => entry.Action).Should()
            .BeEquivalentTo([SentinelAccessLogActions.Previewed, SentinelAccessLogActions.Searched]);
    }
}
