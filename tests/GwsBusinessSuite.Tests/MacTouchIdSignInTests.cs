using FluentAssertions;
using GwsBusinessSuite.App;

namespace GwsBusinessSuite.Tests;

// The Mac app's Touch ID sign-in (18-12-26): Touch ID comes up by itself on the sign-in page when the
// session has expired, once per visit, and the key's sign-in carries the Mac-only tools.
public sealed class MacTouchIdSignInTests
{
    private const string Origin = "https://example.test";
    private static readonly string RepoRoot = Path.GetFullPath(Path.Combine(AppContext.BaseDirectory, "../../../../.."));

    [Theory]
    [InlineData(Origin + "/admin/login", true, false, true)]
    [InlineData(Origin + "/admin/login/?ReturnUrl=%2Fadmin%2Fcrm", true, false, true)]
    [InlineData(Origin + "/admin/login", false, false, false)]
    [InlineData(Origin + "/admin/login", true, true, false)]
    [InlineData(Origin + "/admin/login?error=touchid", true, false, false)]
    [InlineData(Origin + "/admin/login?error=device", true, false, false)]
    [InlineData(Origin + "/admin/crm", true, false, false)]
    [InlineData("https://elsewhere.test/admin/login", true, false, false)]
    [InlineData(null, true, false, false)]
    public void TouchIdComesUpOncePerVisitToThisServersSignInPage(string? url, bool setUp, bool prompted, bool expected) =>
        MacWorkspaceNavigation.ShouldPromptTouchIdOnLoginPage(Origin, url, setUp, prompted).Should().Be(expected);

    [Theory]
    [InlineData(Origin + "/admin/login?ReturnUrl=%2Fadmin%2Fcrm%3Ftab%3D2", "/admin/crm?tab=2")]
    [InlineData(Origin + "/admin/login?returnUrl=/admin/boards", "/admin/boards")]
    [InlineData(Origin + "/admin/login?ReturnUrl=%2F%2Fevil.test", null)]
    [InlineData(Origin + "/admin/login?ReturnUrl=https%3A%2F%2Fevil.test", null)]
    [InlineData(Origin + "/admin/login", null)]
    public void TouchIdSignInKeepsOnlyALocalReturnPath(string url, string? expected) =>
        MacWorkspaceNavigation.LoginReturnPath(url).Should().Be(expected);

    [Fact]
    public void MainPage_AsksForTouchIdOnTheSignInPage_BeforeTheDeviceSecret_AndNotAfterSigningOut()
    {
        var source = File.ReadAllText(Path.Combine(RepoRoot, "src/GwsBusinessSuite.App/MainPage.xaml.cs"));
        var navigated = source[source.IndexOf("private async void OnWorkspaceNavigated", StringComparison.Ordinal)..];
        var touchId = navigated.IndexOf("ShouldPromptTouchIdOnLoginPage(", StringComparison.Ordinal);
        touchId.Should().BePositive();
        touchId.Should().BeLessThan(navigated.IndexOf("ShouldPromptDeviceLoginOnLoginPage(", StringComparison.Ordinal));

        var signOut = source[source.IndexOf("internal void SignOutWorkspace()", StringComparison.Ordinal)..];
        signOut[..signOut.IndexOf("/auth/logout", StringComparison.Ordinal)].Should().Contain("_promptedTouchIdOnCurrentLogin = true;");
        source.Should().Contain("if (action == \"signin\")");
    }

    [Fact]
    public void MacKeySignIn_CarriesTheMacOnlyTools_AndOnlyForTheOwner()
    {
        var program = File.ReadAllText(Path.Combine(RepoRoot, "src/GwsBusinessSuite.Web/Program.cs"));
        var webLogin = program[program.IndexOf("app.MapGet(\"/auth/touchid/web-login\"", StringComparison.Ordinal)..];
        webLogin[..webLogin.IndexOf(".AllowAnonymous()", StringComparison.Ordinal)]
            .Should().Contain("\"device\", \"device-secret\"", "the key proves this Mac, like the device attestation");

        var complete = program[program.IndexOf("async Task<string?> CompleteBiometricSignInAsync", StringComparison.Ordinal)..];
        complete[..complete.IndexOf("SignInPortalAsync(", StringComparison.Ordinal)]
            .Should().Contain("BiometricSignIn.IsAllowed(username, owner)");
    }
}
