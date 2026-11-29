using FluentAssertions;
using GwsBusinessSuite.Application.Hazards;
using GwsBusinessSuite.WorldNewsKit;

namespace GwsBusinessSuite.Tests;

// The 29-11-26 headline audit (Grant: news must be connected to its own headline, after an Overwatch
// window whose words and link told two stories). Cases are real World News groups from that day.
public sealed class HeadlineAuditTests : IDisposable
{
    private static readonly DateTimeOffset Now = new(2026, 11, 29, 12, 0, 0, TimeSpan.Zero);
    private readonly string _dbPath = Path.Combine(Path.GetTempPath(), $"headline-audit-{Guid.NewGuid():N}.db");

    [Fact]
    public void MostTypical_ShouldPickTheHeadlineTheRestOfTheStoryShares()
    {
        string[] reports =
        [
            "Bring your umbrella: Showers likely as Brisbane heads for wet summer",
            "Liberals sweep to power in Victoria after 'simply devastating' Labor result",
            "Jess Wilson claims victory in Victorian election",
            "Victorian election: Liberals sweep to power as Labor concedes",
            "The meteoric rise of Victoria's new millennial premier Jess Wilson"
        ];

        reports[HeadlinePicker.MostTypical(reports)].Should().Be("Victorian election: Liberals sweep to power as Labor concedes");
        HeadlinePicker.MostTypical([]).Should().Be(-1);
        HeadlinePicker.MostTypical(["Only one"]).Should().Be(0);
    }

    [Theory]
    [InlineData("Holywell Town v Llandudno", "Inter Kashi v Churchill Brothers", true)]
    [InlineData("Brest v Paris FC", "Brest vs. Paris FC", false)]
    [InlineData("Brest v Paris FC", "Paris FC v Brest", false)]
    [InlineData("Central Victoria local news briefing: Friday, November 27, 2026", "Morning Briefing Nov. 29, 2026", true)]
    [InlineData("Morning Briefing: Nov. 28, 2026", "Evening briefing, 28 November", false)]
    // Not templates: left to the model and the place guard.
    [InlineData("Why the US vs China rivalry matters", "US vs China trade talks resume", false)]
    [InlineData("Storm hits on November 27", "Storm clean-up continues November 29", false)]
    public void Templates_ShouldKeepDifferentFixturesAndDaysApart(string a, string b, bool apart) =>
        HeadlineTemplates.Conflict(a, b).Should().Be(apart);

    [Fact]
    public void GroupingRules_ShouldApplyTheTemplateGuard_UnlessItsOff()
    {
        new GroupingRules().Conflicts("Holywell Town v Llandudno", "Rizespor v Kasımpaşa").Should().BeTrue();
        new GroupingRules(TemplateGuard: false).Conflicts("Holywell Town v Llandudno", "Rizespor v Kasımpaşa").Should().BeFalse();
    }

    [Fact]
    public void Store_ShouldGiveAStoryItsMostTypicalReportsHeadline_NotItsFirst()
    {
        var store = new WorldNewsStore(_dbPath);
        // The stray report arrived first: it used to stay the story's title.
        var reports = new[]
        {
            Report("a", "Bring your umbrella: Showers likely as Brisbane heads for wet summer", 5),
            Report("b", "Liberals sweep to power in Victoria after Labor result", 4),
            Report("c", "Victorian election: Liberals sweep to power as Labor concedes", 3),
            Report("d", "Jess Wilson claims victory in Victorian election", 2)
        };
        store.AddArticles(reports);
        store.SaveClustering(new ClusterResult(reports.Select(r => (r.Id, "vic")).ToList(), [Event("vic", reports[0].Title)], 1));

        var story = store.Event("vic")!;
        story.Title.Should().Be("Victorian election: Liberals sweep to power as Labor concedes");
    }

    [Fact]
    public void Ucdp_ShouldDescribeTheConflictThePinIsNamedAndLinkedBy()
    {
        // Two conflicts in one cell: the deadlier one names the pin; the other has the newest event.
        var events = new[]
        {
            new ConflictEventService.UcdpEvent("Sudan: Government", "11347", 1, "Sudan", 13.1, 30.2, new DateOnly(2026, 8, 1), new DateOnly(2026, 8, 1), 40,
                "Government of Sudan", "RSF", "El Obeid"),
            new ConflictEventService.UcdpEvent("RSF - civilians", "13600", 3, "Sudan", 13.2, 30.1, new DateOnly(2026, 8, 20), new DateOnly(2026, 8, 20), 3,
                "RSF", "Civilians", "Bara")
        };

        var pin = ConflictEventService.Confirmed(events).Should().ContainSingle().Subject;

        pin.Title.Should().StartWith("Sudan: Government");
        pin.Url.Should().Be("https://ucdp.uu.se/conflict/11347");
        pin.Detail.Should().Contain("El Obeid").And.NotContain("Bara", "the window describes the conflict it's named and linked by")
            .And.Contain("this and 1 other conflict");
    }

    public void Dispose()
    {
        Microsoft.Data.Sqlite.SqliteConnection.ClearAllPools();
        foreach (var suffix in new[] { "", "-wal", "-shm" })
            if (File.Exists(_dbPath + suffix)) File.Delete(_dbPath + suffix);
    }

    private static WorldArticle Report(string id, string title, int hoursAgo) =>
        new(id, $"https://example.com/{id}", title, "Outlet " + id, "English", "Australia", Now.AddHours(-hoursAgo), "test");

    private static NewsEvent Event(string id, string title) => new()
    {
        Id = id, Title = title, TitleLanguage = "English", Sum = [4f, 0f], ArticleCount = 4,
        FirstSeen = Now.AddHours(-5), LastSeen = Now.AddHours(-2)
    };
}
