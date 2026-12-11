using FluentAssertions;
using GwsBusinessSuite.Application.AdminPortal;
using GwsBusinessSuite.Application.ThreatIntel;
using GwsBusinessSuite.Domain.Entities;
using GwsBusinessSuite.Infrastructure.Data;
using GwsBusinessSuite.Infrastructure.Services;
using Microsoft.Data.Sqlite;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Logging.Abstractions;

namespace GwsBusinessSuite.Tests;

// One alert engine (11-12-26, intelligence unit 18): the alert digest's rules, the case indicator
// watch, and the new bell kinds.
public sealed class AlertEngineTests
{
    private static readonly DateTimeOffset Monday0800 = new(2026, 12, 14, 8, 0, 0, TimeSpan.Zero);

    [Fact]
    public void Digest_RoundTripsAndFallsBackToOff()
    {
        var settings = new AlertDigestSettings(AlertDigestFrequencies.Weekly, "me@example.com", 1_800_000_000);
        AlertDigest.Parse(AlertDigest.Serialize(settings)).Should().Be(settings);
        AlertDigest.Parse("{\"every\":\"hourly\",\"to\":\"me@example.com\"}").Every.Should().Be(AlertDigestFrequencies.Off);
        AlertDigest.Parse("not json").Should().Be(AlertDigestSettings.Off);
        AlertDigest.Parse(null).IsOn.Should().BeFalse();
        new AlertDigestSettings(AlertDigestFrequencies.Daily, null, null).IsOn.Should().BeFalse("there's nowhere to send it");
        UserPreferenceRules.IsAllowed(UserPreferenceRules.AlertDigest, AlertDigest.Serialize(settings)).Should().BeTrue();
    }

    [Fact]
    public void Digest_IsDueDailyAfterSevenAndWeeklyOnMondays()
    {
        var daily = new AlertDigestSettings(AlertDigestFrequencies.Daily, "me@example.com", null);
        AlertDigest.IsDue(daily, Monday0800).Should().BeTrue();
        AlertDigest.IsDue(daily, Monday0800.AddHours(-2)).Should().BeFalse("not before 07:00");
        AlertDigest.IsDue(daily with { SentAtUnix = Monday0800.AddMinutes(-30).ToUnixTimeSeconds() }, Monday0800).Should().BeFalse("already sent today");
        AlertDigest.IsDue(daily with { SentAtUnix = Monday0800.AddDays(-1).ToUnixTimeSeconds() }, Monday0800).Should().BeTrue();

        var weekly = daily with { Every = AlertDigestFrequencies.Weekly };
        AlertDigest.IsDue(weekly, Monday0800).Should().BeTrue();
        AlertDigest.IsDue(weekly, Monday0800.AddDays(1)).Should().BeFalse("Mondays only");
        AlertDigest.IsDue(weekly with { SentAtUnix = Monday0800.AddHours(-1).ToUnixTimeSeconds() }, Monday0800).Should().BeFalse();
        AlertDigest.IsDue(weekly with { SentAtUnix = Monday0800.AddDays(-7).ToUnixTimeSeconds() }, Monday0800).Should().BeTrue();
        AlertDigest.IsDue(AlertDigestSettings.Off, Monday0800).Should().BeFalse();
    }

    [Fact]
    public void Digest_HoldsWhatsNewUnreadShowingAndNotMuted()
    {
        var since = Monday0800.AddDays(-1);
        var settings = new AlertDigestSettings(AlertDigestFrequencies.Daily, "me@example.com", since.ToUnixTimeSeconds());
        var fresh = Item("intel", "Fresh", Monday0800.AddHours(-1));
        var read = Item("intel", "Read", Monday0800.AddHours(-1)) with { IsRead = true };
        var old = Item("intel", "Old", since.AddHours(-1));
        var muted = Item("board", "Muted kind", Monday0800.AddHours(-1));
        var done = Item("exposure", "Done", Monday0800.AddHours(-2));
        var states = new[] { new InboxItemState("exposure", done.Id, Monday0800.AddHours(-1).ToUnixTimeMilliseconds(), null, null) };

        var picked = AlertDigest.Select(settings, [fresh, read, old, muted, done], states, new HashSet<string> { "board" }, Monday0800);

        picked.Should().ContainSingle().Which.Title.Should().Be("Fresh");
        AlertDigest.Subject(picked).Should().Be("[GWS] 1 new alert");
    }

