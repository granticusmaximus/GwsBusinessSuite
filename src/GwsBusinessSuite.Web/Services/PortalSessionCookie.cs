using System.Collections.Concurrent;
using System.Security.Claims;
using GwsBusinessSuite.Application.Users;
using Microsoft.AspNetCore.Authentication;
using Microsoft.AspNetCore.Authentication.Cookies;

namespace GwsBusinessSuite.Web.Services;

// Every admin session expires eight hours after sign-in (password, or Touch ID / Face ID since
// 18-12-26). Cookies from the first, retired Touch ID sign-in are refused.
// The cookie is persistent (it carries Expires = sign-in + 8 h) so quitting and relaunching a
// Mac app keeps the session: WebKit drops session-only cookies when the app quits, which made
// every Mac app ask for the password on each launch (10-12-26).
public static class PortalSessionCookie
{
    // The account's SecurityStamp at sign-in (12-12-26): turning an account off, or setting its
    // password, changes the stamp, and every session signed in before ends on its next request.
    public const string StampClaim = "gws:stamp";
    private static readonly TimeSpan CheckEvery = TimeSpan.FromSeconds(30);
    private static readonly ConcurrentDictionary<string, (bool Valid, long CheckedAt)> Checked = new(StringComparer.Ordinal);

    public static async Task<bool> IsStillValidAsync(ClaimsPrincipal principal, IUserManagementService users, CancellationToken cancellationToken = default)
    {
        if (!Guid.TryParse(principal.FindFirst("UserId")?.Value, out var userId)) return true;
        var stamp = principal.FindFirst(StampClaim)?.Value;
        var key = $"{userId:N}:{stamp}";
        var now = Environment.TickCount64;
        if (Checked.TryGetValue(key, out var seen) && now - seen.CheckedAt < CheckEvery.TotalMilliseconds) return seen.Valid;
        var valid = await users.IsSessionValidAsync(userId, stamp, cancellationToken);
        if (Checked.Count > 5000) Checked.Clear();
        Checked[key] = (valid, now);
        return valid;
    }

    // After the owner turns an account off: no waiting out the 30-second check.
    public static void Forget() => Checked.Clear();

    public static void Configure(CookieAuthenticationOptions options)
    {
        options.LoginPath = "/admin/login";
        options.AccessDeniedPath = "/admin/access-denied";
        options.SlidingExpiration = false;
        options.ExpireTimeSpan = TimeSpan.FromHours(8);
        options.Cookie.SecurePolicy = CookieSecurePolicy.Always;
        options.Cookie.SameSite = SameSiteMode.Lax;
        options.Events.OnSigningIn = context =>
        {
            context.Properties.IsPersistent = true;
            return Task.CompletedTask;
        };
        options.Events.OnValidatePrincipal = async context =>
        {
            // Cookies from the first Touch ID sign-in (amr device-key / mac-approval, retired
            // 04-12-26) stay refused. Today's Touch ID / Face ID sign-in issues "passkey" (browser,
            // PWA) or "device-secret" (the Mac app's key), checked like any other session below.
            if (context.Principal?.FindFirst("amr")?.Value is "device-key" or "mac-approval")
            {
                context.RejectPrincipal();
                return;
            }
            if (context.Principal is { } principal
                && context.HttpContext.RequestServices?.GetService(typeof(IUserManagementService)) is IUserManagementService users
                && !await IsStillValidAsync(principal, users, context.HttpContext.RequestAborted))
            {
                context.RejectPrincipal();
                await context.HttpContext.SignOutAsync(CookieAuthenticationDefaults.AuthenticationScheme);
            }
        };
    }
}
