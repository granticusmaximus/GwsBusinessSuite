using FluentAssertions;
using GwsBusinessSuite.Application.Abstractions;
using GwsBusinessSuite.Application.AdminPortal;
using GwsBusinessSuite.Application.Users;
using GwsBusinessSuite.Domain.Entities;
using GwsBusinessSuite.Infrastructure.Data;
using GwsBusinessSuite.Infrastructure.Services;
using Microsoft.AspNetCore.Identity;
using Microsoft.Data.Sqlite;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Logging.Abstractions;
using Xunit;

namespace GwsBusinessSuite.Tests;

// Grant (12-12-26): only he adds people or turns access off; a new person sets their own password
// from an emailed one-time link, so nobody else ever knows it; turning access off ends every session.
public sealed class AccountSetupTests : IAsyncLifetime
{
    private SqliteConnection _connection = null!;
    private readonly Clock _clock = new(new DateTimeOffset(2026, 12, 12, 9, 0, 0, TimeSpan.Zero));
    private readonly RecordingNotifications _notices = new();

    public async Task InitializeAsync()
    {
        _connection = new SqliteConnection("Data Source=:memory:");
        await _connection.OpenAsync();
        await using var db = NewDb();
        await db.Database.EnsureCreatedAsync();
    }

    public async Task DisposeAsync() => await _connection.DisposeAsync();

    [Fact]
    public async Task OnlyTheAppsOwner_ShouldCreateAccountsOrTurnThemOff()
    {
        var grant = Service("grant");
        (await grant.CreateUserAsync(new CreateUserInput { Username = "grant", Password = "correct-horse-battery", Role = AppRoles.Admin })).Succeeded.Should().BeTrue("the first Admin of a new install");
        _clock.Advance(TimeSpan.FromMinutes(1));
        var samId = (await grant.CreateUserAsync(new CreateUserInput { Username = "sam", Email = "sam@example.com", Role = AppRoles.Admin })).UserId!.Value;

        var sam = Service("sam");
        (await sam.CanManageAccountsAsync("sam")).Should().BeFalse("another Admin isn't the owner");
        var refused = await sam.CreateUserAsync(new CreateUserInput { Username = "kim", Email = "kim@example.com", Role = AppRoles.Author });
        refused.Succeeded.Should().BeFalse();
        refused.FailureReason.Should().Be("Only grant can manage accounts.");
        var grantId = (await grant.ListUsersAsync()).Single(u => u.Username == "grant").Id;
        (await sam.ToggleActiveAsync(grantId)).Succeeded.Should().BeFalse();
        (await sam.SendPasswordLinkAsync(samId)).Succeeded.Should().BeFalse();
        (await sam.ChangeRoleAsync(samId, AppRoles.Author)).FailureReason.Should().Contain("Only grant");

        (await grant.CanManageAccountsAsync("Grant")).Should().BeTrue();
        (await grant.ToggleActiveAsync(grantId)).FailureReason.Should().Contain("your own account");
    }

    [Fact]
    public async Task ANewAccount_ShouldSetItsOwnPasswordFromTheEmailedLink_Once()
    {
        var grant = await OwnerAsync();
        var created = await grant.CreateUserAsync(new CreateUserInput { Username = "sam", Email = "sam@example.com", Role = AppRoles.Author });
        created.Succeeded.Should().BeTrue();
        (await grant.CreateUserAsync(new CreateUserInput { Username = "kim", Role = AppRoles.Author })).FailureReason.Should().Contain("Email is required");
        var sam = (await grant.ListUsersAsync()).Single(u => u.Username == "sam");
        sam.PasswordSetAt.Should().BeNull("nobody has set a password for them");
        (await grant.AttemptLoginAsync("sam", "correct-horse-battery")).Succeeded.Should().BeFalse();

        var link = await grant.SendPasswordLinkAsync(sam.Id);
        link.Succeeded.Should().BeTrue();
        link.Emailed.Should().BeTrue();
        link.Link.Should().BeNull("an emailed link isn't shown to the owner");
        var sent = _notices.Links.Single();
        sent.User.Email.Should().Be("sam@example.com");
        sent.IsNew.Should().BeTrue();
        var token = sent.Link[(sent.Link.IndexOf("token=", StringComparison.Ordinal) + 6)..];
        await using (var db = NewDb())
            (await db.AppUsers.SingleAsync(u => u.Username == "sam")).PasswordSetupTokenHash.Should().Be(PasswordLinks.Hash(token)).And.NotBe(token, "only the hash is kept");

        (await grant.SetPasswordWithLinkAsync(token, "sam")).FailureReason.Should().StartWith("Password");
        var set = await grant.SetPasswordWithLinkAsync(token, "a-long-own-choice-42");
        set.Succeeded.Should().BeTrue();
        set.FirstTime.Should().BeTrue();
        _notices.PasswordsSet.Should().ContainSingle(item => item.Username == "sam" && item.FirstTime);
        (await grant.AttemptLoginAsync("sam", "a-long-own-choice-42")).Succeeded.Should().BeTrue();
        (await grant.SetPasswordWithLinkAsync(token, "another-long-choice-7")).FailureReason.Should().Contain("expired or was already used");
    }

