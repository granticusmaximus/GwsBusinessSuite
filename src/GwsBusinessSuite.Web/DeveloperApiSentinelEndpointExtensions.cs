using System.Security.Claims;
using GwsBusinessSuite.Application.DeveloperApi;
using GwsBusinessSuite.Web.Security;

namespace GwsBusinessSuite.Web;

public static class DeveloperApiSentinelEndpointExtensions
{
    public static WebApplication MapDeveloperApiSentinelEndpoints(this WebApplication app)
    {
        var api = app.MapGroup("/api/v1/sentinel")
            .WithTags("Developer API")
            .RequireRateLimiting("developer-api");

        api.MapGet("/search", async (string query, ClaimsPrincipal user, IDeveloperApiSentinelReadService service, CancellationToken ct) =>
            Results.Ok(await service.SearchWikiAsync(query, Owner(user), ct)))
            .RequireAuthorization(DeveloperApiPolicies.ForScope(DeveloperApiScopes.SentinelRead));

        api.MapGet("/pages/{id:guid}", async (Guid id, ClaimsPrincipal user, IDeveloperApiSentinelReadService service, CancellationToken ct) =>
            await service.GetPageAsync(id, Owner(user), ct) is { } page ? Results.Ok(page) : Results.NotFound())
            .RequireAuthorization(DeveloperApiPolicies.ForScope(DeveloperApiScopes.SentinelRead));

        // The business-data reads below take no owner: unlike wiki pages, none of these records
        // carry a per-record ACL, and the sentinel:read scope is itself the gate. See the
        // interface for the full reasoning. All are read-only - there is no sentinel:write scope
        // for any of them to pair with.
        api.MapGet("/crm/search", async (string query, IDeveloperApiSentinelReadService service, CancellationToken ct) =>
            Results.Ok(await service.SearchCrmAsync(query, ct)))
            .RequireAuthorization(DeveloperApiPolicies.ForScope(DeveloperApiScopes.SentinelRead));

        api.MapGet("/crm/pipeline", async (IDeveloperApiSentinelReadService service, CancellationToken ct) =>
            Results.Ok(await service.GetPipelineAsync(ct)))
            .RequireAuthorization(DeveloperApiPolicies.ForScope(DeveloperApiScopes.SentinelRead));

        api.MapGet("/cms/search", async (string query, IDeveloperApiSentinelReadService service, CancellationToken ct) =>
            Results.Ok(await service.SearchCmsPagesAsync(query, ct)))
            .RequireAuthorization(DeveloperApiPolicies.ForScope(DeveloperApiScopes.SentinelRead));

        api.MapGet("/health", async (IDeveloperApiSentinelReadService service, CancellationToken ct) =>
            Results.Ok(await service.GetSystemHealthAsync(ct)))
            .RequireAuthorization(DeveloperApiPolicies.ForScope(DeveloperApiScopes.SentinelRead));

        // What the world's press is reporting (World News): the last week's events matching the
        // question by meaning, each with its situation and a few sources. Read-only, like the rest.
        api.MapGet("/world-news/search", async (string query, GwsBusinessSuite.Infrastructure.Services.WorldNewsService news, CancellationToken ct) =>
            Results.Ok(await news.SearchAsync(query, ct)))
            .RequireAuthorization(DeveloperApiPolicies.ForScope(DeveloperApiScopes.SentinelRead));

        // The menu-bar companion's glance: counts that want attention, plus the key owner's own
        // unread messages/area alerts and running timer. Read-only like everything above.
        api.MapGet("/status", async (ClaimsPrincipal user, IDeveloperApiStatusService service, CancellationToken ct) =>
            Results.Ok(await service.GetSummaryAsync(Owner(user), ct)))
            .RequireAuthorization(DeveloperApiPolicies.ForScope(DeveloperApiScopes.SentinelRead));

        // F-337 (03-12-26): the same reads as an MCP server for AI clients (SentinelMcpProtocol).
        app.MapPost("/api/v1/mcp", async (HttpContext httpContext, ClaimsPrincipal user, IDeveloperApiSentinelReadService service,
                GwsBusinessSuite.Application.Boards.IKanbanBoardService boards, CancellationToken ct) =>
            {
                System.Text.Json.Nodes.JsonObject? request;
                try { request = await System.Text.Json.JsonSerializer.DeserializeAsync<System.Text.Json.Nodes.JsonObject>(httpContext.Request.Body, cancellationToken: ct); }
                catch (System.Text.Json.JsonException) { request = null; }
                if (request is null) return Results.BadRequest(new { error = "Send one JSON-RPC 2.0 request." });
                var owner = Owner(user);
                var response = await SentinelMcpProtocol.HandleAsync(request, async (tool, arguments, token) => tool switch
                {
                    "sentinel_search" => await service.SearchWikiAsync(SentinelMcpProtocol.RequiredText(arguments, "query"), owner, token),
                    "sentinel_read_page" => Guid.TryParse(SentinelMcpProtocol.RequiredText(arguments, "id"), out var pageId)
                        ? await service.GetPageAsync(pageId, owner, token) ?? throw new ArgumentException("There's no page with that id that you can see.")
                        : throw new ArgumentException("id must be a page id (a GUID)."),
                    "boards_list" => (await boards.ListBoardsForAsync(owner, token)).Select(board => new { id = board.DatabaseId, board.Title, board.OpenCount }),
                    _ => null
                }, ct);
                return response is null ? Results.Accepted() : Results.Json(response);
            })
            .WithTags("Developer API")
            .RequireRateLimiting("developer-api")
            .RequireAuthorization(DeveloperApiPolicies.ForScope(DeveloperApiScopes.SentinelRead));

        return app;
    }

    private static string Owner(ClaimsPrincipal user) =>
        user.FindFirstValue(DeveloperApiAuthenticationDefaults.OwnerUsernameClaim) ?? string.Empty;
}
