using System.Security.Claims;
using System.Security.Cryptography;
using System.Text;
using GwsBusinessSuite.Application.Users;
using Microsoft.AspNetCore.Components.Authorization;
using Microsoft.AspNetCore.Components.Server;

namespace GwsBusinessSuite.Web.Services;

// An open page (a Blazor circuit) keeps the identity it started with, so a cookie check alone
// would let someone the owner turned off carry on until they reload. This checks the account every
// minute and ends the circuit's sign-in when it's off or its password was set since (12-12-26).
public sealed class PortalAuthenticationRevalidator(ILoggerFactory loggerFactory, IServiceScopeFactory scopes)
    : RevalidatingServerAuthenticationStateProvider(loggerFactory)
{
    protected override TimeSpan RevalidationInterval => TimeSpan.FromMinutes(1);

    protected override async Task<bool> ValidateAuthenticationStateAsync(AuthenticationState authenticationState, CancellationToken cancellationToken)
    {
        if (authenticationState.User.Identity?.IsAuthenticated != true) return true;
        await using var scope = scopes.CreateAsyncScope();
        var users = scope.ServiceProvider.GetRequiredService<IUserManagementService>();
        return await PortalSessionCookie.IsStillValidAsync(authenticationState.User, users, cancellationToken);
    }
}

// A sign-in from a browser or app not seen before emails the account holder (12-12-26). The device
// is a long-lived random cookie; only its hash is stored. The very first device of an account
// sends nothing: that's the person setting up.
public static class PortalSignInDevices
{
    public const string CookieName = "gws_device";

    public static async Task NoteAsync(HttpContext httpContext, UserView user, IUserManagementService users)
    {
        try
        {
            var deviceId = httpContext.Request.Cookies[CookieName];
            if (string.IsNullOrWhiteSpace(deviceId) || deviceId.Length is < 32 or > 128)
            {
                deviceId = Convert.ToHexString(RandomNumberGenerator.GetBytes(24)).ToLowerInvariant();
                httpContext.Response.Cookies.Append(CookieName, deviceId, new CookieOptions
                {
                    HttpOnly = true, Secure = true, SameSite = SameSiteMode.Lax, IsEssential = true,
                    Expires = DateTimeOffset.UtcNow.AddDays(400)
                });
            }
            var hash = Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(user.Id.ToString("N") + ":" + deviceId))).ToLowerInvariant();
            var label = Describe(httpContext.Request.Headers.UserAgent.ToString());
            if (!await users.RecordSignInDeviceAsync(user.Id, hash, label)) return;
            var notifications = httpContext.RequestServices.GetService<IAccountNotifications>();
            var address = httpContext.Connection.RemoteIpAddress?.ToString();
            if (notifications is not null) _ = Task.Run(() => notifications.NewSignInAsync(user, label, address));
        }
        catch (Exception ex)
        {
            httpContext.RequestServices.GetService<ILoggerFactory>()?.CreateLogger(nameof(PortalSignInDevices))
                .LogWarning(ex, "Couldn't note the sign-in device for {Username}.", user.Username);
        }
    }

    // A plain name for the email: "Safari on a Mac", "the GWS Mac app", "Chrome on Windows".
    public static string Describe(string userAgent)
    {
        if (string.IsNullOrWhiteSpace(userAgent)) return "an unknown browser";
        var ua = userAgent;
        if (ua.Contains("GWSBusinessSuite-Mac", StringComparison.OrdinalIgnoreCase) || ua.Contains("GWSStandalone/", StringComparison.Ordinal)) return "the GWS Mac app";
        var browser = ua.Contains("Edg/", StringComparison.Ordinal) ? "Edge"
            : ua.Contains("Firefox/", StringComparison.Ordinal) ? "Firefox"
            : ua.Contains("Chrome/", StringComparison.Ordinal) ? "Chrome"
            : ua.Contains("Safari/", StringComparison.Ordinal) || ua.Contains("AppleWebKit", StringComparison.Ordinal) ? "Safari"
            : "a browser";
        var system = ua.Contains("iPhone", StringComparison.Ordinal) ? "an iPhone"
            : ua.Contains("iPad", StringComparison.Ordinal) ? "an iPad"
            : ua.Contains("Android", StringComparison.Ordinal) ? "Android"
            : ua.Contains("Mac OS X", StringComparison.Ordinal) || ua.Contains("Macintosh", StringComparison.Ordinal) ? "a Mac"
            : ua.Contains("Windows", StringComparison.Ordinal) ? "Windows"
            : ua.Contains("Linux", StringComparison.Ordinal) ? "Linux"
            : "an unknown system";
        return $"{browser} on {system}";
    }
}