    [Fact]
    public async Task ALink_ShouldStopWorkingAfter48Hours_AndANewOneReplacesTheOld()
    {
        var grant = await OwnerAsync();
        var samId = (await grant.CreateUserAsync(new CreateUserInput { Username = "sam", Email = "sam@example.com", Role = AppRoles.Author })).UserId!.Value;
        await grant.SendPasswordLinkAsync(samId);
        var first = Token(_notices.Links[^1].Link);
        await grant.SendPasswordLinkAsync(samId);
        var second = Token(_notices.Links[^1].Link);

        (await grant.SetPasswordWithLinkAsync(first, "a-long-own-choice-42")).Succeeded.Should().BeFalse("a newer link replaced it");
        _clock.Advance(PasswordLinks.Lifetime + TimeSpan.FromMinutes(1));
        (await grant.SetPasswordWithLinkAsync(second, "a-long-own-choice-42")).Succeeded.Should().BeFalse("it expired");
    }

    [Fact]
    public async Task TurningAnAccountOff_ShouldEndItsSessions_AndTellThem()
    {
        var grant = await OwnerAsync();
        var samId = (await grant.CreateUserAsync(new CreateUserInput { Username = "sam", Email = "sam@example.com", Password = "a-long-own-choice-42", Role = AppRoles.Author })).UserId!.Value;
        var stamp = await grant.GetSecurityStampAsync(samId);
        stamp.Should().NotBeEmpty();
        (await grant.IsSessionValidAsync(samId, stamp)).Should().BeTrue();

        (await grant.ToggleActiveAsync(samId)).Succeeded.Should().BeTrue();
        (await grant.IsSessionValidAsync(samId, stamp)).Should().BeFalse("off is off, at once");
        _notices.AccessChanges.Should().ContainSingle(item => item.Username == "sam" && !item.IsActive);

        (await grant.ToggleActiveAsync(samId)).Succeeded.Should().BeTrue();
        (await grant.IsSessionValidAsync(samId, stamp)).Should().BeFalse("turning it back on doesn't revive the old sessions");
        (await grant.IsSessionValidAsync(samId, await grant.GetSecurityStampAsync(samId))).Should().BeTrue();
        // A session from before stamps existed is good only while the account has none.
        (await grant.IsSessionValidAsync(samId, null)).Should().BeFalse();
    }

    [Fact]
    public async Task ASignInFromANewDevice_ShouldBeWorthAnEmail_ButNotTheVeryFirst()
    {
        var grant = await OwnerAsync();
        var samId = (await grant.CreateUserAsync(new CreateUserInput { Username = "sam", Email = "sam@example.com", Password = "a-long-own-choice-42", Role = AppRoles.Author })).UserId!.Value;

        (await grant.RecordSignInDeviceAsync(samId, "laptop", "Safari on a Mac")).Should().BeFalse("their first device: that's them setting up");
        (await grant.RecordSignInDeviceAsync(samId, "laptop", "Safari on a Mac")).Should().BeFalse("seen before");
        (await grant.RecordSignInDeviceAsync(samId, "phone", "Safari on an iPhone")).Should().BeTrue();
    }

    [Fact]
    public async Task ALockout_ShouldTellTheOwner()
    {
        var grant = await OwnerAsync();
        await grant.CreateUserAsync(new CreateUserInput { Username = "sam", Email = "sam@example.com", Password = "a-long-own-choice-42", Role = AppRoles.Author });
        for (var attempt = 0; attempt < LoginLockoutPolicy.MaxFailedAttempts; attempt++)
            await grant.AttemptLoginAsync("sam", "wrong-password-here");

        _notices.Lockouts.Should().ContainSingle().Which.Should().Be("sam");
    }

    [Fact]
    public void AccountEmails_ShouldUseTheAppsDateFormat_AndCarryTheLink()
    {
        var email = AccountEmails.PasswordLink("sam", "https://example.com/admin/set-password?token=abc", true,
            new DateTimeOffset(2026, 12, 14, 9, 5, 0, TimeSpan.Zero), TimeZoneInfo.Utc);
        email.Subject.Should().Contain("set your password");
        email.Text.Should().Contain("14-12-26 09:05").And.Contain("https://example.com/admin/set-password?token=abc").And.Contain("sam");
        email.Html.Should().Contain("href=\"https://example.com/admin/set-password?token=abc\"");
    }