    [Fact]
    public void Digest_EmailGroupsBySourceEncodesAndLinksBack()
    {
        var items = new[]
        {
            Item("exposure", "<script>x</script>", new DateTimeOffset(2026, 12, 11, 14, 5, 0, TimeSpan.Zero)),
            Item("case", "1.2.3.4 is on URLhaus", new DateTimeOffset(2026, 12, 11, 9, 0, 0, TimeSpan.Zero))
        };
        var html = AlertDigest.Html(items, "https://admin.example.com/", NotificationInboxItems.KindLabel, TimeZoneInfo.Utc);
        var text = AlertDigest.Text(items, "https://admin.example.com/", NotificationInboxItems.KindLabel, TimeZoneInfo.Utc);

        html.Should().Contain("My exposure").And.Contain("Case watch").And.Contain("&lt;script&gt;").And.NotContain("<script>");
        html.Should().Contain("https://admin.example.com/admin/somewhere");
        text.Should().Contain("11-12-26 14:05").And.Contain("Case watch");
    }

    [Fact]
    public void BellKinds_ExposureIsForAdminsAndCaseHitsOpenTheirCase()
    {
        NotificationInboxItems.AllKinds.Should().Contain(["case", "exposure"]);
        NotificationInboxItems.AdminKinds.Should().Contain("exposure");
        var finding = new ThreatFindingView(Guid.NewGuid(), "stack", "PAN-OS", ThreatFindingSeverities.Critical, "CVE-2026-1111 exploited", null, null,
            Monday0800, Monday0800, null, null, null);
        var item = NotificationInboxItems.From(finding);
        item.Kind.Should().Be("exposure");
        item.Message.Should().Be("Critical · PAN-OS");
        item.IsRead.Should().BeFalse();
        (NotificationInboxItems.From(finding with { AcknowledgedAt = Monday0800 })).IsRead.Should().BeTrue();

        var caseId = Guid.NewGuid();
        NotificationInboxItems.From(new CaseIndicatorHit(caseId, "Phishing", Guid.NewGuid(), "evil.example", "URLhaus", "", Monday0800))
            .NavigateTo.Should().Be($"/admin/threat-intel?view=cases&case={caseId}");
        ThreatAlertNotifier.Alerts(ThreatFindingSeverities.High).Should().BeTrue();
        ThreatAlertNotifier.Alerts(ThreatFindingSeverities.Medium).Should().BeFalse("medium and below wait for the digests");
    }

    [Fact]
    public void CaseWatchNoteTitle_RoundTrips()
    {
        var title = CaseIndicatorWatchRules.NoteTitle("http://evil.example/a (1)", "URLhaus");
        CaseIndicatorWatchRules.ParseTitle(title).Should().Be(("http://evil.example/a (1)", "URLhaus"));
        CaseIndicatorWatchRules.ParseTitle("A note of my own").Should().BeNull();
        CaseIndicatorWatchRules.Watchable(ThreatIndicatorClassifier.Classify("CVE-2026-1111")).Should().BeFalse();
        CaseIndicatorWatchRules.Watchable(ThreatIndicatorClassifier.Classify("8.8.8.8")).Should().BeTrue();
    }

