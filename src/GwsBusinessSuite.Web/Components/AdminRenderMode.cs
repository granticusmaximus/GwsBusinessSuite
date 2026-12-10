using Microsoft.AspNetCore.Components;
using Microsoft.AspNetCore.Components.Web;

namespace GwsBusinessSuite.Web.Components;

// The render mode for admin pages (10-12-26): interactive, without prerendering.
//
// With prerendering, Blazor runs a page's OnInitializedAsync twice per visit: once on the HTTP
// request to build static HTML (the response waits for every query), then again when the circuit
// starts, when the page redraws in its loading state and loads everything a second time. Admin
// pages sit behind sign-in, aren't indexed, and the prerendered HTML can't be clicked anyway, so
// the first pass was pure cost: every admin page's database work ran twice. Without it the page
// loads once, on the circuit, exactly as its second pass always did.
//
// Public pages (booking, unsubscribe, the client portal) keep the default prerendering.
public static class AdminRenderMode
{
    public static IComponentRenderMode Interactive { get; } = new InteractiveServerRenderMode(prerender: false);
}
