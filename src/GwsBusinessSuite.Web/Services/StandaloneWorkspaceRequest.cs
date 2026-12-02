using GwsBusinessSuite.Application.NativeApp;

namespace GwsBusinessSuite.Web.Services;

/// <summary>Applies the installed app's UI scope to full and Blazor-enhanced document requests.</summary>
public static class StandaloneWorkspaceRequest
{
    public static string? GetWorkspace(HttpContext? context)
    {
        if (context is null) return null;

        foreach (var product in context.Request.Headers.UserAgent.ToString().Split(' ', StringSplitOptions.RemoveEmptyEntries))
        {
            if (!product.StartsWith(StandaloneWorkspaceRoutes.UserAgentPrefix, StringComparison.Ordinal)) continue;
            var key = product[StandaloneWorkspaceRoutes.UserAgentPrefix.Length..];
            if (StandaloneWorkspaceRoutes.Home(key) is not null) return key;
        }

        return null;
    }

    public static Task ConstrainNavigationAsync(HttpContext context, RequestDelegate next)
    {
        var request = context.Request;
        if (GetWorkspace(context) is not { } key || !IsDocumentNavigation(request))
            return next(context);

        var path = request.Path.Value ?? string.Empty;
        var isSentinelAlias = StandaloneWorkspaceRoutes.IsSentinelAlias(key, path);
        if ((!isSentinelAlias && StandaloneWorkspaceRoutes.CanNavigate(key, path))
            || (HttpMethods.IsPost(request.Method) && StandaloneWorkspaceRoutes.IsFormAction(key, path)))
            return next(context);

        // The marker selects UI only. Authentication and authorization still run on the
        // destination and all data endpoints. The redirect also covers non-circuit fetches.
        context.Response.Headers.CacheControl = "no-store";
        var destination = request.PathBase + StandaloneWorkspaceRoutes.Home(key);
        context.Response.Redirect(destination + (isSentinelAlias ? request.QueryString.Value : string.Empty));
        return Task.CompletedTask;
    }

    private static bool IsDocumentNavigation(HttpRequest request) =>
        request.Headers["Sec-Fetch-Mode"] == "navigate"
        || request.Headers.Accept.ToString().Contains("text/html", StringComparison.OrdinalIgnoreCase);
}
