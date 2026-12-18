#if MACCATALYST
using Foundation;
using WebKit;
#elif WINDOWS
using System.Diagnostics;
#endif

namespace GwsBusinessSuite.App;

public partial class MainPage : ContentPage
{
    // TEMPORARY diagnostic - remove once the page-editor loading investigation is done.
    // App Sandbox blocks writes to a literal /tmp path, so this uses the app's own sandboxed
    // container instead (visible from Terminal via DebugLogPath).
    private static readonly string DebugLogPath =
        Path.Combine(FileSystem.Current.AppDataDirectory, "gws-mainpage-debug.log");

    private static void DebugLog(string message)
    {
        try
        {
            File.AppendAllText(DebugLogPath, $"{DateTime.Now:HH:mm:ss.fff} {message}{Environment.NewLine}");
        }
        catch (Exception ex)
        {
            try { File.AppendAllText(DebugLogPath, $"DebugLog FAILED: {ex}{Environment.NewLine}"); } catch { }
        }
    }

    private static readonly TimeSpan NavigationTimeout = TimeSpan.FromSeconds(20);

    private readonly DeviceSecretStore _deviceSecretStore;
    private readonly NativeAppAuthService _nativeAppAuthService;
    private bool _connectivitySubscribed;
    private bool _wasOffline;
    private bool _startedLoading;
    internal MacWorkspaceKind? WorkspaceKind { get; set; }
    internal bool IsSentinelWindow => WorkspaceKind == MacWorkspaceKind.Sentinel;
    internal bool IsWorkspaceWindow => WorkspaceKind is not null;
    // The page or database the Sentinel window opens on (from gws-native://sentinel-window?page=...).
    internal string? SentinelWindowQuery { get; set; }
    internal string? RestoredWorkspaceLocation { get; set; }

    // A page another workspace app asked this one to open (12-12-26). Opened at once when the
    // workspace is running, else kept for the window about to be built.
    private static string? _pendingLaunchPath;

    internal static string? TakeLaunchPath() => Interlocked.Exchange(ref _pendingLaunchPath, null);

    internal static void OpenLaunchPath(string path) => MainThread.BeginInvokeOnMainThread(() =>
    {
        var page = Microsoft.Maui.Controls.Application.Current?.Windows.Select(window => window.Page)
            .OfType<MainPage>().FirstOrDefault(p => p.IsWorkspaceWindow);
        if (page is { _startedLoading: true }) page.WorkspaceView.Source = AppEndpoints.BaseUrl + path;
        else if (page is not null) page.RestoredWorkspaceLocation = AppEndpoints.BaseUrl + path;
        else _pendingLaunchPath = path;
    });
    private string WorkspaceStartUrl => WorkspaceKind is { } kind
        ? MacWorkspaceNavigation.StartUrl(AppEndpoints.BaseUrl, kind, RestoredWorkspaceLocation, SentinelWindowQuery)
        : AppEndpoints.StartUrl;
    private CancellationTokenSource? _navigationTimeoutCts;
#if MACCATALYST
    private bool _nativeOverwatchCompatibilityReloaded;
    private WKWebView? _workspaceChromeConfiguredView;
    private bool _promptedDeviceLoginOnCurrentLogin;
    private bool _attemptedDeviceAttestOnSession;
    private bool _deviceLoginInFlight;
    // Touch ID sign-in: asked once per visit to the sign-in page (and not after signing out).
    private bool _promptedTouchIdOnCurrentLogin;
    // Set on the sign-in page: the next workspace page is right after a sign-in.
    private bool _cameFromSignInPage;
#endif

    private readonly CameraWatcher _cameraWatcher;

    private readonly TouchIdLockService _touchIdLock;
#if MACCATALYST
    private readonly TouchIdKeyStore _touchIdKeys;
#endif
    private readonly NativeSessionClient _session;

    public MainPage(DeviceSecretStore deviceSecretStore, NativeAppAuthService nativeAppAuthService, CameraWatcher cameraWatcher,
        TouchIdLockService touchIdLock, TouchIdKeyStore touchIdKeys, NativeSessionClient session)
    {
        _session = session;
        _touchIdLock = touchIdLock;
#if MACCATALYST
        _touchIdKeys = touchIdKeys;
#else
        _ = touchIdKeys;
#endif
        InitializeComponent();
        _deviceSecretStore = deviceSecretStore;
        _nativeAppAuthService = nativeAppAuthService;
        _cameraWatcher = cameraWatcher;
#if MACCATALYST
        WorkspaceView.HandlerChanged += OnWorkspaceViewHandlerChanged;
        OnWorkspaceViewHandlerChanged(WorkspaceView, EventArgs.Empty);
#endif
    }

#if MACCATALYST
    internal void EvaluateWorkspaceScript(string script) => _ = WorkspaceView.EvaluateJavaScriptAsync(script);
    internal void ReloadCurrentWorkspace()
    {
        if (CurrentWorkspaceLocation is null) ReloadWorkspace();
        else OnReloadClicked(this, EventArgs.Empty);
    }

    internal void SignOutWorkspace()
    {
        _attemptedDeviceAttestOnSession = false;
        // Signing out on purpose: no Touch ID sheet on the sign-in page that follows.
        _promptedTouchIdOnCurrentLogin = true;
        BeginBlockingNavigation();
        WorkspaceView.Source = AppEndpoints.BaseUrl + "/auth/logout";
    }

    internal string? CurrentWorkspaceLocation => (WorkspaceView.Handler?.PlatformView as WKWebView)?.Url?.AbsoluteString;

