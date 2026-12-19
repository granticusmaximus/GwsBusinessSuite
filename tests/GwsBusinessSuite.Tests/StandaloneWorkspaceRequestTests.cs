using GwsBusinessSuite.Web.Services;
using Microsoft.AspNetCore.Http;

namespace GwsBusinessSuite.Tests;

public sealed class StandaloneWorkspaceRequestTests
{
    [Theory]
    [InlineData("sentinel", "/admin/boards", "/admin/sentinel/window")]
    [InlineData("kanban", "/admin/osint", "/admin/boards")]
    [InlineData("overwatch", "/admin/boards", "/admin/osint")]
    [InlineData("world-news", "/admin", "/admin/world-news")]
    [InlineData("threat-intel", "/admin/osint", "/admin/threat-intel")]
    [InlineData("sentinel", "/auth/mfa/enroll", "/admin/sentinel/window")]
    [InlineData("overwatch", "/auth/mac-approval/start", "/admin/osint")]
    public async Task CrossWorkspaceDocumentsReturnToTheWorkspace(string workspace, string path, string home)
    {
        foreach (var accept in new[] { "text/html,application/xhtml+xml", "text/html; blazor-enhanced-nav=on" })
        {
            var context = await NavigateAsync(workspace, path, accept);
            Assert.Equal(StatusCodes.Status302Found, context.Response.StatusCode);
            Assert.Equal(home, context.Response.Headers.Location.ToString());
            Assert.Equal("no-store", context.Response.Headers.CacheControl.ToString());
        }
    }

    [Fact]
    public async Task SentinelAliasPreservesTheSelection()
    {
        var context = await NavigateAsync("sentinel", "/admin/wiki/?page=example", "text/html");
        Assert.Equal("/admin/sentinel/window?page=example", context.Response.Headers.Location.ToString());
    }

    [Theory]
    [InlineData("kanban", "/admin/shared-boards", "text/html")]
    [InlineData("sentinel", "/admin/login", "text/html")]
    [InlineData("sentinel", "/auth/login", "text/html")]
    [InlineData("overwatch", "/auth/device-login/web", "text/html")]
    [InlineData("overwatch", "/auth/touchid/web-login", "text/html")]
    [InlineData("overwatch", "/admin/field-kit/01234567-89ab-4cde-8fab-0123456789ab", "text/html")]
    [InlineData("overwatch", "/admin/api/overwatch/incident-report", "text/html")]
    [InlineData("world-news", "/admin/world-news/events/example/document.pdf", "text/html")]
    [InlineData("world-news", "/world-news/live/example", "text/html")]
    [InlineData("world-news", "/world-news/corrections/example", "text/html")]
    [InlineData("world-news", "/tip", "text/html")]
    [InlineData("world-news", "/api/world-news/tips", "text/html")]
    [InlineData("world-news", "/_blazor/negotiate", "*/*")]
    [InlineData("world-news", "/admin/api/world-news", "application/json")]
    [InlineData("unknown", "/admin", "text/html")]
    [InlineData(null, "/admin", "text/html")]
    public async Task WorkspaceAndUnscopedRequestsReachTheRealEndpoints(string? workspace, string path, string accept)
    {
        var context = await NavigateAsync(workspace, path, accept);
        Assert.Equal(StatusCodes.Status204NoContent, context.Response.StatusCode);
    }

    private static async Task<HttpContext> NavigateAsync(string? workspace, string path, string accept)
    {
        var context = new DefaultHttpContext();
        var url = new Uri(new Uri("https://example.test"), path);
        context.Request.Path = url.AbsolutePath;
        context.Request.QueryString = new QueryString(url.Query);
        context.Request.Method = path is "/auth/login" or "/api/world-news/tips" ? "POST" : "GET";
        context.Request.Headers.Accept = accept;
        context.Request.Headers.UserAgent = workspace is null ? "Mozilla/5.0" : $"Mozilla/5.0 GWSStandalone/{workspace}";
        await StandaloneWorkspaceRequest.ConstrainNavigationAsync(context, routed =>
        {
            routed.Response.StatusCode = StatusCodes.Status204NoContent;
            return Task.CompletedTask;
        });
        return context;
    }
}
