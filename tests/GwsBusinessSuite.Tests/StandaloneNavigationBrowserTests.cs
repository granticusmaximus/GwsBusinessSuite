using FluentAssertions;
using GwsBusinessSuite.Application.NativeApp;
using Microsoft.Playwright;
using System.Net;
using System.Net.Sockets;
using System.Text;
using System.Text.Encodings.Web;
using System.Text.RegularExpressions;
using static Microsoft.Playwright.Assertions;

namespace GwsBusinessSuite.Tests;

[Collection("Playwright")]
public sealed class StandaloneNavigationBrowserTests(PlaywrightBrowserFixture fixture)
{
    private static readonly string WwwRoot = Path.GetFullPath(Path.Combine(AppContext.BaseDirectory, "../../../../../src/GwsBusinessSuite.Web/wwwroot"));
    private const string DownloadPath = "/admin/sentinel/pages/7e8dde7c-f1be-4494-87b3-ab52137fa3ee/export.md";

    private async Task<IPage> OpenAsync(string? workspace, string origin = "http://localhost")
    {
        var page = await fixture.Browser.NewPageAsync();
        var scopeAttribute = workspace is null ? string.Empty : $"""data-gws-standalone="{workspace}" """;
        var navigationMeta = workspace is null
            ? string.Empty
            : $"""<meta name="gws-standalone-navigation" content="{HtmlEncoder.Default.Encode(StandaloneWorkspaceRoutes.NavigationPattern(workspace))}">""";
        await page.RouteAsync(origin + "/**", async route =>
        {
            var path = new Uri(route.Request.Url).AbsolutePath.TrimStart('/');
            if (path is "app.css" or "js/theme-init.js" or "js/standalone-navigation.js")
            {
                await route.FulfillAsync(new()
                {
                    ContentType = path.EndsWith(".js", StringComparison.Ordinal) ? "application/javascript" : "text/css",
                    Body = await File.ReadAllTextAsync(Path.Combine(WwwRoot, path))
                });
                return;
            }
            if (path == "js/blazor-navigation-probe.js")
            {
                await route.FulfillAsync(new()
                {
                    ContentType = "application/javascript",
                    Body = """
                        const probeNavigateTo = target => location.assign(target);
                        window.Blazor = { navigateTo: probeNavigateTo };
                        document.addEventListener('DOMContentLoaded', () => {
                            if (window.Blazor.navigateTo !== probeNavigateTo)
                                document.body.dataset.blazorGuardReady = location.pathname;
                        }, { once: true });
                        """
                });
                return;
            }
            if (path == DownloadPath.TrimStart('/'))
            {
                await route.ContinueAsync();
                return;
            }
            await route.FulfillAsync(new()
            {
                ContentType = "text/html",
                Body = $"""
                    <!doctype html><html {scopeAttribute}><head>{navigationMeta}<base href="/">
                    <script src="/js/theme-init.js"></script><script src="/js/standalone-navigation.js"></script>
                    <script src="/js/blazor-navigation-probe.js"></script><link rel="stylesheet" href="/app.css"></head>
                    <body><div class="gws-layout"><header class="gws-admin-bar">Suite bar</header>
                    <div class="gws-layout-body"><aside class="gws-sidebar">Suite navigation</aside>
                    <div class="gws-body"><main class="gws-content">
                    <a id="other" href="/admin/osint">Overwatch</a>
                    <a id="own" href="/admin/world-news/search">Search</a>
                    <a id="export" href="{DownloadPath}" download>Markdown</a>
                    <a id="cross-download" href="/admin/osint" download>Other workspace</a>
                    <a id="external" href="https://example.test/article" target="_blank">Article</a>
                    <form action="/admin/osint"><button id="cross-form" type="submit">Other workspace</button></form>
                    <form action="/auth/logout"><button id="sign-out" type="submit">Sign out</button></form>
                    </main></div></div></div></body></html>
                    """
            });
        });
        var home = workspace is null ? null : StandaloneWorkspaceRoutes.Home(workspace);
        await page.GotoAsync(origin + (home ?? "/admin/world-news"));
        return page;
    }

    [Fact]
    public async Task Standalone_HidesSuiteChromeAndBlocksCrossAppLinks_ButKeepsOwnPages()
    {
        await using var page = await OpenAsync("world-news");
        await Expect(page.Locator(".gws-admin-bar")).ToBeHiddenAsync();
        await Expect(page.Locator(".gws-sidebar")).ToBeHiddenAsync();
        await page.ClickAsync("#other");
        await Expect(page.Locator("#gws-standalone-notice")).ToBeVisibleAsync();
        page.Url.Should().Be("http://localhost/admin/world-news");
        await page.ClickAsync("#own");
        page.Url.Should().Be("http://localhost/admin/world-news/search");
    }