    private void OnWorkspaceViewHandlerChanged(object? sender, EventArgs e)
    {
        if (WorkspaceView.Handler?.PlatformView is WKWebView webView)
        {
            MacWebViewCompatibility.Configure(webView);
            if (IsWorkspaceWindow && !ReferenceEquals(_workspaceChromeConfiguredView, webView))
            {
                if (webView.NavigationDelegate is TrustedDownloadNavigationDelegate navigation)
                    navigation.WorkspacePage = new WeakReference<MainPage>(this);
                var standalone = App.StandaloneKind is { } kind
                    ? $"\nwindow.__gwsStandaloneWorkspace = '{MacWorkspaceNavigation.Key(kind)}';"
                    : "";
                webView.Configuration.UserContentController.AddUserScript(new WKUserScript(
                    new NSString("window.__gwsMacNativeChrome = false;" + standalone),
                    WKUserScriptInjectionTime.AtDocumentStart, true));
                _workspaceChromeConfiguredView = webView;
            }
        }
    }
#endif

    protected override async void OnAppearing()
    {
        base.OnAppearing();
        if (IsSentinelWindow) DebugLog("Sentinel window: OnAppearing");
#if MACCATALYST
        OnWorkspaceViewHandlerChanged(WorkspaceView, EventArgs.Empty);
#endif
        if (!_connectivitySubscribed)
        {
            Connectivity.Current.ConnectivityChanged += OnConnectivityChanged;
            _connectivitySubscribed = true;
        }

        UpdateConnectivity(Connectivity.Current.NetworkAccess);

#if MACCATALYST
        // Route the Mac window's native titlebar buttons to this page's own handlers while it is
        // the visible tab. Cleared in OnDisappearing so Reload is a no-op while the SentinelGPT
        // tab is showing instead of silently reloading a WebView the user can no longer see.
        if (!IsWorkspaceWindow)
        {
            MacToolbarActions.Reload = () => OnReloadClicked(this, EventArgs.Empty);
            MacToolbarActions.EvaluateScript = script => _ = WorkspaceView.EvaluateJavaScriptAsync(script);
            MacToolbarActions.ConfigureDeviceLogin = () => OnConfigureDeviceLoginClicked(this, EventArgs.Empty);
            MacToolbarActions.SyncSelectedTab?.Invoke("MainPage");
        }
#endif

        // Another tab (e.g. Notes after saving) asked to open a page here.
        if (!IsWorkspaceWindow && _startedLoading && WorkspaceNavigation.TakePending() is { } pendingUrl)
        {
            WorkspaceView.Source = pendingUrl;
        }

        // Only attempt device login once per launch - re-appearing (e.g. returning from another
        // Shell tab) must never re-show the sign-in prompt over an already-loading/loaded WebView.
        if (!_startedLoading)
        {
            _startedLoading = true;
            await StartWorkspaceAsync();
#if MACCATALYST
            // Overwatch camera watch runs on this Mac's own Ollama, using the Workspace session.
            if (!IsWorkspaceWindow) _cameraWatcher.Start();
#elif WINDOWS
            if (!IsWorkspaceWindow) _ = CheckForWindowsUpdateOnLaunchAsync();
#endif
        }
    }

#if MACCATALYST
    // A secondary Mac scene doesn't reliably raise OnAppearing, which left the Sentinel window
    // blank. The window starts the load itself; _startedLoading keeps it to once.
    internal void StartWorkspaceWindow()
    {
        if (!IsWorkspaceWindow || _startedLoading) return;
        _startedLoading = true;
        OnWorkspaceViewHandlerChanged(WorkspaceView, EventArgs.Empty);
        DebugLog("Sentinel window: started by window");
        if (!_connectivitySubscribed)
        {
            Connectivity.Current.ConnectivityChanged += OnConnectivityChanged;
            _connectivitySubscribed = true;
        }
        _ = StartWorkspaceAsync();
    }

    // The window is closing: a closed window doesn't always raise OnDisappearing, so drop the
    // app-wide subscriptions here or the page lives on, reacting to network changes.
    internal void StopWorkspaceWindow()
    {
        if (_connectivitySubscribed)
        {
            Connectivity.Current.ConnectivityChanged -= OnConnectivityChanged;
            _connectivitySubscribed = false;
        }
        _navigationTimeoutCts?.Cancel();
        if (ReferenceEquals(MacToolbarActions.ActiveSentinelWindow, this)) MacToolbarActions.ActiveSentinelWindow = null;
        DebugLog("Sentinel window: closed");
    }
#endif

    private async Task StartWorkspaceAsync()
    {
#if MACCATALYST
        if (IsWorkspaceWindow)
        {
            DebugLog($"Workspace window: loading {WorkspaceStartUrl} handler={(WorkspaceView.Handler is not null)}");
            BeginBlockingNavigation();
            if (App.StandaloneKind is not null) await StartPasswordSignInAsync();
            else WorkspaceView.Source = WorkspaceStartUrl;
            return;
        }
        await ClearStaleWebViewCacheAsync();
#endif
        await StartPasswordSignInAsync();
    }

    // The device-secret sign-in when there is one, otherwise the sign-in page in the web view.
    private async Task StartPasswordSignInAsync()
    {
#if MACCATALYST
        var deviceSecret = await _deviceSecretStore.GetAsync();
        // A session kept from the last launch (the cookie lasts 8 hours) signs the web view in
        // already. When this Mac has a registered device key or shared secret, verify that the
        // cookie carries Content Studio's native-only claim and upgrade it automatically if not.
        var hasLiveSession = await HasLiveSessionCookieAsync();
        var isProvisioned = !string.IsNullOrWhiteSpace(deviceSecret);
        var hasMacKey = _touchIdLock.IsSetUp;
        var hasNativeProof = isProvisioned || hasMacKey;
        var nativeAccess = hasLiveSession && hasNativeProof
            ? await _session.HasNativeContentStudioAccessAsync()
            : null;
        DebugLog($"StartPasswordSignInAsync: hasLiveSession={hasLiveSession} provisioned={isProvisioned} macKey={hasMacKey} nativeAccess={nativeAccess?.ToString() ?? "null"}");
        if (ShouldReuseSession(hasLiveSession, hasNativeProof, nativeAccess))
        {
            WorkspaceView.Source = WorkspaceStartUrl;
            return;
        }
        if (hasLiveSession && hasMacKey && nativeAccess == false)
        {
            _attemptedDeviceAttestOnSession = true;
            var (attestUrl, attestError) = await _touchIdLock.AttestMacAccessAsync();
            DebugLog($"Mac device attestation (startup): ok={attestUrl is not null} error={attestError ?? "none"}");
            if (attestUrl is not null)
            {
                WorkspaceView.Source = attestUrl;
                return;
            }
        }
        if (isProvisioned && await TryDeviceLoginAsync(deviceSecret!) is { } signInUrl)
        {
            WorkspaceView.Source = signInUrl;
            return;
        }
        if (isProvisioned) _promptedDeviceLoginOnCurrentLogin = true;
#else
        await Task.CompletedTask;
#endif
        // No device secret configured, device login failed/was cancelled, or a non-MacCatalyst
        // platform: load the WebView and let the user sign in with their password.
        WorkspaceView.Source = WorkspaceStartUrl;
    }