    [Fact]
    public async Task CaseWatch_NotesANewListingOnceAndTellsOnlyTheOwner()
    {
        await using var connection = new SqliteConnection("Data Source=:memory:");
        await connection.OpenAsync();
        await using var db = new ApplicationDbContext(new DbContextOptionsBuilder<ApplicationDbContext>().UseSqlite(connection).Options);
        await db.Database.EnsureCreatedAsync();
        var open = new ThreatCase { Title = "Phishing wave", CreatedBy = "grant" };
        var closed = new ThreatCase { Title = "Old", CreatedBy = "grant", Status = ThreatCaseStatuses.Closed };
        db.ThreatCases.AddRange(open, closed);
        db.ThreatCaseEntries.AddRange(
            new ThreatCaseEntry { CaseId = open.Id, Kind = ThreatCaseEntryKinds.Indicator, Title = "evil.example" },
            new ThreatCaseEntry { CaseId = open.Id, Kind = ThreatCaseEntryKinds.Indicator, Title = "CVE-2026-1111" },
            new ThreatCaseEntry { CaseId = closed.Id, Kind = ThreatCaseEntryKinds.Indicator, Title = "closed.example" });
        await db.SaveChangesAsync();

        var feeds = new Feeds();
        var notifier = new ThreatAlertNotifier();
        var raised = new List<(string Owner, CaseIndicatorHit Hit)>();
        notifier.OnCaseHit += (owner, hit) => raised.Add((owner, hit));
        var watch = new CaseIndicatorWatch(db, feeds, feeds, notifier, TimeProvider.System, NullLogger<CaseIndicatorWatch>.Instance);

        (await watch.RunAsync()).Should().Be(1);
        (await watch.RunAsync()).Should().Be(0, "the same listing isn't noted twice");

        feeds.Asked.Should().BeEquivalentTo(["evil.example", "evil.example", "evil.example", "evil.example"], "only the open case's domain is asked (two feeds, two runs)");
        raised.Should().ContainSingle().Which.Owner.Should().Be("grant");
        var note = await db.ThreatCaseEntries.SingleAsync(e => e.CreatedBy == CaseIndicatorWatch.Author);
        note.Title.Should().Be("Now on a threat feed: evil.example (URLhaus)");
        note.Url.Should().Be("https://urlhaus.example/1");

        (await watch.RecentHitsAsync("grant")).Should().ContainSingle(h => h.Indicator == "evil.example" && h.Feed == "URLhaus" && h.CaseTitle == "Phishing wave");
        (await watch.RecentHitsAsync("someone-else")).Should().BeEmpty();
    }

    private static InboxItem Item(string kind, string title, DateTimeOffset at) => new(kind, Guid.NewGuid(), title, "detail", false, at, "/admin/somewhere");

    private sealed class Feeds : IMalwareFeedService, IBlocklistService
    {
        public List<string> Asked { get; } = [];

        public Task<IReadOnlyList<IndicatorMatch>> FindMatchesAsync(ClassifiedIndicator indicator, CancellationToken cancellationToken = default)
        {
            Asked.Add(indicator.Value);
            return Task.FromResult<IReadOnlyList<IndicatorMatch>>([new("URLhaus", indicator.Value, "Malware distribution site.", null, "https://urlhaus.example/1")]);
        }

        public Task<IReadOnlyList<IndicatorMatch>> FindAsync(ClassifiedIndicator indicator, CancellationToken cancellationToken = default)
        {
            Asked.Add(indicator.Value);
            return Task.FromResult<IReadOnlyList<IndicatorMatch>>([]);
        }

        public Task<IReadOnlyList<BotnetC2Server>> GetBotnetC2ServersAsync(CancellationToken cancellationToken = default) => Task.FromResult<IReadOnlyList<BotnetC2Server>>([]);
        public Task<IReadOnlyList<MaliciousUrl>> GetRecentMaliciousUrlsAsync(int limit = 25, CancellationToken cancellationToken = default) => Task.FromResult<IReadOnlyList<MaliciousUrl>>([]);
        public Task<IReadOnlyList<ThreatIndicator>> GetRecentIndicatorsAsync(int limit = 25, CancellationToken cancellationToken = default) => Task.FromResult<IReadOnlyList<ThreatIndicator>>([]);
        public Task<IReadOnlyList<MalwareSample>> GetRecentSamplesAsync(int limit = 25, CancellationToken cancellationToken = default) => Task.FromResult<IReadOnlyList<MalwareSample>>([]);
    }
}
