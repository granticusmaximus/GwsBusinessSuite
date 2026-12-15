using System.Runtime.InteropServices;
using GwsBusinessSuite.Application.NativeApp;
using Microsoft.UI.Xaml.Controls;
using Microsoft.Web.WebView2.Core;

namespace GwsBusinessSuite.App;

// The Windows app's Sentinel and Kanban (14-12-26): the same program as GWS Business Suite,
// started from its own shortcut with --workspace <key>. It shows only that workspace, with its
// own window icon and taskbar identity, and tells the server which workspace it is the way the
// Mac's standalone apps do (the GWSStandalone/<key> user agent marker).
internal static class WindowsWorkspace
{
    private const int SwRestore = 9;

    private static readonly (MacWorkspaceKind? Kind, string? LaunchPath) Launch =
        MacWorkspaceNavigation.FromCommandLine(Environment.GetCommandLineArgs());

    private static WorkspaceSingleInstance? _singleInstance;
    private static Microsoft.UI.Xaml.Window? _activeWindow;

    public static MacWorkspaceKind? Kind => Launch.Kind;

    // The page a gws-workspace-<key>:// link asked for, if it started this program.
    public static string? LaunchPath => Launch.LaunchPath;

    // Single-instance check (15-12-26): when this workspace (or main suite) is already running,
    // forward any protocol launch path to that instance over the per-user named pipe and return
    // true so the second process exits cleanly instead of spawning a duplicate window.
    public static bool TryForwardToExistingInstance()
    {
        _singleInstance = WorkspaceSingleInstance.TryAcquireOrForward(Kind, LaunchPath, OnForwardedActivation);
        if (_singleInstance is null) return true;
        AppDomain.CurrentDomain.ProcessExit += (_, _) => _singleInstance?.Dispose();
        return false;
    }

    private static void OnForwardedActivation(string? path)
    {
        MainThread.BeginInvokeOnMainThread(() =>
        {
            BringActiveWindowToForeground();
            if (!string.IsNullOrEmpty(path)) MainPage.OpenLaunchPath(path);
        });
    }

    // Before the first window, so the taskbar groups this process under its own shortcut.
    public static void SetTaskbarIdentity()
    {
        var result = SetCurrentProcessExplicitAppUserModelID(MacWorkspaceNavigation.WindowsAppId(Kind));
        if (result != 0) System.Diagnostics.Debug.WriteLine($"Taskbar identity not set: 0x{result:X8}");
    }

    public static void TrackWindow(Microsoft.UI.Xaml.Window window) => _activeWindow = window;

    public static void ConfigureWindow(Microsoft.UI.Xaml.Window window)
    {
        _activeWindow = window;
        if (Kind is not { } kind) return;
        window.Title = "GWS " + MacWorkspaceNavigation.Title(kind);
        var icon = Path.Combine(AppContext.BaseDirectory, "WorkspaceIcons", MacWorkspaceNavigation.Key(kind) + ".ico");
        if (File.Exists(icon)) window.AppWindow.SetIcon(icon);
    }

    private static void BringActiveWindowToForeground()
    {
        if (_activeWindow is not { } window) return;
        try
        {
            var hwnd = WinRT.Interop.WindowNative.GetWindowHandle(window);
            if (hwnd != IntPtr.Zero)
            {
                if (IsIconic(hwnd)) ShowWindow(hwnd, SwRestore);
                SetForegroundWindow(hwnd);
            }
            window.Activate();
        }
        catch (Exception ex)
        {
            System.Diagnostics.Debug.WriteLine($"Unable to focus existing window: {ex.Message}");
        }
    }

    public static void ConfigureWebView(WebView2 webView)
    {
        if (Kind is null) return;
        webView.CoreWebView2Initialized -= OnCoreWebView2Initialized;
        webView.CoreWebView2Initialized += OnCoreWebView2Initialized;
        if (webView.CoreWebView2 is { } core) Configure(core);
    }

    private static void OnCoreWebView2Initialized(WebView2 sender, CoreWebView2InitializedEventArgs args)
    {
        if (sender.CoreWebView2 is { } core) Configure(core);
    }

    private static void Configure(CoreWebView2 core)
    {
        if (Kind is not { } kind) return;
        var key = MacWorkspaceNavigation.Key(kind);
        var marker = StandaloneWorkspaceRoutes.UserAgentPrefix + key;
        if (core.Settings.UserAgent.Contains(marker, StringComparison.Ordinal)) return;
        core.Settings.UserAgent += " " + marker;
        _ = core.AddScriptToExecuteOnDocumentCreatedAsync($"window.__gwsStandaloneWorkspace = '{key}';");
        // A page that began loading before the marker was set loads again with it.
        if (Uri.TryCreate(core.Source, UriKind.Absolute, out var source) && source.Scheme == Uri.UriSchemeHttps)
            core.Reload();
    }

    [DllImport("shell32.dll", CharSet = CharSet.Unicode)]
    private static extern int SetCurrentProcessExplicitAppUserModelID(string appId);

    [DllImport("user32.dll")]
    private static extern bool SetForegroundWindow(IntPtr hWnd);

    [DllImport("user32.dll")]
    private static extern bool ShowWindow(IntPtr hWnd, int nCmdShow);

    [DllImport("user32.dll")]
    private static extern bool IsIconic(IntPtr hWnd);
}
