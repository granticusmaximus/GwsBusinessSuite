using System.Net;
using System.Security.Claims;
using FluentAssertions;
using GwsBusinessSuite.Web.Services;
using Microsoft.AspNetCore.Authentication;
using Microsoft.AspNetCore.Authentication.Cookies;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Hosting.Server;
using Microsoft.AspNetCore.Hosting.Server.Features;
using Microsoft.AspNetCore.Http;
using Microsoft.Extensions.DependencyInjection;

namespace GwsBusinessSuite.Tests;

// 05-11-26: the Mac app asked for Touch ID on every launch because its session cookie died with the
// app. Only that sign-in now outlives the app; every browser sign-in still ends with the browser.
public sealed class PortalSessionCookieTests
{
    [Fact]
    public void TheMacAppsTouchIdSignIn_ShouldOutliveTheApp() =>
        PortalSessionCookie.PropertiesFor("device-key").IsPersistent.Should().BeTrue();

    [Theory]
    [InlineData("mfa")]
    [InlineData("passkey")]
    [InlineData("mac-approval")]
    [InlineData("device-secret")]
    [InlineData("dev-bypass")]
    public void EveryOtherSignIn_ShouldEndWithTheBrowser(string amr) =>
        PortalSessionCookie.PropertiesFor(amr).IsPersistent.Should().BeFalse();

    [Fact]
    public void ThePersistentSession_ShouldKeepTheCookiesFixedLifetime() =>
        PortalSessionCookie.PropertiesFor("device-key").ExpiresUtc.Should().BeNull("the cookie's 8-hour ExpireTimeSpan sets it, unrenewed");

    [Fact]
    public async Task AdminCookie_ShouldExpireEightHoursAfterSignInDespiteActivity()
    {
        var clock = new ManualClock();
        var builder = WebApplication.CreateBuilder();
        builder.WebHost.UseUrls("http://127.0.0.1:0");
        builder.Services.AddAuthentication(CookieAuthenticationDefaults.AuthenticationScheme)
            .AddCookie(options =>
            {
                PortalSessionCookie.Configure(options);
                options.TimeProvider = clock;
            });
        builder.Services.AddAuthorization();
        await using var app = builder.Build();
        app.UseAuthentication();
        app.UseAuthorization();
        app.MapGet("/signin", async (HttpContext context) =>
        {
            var principal = new ClaimsPrincipal(new ClaimsIdentity(
                [new Claim(ClaimTypes.Name, "test-user")], CookieAuthenticationDefaults.AuthenticationScheme));
            await context.SignInAsync(CookieAuthenticationDefaults.AuthenticationScheme, principal,
                PortalSessionCookie.PropertiesFor("mfa"));
        });
        app.MapGet("/protected", () => "ok").RequireAuthorization();
        await app.StartAsync();

        var address = app.Services.GetRequiredService<IServer>().Features.Get<IServerAddressesFeature>()!.Addresses.Single();
        using var client = new HttpClient(new HttpClientHandler { AllowAutoRedirect = false, UseCookies = false })
        {
            BaseAddress = new Uri(address)
        };
        var login = await client.GetAsync("/signin");
        login.StatusCode.Should().Be(HttpStatusCode.OK);
        var cookie = login.Headers.GetValues("Set-Cookie").Single().Split(';', 2)[0];
        client.DefaultRequestHeaders.Add("Cookie", cookie);

        clock.Now += TimeSpan.FromHours(7);
        var active = await client.GetAsync("/protected");
        active.StatusCode.Should().Be(HttpStatusCode.OK);
        active.Headers.Contains("Set-Cookie").Should().BeFalse("activity must not renew the session");

        clock.Now += TimeSpan.FromHours(1) + TimeSpan.FromSeconds(1);
        var expired = await client.GetAsync("/protected");
        expired.StatusCode.Should().Be(HttpStatusCode.Redirect);
        expired.Headers.Location!.AbsolutePath.Should().Be("/admin/login");
    }

    private sealed class ManualClock : TimeProvider
    {
        public DateTimeOffset Now { get; set; } = DateTimeOffset.UtcNow;
        public override DateTimeOffset GetUtcNow() => Now;
    }
}