    internal static bool ShouldReuseSession(bool hasLiveSession, bool deviceIsProvisioned, bool? nativeAccess) =>
        hasLiveSession && (!deviceIsProvisioned || nativeAccess is not false);

    // After signing out (or when the 8-hour cookie expires mid-session), the WebView lands on
    // /admin/login. On a provisioned Mac, offer device-secret sign-in once per login visit so
    // re-signing in restores the amr=device-secret claim (and AI Studio) instead of dropping
    // back to a browser-only password session.
    internal static bool ShouldPromptDeviceLoginOnLoginPage(string? url, bool deviceIsProvisioned, bool alreadyPrompted) =>
        deviceIsProvisioned
        && !alreadyPrompted
        && Uri.TryCreate(url, UriKind.Absolute, out var uri)
        && AppEndpoints.IsTrusted(uri)
        && uri.AbsolutePath.TrimEnd('/').Equals("/admin/login", StringComparison.OrdinalIgnoreCase)
        && !uri.Query.Contains("error=device", StringComparison.OrdinalIgnoreCase);

#if MACCATALYST
    // A real incident: WKWebsiteDataStore.DefaultDataStore's on-disk cache kept serving a
    // pre-fix response for Overwatch (wrong CSP header) indefinitely - the cache lives in
    // this app's sandbox container, not process memory, so a full quit/relaunch (which the user
    // tried first) does nothing to it, unlike a normal browser tab's cache. Only cache-type data
    // is cleared here - cookies (the login session) and local storage (e.g. the coverage
    // banner's own dismiss preference) are deliberately left alone.
    private static Task ClearStaleWebViewCacheAsync()
    {
        var cacheTypes = new NSSet<NSString>(new NSString[]
        {
            WKWebsiteDataType.DiskCache,
            WKWebsiteDataType.MemoryCache,
            WKWebsiteDataType.OfflineWebApplicationCache,
            WKWebsiteDataType.FetchCache,
            WKWebsiteDataType.ServiceWorkerRegistrations
        });
        return WKWebsiteDataStore.DefaultDataStore.RemoveDataOfTypesAsync(cacheTypes, NSDate.DistantPast);
    }

    // The staff sign-in cookie (ASP.NET's default name, possibly chunked) for this server, unexpired.
    private static async Task<bool> HasLiveSessionCookieAsync()
    {
        if (!Uri.TryCreate(AppEndpoints.BaseUrl, UriKind.Absolute, out var baseUri)) return false;
        var cookies = await WKWebsiteDataStore.DefaultDataStore.HttpCookieStore.GetAllCookiesAsync();
        var now = DateTime.UtcNow;
        return cookies.Any(c =>
            c.Name.StartsWith(".AspNetCore.Cookies", StringComparison.Ordinal)
            && baseUri.Host.EndsWith(c.Domain.TrimStart('.'), StringComparison.OrdinalIgnoreCase)
            && c.ExpiresDate is { } expires && ((DateTime)expires).ToUniversalTime() > now);
    }

    // Native prompts, not custom XAML - kept intentionally minimal since this is opt-in,
    // single-device tooling, not a polished multi-user login screen. Note DisplayPromptAsync has
    // no masked/secure-entry mode, so the password is briefly visible in the OS alert - an
    // accepted tradeoff for a local, physically-trusted machine, not something to build a custom
    // masked-entry page to avoid.
    // Returns the address to open in the web view (it signs the web view in), or null to fall back
    // to the normal sign-in page.
    private async Task<string?> TryDeviceLoginAsync(string deviceSecret)
    {
        var username = await DisplayPromptAsync("Sign In", "Username", accept: "Next", cancel: "Use browser login instead");
        if (string.IsNullOrWhiteSpace(username)) return null;

        var password = await DisplayPromptAsync("Sign In", $"Password for {username}", accept: "Sign In", cancel: "Cancel");
        if (string.IsNullOrWhiteSpace(password)) return null;

        var result = await _nativeAppAuthService.LoginAsync(deviceSecret, username, password);
        if (!result.Succeeded)
        {
            await DisplayAlertAsync("Sign In Failed", result.ErrorMessage ?? "Could not sign in.", "OK");
            return null;
        }
        DebugLog($"Device sign-in: handoff={result.WebSignInUrl is not null}");
        return result.WebSignInUrl ?? WorkspaceStartUrl;
    }
#endif

    internal void ConfigureDeviceLogin() => OnConfigureDeviceLoginClicked(this, EventArgs.Empty);

