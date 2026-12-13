using FluentAssertions;
using GwsBusinessSuite.Application.Abstractions;
using GwsBusinessSuite.Application.AdminPortal;
using GwsBusinessSuite.Application.CmsBuilder;
using GwsBusinessSuite.Application.Users;
using GwsBusinessSuite.Application.Wiki;
using GwsBusinessSuite.Domain.Entities;
using GwsBusinessSuite.Infrastructure.Data;
using GwsBusinessSuite.Infrastructure.Services;
using Microsoft.Data.Sqlite;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;
using MimeKit;
using Xunit;

namespace GwsBusinessSuite.Tests;

// Email notifications (12-12-26): bell kinds by email as they happen, privacy emails (asked for /
// invited to), and others' looks at your data, all to the address on the account.
public sealed class NotificationEmailTests : IAsyncLifetime
{
    private SqliteConnection _connection = null!;
    private ServiceProvider _provider = null!;
    private readonly RecordingTransport _transport = new();
    private readonly SentinelAccessRequestNotifier _requests = new();
    private readonly SentinelInviteNotifier _invites = new();
    private readonly SentinelLookNotifier _looks = new();
    private NotificationEmailService _emails = null!;

    public async Task InitializeAsync()
    {
        _connection = new SqliteConnection("Data Source=:memory:");
        await _connection.OpenAsync();
        var services = new ServiceCollection();
        services.AddDbContextFactory<ApplicationDbContext>(options => options.UseSqlite(_connection));
        services.AddScoped<IAppDbContext>(sp => sp.GetRequiredService<IDbContextFactory<ApplicationDbContext>>().CreateDbContext());
        services.AddSingleton(TimeProvider.System);
        services.AddScoped<IUserPreferenceService, UserPreferenceService>();
        _provider = services.BuildServiceProvider();
        await using (var db = await _provider.GetRequiredService<IDbContextFactory<ApplicationDbContext>>().CreateDbContextAsync())
        {
            await db.Database.EnsureCreatedAsync();
            var ana = new AppUser { Username = "ana", Role = AppRoles.Author, Email = "ana@example.com" };
            var ben = new AppUser { Username = "ben", Role = AppRoles.Author };
            db.AppUsers.AddRange(ana, ben, new AppUser { Username = "cal", Role = AppRoles.Author, Email = "cal@example.com", IsActive = false });
            // Ben has no account address: his Community profile's is used.
            db.MemberProfiles.Add(new MemberProfile { AppUserId = ben.Id, Email = "ben@example.com" });
            await db.SaveChangesAsync();
        }
        var scopes = _provider.GetRequiredService<IServiceScopeFactory>();
        var mailer = new AccountNotificationService(scopes, _transport,
            Options.Create(new GrowthReportEmailOptions { Host = "smtp.example.com", FromAddress = "app@example.com" }),
            Options.Create(new FormNotificationOptions { AdminBaseUrl = "https://admin.example.com" }),
            new AppOwnerSetting(null), TimeProvider.System, NullLogger<AccountNotificationService>.Instance);
        _emails = new NotificationEmailService(scopes, mailer, _requests, _invites, _looks, TimeProvider.System, NullLogger<NotificationEmailService>.Instance);
        await _emails.StartAsync(default);
    }

    public async Task DisposeAsync()
    {
        await _emails.StopAsync(default);
        await _provider.DisposeAsync();
        await _connection.DisposeAsync();
    }

    [Fact]
    public async Task AKindChosenForEmail_ShouldArriveAsOneBatchedEmail_ToTheAccountsAddress()
    {
        await SetAsync("ana", NotificationEmailSettings.Default with { Now = new HashSet<string>(["chat"]) });
        var first = Item("chat", "Ops", "Deploy done");
        await _emails.OfferAsync(["ana", "ben"], first);
        await _emails.OfferAsync(["ana"], first);
        await _emails.OfferAsync(["ana"], Item("chat", "Design", "New mockups"));
        await _emails.OfferAsync(["ana"], Item("board", "Launch", "Card moved"));

        (await _emails.FlushAsync()).Should().Be(1, "Ben didn't ask for chat by email");
        var message = _transport.Sent.Single();
        message.To.Mailboxes.Single().Address.Should().Be("ana@example.com");
        message.Subject.Should().Be("[GWS] 2 new notifications", "the same notification twice is one entry, and board wasn't chosen");
        message.TextBody.Should().Contain("Deploy done").And.Contain("New mockups").And.NotContain("Card moved");
        (await _emails.FlushAsync()).Should().Be(0, "nothing waits after a flush");
    }

    [Fact]
    public async Task AnInvite_ShouldEmailTheInvitee_UnlessTheyTurnedPrivacyEmailsOff()
    {
        Guid pageId;
        await using (var db = await _provider.GetRequiredService<IDbContextFactory<ApplicationDbContext>>().CreateDbContextAsync())
        {
            var page = new WikiPage { Title = "Q4 plan", Slug = "q4-plan", CreatedBy = "ana" };
            db.WikiPages.Add(page);
            await db.SaveChangesAsync();
            pageId = page.Id;
        }

        _invites.Notify(new SentinelInvite("ana", "ben", pageId, false, SentinelAccessLevels.Edit));
        await EventuallyFlushedAsync(1);
        var invite = _transport.Sent.Single();
        invite.To.Mailboxes.Single().Address.Should().Be("ben@example.com", "his profile's address, with none on the account");
        invite.Subject.Should().Contain("ana invited you to “Q4 plan”");
        invite.TextBody.Should().Contain("view and edit").And.Contain($"/admin/sentinel?page={pageId}");

        await SetAsync("ben", NotificationEmailSettings.Default with { Privacy = false });
        _invites.Notify(new SentinelInvite("ana", "ben", pageId, false, SentinelAccessLevels.View));
        await Task.Delay(200);
        (await _emails.FlushAsync()).Should().Be(0);
    }