    [Fact]
    public void NotificationEmailSettings_ShouldRoundTrip_AndDefaultToPrivacyOnLooksOff()
    {
        NotificationEmails.Parse(null).Should().BeEquivalentTo(NotificationEmailSettings.Default);
        NotificationEmailSettings.Default.Privacy.Should().BeTrue();
        NotificationEmailSettings.Default.Looks.Should().Be(NotificationLookEmails.Off);
        var settings = new NotificationEmailSettings(new HashSet<string>(["chat", "board"]), false, NotificationLookEmails.Daily, 42);
        NotificationEmails.Parse(NotificationEmails.Serialize(settings)).Should().BeEquivalentTo(settings);
        NotificationEmails.Parse("{\"looks\":\"loud\"}").Looks.Should().Be(NotificationLookEmails.Off);

        var morning = new DateTimeOffset(2026, 12, 12, 7, 30, 0, TimeSpan.Zero);
        NotificationEmails.LooksSummaryDue(settings with { LooksSentAtUnix = null }, morning).Should().BeTrue();
        NotificationEmails.LooksSummaryDue(settings with { LooksSentAtUnix = morning.ToUnixTimeSeconds() }, morning.AddHours(2)).Should().BeFalse("once a day");
        NotificationEmails.LooksSummaryDue(settings with { LooksSentAtUnix = null }, morning.AddHours(-1)).Should().BeFalse("not before 07:00");
    }

    private async Task<UserManagementService> OwnerAsync()
    {
        var grant = Service("grant");
        await grant.CreateUserAsync(new CreateUserInput { Username = "grant", Password = "correct-horse-battery", Role = AppRoles.Admin });
        _clock.Advance(TimeSpan.FromMinutes(1));
        return grant;
    }

    private static string Token(string link) => link[(link.IndexOf("token=", StringComparison.Ordinal) + 6)..];

    private UserManagementService Service(string signedIn) => new(
        new Factory(_connection), new PasswordHasher<AppUser>(), NullLogger<UserManagementService>.Instance,
        new FixedCurrentUserAccessor(signedIn), timeProvider: _clock, accountNotifications: _notices, ownerSetting: new AppOwnerSetting(null));

    private ApplicationDbContext NewDb() => new(new DbContextOptionsBuilder<ApplicationDbContext>().UseSqlite(_connection).Options);

    private sealed class Factory(SqliteConnection connection) : IDbContextFactory<ApplicationDbContext>
    {
        public ApplicationDbContext CreateDbContext() => new(new DbContextOptionsBuilder<ApplicationDbContext>().UseSqlite(connection).Options);
    }

    private sealed class Clock(DateTimeOffset start) : TimeProvider
    {
        private DateTimeOffset _now = start;
        public override DateTimeOffset GetUtcNow() => _now;
        public void Advance(TimeSpan by) => _now += by;
    }

    private sealed class RecordingNotifications : IAccountNotifications
    {
        public List<(UserView User, string Link, bool IsNew)> Links { get; } = [];
        public List<(string Username, bool FirstTime)> PasswordsSet { get; } = [];
        public List<(string Username, bool IsActive)> AccessChanges { get; } = [];
        public List<string> Lockouts { get; } = [];
        public string AdminBaseUrl => "https://admin.example.com";

        public Task<bool> SendPasswordLinkAsync(UserView user, string link, bool isNewAccount, CancellationToken cancellationToken = default)
        {
            Links.Add((user, link, isNewAccount));
            return Task.FromResult(true);
        }

        public Task PasswordSetAsync(UserView user, bool firstTime, CancellationToken cancellationToken = default)
        {
            PasswordsSet.Add((user.Username, firstTime));
            return Task.CompletedTask;
        }

        public Task AccessChangedAsync(UserView user, bool isActive, CancellationToken cancellationToken = default)
        {
            AccessChanges.Add((user.Username, isActive));
            return Task.CompletedTask;
        }

        public Task NewSignInAsync(UserView user, string device, string? networkAddress, CancellationToken cancellationToken = default) => Task.CompletedTask;
        public Task SignInFailedAsync(string username, string? networkAddress, CancellationToken cancellationToken = default) => Task.CompletedTask;

        public Task LockedOutAsync(string username, DateTimeOffset until, CancellationToken cancellationToken = default)
        {
            Lockouts.Add(username);
            return Task.CompletedTask;
        }
    }
}