    private async void OnConfigureDeviceLoginClicked(object? sender, EventArgs e)
    {
        var existing = await _deviceSecretStore.GetAsync();
#if MACCATALYST
        const string TouchIdOption = "Verify This Mac with Touch ID (Recommended)";
        const string SecretOption = "Configure Server Device Secret…";
        var choice = await DisplayActionSheetAsync(
            "Configure Mac Access (AI Studio)",
            "Cancel",
            null,
            TouchIdOption,
            SecretOption);
        if (choice is null || choice == "Cancel") return;

        if (choice == TouchIdOption)
        {
            if (!_touchIdLock.IsSetUp)
            {
                var (enrollOk, enrollMsg) = await _touchIdLock.EnrollAsync();
                if (!enrollOk && enrollMsg.Contains("Confirm", StringComparison.OrdinalIgnoreCase))
                {
                    if (await ConfirmItsYouAsync() is { } confirmError)
                    {
                        await DisplayAlertAsync("Mac Access", confirmError, "OK");
                        return;
                    }
                    (enrollOk, enrollMsg) = await _touchIdLock.EnrollAsync();
                }
                if (!enrollOk)
                {
                    await DisplayAlertAsync("Mac Access", enrollMsg, "OK");
                    return;
                }
            }

            var (attestUrl, attestError) = await _touchIdLock.AttestMacAccessAsync();
            if (attestUrl is null && attestError is not null && attestError.Contains("registered", StringComparison.OrdinalIgnoreCase))
            {
                if (await ConfirmItsYouAsync() is { } confirmError)
                {
                    await DisplayAlertAsync("Mac Access", confirmError, "OK");
                    return;
                }
                var (reEnrollOk, reEnrollMsg) = await _touchIdLock.EnrollAsync();
                if (!reEnrollOk)
                {
                    await DisplayAlertAsync("Mac Access", reEnrollMsg, "OK");
                    return;
                }
                (attestUrl, attestError) = await _touchIdLock.AttestMacAccessAsync();
            }

            if (attestUrl is not null)
            {
                _attemptedDeviceAttestOnSession = true;
                BeginBlockingNavigation();
                WorkspaceView.Source = attestUrl;
                return;
            }

            await DisplayAlertAsync("Mac Access", attestError ?? "Could not verify this Mac. Make sure you are signed in first.", "OK");
            return;
        }
#endif
        var status = string.IsNullOrWhiteSpace(existing) ? "Not configured on this Mac yet." : "Currently configured on this Mac.";
        var secret = await DisplayPromptAsync(
            "Configure Mac Access",
            $"{status} Enter the device secret configured on the server (NATIVE_APP_DEVICE_SECRET) to enable Mac-only tools like AI Studio. Leave blank and confirm to remove a previously saved secret.");
        if (secret is null) return;

        if (string.IsNullOrWhiteSpace(secret))
        {
            _deviceSecretStore.Remove();
            await DisplayAlertAsync("Mac Access", "Server device secret removed for this app.", "OK");
            return;
        }

        var trimmed = secret.Trim();
        await _deviceSecretStore.SetAsync(trimmed);
#if MACCATALYST
        if (!IsWorkspaceWindow && !_deviceLoginInFlight)
        {
            _deviceLoginInFlight = true;
            try
            {
                if (await TryDeviceLoginAsync(trimmed) is { } signInUrl)
                {
                    _promptedDeviceLoginOnCurrentLogin = false;
                    BeginBlockingNavigation();
                    WorkspaceView.Source = signInUrl;
                    return;
                }
            }
            finally
            {
                _deviceLoginInFlight = false;
            }
        }
#endif
        await DisplayAlertAsync("Mac Access", "Saved. Sign out and sign back in (or relaunch the app) to enable Mac-only tools.", "OK");
    }

    protected override void OnDisappearing()
    {
        if (_connectivitySubscribed)
        {
            Connectivity.Current.ConnectivityChanged -= OnConnectivityChanged;
            _connectivitySubscribed = false;
        }

#if MACCATALYST
        if (!IsWorkspaceWindow)
        {
            MacToolbarActions.Reload = null;
            MacToolbarActions.EvaluateScript = null;
            MacToolbarActions.ConfigureDeviceLogin = null;
        }
#endif

        base.OnDisappearing();
    }

    protected override bool OnBackButtonPressed()
    {
        if (!WorkspaceView.CanGoBack) return base.OnBackButtonPressed();

        WorkspaceView.GoBack();
        return true;
    }

    private void OnConnectivityChanged(object? sender, ConnectivityChangedEventArgs args) =>
        MainThread.BeginInvokeOnMainThread(() => UpdateConnectivity(args.NetworkAccess));

    private void UpdateConnectivity(NetworkAccess access)
    {
        var offline = access != NetworkAccess.Internet;
        if (offline)
        {
            _wasOffline = true;
            ShowUnavailable("You are offline. Sentinel will reconnect when internet access returns.");
            return;
        }

        if (!_wasOffline) return;

        _wasOffline = false;
        ReloadWorkspace();
    }

