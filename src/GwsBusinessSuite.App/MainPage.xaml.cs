#if MACCATALYST
using Foundation;
using WebKit;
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
    private string WorkspaceStartUrl => WorkspaceKind is { } kind
        ? MacWorkspaceNavigation.StartUrl(AppEndpoints.BaseUrl, kind, RestoredWorkspaceLocation, SentinelWindowQuery)
        : AppEndpoints.StartUrl;
    private CancellationTokenSource? _navigationTimeoutCts;
#if MACCATALYST
    private bool _nativeOverwatchCompatibilityReloaded;
    private WKWebView? _workspaceChromeConfiguredView;
#endif

    private readonly CameraWatcher _cameraWatcher;

    private readonly TouchIdKeyStore _touchIdKeys;
    private readonly TouchIdLockService _touchIdLock;
    private readonly NativeSessionClient _session;

    public MainPage(DeviceSecretStore deviceSecretStore, NativeAppAuthService nativeAppAuthService, CameraWatcher cameraWatcher,
        TouchIdKeyStore touchIdKeys, TouchIdLockService touchIdLock, NativeSessionClient session)
    {
        _session = session;
        InitializeComponent();
        _deviceSecretStore = deviceSecretStore;
        _nativeAppAuthService = nativeAppAuthService;
        _cameraWatcher = cameraWatcher;
        _touchIdKeys = touchIdKeys;
        _touchIdLock = touchIdLock;
#if MACCATALYST
        WorkspaceView.HandlerChanged += OnWorkspaceViewHandlerChanged;
        OnWorkspaceViewHandlerChanged(WorkspaceView, EventArgs.Empty);
#endif
    }

#if MACCATALYST
    internal void EvaluateWorkspaceScript(string script) => _ = WorkspaceView.EvaluateJavaScriptAsync(script);
    internal void SignInWithTouchId() => _ = SignInWithTouchIdAsync(reportProblems: true);
    internal void SetUpTouchId() => _ = SetUpTouchIdAsync();
    internal void ReloadCurrentWorkspace()
    {
        if (CurrentWorkspaceLocation is null) ReloadWorkspace();
        else OnReloadClicked(this, EventArgs.Empty);
    }

    internal void SignOutWorkspace()
    {
        _resumingSession = false;
        _touchIdSigningIn = false;
        _verifyTouchIdSessionAfterLoad = false;
        HideTouchIdScreen();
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
            MacToolbarActions.SetUpTouchId = () => _ = SetUpTouchIdAsync();
            MacToolbarActions.SignInWithTouchId = () => _ = SignInWithTouchIdAsync(reportProblems: true);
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
            _resumingSession = _touchIdLock.IsSetUp;
            DebugLog($"Workspace window: loading {WorkspaceStartUrl} handler={(WorkspaceView.Handler is not null)}");
            BeginBlockingNavigation();
            if (App.StandaloneKind is not null && !_resumingSession) await StartPasswordSignInAsync();
            else WorkspaceView.Source = WorkspaceStartUrl;
            return;
        }
        await ClearStaleWebViewCacheAsync();

        // With Touch ID set up, open the workspace first (05-11-26). A Touch ID sign-in now lasts its
        // full 8 hours across quitting the app (PortalSessionCookie on the server), so a session
        // that's still valid opens with no Touch ID at all. Only when the server sends the workspace
        // to the sign-in page does Touch ID run (OnWorkspaceNavigated) - silently, if this Mac was
        // unlocked with Touch ID in the last 5 minutes. If that doesn't go through, the Touch ID
        // screen stays up with Try Again and Use Password (the sign-in below).
        if (_touchIdLock.IsSetUp)
        {
            _resumingSession = true;
            BeginBlockingNavigation();
            WorkspaceView.Source = WorkspaceStartUrl;
            return;
        }
