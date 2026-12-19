using FluentAssertions;
using Microsoft.Playwright;

namespace GwsBusinessSuite.Tests;

// The sign-in page's Touch ID / Face ID button (18-12-26): shown only where it can work, signs in with
// a passkey on this device, and leaves the password form as the fallback. The server is stubbed.
[Collection("Playwright")]
public sealed class BiometricLoginBrowserTests(PlaywrightBrowserFixture fixture)
{
    private static readonly string Scripts = Path.GetFullPath(Path.Combine(AppContext.BaseDirectory, "../../../../../src/GwsBusinessSuite.Web/wwwroot/js"));
    private const string MacSafari = "Mozilla/5.0 (Macintosh; Intel Mac OS X 10_15_7) AppleWebKit/605.1.15 (KHTML, like Gecko) Version/18.0 Safari/605.1.15";
    private const string MacApp = "Mozilla/5.0 (Macintosh; Intel Mac OS X 10_15_7) AppleWebKit/605.1.15 (KHTML, like Gecko)";
    private readonly List<string> _logins = [];

    [Fact]
    public async Task ADeviceWithoutBiometrics_ShowsOnlyThePasswordForm()
    {
        await using var page = await OpenAsync(MacSafari, platformAuthenticator: false);
        await page.WaitForTimeoutAsync(200);
        (await page.IsHiddenAsync("#gws-biometric")).Should().BeTrue();
        (await page.IsHiddenAsync("#gws-biometric-divider")).Should().BeTrue();
    }

    [Fact]
    public async Task TheMacApp_OffersItsOwnTouchId()
    {
        await using var page = await OpenAsync(MacApp, platformAuthenticator: false);
        await page.WaitForSelectorAsync("#gws-biometric-app", new() { State = WaitForSelectorState.Visible });
        (await page.IsHiddenAsync("#gws-biometric-here")).Should().BeTrue();
        (await page.GetAttributeAsync("#gws-biometric-app", "href")).Should().Be("gws-native://signin");
    }

    [Fact]
    public async Task ABrowserWithTouchId_SignsInWithAPasskey_AndGoesWhereSignInWasHeaded()
    {
        await using var page = await OpenAsync(MacSafari, platformAuthenticator: true);
        await page.WaitForSelectorAsync("#gws-biometric-here", new() { State = WaitForSelectorState.Visible });
        (await page.InnerTextAsync("#gws-biometric-here")).Should().Contain("Touch ID");
        (await page.IsVisibleAsync("#gws-login-username")).Should().BeTrue("the password form stays as the fallback");

        var arrived = page.WaitForURLAsync("**/admin/crm");
        await page.ClickAsync("#gws-biometric-here");
        await arrived;
        _logins.Should().ContainSingle().Which.Should().Contain("\"ceremonyId\":\"c1\"").And.Contain("\"returnUrl\":\"/admin/crm\"");
    }

    [Fact]
    public async Task ARefusedSignIn_SaysSo_AndLeavesThePasswordForm()
    {
        await using var page = await OpenAsync(MacSafari, platformAuthenticator: true, refuse: true);
        await page.WaitForSelectorAsync("#gws-biometric-here", new() { State = WaitForSelectorState.Visible });
        await page.ClickAsync("#gws-biometric-here");
        await page.WaitForFunctionAsync("() => document.getElementById('gws-biometric').dataset.state === 'error'");
        (await page.InnerTextAsync("#gws-biometric-status")).Should().Contain("use your password");
        (await page.IsEnabledAsync("#gws-biometric-here")).Should().BeTrue();
    }

    private async Task<IPage> OpenAsync(string userAgent, bool platformAuthenticator, bool refuse = false)
    {
        var page = await fixture.Browser.NewPageAsync(new BrowserNewPageOptions { UserAgent = userAgent });
        await page.AddInitScriptAsync($$"""
            (() => {
                const buf = () => new Uint8Array([1, 2, 3]).buffer;
                Object.defineProperty(window, 'PublicKeyCredential', { configurable: true, value: { isUserVerifyingPlatformAuthenticatorAvailable: async () => {{(platformAuthenticator ? "true" : "false")}} } });
                Object.defineProperty(navigator, 'credentials', { value: { get: async () => ({
                    id: 'k', rawId: buf(), type: 'public-key',
                    response: { authenticatorData: buf(), clientDataJSON: buf(), signature: buf(), userHandle: buf() },
                    getClientExtensionResults: () => ({})
                }) } });
            })();
            """);
        await page.RouteAsync("http://localhost/admin/login", route => route.FulfillAsync(new()
        {
            Status = 200, ContentType = "text/html",
            Body = """
                <!DOCTYPE html><html><head><base href="/" /></head><body>
                <section id="gws-biometric" data-state="idle" data-return-url="/admin/crm" hidden>
                  <button type="button" id="gws-biometric-here" hidden><span id="gws-biometric-label">Sign in with Touch ID</span></button>
                  <a id="gws-biometric-app" href="gws-native://signin" hidden>Sign in with Touch ID</a>
                  <div id="gws-biometric-status"></div>
                </section>
                <div id="gws-biometric-divider" hidden></div>
                <form method="post" action="auth/login"><input id="gws-login-username" name="username" /></form>
                <script type="module" src="js/biometric-login.js?v=1"></script>
                </body></html>
                """
        }));
        foreach (var script in new[] { "biometric-login.js", "sentinel-passkey.js" })
        {
            var source = await File.ReadAllTextAsync(Path.Combine(Scripts, script));
            await page.RouteAsync($"http://localhost/js/{script}*", route => route.FulfillAsync(new() { Status = 200, ContentType = "application/javascript", Body = source }));
        }
        await page.RouteAsync("http://localhost/auth/passkey/options", route => route.FulfillAsync(new()
        {
            Status = 200, ContentType = "application/json",
            Body = """{"ceremonyId":"c1","options":"{\"challenge\":\"AQID\",\"allowCredentials\":[]}"}"""
        }));
        await page.RouteAsync("http://localhost/auth/passkey/login", route =>
        {
            _logins.Add(route.Request.PostData ?? string.Empty);
            return route.FulfillAsync(refuse
                ? new() { Status = 401, ContentType = "application/json", Body = """{"error":"Touch ID / Face ID sign-in didn't work - use your password instead."}""" }
                : new() { Status = 200, ContentType = "application/json", Body = """{"redirect":"/admin/crm"}""" });
        });
        await page.RouteAsync("http://localhost/admin/crm", route => route.FulfillAsync(new() { Status = 200, ContentType = "text/html", Body = "<!DOCTYPE html><p>signed in</p>" }));
        await page.GotoAsync("http://localhost/admin/login");
        return page;
    }
}
