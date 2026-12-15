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
    private static readonly (MacWorkspaceKind? Kind, string? LaunchPath) Launch =
        MacWorkspaceNavigation.FromCommandLine(Environment.GetCommandLineArgs());

    public static MacWorkspaceKind? Kind => Launch.Kind;

    // The page a gws-workspace-<key>:// link asked for, if it started this program.
    public static string? LaunchPath => Launch.LaunchPath;

    // Before the first window, so the taskbar groups this process under its own shortcut.
    public static void SetTaskbarIdentity()
    {
        var result = SetCurrentProcessExplicitAppUserModelID(MacWorkspaceNavigation.WindowsAppId(Kind));
        if (result != 0) System.Diagnostics.Debug.WriteLine($"Taskbar identity not set: 0x{result:X8}");
    }

    public static void ConfigureWindow(Microsoft.UI.Xaml.Window window)
    {
        if (Kind is not { } kind) return;
        window.Title = "GWS " + MacWorkspaceNavigation.Title(kind);
        var icon = Path.Combine(AppContext.BaseDirectory, "WorkspaceIcons", MacWorkspaceNavigation.Key(kind) + ".ico");
        if (File.Exists(icon)) window.AppWindow.SetIcon(icon);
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
}