#endif
        await StartPasswordSignInAsync();
    }

    // The device-secret sign-in when there is one, otherwise the sign-in page in the web view.
    private async Task StartPasswordSignInAsync()
    {
#if MACCATALYST
        var deviceSecret = await _deviceSecretStore.GetAsync();
        if (!string.IsNullOrWhiteSpace(deviceSecret) && await TryDeviceLoginAsync(deviceSecret) is { } signInUrl)
        {
            WorkspaceView.Source = signInUrl;
            return;
        }
#else
        await Task.CompletedTask;
#endif
        // No device secret configured, device login failed/was cancelled, or a non-MacCatalyst
        // platform - fall back to today's behavior exactly: load the WebView and let the user
        // sign in (with MFA) inside it.
        WorkspaceView.Source = WorkspaceStartUrl;
    }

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
        var choice = await DisplayActionSheetAsync("Sign-in for this Mac", "Cancel", null,
            _touchIdLock.IsSetUp ? "Set Up Touch ID Again" : "Set Up Touch ID (recommended)", "Device Secret…");
        if (choice is null || choice == "Cancel") return;
        if (choice.StartsWith("Set Up Touch ID", StringComparison.Ordinal))
        {
            await SetUpTouchIdAsync();
            return;
        }

        var secret = await DisplayPromptAsync(
            "Device Login",
            "Enter the device secret configured on the server (NATIVE_APP_DEVICE_SECRET). Leave blank and confirm to remove a previously saved secret.");
        if (secret is null) return;

        if (string.IsNullOrWhiteSpace(secret))
        {
            _deviceSecretStore.Remove();
            await DisplayAlertAsync("Device Login", "Device login disabled for this app. It will use the normal browser login next launch.", "OK");
            return;
        }

        await _deviceSecretStore.SetAsync(secret.Trim());
        await DisplayAlertAsync("Device Login", "Saved. Relaunch the app to sign in without the browser MFA challenge.", "OK");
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
        // Page lock: the web page asks the app for Touch ID with gws-native://unlock or ://enroll.
        if (Uri.TryCreate(args.Url, UriKind.Absolute, out var nativeUri) && nativeUri.Scheme == "gws-native")
        {
            args.Cancel = true;
            _ = HandleNativeRequestAsync(nativeUri.Host, nativeUri.Query);
            return;
        }
#if MACCATALYST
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
        else if (IsWorkspaceWindow && _touchIdSigningIn && Uri.TryCreate(args.Url, UriKind.Absolute, out var signInUri)
            && MacWorkspaceNavigation.ShouldReturnAfterSignIn(AppEndpoints.BaseUrl, signInUri, new Uri(WorkspaceStartUrl)))
        {
            args.Cancel = true;
            WorkspaceView.Source = WorkspaceStartUrl;
            return;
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

#if MACCATALYST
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
                _ = DisplayAlertAsync("Open in GWS Business Suite",
                    $"This page is outside {MacWorkspaceNavigation.Title(kind)}. Open it in GWS Business Suite instead.", "OK");
        });

    internal void ClearStandaloneNavigationProgress()
    {
        StopNavigationTimeout();
        LoadingOverlay.IsVisible = false;
        NavigationProgress.IsVisible = false;
        SlowNavigationNotice.IsVisible = false;
    }
