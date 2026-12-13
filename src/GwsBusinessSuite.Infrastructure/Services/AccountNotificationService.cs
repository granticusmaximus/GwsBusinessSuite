using System.Collections.Concurrent;
using GwsBusinessSuite.Application.Abstractions;
using GwsBusinessSuite.Application.CmsBuilder;
using GwsBusinessSuite.Application.Users;
using GwsBusinessSuite.Domain.Entities;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;
using MimeKit;

namespace GwsBusinessSuite.Infrastructure.Services;

// Account emails (12-12-26, Grant): the set-your-password link, security notices to the account
// holder (always on: they can't be turned off), and notices to the app's owner about accounts
// (lockouts, a run of failed sign-ins, someone finishing their set-up). Sent through IMailTransport,
// so production uses the Gmail API (SMTP is blocked on the droplet). Never throws.
public sealed class AccountNotificationService(
    IServiceScopeFactory scopes,
    IMailTransport mailTransport,
    IOptions<GrowthReportEmailOptions> smtpOptions,
    IOptions<FormNotificationOptions> links,
    AppOwnerSetting ownerSetting,
    TimeProvider timeProvider,
    ILogger<AccountNotificationService> logger) : IAccountNotifications
{
    // A run of failed sign-ins: this many across all accounts inside the window tells the owner,
    // at most once an hour.
    public const int FailedSignInBurst = 10;
    private static readonly TimeSpan BurstWindow = TimeSpan.FromMinutes(15);
    private static readonly TimeSpan BurstQuiet = TimeSpan.FromHours(1);
    private readonly ConcurrentQueue<DateTimeOffset> _failures = new();
    private long _lastBurstNoticeUnix;

    public string AdminBaseUrl => links.Value.AdminBaseUrl;
    private string SignInUrl => AdminBaseUrl.TrimEnd('/') + "/admin/login";
    private string UsersUrl => AdminBaseUrl.TrimEnd('/') + "/admin/users";
    private static TimeZoneInfo Zone => TimeZoneInfo.Local;

    public Task<bool> SendPasswordLinkAsync(UserView user, string link, bool isNewAccount, CancellationToken cancellationToken = default) =>
        SendAsync(user.Email, AccountEmails.PasswordLink(user.Username, link, isNewAccount, timeProvider.GetUtcNow().Add(PasswordLinks.Lifetime), Zone), "account-link", cancellationToken);

    public async Task PasswordSetAsync(UserView user, bool firstTime, CancellationToken cancellationToken = default)
    {
        await SendAsync(user.Email, AccountEmails.PasswordSet(user.Username, timeProvider.GetUtcNow(), Zone, SignInUrl), "account-password", cancellationToken);
        if (firstTime)
            await NotifyOwnerAsync($"{user.Username} finished setting up", $"{user.Username} set their password and can now sign in.", "Open users", UsersUrl, user.Username, cancellationToken);
    }

    public Task AccessChangedAsync(UserView user, bool isActive, CancellationToken cancellationToken = default) =>
        SendAsync(user.Email, AccountEmails.AccessChanged(user.Username, isActive, timeProvider.GetUtcNow(), Zone, SignInUrl), "account-access", cancellationToken);

    public Task NewSignInAsync(UserView user, string device, string? networkAddress, CancellationToken cancellationToken = default) =>
        SendAsync(user.Email, AccountEmails.NewSignIn(user.Username, device, networkAddress, timeProvider.GetUtcNow(), Zone), "account-signin", cancellationToken);

    public async Task SignInFailedAsync(string username, string? networkAddress, CancellationToken cancellationToken = default)
    {
        var now = timeProvider.GetUtcNow();
        _failures.Enqueue(now);
        while (_failures.TryPeek(out var oldest) && now - oldest > BurstWindow) _failures.TryDequeue(out _);
        if (_failures.Count < FailedSignInBurst) return;
        var last = Interlocked.Read(ref _lastBurstNoticeUnix);
        if (now.ToUnixTimeSeconds() - last < (long)BurstQuiet.TotalSeconds) return;
        if (Interlocked.CompareExchange(ref _lastBurstNoticeUnix, now.ToUnixTimeSeconds(), last) != last) return;
        await NotifyOwnerAsync("A run of failed sign-ins",
            $"{_failures.Count} sign-ins failed in the last {(int)BurstWindow.TotalMinutes} minutes (the latest for \"{username}\"{(string.IsNullOrWhiteSpace(networkAddress) ? "" : $" from {networkAddress}")}). Accounts lock themselves after repeated failures; the security log has each attempt.",
            "Open the security log", AdminBaseUrl.TrimEnd('/') + "/admin/security", null, cancellationToken);
    }

    public Task LockedOutAsync(string username, DateTimeOffset until, CancellationToken cancellationToken = default) =>
        NotifyOwnerAsync($"{username} is locked out",
            $"{username} was locked out after repeated wrong passwords, until {AccountEmails.When(until, Zone)}. You can unlock them on the users page.",
            "Open users", UsersUrl, username, cancellationToken);

    private async Task NotifyOwnerAsync(string subject, string line, string? actionLabel, string? actionUrl, string? about, CancellationToken cancellationToken)
    {
        try
        {
            await using var scope = scopes.CreateAsyncScope();
            var db = scope.ServiceProvider.GetRequiredService<IAppDbContext>();
            var owner = await AppOwner.ResolveAsync(db, ownerSetting.ConfiguredUsername, cancellationToken);
            // Not about the owner's own account to the owner: their security emails already cover it.
            if (owner is null || string.Equals(owner, about, StringComparison.OrdinalIgnoreCase)) return;
            var address = await AccountAddressAsync(db, owner, cancellationToken);
            await SendAsync(address, AccountEmails.OwnerNotice(subject, line, actionLabel, actionUrl), "account-owner", cancellationToken);
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            logger.LogWarning(ex, "The account notice \"{Subject}\" wasn't sent.", subject);
        }
    }

    // Where a person's emails go: their account address, else their Community profile's.
    public static async Task<string?> AccountAddressAsync(IAppDbContext db, string username, CancellationToken cancellationToken)
    {
        var user = await db.AppUsers.AsNoTracking().Where(u => u.Username == username).Select(u => new { u.Id, u.Email }).FirstOrDefaultAsync(cancellationToken);
        if (user is null) return null;
        if (!string.IsNullOrWhiteSpace(user.Email)) return user.Email;
        return await db.MemberProfiles.AsNoTracking().Where(p => p.AppUserId == user.Id && p.Email != "").OrderBy(p => p.Id).Select(p => p.Email).FirstOrDefaultAsync(cancellationToken);
    }

    public async Task<bool> SendAsync(string? toAddress, AccountEmail email, string filePrefix, CancellationToken cancellationToken)
    {
        try
        {
            if (string.IsNullOrWhiteSpace(toAddress) || !MailboxAddress.TryParse(toAddress, out var to)) return false;
            var smtp = smtpOptions.Value;
            var route = mailTransport.DescribeNotices(smtp);
            // The owner's mailbox and the app's mail account put their own address on (UseAccountFrom).
            var from = MailboxAddress.TryParse(smtp.FromAddress, out var configured) ? configured : null;
            if (!route.CanSend || (from is null && !route.OwnAddress))
            {
                logger.LogWarning("Account email \"{Subject}\" not sent: email delivery isn't set up (Settings > Email).", email.Subject);
                return false;
            }
            var message = new MimeMessage { Subject = email.Subject };
            message.From.Add(from ?? new MailboxAddress("GWS Business Suite", "noreply@invalid"));
            message.To.Add(to);
            message.Body = new BodyBuilder { TextBody = email.Text, HtmlBody = email.Html }.ToMessageBody();
            await mailTransport.SendNoticeAsync(message, smtp, filePrefix, cancellationToken);
            return true;
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            logger.LogWarning(ex, "Account email \"{Subject}\" wasn't sent.", email.Subject);
            return false;
        }
    }
}