    private void OnWorkspaceNavigating(object? sender, WebNavigatingEventArgs args)
    {
        DebugLog($"OnWorkspaceNavigating url={args.Url}");
        // The suite can open a Sentinel workspace window from a link.
        if (Uri.TryCreate(args.Url, UriKind.Absolute, out var nativeUri) && nativeUri.Scheme == "gws-native")
        {
            args.Cancel = true;
            _ = HandleNativeRequestAsync(nativeUri.Host, nativeUri.Query);
            return;
        }
#if MACCATALYST || WINDOWS
        if (App.StandaloneKind is { } standalone && Uri.TryCreate(args.Url, UriKind.Absolute, out var standaloneUri))
        {
            var destination = MacWorkspaceNavigation.ClassifyStandalone(AppEndpoints.BaseUrl, standalone, standaloneUri);
            if (destination != StandaloneNavigationDestination.Allow)
            {
                args.Cancel = true;
                HandleStandaloneDestination(destination, standaloneUri);
                return;
            }
        }
        else if (IsSentinelWindow && Uri.TryCreate(args.Url, UriKind.Absolute, out var sentinelUri)
            && AppEndpoints.IsTrusted(sentinelUri))
        {
            var destination = SentinelWindowNavigation.Classify(sentinelUri);
            if (destination == SentinelWindowDestination.Workspace)
            {
                args.Cancel = true;
                WorkspaceView.Source = SentinelWindowNavigation.WindowUrl(AppEndpoints.BaseUrl,
                    string.IsNullOrEmpty(sentinelUri.Query) ? SentinelWindowQuery : sentinelUri.Query) + sentinelUri.Fragment;
                return;
            }
            if (destination == SentinelWindowDestination.External)
            {
                args.Cancel = true;
                _ = Launcher.Default.OpenAsync(sentinelUri);
                return;
            }
        }
#endif
        SlowNavigationNotice.IsVisible = false;
        NavigationProgress.IsVisible = !LoadingOverlay.IsVisible;
        if (!Uri.TryCreate(args.Url, UriKind.Absolute, out var uri) || AppEndpoints.IsTrusted(uri))
        {
            StartNavigationTimeout(blockOnTimeout: LoadingOverlay.IsVisible);
            return;
        }

        DebugLog($"OnWorkspaceNavigating: untrusted, cancelling and opening externally url={args.Url}");
        args.Cancel = true;
        NavigationProgress.IsVisible = false;
        SlowNavigationNotice.IsVisible = false;
        LoadingOverlay.IsVisible = false;
        _ = Launcher.Default.OpenAsync(uri);
    }

#if MACCATALYST || WINDOWS
    // A page of another workspace opens in that workspace's app (12-12-26); any other page, or a
    // workspace app that isn't installed, asks to open it in the suite.
    private async Task OpenElsewhereAsync(MacWorkspaceKind kind, Uri uri)
    {
        if (MacWorkspaceNavigation.OwnerOf(AppEndpoints.BaseUrl, uri, kind) is { } other)
        {
            try
            {
                if (await Launcher.Default.TryOpenAsync(new Uri(MacWorkspaceNavigation.LaunchUrl(other, uri.PathAndQuery)))) return;
            }
            catch (Exception ex) when (ex is UriFormatException or InvalidOperationException or FeatureNotSupportedException
                or System.Runtime.InteropServices.COMException)
            {
                DebugLog($"Workspace link: {MacWorkspaceNavigation.Title(other)} didn't open: {ex.Message}");
            }
        }
        await DisplayAlertAsync("Open in GWS Business Suite",
            $"This page is outside {MacWorkspaceNavigation.Title(kind)}. Open it in GWS Business Suite instead.", "OK");
    }

    internal void HandleStandaloneDestination(StandaloneNavigationDestination destination, Uri uri) =>
        Dispatcher.Dispatch(() =>
        {
            if (destination == StandaloneNavigationDestination.Home)
            {
                WorkspaceView.Source = WorkspaceStartUrl;
                return;
            }
            if (destination == StandaloneNavigationDestination.SentinelEditor)
            {
                WorkspaceView.Source = SentinelWindowNavigation.WindowUrl(AppEndpoints.BaseUrl,
                    string.IsNullOrEmpty(uri.Query) ? SentinelWindowQuery : uri.Query) + uri.Fragment;
                return;
            }

            ClearStandaloneNavigationProgress();
            if (destination == StandaloneNavigationDestination.External)
                _ = Launcher.Default.OpenAsync(uri);
            else if (App.StandaloneKind is { } kind)
                _ = OpenElsewhereAsync(kind, uri);
        });

    internal void ClearStandaloneNavigationProgress()
    {
        StopNavigationTimeout();
        LoadingOverlay.IsVisible = false;
        NavigationProgress.IsVisible = false;
        SlowNavigationNotice.IsVisible = false;
    }
#endif

    private async Task HandleNativeRequestAsync(string action, string query = "")
    {
        // The dashboard's "Open Sentinel in New Window" button and the nav's right-click menu.
        if (action == "sentinel-window")
        {
#if MACCATALYST
            if (App.StandaloneKind is not null)
            {
                await DisplayAlertAsync("Open in GWS Business Suite",
                    "Open additional suite windows from GWS Business Suite.", "OK");
                return;
            }
            if (Microsoft.Maui.Controls.Application.Current is App app) app.OpenSentinelWindow(query);
#elif WINDOWS
            // On Windows the Sentinel window is the GWS Sentinel app, through the link its installer registers.
            if (App.StandaloneKind is not null) return;
            try
            {
                var link = MacWorkspaceNavigation.LaunchUrl(MacWorkspaceKind.Sentinel, SentinelWindowNavigation.WindowPath + query);
                if (await Launcher.Default.TryOpenAsync(new Uri(link))) return;
            }
            catch (Exception ex) when (ex is UriFormatException or InvalidOperationException or FeatureNotSupportedException
                or System.Runtime.InteropServices.COMException)
            {
                DebugLog($"Sentinel window: GWS Sentinel didn't open: {ex.Message}");
            }
            await DisplayAlertAsync("GWS Sentinel", "GWS Sentinel isn't installed. Run the GWS Business Suite installer again.", "OK");
#endif
            return;
        }
#if MACCATALYST
        // The sign-in page's "Sign in with Touch ID" button (js/biometric-login.js).
        if (action == "signin")
        {
            _promptedTouchIdOnCurrentLogin = true;
            if (await TrySignInWithTouchIdAsync(CurrentWorkspaceLocation) is { } problem)
                await DisplayAlertAsync("Sign In with Touch ID", problem, "OK");
            return;
        }
#endif
        var (ok, message) = action switch
        {
            "unlock" => await _touchIdLock.UnlockAsync(),
            "enroll" => await EnrollTouchIdAsync(),
            _ => (false, "Unknown request.")
        };
        DebugLog($"Native {action}: ok={ok} message={message}");
        var detail = System.Text.Json.JsonSerializer.Serialize(new { action, ok, message });
        try
        {
            await WorkspaceView.EvaluateJavaScriptAsync($"window.dispatchEvent(new CustomEvent('gws-native', {{ detail: {detail} }}))");
        }
        catch (Exception ex)
        {
            DebugLog($"HandleNativeRequestAsync: couldn't notify the page: {ex.Message}");
        }
    }

