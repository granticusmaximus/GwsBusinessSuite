using System.Security.Claims;
using GwsBusinessSuite.Application.Abstractions;
using GwsBusinessSuite.Application.Settings;
using Microsoft.AspNetCore.Components.Authorization;

namespace GwsBusinessSuite.Web.Services;

// Who's looking, for the sidebar and the apps' tab strips alike (28-11-26): role, whether this is the
// Mac app (its device sign-in, the claim Content Studio's policy requires), and the features Settings
// hides. Read once per circuit, as the sidebar always has.
public sealed class NavAudienceProvider(AuthenticationStateProvider auth, ISiteSettingsService settings)
{
    private NavAudience? _audience;

    public async Task<NavAudience> GetAsync()
    {
        if (_audience is not null) return _audience;
        var user = (await auth.GetAuthenticationStateAsync()).User;
        var role = user.FindFirst(ClaimTypes.Role)?.Value ?? string.Empty;
        var native = user.HasClaim(claim => claim.Type == "amr" && claim.Value is "device-secret" or "device-key");
        IReadOnlyList<string> hidden = [];
        if (user.Identity?.IsAuthenticated == true)
        {
            // A display preference: a settings failure must never take the menu down, so on error
            // everything simply stays visible.
            try { hidden = AdminFeatures.Parse((await settings.GetSettingsAsync()).HiddenNavKeys); }
            catch (Exception) { hidden = []; }
        }
        return _audience = new NavAudience(role, native, hidden);
    }
}
