using System.Globalization;
using System.Net;
using System.Security.Cryptography;
using System.Text;
using GwsBusinessSuite.Application.Abstractions;
using GwsBusinessSuite.Domain.Entities;
using Microsoft.EntityFrameworkCore;

namespace GwsBusinessSuite.Application.Users;

// Grant (12-12-26): "I am the only individual that can add users to this application... the only one
// that can revoke access." The app's owner is Sentinel:SystemOwner when that names an active Admin,
// otherwise the longest-standing active Admin (the same person Sentinel gives app-made pages to).
public sealed record AppOwnerSetting(string? ConfiguredUsername);

public static class AppOwner
{
    public static async Task<string?> ResolveAsync(IAppDbContext db, string? configured, CancellationToken cancellationToken = default)
    {
        var admins = await db.AppUsers.AsNoTracking()
            .Where(user => user.Role == AppRoles.Admin && user.IsActive)
            .Select(user => new { user.Username, user.CreatedAt })
            .ToListAsync(cancellationToken);
        if (configured is { Length: > 0 } name && admins.FirstOrDefault(user => string.Equals(user.Username, name.Trim(), StringComparison.OrdinalIgnoreCase)) is { } named)
            return named.Username;
        // SQLite can't order DateTimeOffset: sorted here, in memory.
        return admins.OrderBy(user => user.CreatedAt).ThenBy(user => user.Username, StringComparer.Ordinal).FirstOrDefault()?.Username;
    }

    // No active Admin yet (a brand-new install) lets the first one be made.
    public static async Task<bool> MayManageAccountsAsync(IAppDbContext db, string? configured, string? username, CancellationToken cancellationToken = default) =>
        await ResolveAsync(db, configured, cancellationToken) is not { } owner
        || string.Equals(owner, username?.Trim(), StringComparison.OrdinalIgnoreCase);
}

// One-time set-your-password links: 32 random bytes, only the SHA-256 kept, 48 hours, used once.
public static class PasswordLinks
{
    public static readonly TimeSpan Lifetime = TimeSpan.FromHours(48);
    public const string Path = "/admin/set-password";

    public static string NewToken() => Convert.ToHexString(RandomNumberGenerator.GetBytes(32)).ToLowerInvariant();

    public static string Hash(string token) =>
        Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(token.Trim()))).ToLowerInvariant();

    public static string NewSecurityStamp() => Convert.ToHexString(RandomNumberGenerator.GetBytes(16)).ToLowerInvariant();

    public static string Url(string baseUrl, string token) => $"{baseUrl.TrimEnd('/')}{Path}?token={Uri.EscapeDataString(token)}";
}

// Account emails (12-12-26): the set-your-password link, security notices to the account holder
// (always on), and notices to the app's owner. Each call never throws; false = not emailed.
public interface IAccountNotifications
{
    Task<bool> SendPasswordLinkAsync(UserView user, string link, bool isNewAccount, CancellationToken cancellationToken = default);
    Task PasswordSetAsync(UserView user, bool firstTime, CancellationToken cancellationToken = default);
    Task AccessChangedAsync(UserView user, bool isActive, CancellationToken cancellationToken = default);
    Task NewSignInAsync(UserView user, string device, string? networkAddress, CancellationToken cancellationToken = default);
    Task SignInFailedAsync(string username, string? networkAddress, CancellationToken cancellationToken = default);
    Task LockedOutAsync(string username, DateTimeOffset until, CancellationToken cancellationToken = default);
    string AdminBaseUrl { get; }
}

public sealed record AccountEmail(string Subject, string Text, string Html);

public static class AccountEmails
{
    public static AccountEmail PasswordLink(string username, string link, bool isNewAccount, DateTimeOffset expiresAt, TimeZoneInfo zone)
    {
        var until = When(expiresAt, zone);
        return isNewAccount
            ? Build("[GWS] Your account is ready: set your password",
                $"An account has been set up for you on GWS Business Suite. Your username is {username}.",
                "Set your password", link,
                $"The link works once and lasts until {until}. Nobody else knows or chooses your password. If you weren't expecting this, ignore it.")
            : Build("[GWS] Set a new password",
                $"A link to set a new password for {username} on GWS Business Suite.",
                "Set your password", link,
                $"The link works once and lasts until {until}. Your current password keeps working until you set the new one. If you didn't expect this, tell the person who runs your account.");
    }

    public static AccountEmail PasswordSet(string username, DateTimeOffset at, TimeZoneInfo zone, string signInUrl) =>
        Build("[GWS] Your password was set",
            $"The password for {username} was set at {When(at, zone)}. Every other session was signed out.",
            "Sign in", signInUrl,
            "If this wasn't you, tell the person who runs your account straight away.");

    public static AccountEmail AccessChanged(string username, bool isActive, DateTimeOffset at, TimeZoneInfo zone, string signInUrl) => isActive
        ? Build("[GWS] Your access is back on", $"The account {username} can sign in again from {When(at, zone)}.", "Sign in", signInUrl, "")
        : Build("[GWS] Your access was turned off", $"The account {username} was turned off at {When(at, zone)} and signed out everywhere.", null, null,
            "Contact the person who runs your account if you think this is a mistake.");

    public static AccountEmail NewSignIn(string username, string device, string? networkAddress, DateTimeOffset at, TimeZoneInfo zone) =>
        Build("[GWS] New sign-in to your account",
            $"{username} signed in from a device not seen before: {device}{(string.IsNullOrWhiteSpace(networkAddress) ? "" : $" ({networkAddress})")}, at {When(at, zone)}.",
            null, null,
            "If this was you, there's nothing to do. If not, tell the person who runs your account straight away so they can turn the account off.");

    public static AccountEmail OwnerNotice(string subject, string line, string? actionLabel, string? actionUrl) =>
        Build("[GWS] " + subject, line, actionLabel, actionUrl, "You get these because you run the accounts on GWS Business Suite.");

    public static string When(DateTimeOffset at, TimeZoneInfo zone) =>
        TimeZoneInfo.ConvertTime(at, zone).ToString("dd-MM-yy HH:mm", CultureInfo.InvariantCulture);

    private static AccountEmail Build(string subject, string line, string? actionLabel, string? actionUrl, string footer)
    {
        static string E(string value) => WebUtility.HtmlEncode(value);
        var text = new StringBuilder(line).Append("\n\n");
        if (actionUrl is not null) text.Append(actionLabel).Append(": ").Append(actionUrl).Append("\n\n");
        if (footer.Length > 0) text.Append(footer).Append('\n');
        var html = new StringBuilder("<div style=\"font-family:-apple-system,Segoe UI,sans-serif;font-size:14px;color:#1f2933\">")
            .Append("<p>").Append(E(line)).Append("</p>");
        if (actionUrl is not null)
            html.Append("<p><a href=\"").Append(E(actionUrl)).Append("\" style=\"display:inline-block;padding:10px 16px;background:#2563eb;color:#fff;border-radius:6px;text-decoration:none\">")
                .Append(E(actionLabel ?? "Open")).Append("</a></p>");
        if (footer.Length > 0) html.Append("<p style=\"color:#6b7280\">").Append(E(footer)).Append("</p>");
        html.Append("</div>");
        return new AccountEmail(subject, text.ToString(), html.ToString());
    }
}