    // Setting Touch ID up, from the app menu or the web page's button (both used to differ: the
    // button had no PIN step, so it always failed once a PIN existed). The server asks for the
    // page-lock PIN first when there's another way to unlock; the app asks for it and tries again.
    // Once at a time: on 29-10-26 two clicks on the button ran it twice. A failure or cancel leaves
    // the current key as it was (TouchIdLockService.EnrollAsync).
    private bool _enrolling;

    private async Task<(bool Ok, string Message)> EnrollTouchIdAsync()
    {
        if (_enrolling) return (false, "Touch ID set-up is already open - finish that one first.");
        _enrolling = true;
        try
        {
            var (ok, message) = await _touchIdLock.EnrollAsync();
            DebugLog($"Touch ID set-up: ok={ok} message={message}");
            if (ok || !message.StartsWith("Unlock first", StringComparison.Ordinal)) return (ok, message);
            if (await ConfirmItsYouAsync() is { } confirmError) return (false, confirmError);
            (ok, message) = await _touchIdLock.EnrollAsync();
            DebugLog($"Touch ID set-up after confirming: ok={ok} message={message}");
            return (ok, message);
        }
        finally
        {
            _enrolling = false;
        }
    }

    // Unlocks this session before another way to unlock is added: the page-lock PIN, or the code
    // from the sign-in authenticator app. Without a PIN it's the code straight away (31-10-26: the
    // prompt asked for a PIN Grant had never set, while the only key was the one this Mac lost).
    // Null once unlocked, otherwise why not.
    private async Task<string?> ConfirmItsYouAsync()
    {
        const string Cancelled = "Set-up cancelled. Touch ID on this Mac is as it was.";
        const string PinChoice = "Page-lock PIN";
        const string CodeChoice = "Authenticator app code";
        var (hasPin, methodsError) = await _session.GetHasLockPinAsync();
        if (hasPin is null) return methodsError;
        var choice = hasPin.Value
            ? await DisplayActionSheetAsync("Confirm it's you to set up Touch ID", "Cancel", null, PinChoice, CodeChoice)
            : CodeChoice;
        if (choice is null || choice == "Cancel") return Cancelled;

        var usePin = choice == PinChoice;
        var entered = await DisplayPromptAsync("Set Up Touch ID",
            usePin ? "Enter your page-lock PIN." : "Enter the 6-digit code from your previously enrolled authenticator app.",
            accept: "Continue", cancel: "Cancel", maxLength: usePin ? 8 : 20, keyboard: Keyboard.Numeric);
        if (string.IsNullOrWhiteSpace(entered)) return Cancelled;
        var error = usePin
            ? await _session.UnlockWithPinAsync(entered.Trim())
            : await _session.UnlockWithAuthenticatorAsync(entered.Trim());
        if (error is not null) DebugLog($"Touch ID set-up: {(usePin ? "PIN" : "authenticator code")} refused: {error}");
        return error;
    }

#if MACCATALYST
    // Each Mac app keeps its own Touch ID key (its own sandbox), the standalone Sentinel, Kanban,
    // Overwatch, World News and Threat Intelligence apps included. So after the first password
    // sign-in in an app without one, offer once to set it up, for an account allowed to sign in
    // with Touch ID. Later: GWS Business Suite > Configure Mac Access.
    private const string TouchIdOfferedKey = "touchid-signin-offered";

    private async Task OfferTouchIdOnceAsync()
    {
        if (_touchIdLock.IsSetUp || Preferences.Default.Get(TouchIdOfferedKey, false)) return;
        if (IsWorkspaceWindow && App.StandaloneKind is null) return;
        if (!await _session.CanUseBiometricSignInAsync()) return;
        Preferences.Default.Set(TouchIdOfferedKey, true);
        var setUp = await DisplayAlertAsync("Sign In with Touch ID?",
            "Set up Touch ID for this app and it signs you in with your fingerprint when your session runs out - no password or code. Your password still works as a fallback. You can do it later from the app menu: Configure Mac Access.",
            "Set Up Touch ID", "Not Now");
        if (!setUp) return;
        var (ok, message) = await EnrollTouchIdAsync();
        DebugLog($"Touch ID sign-in set-up: ok={ok} message={message}");
        await DisplayAlertAsync("Touch ID", ok ? $"{message} Next time this app signs you in with Touch ID." : message, "OK");
    }

    // Signs the web view in with this Mac's Touch ID key: Touch ID and the signature here, then the
    // web view opens the one-time sign-in address so the cookie lands in its own store. The key
    // proves this Mac, so AI Studio and the other Mac-only tools come with it. Null once the
    // sign-in is under way, else why it didn't start (logged; the password form stays up).
    private async Task<string?> TrySignInWithTouchIdAsync(string? loginUrl)
    {
        if (!_touchIdLock.IsSetUp)
            return "Touch ID isn't set up on this Mac yet. Sign in with your password, then choose Configure Mac Access.";
        var (url, error) = await _nativeAppAuthService.PrepareTouchIdWebSignInAsync(_touchIdKeys, MacWorkspaceNavigation.LoginReturnPath(loginUrl));
        DebugLog($"Touch ID sign-in: prepared={url is not null} error={error ?? "none"}");
        if (url is null) return error ?? "Touch ID sign-in didn't work.";
        _attemptedDeviceAttestOnSession = true;
        BeginBlockingNavigation();
        WorkspaceView.Source = url;
        return null;
    }
#endif

