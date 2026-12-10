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

public sealed class PortalSessionCookieTests
{
    [Theory]
    [InlineData("password", true)]
    [InlineData("device-secret", true)]
    [InlineData("mfa", true)]
    [InlineData("device-key", false)]
    [InlineData("passkey", false)]
    [InlineData("mac-approval", false)]
    public async Task PasswordSessionsRemainUsableAndRetiredBiometricSessionsAreRejected(string method, bool accepted)
    {
        var options = new CookieAuthenticationOptions();
        PortalSessionCookie.Configure(options);
        var scheme = new AuthenticationScheme(CookieAuthenticationDefaults.AuthenticationScheme, null, typeof(CookieAuthenticationHandler));
        var principal = new ClaimsPrincipal(new ClaimsIdentity([new Claim("amr", method)], scheme.Name));
        var context = new CookieValidatePrincipalContext(new DefaultHttpContext(), scheme, options,
            new AuthenticationTicket(principal, new AuthenticationProperties(), scheme.Name));
        await options.Events.ValidatePrincipal(context);
        (context.Principal is not null).Should().Be(accepted);
    }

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
            await context.SignInAsync(CookieAuthenticationDefaults.AuthenticationScheme, principal);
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
        var setCookie = login.Headers.GetValues("Set-Cookie").Single();
        setCookie.Should().Contain("expires=", "the session must survive quitting and relaunching a Mac app");
        var expires = DateTimeOffset.Parse(setCookie.Split("expires=", 2)[1].Split(';', 2)[0], System.Globalization.CultureInfo.InvariantCulture);
        expires.Should().BeCloseTo(clock.Now + TimeSpan.FromHours(8), TimeSpan.FromSeconds(2));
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
