using Microsoft.AspNetCore.Authentication.Cookies;

namespace GwsBusinessSuite.Web.Services;

// Password sessions expire eight hours after login. Reject cookies previously issued by
// the retired passwordless sign-in paths, including the persistent native Touch ID cookie.
// The cookie is persistent (it carries Expires = sign-in + 8 h) so quitting and relaunching a
// Mac app keeps the session: WebKit drops session-only cookies when the app quits, which made
// every Mac app ask for the password on each launch (10-12-26).
public static class PortalSessionCookie
{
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
        options.Events.OnValidatePrincipal = context =>
        {
            if (context.Principal?.FindFirst("amr")?.Value is "device-key" or "passkey" or "mac-approval")
                context.RejectPrincipal();
            return Task.CompletedTask;
        };
    }
}
