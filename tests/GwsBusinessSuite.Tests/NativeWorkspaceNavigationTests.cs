using FluentAssertions;

namespace GwsBusinessSuite.Tests;

public sealed class NativeWorkspaceNavigationTests
{
    private static readonly string RepoRoot = Path.GetFullPath(Path.Combine(AppContext.BaseDirectory, "../../../../.."));

    [Fact]
    public void OrdinaryNavigation_ShouldRemainNonBlocking()
    {
        var source = File.ReadAllText(Path.Combine(RepoRoot, "src/GwsBusinessSuite.App/MainPage.xaml.cs"));
        var navigating = Slice(source, "private void OnWorkspaceNavigating", "private async Task HandleNativeRequestAsync");

        navigating.Should().Contain("NavigationProgress.IsVisible = !LoadingOverlay.IsVisible;");
        navigating.Should().Contain("StartNavigationTimeout(blockOnTimeout: LoadingOverlay.IsVisible);");
        navigating.Should().NotContain("LoadingOverlay.IsVisible = true;");
    }

    [Fact]
    public void SlowOrdinaryNavigation_ShouldNotShowFullScreenFailure()
    {
        var source = File.ReadAllText(Path.Combine(RepoRoot, "src/GwsBusinessSuite.App/MainPage.xaml.cs"));
        var timeout = Slice(source, "private void StartNavigationTimeout", "private void StopNavigationTimeout");

        timeout.Should().Contain("if (blockOnTimeout)");
        timeout.Should().Contain("SlowNavigationNotice.IsVisible = true;");
    }

    [Fact]
    public void ProgressIndicator_ShouldNotCaptureInput()
    {
        var xaml = File.ReadAllText(Path.Combine(RepoRoot, "src/GwsBusinessSuite.App/MainPage.xaml"));
        var progress = Slice(xaml, "<BoxView x:Name=\"NavigationProgress\"", "/>");

        progress.Should().Contain("InputTransparent=\"True\"");
    }

    [Fact]
    public void ProvisionedMac_ShouldCheckNativeClaimBeforeReusingPersistentSession()
    {
        var source = File.ReadAllText(Path.Combine(RepoRoot, "src/GwsBusinessSuite.App/MainPage.xaml.cs"));
        var startup = Slice(source, "private async Task StartPasswordSignInAsync", "#if MACCATALYST\n    // A real incident");

        startup.Should().Contain("_session.HasNativeContentStudioAccessAsync()");
        startup.Should().Contain("hasLiveSession && (!deviceIsProvisioned || nativeAccess is not false)");

        var program = File.ReadAllText(Path.Combine(RepoRoot, "src/GwsBusinessSuite.Web/Program.cs"));
        var endpoint = Slice(program, "app.MapGet(\"/admin/api/native/session\"", "app.MapPost(\"/admin/api/native/quick-notes\"");
        endpoint.Should().Contain("X-GWS-Native");
        endpoint.Should().Contain("httpContext.User.HasClaim(\"amr\", \"device-secret\")");
        endpoint.Should().Contain(".RequireAuthorization()");

        // Signing out or hitting /admin/login mid-session must re-offer device login on provisioned
        // Macs instead of silently falling back to a password-only cookie without AI Studio.
        var navigated = Slice(source, "private async void OnWorkspaceNavigated", "private void StartNavigationTimeout");
        navigated.Should().Contain("ShouldPromptDeviceLoginOnLoginPage(")
            .And.Contain("TryDeviceLoginAsync(deviceSecret!)");

        // Saving the device secret in Configure Mac Access should sign in immediately rather than
        // forcing an extra relaunch.
        var configure = Slice(source, "private async void OnConfigureDeviceLoginClicked", "protected override void OnDisappearing");
        configure.Should().Contain("TryDeviceLoginAsync(trimmed)");

        // NativeSessionClient must treat expired/missing sessions as false (re-login), not null (offline).
        var client = File.ReadAllText(Path.Combine(RepoRoot, "src/GwsBusinessSuite.App/NativeSessionClient.cs"));
        var check = Slice(client, "HasNativeContentStudioAccessAsync", "GetOfflinePagesAsync");
        check.Should().Contain("if (error is SignInFirst or SessionExpired) return false;");

        // Main Mac WebView should identify itself with GWSBusinessSuite-Mac UA.
        var handler = File.ReadAllText(Path.Combine(RepoRoot, "src/GwsBusinessSuite.App/Platforms/MacCatalyst/StandaloneWorkspaceWebViewHandler.cs"));
        handler.Should().Contain("GWSBusinessSuite-Mac");

        // Registered Mac Touch ID / device keys automatically attest an already-authenticated
        // password/MFA session both on startup and right after login so Mac-only AI Studio unlocks
        // without requiring a manually pasted shared secret, and the toolbar exposes Mac Access.
        startup.Should().Contain("_touchIdLock.AttestMacAccessAsync()");
        navigated.Should().Contain("_touchIdLock.AttestMacAccessAsync(");
        configure.Should().Contain("Verify This Mac with Touch ID");
        program.Should().Contain("app.MapPost(\"/admin/api/native/device-attest/challenge\"")
            .And.Contain("app.MapPost(\"/admin/api/native/device-attest/verify\"")
            .And.Contain("\"DeviceKeyAttestation\"");
        var toolbar = File.ReadAllText(Path.Combine(RepoRoot, "src/GwsBusinessSuite.App/Platforms/MacCatalyst/MacWindowToolbar.cs"));
        Slice(toolbar, "AllowedItemIdentifiers", "DefaultItemIdentifiers").Should().Contain("DeviceLoginId");
        var appDelegate = File.ReadAllText(Path.Combine(RepoRoot, "src/GwsBusinessSuite.App/Platforms/MacCatalyst/AppDelegate.cs"));
        appDelegate.Should().Contain("Configure Mac Access").And.Contain("gwsConfigureDeviceLogin:");
    }

    [Fact]
    public void ContentStudioPages_ShouldLoadSeriesSequentiallyAndSurfaceSourceNotes()
    {
        var studio = File.ReadAllText(Path.Combine(RepoRoot, "src/GwsBusinessSuite.Web/Components/Pages/BusinessSuite/ContentStudio.razor"));
        studio.Should().NotContain("Task.WhenAll(RefreshDrafts(), RefreshSeriesAsync())",
            "both methods share one scoped DbContext and must not run concurrently");

        var draft = File.ReadAllText(Path.Combine(RepoRoot, "src/GwsBusinessSuite.Web/Components/Pages/BusinessSuite/ContentStudioDraft.razor"));
        draft.Should().Contain("CurrentDraft.SourceNotes");
        draft.Should().Contain("Sources and Verification");
        draft.Should().Contain("CurrentDraft.SeriesTitle");
    }

    private static string Slice(string source, string start, string end)
    {
        var startIndex = source.IndexOf(start, StringComparison.Ordinal);
        startIndex.Should().BeGreaterThanOrEqualTo(0);
        var endIndex = source.IndexOf(end, startIndex, StringComparison.Ordinal);
        endIndex.Should().BeGreaterThan(startIndex);
        return source[startIndex..endIndex];
    }
}