#endif

    // Does the Touch ID step, then tells the page (a "gws-native" DOM event). The page doesn't
    // trust the event: it asks the server whether the unlock or the new key is really there.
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
#endif
            return;
        }
        // The sign-in page's Touch ID button: the Touch ID screen takes it from here.
        if (action == "signin")
        {
            await SignInWithTouchIdAsync(reportProblems: true);
            return;
        }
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
            usePin ? "Enter your page-lock PIN." : "Enter the 6-digit code from the authenticator app you sign in with.",
            accept: "Continue", cancel: "Cancel", maxLength: usePin ? 8 : 20, keyboard: Keyboard.Numeric);
        if (string.IsNullOrWhiteSpace(entered)) return Cancelled;
        var error = usePin
            ? await _session.UnlockWithPinAsync(entered.Trim())
            : await _session.UnlockWithAuthenticatorAsync(entered.Trim());
        if (error is not null) DebugLog($"Touch ID set-up: {(usePin ? "PIN" : "authenticator code")} refused: {error}");
        return error;
    }

    // Set Up Touch ID: creates this Mac's key (Touch ID asked), registers it with Sentinel - after
    // the PIN or authenticator code when it asks - and then offers to sign in with it straight away, which
    // gives the session the Mac-app sign-in that Content Studio needs.
    private async Task SetUpTouchIdAsync()
    {
#if MACCATALYST
        var (ok, message) = await EnrollTouchIdAsync();
        if (!ok)
        {
            await DisplayAlertAsync("Set Up Touch ID", message.Contains("Sign in", StringComparison.OrdinalIgnoreCase) || message.Contains("session", StringComparison.OrdinalIgnoreCase)
                ? $"{message}\n\nSign in on the Workspace tab first, then choose Set Up Touch ID again."
                : message, "OK");
            return;
        }
        Preferences.Default.Set(TouchIdOfferedKey, true);
        var signInNow = await DisplayAlertAsync("Touch ID Is Set Up",
            $"{message} From now on the app signs you in with Touch ID when it opens. Sign in with Touch ID now? That also turns on Mac-only tools like Content Studio.",
            "Sign In Now", "Later");
        if (!signInNow) return;
        await SignInWithTouchIdAsync(reportProblems: true);
#else
        await DisplayAlertAsync("Set Up Touch ID", "Touch ID is available in the Mac app.", "OK");
#endif
    }

    // Signs the web view in with Touch ID, then asks the server what session the web view really
    // has - Content Studio and the other Mac-only tools need the Touch ID (or device) sign-in.
    // Every step goes to the debug log (never cookie values).
    private async Task<bool> SignInWithTouchIdAsync(bool reportProblems)
    {
#if MACCATALYST
        if (!_touchIdLock.IsSetUp)
        {
            if (reportProblems) await DisplayAlertAsync("Sign In with Touch ID", "Touch ID isn't set up on this Mac yet - choose GWS Business Suite > Set Up Touch ID first.", "OK");
            return false;
        }
        // Touch ID + signature here, on the Touch ID screen; the web view itself opens the sign-in
        // address, so the session cookie is set in its own store (an HTTP-client cookie can't be
        // handed over on macOS).
        ShowTouchIdScreen("Sign in with Touch ID", "Touch the sensor to open GWS Business Suite.", scanning: true);
        var (url, error) = await _nativeAppAuthService.PrepareTouchIdWebSignInAsync(_touchIdKeys);
        DebugLog($"TouchId sign-in: prepared={url is not null} error={error}");
        if (url is null)
        {
            ShowTouchIdScreen("Touch ID didn't sign you in", error ?? "Touch ID sign-in didn't work.", scanning: false);
            return false;
        }
        _verifyTouchIdSessionAfterLoad = reportProblems;
        _touchIdSigningIn = true;
        TouchIdMessage.Text = "Opening your workspace…";
        BeginBlockingNavigation();
        WorkspaceView.Source = url;
        return true;
#else
        await Task.CompletedTask;
        return false;
#endif
    }

    // After a Touch ID sign-in from the menu: once the workspace has loaded, confirm the window's
    // session really is the Mac-app one (what Content Studio needs).
    private bool _verifyTouchIdSessionAfterLoad;

    private async Task VerifyTouchIdSessionAsync(string url)
    {
        if (!_verifyTouchIdSessionAfterLoad || !url.Contains("/admin", StringComparison.OrdinalIgnoreCase)) return;
        _verifyTouchIdSessionAfterLoad = false;
        // A refused sign-in lands on the sign-in page, which the Touch ID screen explains.
        if (url.Contains("/login", StringComparison.OrdinalIgnoreCase)) return;
        var (signedIn, macApp, method) = await _session.GetSessionInfoAsync();
        DebugLog($"TouchId sign-in: web view session signedIn={signedIn} macApp={macApp} amr={method}");
        if (signedIn && !macApp)
            await DisplayAlertAsync("Sign In with Touch ID", $"This window is still using a '{method}' sign-in, so Mac-only tools like Content Studio stay hidden.", "OK");
    }

    // The Touch ID screen (31-10-26): while Touch ID is asked the fingerprint pulses; when it doesn't
    // go through it says why and offers Try Again and Use Password.
    private CancellationTokenSource? _touchIdPulse;
    private bool _touchIdSigningIn;
    // Launching with Touch ID set up: the first load shows whether the last session is still valid.
    private bool _resumingSession;

    private void ShowTouchIdScreen(string title, string message, bool scanning)
    {
        TouchIdTitle.Text = title;
        TouchIdMessage.Text = message;
        TouchIdButtons.IsVisible = !scanning;
        TouchIdBadge.Stroke = Color.FromArgb(scanning ? "#66501F" : "#7F1D1D");
        TouchIdOverlay.IsVisible = true;
        if (scanning && _touchIdPulse is null)
        {
            _touchIdPulse = new CancellationTokenSource();
            _ = TouchIdPulse.RunAsync(TouchIdPulseOuter, TimeSpan.Zero, _touchIdPulse.Token);
            _ = TouchIdPulse.RunAsync(TouchIdPulseInner, TimeSpan.FromMilliseconds(800), _touchIdPulse.Token);
        }
        else if (!scanning)
        {
            StopTouchIdPulse();
        }
    }

    private void HideTouchIdScreen()
    {
        StopTouchIdPulse();
        TouchIdOverlay.IsVisible = false;
    }

    private void StopTouchIdPulse()
    {
        _touchIdPulse?.Cancel();
        _touchIdPulse = null;
    }

    // Where the Touch ID sign-in landed: the workspace (done) or the sign-in page (refused).
    private void FinishTouchIdSignIn(string url, bool loaded)
    {
        if (!_touchIdSigningIn) return;
        _touchIdSigningIn = false;
        if (loaded && url.Contains("/login", StringComparison.OrdinalIgnoreCase))
            ShowTouchIdScreen("Sentinel didn't accept Touch ID",
                "Sign in with your password, then set Touch ID up again (GWS Business Suite > Set Up Touch ID).", scanning: false);
        else
            HideTouchIdScreen();
    }

    private void OnTouchIdRetryClicked(object? sender, EventArgs e) => _ = SignInWithTouchIdAsync(reportProblems: false);

    private void OnTouchIdPasswordClicked(object? sender, EventArgs e)
    {
        HideTouchIdScreen();
        _ = StartPasswordSignInAsync();
    }

    // Offered once, after the first ordinary sign-in on a Mac without Touch ID set up.
    private const string TouchIdOfferedKey = "touchid-setup-offered";

    private async Task OfferTouchIdOnceAsync(string url)
    {
#if MACCATALYST
        if (_touchIdLock.IsSetUp || Preferences.Default.Get(TouchIdOfferedKey, false)) return;
        if (!url.Contains("/admin", StringComparison.OrdinalIgnoreCase) || url.Contains("/login", StringComparison.OrdinalIgnoreCase)) return;
        Preferences.Default.Set(TouchIdOfferedKey, true);
        var setUp = await DisplayAlertAsync("Sign In with Touch ID?",
            "Set up Touch ID and the app signs you in with your fingerprint next time - no password or code. It also turns on Mac-only tools like Content Studio. You can do it later from the app menu: GWS Business Suite > Set Up Touch ID.",
            "Set Up Touch ID", "Not Now");
        if (setUp) await SetUpTouchIdAsync();
#else
        await Task.CompletedTask;
#endif
    }

    private async void OnWorkspaceNavigated(object? sender, WebNavigatedEventArgs args)
    {
        DebugLog($"OnWorkspaceNavigated url={args.Url} result={args.Result}");
        StopNavigationTimeout();
        NavigationProgress.IsVisible = false;
        SlowNavigationNotice.IsVisible = false;
        LoadingOverlay.IsVisible = false;
        // The launch check above: still signed in (the workspace) - done, no Touch ID. Sent to the
        // sign-in page - sign in with Touch ID now.
        if (_resumingSession)
        {
            _resumingSession = false;
            if (args.Result == WebNavigationResult.Success && args.Url.Contains("/login", StringComparison.OrdinalIgnoreCase))
            {
                StatusOverlay.IsVisible = false;
                _ = SignInWithTouchIdAsync(reportProblems: false);
                return;
            }
        }
        FinishTouchIdSignIn(args.Url, args.Result == WebNavigationResult.Success);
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
#if DEBUG
                if (!IsWorkspaceWindow) OverwatchSelfTest.OnNavigated(webView, args.Url);
#endif
            }
#endif
            if (!IsWorkspaceWindow) _ = OfferTouchIdOnceAsync(args.Url);
            _ = VerifyTouchIdSessionAsync(args.Url);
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
}