    private async void OnWorkspaceNavigated(object? sender, WebNavigatedEventArgs args)
    {
        DebugLog($"OnWorkspaceNavigated url={args.Url} result={args.Result}");
        StopNavigationTimeout();
        NavigationProgress.IsVisible = false;
        SlowNavigationNotice.IsVisible = false;
        LoadingOverlay.IsVisible = false;
        if (args.Result == WebNavigationResult.Success)
        {
            StatusOverlay.IsVisible = false;
#if MACCATALYST
            if (WorkspaceView.Handler?.PlatformView is WKWebView webView)
            {
                MacWebViewCompatibility.Configure(webView);
                // WebKit's own call: MAUI's EvaluateJavaScriptAsync wraps the script in a quoted string,
                // and this one's line breaks then made "SyntaxError: Unexpected EOF" on every page load
                // (/admin/logs, 20-11-26).
                await webView.EvaluateJavaScriptAsync(MacWebViewCompatibility.Script
                    + (IsWorkspaceWindow ? "\nwindow.__gwsMacNativeChrome = false;" : ""));
                if (!_nativeOverwatchCompatibilityReloaded
                    && args.Url.Contains("/admin/osint", StringComparison.OrdinalIgnoreCase))
                {
                    _nativeOverwatchCompatibilityReloaded = true;
                    webView.ReloadFromOrigin();
                    return;
                }
                if (Uri.TryCreate(args.Url, UriKind.Absolute, out var navigatedUri)
                    && !navigatedUri.AbsolutePath.TrimEnd('/').Equals("/admin/login", StringComparison.OrdinalIgnoreCase))
                {
                    _promptedDeviceLoginOnCurrentLogin = false;
                    _promptedTouchIdOnCurrentLogin = false;
                    if (_cameFromSignInPage)
                    {
                        _cameFromSignInPage = false;
                        _ = OfferTouchIdOnceAsync();
                    }
                    // Right after password/MFA sign-in inside the Mac app, silently attest this
                    // Mac's registered ECDSA key so Mac-only tools like AI Studio unlock without
                    // requiring a separate manual device secret.
                    if (!IsWorkspaceWindow && !_deviceLoginInFlight && !_attemptedDeviceAttestOnSession
                        && _touchIdLock.IsSetUp
                        && AppEndpoints.IsTrusted(navigatedUri)
                        && navigatedUri.AbsolutePath.StartsWith("/admin", StringComparison.OrdinalIgnoreCase))
                    {
                        _attemptedDeviceAttestOnSession = true;
                        var nativeAccess = await _session.HasNativeContentStudioAccessAsync();
                        if (nativeAccess == false)
                        {
                            _deviceLoginInFlight = true;
                            try
                            {
                                var (attestUrl, attestError) = await _touchIdLock.AttestMacAccessAsync(navigatedUri.PathAndQuery);
                                DebugLog($"Mac device attestation (post-login): ok={attestUrl is not null} error={attestError ?? "none"}");
                                if (attestUrl is not null)
                                {
                                    BeginBlockingNavigation();
                                    WorkspaceView.Source = attestUrl;
                                    return;
                                }
                            }
                            finally
                            {
                                _deviceLoginInFlight = false;
                            }
                        }
                    }
                }
                else
                {
                    _attemptedDeviceAttestOnSession = false;
                    _cameFromSignInPage = true;
                    if (!_deviceLoginInFlight && (!IsWorkspaceWindow || App.StandaloneKind is not null))
                    {
                        // Sign in with Touch ID first (18-12-26): the session expired, so Touch ID
                        // comes up straight away. Cancelled or refused, the password form is there.
                        if (MacWorkspaceNavigation.ShouldPromptTouchIdOnLoginPage(AppEndpoints.BaseUrl, args.Url, _touchIdLock.IsSetUp, _promptedTouchIdOnCurrentLogin))
                        {
                            _promptedTouchIdOnCurrentLogin = true;
                            _deviceLoginInFlight = true;
                            try
                            {
                                await TrySignInWithTouchIdAsync(args.Url);
                            }
                            finally
                            {
                                _deviceLoginInFlight = false;
                            }
                            return;
                        }
                        var deviceSecret = await _deviceSecretStore.GetAsync();
                        if (ShouldPromptDeviceLoginOnLoginPage(args.Url, !string.IsNullOrWhiteSpace(deviceSecret), _promptedDeviceLoginOnCurrentLogin))
                        {
                            _promptedDeviceLoginOnCurrentLogin = true;
                            _deviceLoginInFlight = true;
                            try
                            {
                                if (await TryDeviceLoginAsync(deviceSecret!) is { } signInUrl)
                                {
                                    BeginBlockingNavigation();
                                    WorkspaceView.Source = signInUrl;
                                    return;
                                }
                            }
                            finally
                            {
                                _deviceLoginInFlight = false;
                            }
                        }
                    }
                }
#if DEBUG
                if (!IsWorkspaceWindow) OverwatchSelfTest.OnNavigated(webView, args.Url);
#endif
            }
#else
            await Task.CompletedTask;
#endif
            return;
        }

        ShowUnavailable("The workspace could not be loaded. Check the server address and connection.");
    }

    // Initial loads, sign-in handoffs and explicit reloads still need a blocking failure state
    // because no usable page exists beneath them. Ordinary page changes only receive a compact
    // notice: WebKit can delay or omit Navigated while it waits on subresources, and covering the
    // current page during that interval makes every subsequent click appear broken.
    private void StartNavigationTimeout(bool blockOnTimeout)
    {
        DebugLog("StartNavigationTimeout");
        StopNavigationTimeout();
        var cts = new CancellationTokenSource();
        _navigationTimeoutCts = cts;
        _ = Task.Delay(NavigationTimeout, cts.Token).ContinueWith(
            task =>
            {
                if (task.IsCanceled) return;
                DebugLog("Navigation timeout FIRED");
                MainThread.BeginInvokeOnMainThread(() =>
                {
                    if (blockOnTimeout)
                    {
                        ShowUnavailable("This page is taking too long to load. Check the connection and try again.");
                        return;
                    }

                    NavigationProgress.IsVisible = false;
                    SlowNavigationNotice.IsVisible = true;
                });
            },
            CancellationToken.None,
            TaskContinuationOptions.OnlyOnRanToCompletion,
            TaskScheduler.Default);
    }