    [Theory]
    [InlineData("sentinel", "/admin/sentinel/window", "/admin/boards")]
    [InlineData("sentinel", "/admin/sentinel?page=123", "/admin/world-news")]
    [InlineData("kanban", "/admin/boards/123", "/admin/boards-other")]
    [InlineData("kanban", "/admin/shared-boards", "/admin/sentinel")]
    [InlineData("overwatch", "/admin/osint/camera-sources", "/admin/world-news")]
    [InlineData("world-news", "/admin/world-news/events/123", "/admin/osint")]
    [InlineData("world-news", "/world-news/live/story-1", "/admin/boards")]
    [InlineData("world-news", "/world-news/corrections/story-1", "/admin/sentinel")]
    public async Task Standalone_BlazorBrowserApiFiltersRoutesBeforeDelegating(string workspace, string allowed, string blocked)
    {
        await using var page = await OpenAsync(workspace);
        await Expect(page.Locator("body")).ToHaveAttributeAsync("data-blazor-guard-ready", new Uri(page.Url).AbsolutePath);
        var original = page.Url;
        await page.EvaluateAsync("target => window.Blazor.navigateTo(target)", blocked);
        await Expect(page.Locator("#gws-standalone-notice")).ToBeVisibleAsync();
        page.Url.Should().Be(original);
        await page.EvaluateAsync("target => window.Blazor.navigateTo(target)", allowed);
        await Expect(page).ToHaveURLAsync($"http://localhost{allowed}");
        await Expect(page.Locator("body")).ToHaveAttributeAsync("data-blazor-guard-ready", allowed.Split('?', 2)[0]);
        await page.EvaluateAsync("() => window.Blazor.navigateTo('/admin/login')");
        await Expect(page).ToHaveURLAsync("http://localhost/admin/login");
    }

    [Fact]
    public async Task Standalone_KeepsOwnDownloadsAndExternalLinks_ButFiltersOtherAppDownloadsAndForms()
    {
        using var server = new DownloadServer();
        await using var page = await OpenAsync("sentinel", server.Origin);
        await page.ClickAsync("#cross-download");
        await Expect(page.Locator("#gws-standalone-notice")).ToBeVisibleAsync();
        await page.ClickAsync("#cross-form");
        await Expect(page).ToHaveURLAsync(server.Origin + "/admin/sentinel/window");

        var download = await page.RunAndWaitForDownloadAsync(() => page.ClickAsync("#export"));
        download.SuggestedFilename.Should().Be("workspace.md");
        await using var stream = await download.CreateReadStreamAsync();
        using var reader = new StreamReader(stream!);
        (await reader.ReadToEndAsync()).Should().Be("# Workspace export");

        await page.Context.RouteAsync("https://example.test/**", route => route.FulfillAsync(new() { Body = "External article" }));
        await using var popup = await page.RunAndWaitForPopupAsync(() => page.ClickAsync("#external"));
        await Expect(popup).ToHaveURLAsync("https://example.test/article");
        await Expect(page).ToHaveURLAsync(server.Origin + "/admin/sentinel/window");

        await page.ClickAsync("#sign-out");
        await Expect(page).ToHaveURLAsync(new Regex("^" + Regex.Escape(server.Origin) + @"/auth/logout\??$"));
    }

    [Fact]
    public async Task MainSuite_RetainsChromeAndUnrestrictedNavigation()
    {
        await using var page = await OpenAsync(null);
        await Expect(page.Locator(".gws-admin-bar")).ToBeVisibleAsync();
        await page.ClickAsync("#other");
        page.Url.Should().Be("http://localhost/admin/osint");
    }

    private sealed class DownloadServer : IDisposable
    {
        private readonly HttpListener _listener = new();
        public string Origin { get; }

        public DownloadServer()
        {
            var probe = new TcpListener(IPAddress.Loopback, 0);
            probe.Start();
            var port = ((IPEndPoint)probe.LocalEndpoint).Port;
            probe.Stop();
            Origin = $"http://localhost:{port}";
            _listener.Prefixes.Add(Origin + "/");
            _listener.Start();
            _ = ServeAsync();
        }

        private async Task ServeAsync()
        {
            HttpListenerContext context;
            try { context = await _listener.GetContextAsync(); }
            catch (Exception ex) when (ex is HttpListenerException or ObjectDisposedException) { return; }
            var body = Encoding.UTF8.GetBytes("# Workspace export");
            context.Response.ContentType = "text/markdown";
            context.Response.AddHeader("Content-Disposition", "attachment; filename=workspace.md");
            context.Response.ContentLength64 = body.Length;
            await context.Response.OutputStream.WriteAsync(body);
            context.Response.Close();
        }

        public void Dispose() => _listener.Close();
    }
}