    [Fact]
    public async Task OthersLooks_ShouldEmailTheOwner_RightAwayOrAsASummary_OnlyWhenChosen()
    {
        var look = new SentinelLook("ana", "ben", Guid.NewGuid(), false, "Salaries", SentinelAccessLogActions.Exported, DateTimeOffset.UtcNow);
        _looks.Notify(look);
        await Task.Delay(200);
        (await _emails.FlushAsync()).Should().Be(0, "looks aren't emailed unless the owner chose it");

        await SetAsync("ana", NotificationEmailSettings.Default with { Looks = NotificationLookEmails.Now });
        _looks.Notify(look);
        await EventuallyFlushedAsync(1);
        _transport.Sent.Single().Subject.Should().Contain("ben opened “Salaries”");
        _transport.Sent.Single().TextBody.Should().Contain("Exported it");

        var summary = NotificationEmailService.LookSummary(
            [new SentinelAccessLogEntry { Owner = "ana", Viewer = "ben", Title = "Salaries", Action = SentinelAccessLogActions.Opened, CreatedAt = new DateTimeOffset(2026, 12, 12, 8, 15, 0, TimeSpan.Zero) },
             new SentinelAccessLogEntry { Owner = "ana", Viewer = "cal", Title = "Roadmap", Action = SentinelAccessLogActions.Searched, CreatedAt = new DateTimeOffset(2026, 12, 12, 9, 0, 0, TimeSpan.Zero) }],
            "https://admin.example.com");
        summary.Subject.Should().Be("[GWS] 2 people opened your data");
        summary.Text.Should().Contain("ben").And.Contain("Salaries").And.Contain("found it in a search").And.Contain("https://admin.example.com/admin/sentinel/access-log");
    }

    [Fact]
    public async Task SharingAPage_ShouldRaiseOneInvite_PerNewOrChangedLevel()
    {
        await using var db = await _provider.GetRequiredService<IDbContextFactory<ApplicationDbContext>>().CreateDbContextAsync();
        var page = new WikiPage { Title = "Notes", Slug = "notes-" + Guid.NewGuid().ToString("N"), CreatedBy = "ana" };
        db.WikiPages.Add(page);
        await db.SaveChangesAsync();
        var raised = new List<SentinelInvite>();
        var notifier = new SentinelInviteNotifier();
        notifier.Invited += raised.Add;
        var access = new GwsBusinessSuite.Infrastructure.Services.SentinelAccessService(db, null, notifier);

        await access.SetPermissionAsync(page.Id, false, "ben", SentinelAccessLevels.View, "ana");
        await access.SetPermissionAsync(page.Id, false, "ben", SentinelAccessLevels.View, "ana");
        await access.SetPermissionAsync(page.Id, false, "ben", SentinelAccessLevels.Edit, "ana");

        raised.Select(invite => (invite.Owner, invite.Invitee, invite.AccessLevel)).Should().Equal(
            ("ana", "ben", SentinelAccessLevels.View), ("ana", "ben", SentinelAccessLevels.Edit));
    }

    [Fact]
    public async Task NobodyInactive_ShouldBeEmailed()
    {
        await SetAsync("cal", NotificationEmailSettings.Default with { Now = new HashSet<string>(["chat"]) });
        await _emails.OfferAsync(["cal"], Item("chat", "Ops", "Hi"));
        (await _emails.FlushAsync()).Should().Be(0);
    }

    private async Task EventuallyFlushedAsync(int expected)
    {
        for (var tries = 0; tries < 50 && _transport.Sent.Count < expected; tries++)
        {
            await Task.Delay(50);
            await _emails.FlushAsync();
        }
        _transport.Sent.Should().HaveCount(expected);
    }

    [Fact]
    public async Task AnEmailThatCouldNotGo_ShouldWaitForTheNextRound_InsteadOfBeingLost()
    {
        await SetAsync("ana", NotificationEmailSettings.Default with { Now = new HashSet<string>(["chat"]) });
        await _emails.OfferAsync(["ana"], Item("chat", "Ops", "Deploy done"));

        _transport.Failing = true;
        (await _emails.FlushAsync()).Should().Be(0);
        _transport.Failing = false;

        (await _emails.FlushAsync()).Should().Be(1, "the Mac relay was asleep the first time, not the email wrong");
        _transport.Sent.Single().Subject.Should().Contain("Ops");
        (await _emails.FlushAsync()).Should().Be(0, "once sent, it isn't sent again");
    }

    private async Task SetAsync(string username, NotificationEmailSettings settings)
    {
        await using var scope = _provider.CreateAsyncScope();
        await scope.ServiceProvider.GetRequiredService<IUserPreferenceService>()
            .SetAsync(username, UserPreferenceRules.NotificationEmail, NotificationEmails.Serialize(settings));
    }

    private static InboxItem Item(string kind, string title, string message) =>
        new(kind, Guid.NewGuid(), title, message, false, DateTimeOffset.UtcNow, "/admin/community/messages");

    private sealed class RecordingTransport : IMailTransport
    {
        public List<MimeMessage> Sent { get; } = [];
        public bool Failing { get; set; }
        public MailRoute Describe(ISmtpTransportOptions options) => new(MailRouteKind.Smtp, "test");
        public Task SendAsync(MimeMessage message, ISmtpTransportOptions options, string filePrefix, CancellationToken cancellationToken = default)
        {
            if (Failing) throw new IOException("The mail relay isn't answering.");
            lock (Sent) Sent.Add(message);
            return Task.CompletedTask;
        }
        public Task RefreshGmailStatusAsync(CancellationToken cancellationToken = default) => Task.CompletedTask;
    }
}