    private void StopNavigationTimeout()
    {
        _navigationTimeoutCts?.Cancel();
        _navigationTimeoutCts?.Dispose();
        _navigationTimeoutCts = null;
    }

    private void OnCancelLoadingClicked(object? sender, EventArgs e)
    {
        StopNavigationTimeout();
        if (WorkspaceView.CanGoBack)
        {
            LoadingOverlay.IsVisible = false;
            WorkspaceView.GoBack();
        }
        else
        {
            ReloadWorkspace();
        }
    }

    private void OnDismissSlowNavigationClicked(object? sender, EventArgs e) =>
        SlowNavigationNotice.IsVisible = false;

    private void ShowUnavailable(string message)
    {
        StopNavigationTimeout();
        NavigationProgress.IsVisible = false;
        SlowNavigationNotice.IsVisible = false;
        LoadingOverlay.IsVisible = false;
        StatusMessage.Text = message;
        StatusOverlay.IsVisible = true;
    }

    private void OnRefreshClicked(object? sender, EventArgs e) => ReloadWorkspace();

    // Reloads whatever page is currently showing (like a browser refresh) rather than
    // ReloadWorkspace()'s "go back to the start URL" - for a stuck SignalR circuit or a stale
    // render on a page the user has already navigated into, jumping back to the start page would
    // lose their place for no reason.
    private void OnReloadClicked(object? sender, EventArgs e)
    {
        StopNavigationTimeout();
        StatusOverlay.IsVisible = false;
        BeginBlockingNavigation();
#if MACCATALYST
        // WKWebView.Reload() is allowed to reuse its persistent cache. That can keep an old
        // blazor.web.js alive after a web deployment and leave static HTML visible while every
        // Interactive Server control is inert. The toolbar's explicit Reload action means
        // "get the current application", so bypass the cache without touching login cookies.
        if (WorkspaceView.Handler?.PlatformView is WKWebView webView)
        {
            webView.ReloadFromOrigin();
            return;
        }
#endif
        WorkspaceView.Reload();
    }

    private void ReloadWorkspace()
    {
        StatusOverlay.IsVisible = false;
        BeginBlockingNavigation();
        WorkspaceView.Source = WorkspaceStartUrl;
    }

    private void BeginBlockingNavigation()
    {
        NavigationProgress.IsVisible = false;
        SlowNavigationNotice.IsVisible = false;
        LoadingOverlay.IsVisible = true;
    }

#if WINDOWS
    private static int _windowsUpdateCheckStarted;

    private async Task CheckForWindowsUpdateOnLaunchAsync()
    {
        if (Interlocked.Exchange(ref _windowsUpdateCheckStarted, 1) != 0) return;

        try
        {
            await Task.Delay(TimeSpan.FromSeconds(4));
            using var metadataClient = new HttpClient { Timeout = TimeSpan.FromSeconds(15) };
            var result = await WindowsAutoUpdater.CheckForUpdateAsync(
                metadataClient,
                WindowsAutoUpdater.LatestReleaseApiUrl,
                AppInfo.Current.VersionString);

            if (!result.UpdateAvailable || string.IsNullOrWhiteSpace(result.InstallerDownloadUrl)) return;

            var installNow = await MainThread.InvokeOnMainThreadAsync(() =>
                DisplayAlertAsync(
                    "Update Available",
                    $"GWS Business Suite {result.LatestVersion} is available (currently {result.CurrentVersion}). Download and install it now? The app will close and restart automatically.",
                    "Install Update",
                    "Later"));

            if (!installNow) return;

            try
            {
                var stagingDir = Path.Combine(Path.GetTempPath(), "GWSBusinessSuite-Updates");
                using var downloadClient = new HttpClient { Timeout = TimeSpan.FromMinutes(10) };
                var installerPath = await WindowsAutoUpdater.DownloadInstallerAsync(
                    downloadClient,
                    result.InstallerDownloadUrl,
                    stagingDir);

                Process.Start(WindowsAutoUpdater.BuildSilentInstallStartInfo(installerPath))?.Dispose();
                await MainThread.InvokeOnMainThreadAsync(() => Microsoft.Maui.Controls.Application.Current?.Quit());
            }
            catch (Exception ex) when (ex is HttpRequestException or TaskCanceledException or InvalidOperationException or IOException or System.ComponentModel.Win32Exception)
            {
                DebugLog($"Windows auto-update download/install failed: {ex.Message}");
                if (!string.IsNullOrWhiteSpace(result.ReleasePageUrl)
                    && Uri.TryCreate(result.ReleasePageUrl, UriKind.Absolute, out var releaseUri))
                {
                    var openBrowser = await MainThread.InvokeOnMainThreadAsync(() =>
                        DisplayAlertAsync(
                            "Update Download Failed",
                            "The installer could not be downloaded automatically. Open the GitHub Releases page to download it manually?",
                            "Open GitHub",
                            "Cancel"));
                    if (openBrowser)
                    {
                        await Launcher.Default.OpenAsync(releaseUri);
                    }
                }
                else
                {
                    await MainThread.InvokeOnMainThreadAsync(() =>
                        DisplayAlertAsync(
                            "Update Download Failed",
                            "The installer could not be downloaded right now. Try again on the next launch.",
                            "OK"));
                }
            }
        }
        catch (Exception ex) when (ex is HttpRequestException or TaskCanceledException or InvalidOperationException or IOException)
        {
            DebugLog($"Windows auto-update check skipped: {ex.Message}");
        }
    }
#endif
}
