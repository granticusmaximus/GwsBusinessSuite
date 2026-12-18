using GwsBusinessSuite.Application.NativeApp;

namespace GwsBusinessSuite.App;

internal enum MacWorkspaceKind
{
    Sentinel,
    Kanban,
    Overwatch,
    WorldNews,
    ThreatIntel
}

internal enum StandaloneNavigationDestination
{
    Allow,
    Home,
    SentinelEditor,
    External,
    Block
}

internal static class MacWorkspaceNavigation
{
    private const string BundlePrefix = "net.gwsapp.businesssuite.workspace.";
    public const string LocationKey = "gws.window.location";

    public static string Key(MacWorkspaceKind kind) => kind switch
    {
        MacWorkspaceKind.Sentinel => "sentinel",
        MacWorkspaceKind.Kanban => "kanban",
        MacWorkspaceKind.Overwatch => "overwatch",
        MacWorkspaceKind.WorldNews => "world-news",
        MacWorkspaceKind.ThreatIntel => "threat-intel",
        _ => throw new ArgumentOutOfRangeException(nameof(kind))
    };

    public static string Title(MacWorkspaceKind kind) => kind switch
    {
        MacWorkspaceKind.Sentinel => "Sentinel",
        MacWorkspaceKind.Kanban => "Kanban",
        MacWorkspaceKind.Overwatch => "Overwatch",
        MacWorkspaceKind.WorldNews => "World News",
        MacWorkspaceKind.ThreatIntel => "Threat Intelligence",
        _ => throw new ArgumentOutOfRangeException(nameof(kind))
    };

    public static string Path(MacWorkspaceKind kind) =>
        StandaloneWorkspaceRoutes.Home(Key(kind)) ?? throw new ArgumentOutOfRangeException(nameof(kind));

    public static MacWorkspaceKind? FromKey(string? key) => key switch
    {
        "sentinel" => MacWorkspaceKind.Sentinel,
        "kanban" => MacWorkspaceKind.Kanban,
        "overwatch" => MacWorkspaceKind.Overwatch,
        "world-news" => MacWorkspaceKind.WorldNews,
        "threat-intel" => MacWorkspaceKind.ThreatIntel,
        _ => null
    };

    public static MacWorkspaceKind? FromBundleId(string? bundleId) =>
        bundleId is not null && bundleId.StartsWith(BundlePrefix, StringComparison.Ordinal)
            ? FromKey(bundleId[BundlePrefix.Length..])
            : null;

    // Windows (14-12-26): one install and one program. The Sentinel and Kanban shortcuts start it
    // with --workspace <key>; a gws-workspace-<key>:// link (another workspace's page) adds
    // --launch <link>, and only that workspace's own pages are taken from it.
    public static (MacWorkspaceKind? Kind, string? LaunchPath) FromCommandLine(IReadOnlyList<string> args)
    {
        MacWorkspaceKind? kind = null;
        string? link = null;
        for (var i = 0; i < args.Count - 1; i++)
        {
            if (args[i] == "--workspace") kind = FromKey(args[i + 1]);
            else if (args[i] == "--launch") link = args[i + 1];
        }
        if (kind is not { } workspace) return (null, null);
        return (workspace, Uri.TryCreate(link, UriKind.Absolute, out var uri) ? LaunchPath(workspace, uri) : null);
    }

    // The taskbar identity: each workspace pins and groups as its own app, like the Dock on the
    // Mac. The installer gives each shortcut the same id (scripts/windows/gws-business-suite.iss).
    public static string WindowsAppId(MacWorkspaceKind? kind) =>
        kind is { } workspace ? "GWS.BusinessSuite." + Key(workspace) : "GWS.BusinessSuite";

    public static MacWorkspaceKind? SceneKind(IReadOnlyDictionary<string, string?>? state, bool mainWindowOpen)
    {
        if (state is not null && state.TryGetValue(SentinelWindowNavigation.KindKey, out var saved)
            && FromKey(saved) is { } kind) return kind;
        return mainWindowOpen ? MacWorkspaceKind.Sentinel : null;
    }

    public static MacWorkspaceKind? EffectiveSceneKind(MacWorkspaceKind? standalone,
        IReadOnlyDictionary<string, string?>? state, bool mainWindowOpen) =>
        standalone ?? SceneKind(state, mainWindowOpen);

    public static string LaunchScheme(MacWorkspaceKind kind) => "gws-workspace-" + Key(kind);

    // 12-12-26: a link from one workspace into another (Overwatch's People intelligence pin into
    // People search) opens that workspace's own app at the page. ?path= carries the page.
    public static string LaunchUrl(MacWorkspaceKind kind, string? pathAndQuery = null) =>
        LaunchScheme(kind) + "://open" + (string.IsNullOrEmpty(pathAndQuery) ? "" : "?path=" + Uri.EscapeDataString(pathAndQuery));

    // The other workspace a same-site page belongs to, if any.
    public static MacWorkspaceKind? OwnerOf(string baseUrl, Uri uri, MacWorkspaceKind except) =>
        IsSameOrigin(baseUrl, uri)
            ? Enum.GetValues<MacWorkspaceKind>().Where(k => k != except).Cast<MacWorkspaceKind?>()
                .FirstOrDefault(k => IsWorkspacePath(k!.Value, uri.AbsolutePath))
            : null;

    // The page a launch link asks this workspace to open: only one of its own pages, as a path.
    public static string? LaunchPath(MacWorkspaceKind kind, Uri link)
    {
        if (link.Scheme != LaunchScheme(kind) || link.Host != "open") return null;
        var query = link.Query.TrimStart('?').Split('&', StringSplitOptions.RemoveEmptyEntries)
            .Select(part => part.Split('=', 2))
            .FirstOrDefault(pair => pair[0] == "path");
        if (query is not { Length: 2 }) return null;
        var path = Uri.UnescapeDataString(query[1]);
        if (!path.StartsWith('/') || path.StartsWith("//", StringComparison.Ordinal)) return null;
        var pathOnly = path.Split('?', '#')[0];
        return IsWorkspacePath(kind, pathOnly) ? path : null;
    }

    public static bool IsWorkspacePath(MacWorkspaceKind kind, string path) =>
        StandaloneWorkspaceRoutes.IsWorkspacePath(Key(kind), path);

    public static bool CanDownload(string baseUrl, MacWorkspaceKind kind, Uri uri) =>
        IsSameOrigin(baseUrl, uri) && StandaloneWorkspaceRoutes.IsDownloadPath(Key(kind), uri.AbsolutePath);

    public static StandaloneNavigationDestination ClassifyStandalone(string baseUrl, MacWorkspaceKind kind, Uri uri)
    {
        if (!IsSameOrigin(baseUrl, uri))
            return uri.Scheme is "https" or "http" or "mailto" or "tel"
                ? StandaloneNavigationDestination.External
                : StandaloneNavigationDestination.Block;

        var path = uri.AbsolutePath.TrimEnd('/');
        var key = Key(kind);
        // The site root is the public home page, which no workspace shows. A redirect there
        // (an older server's sign-in fallback, for one) opens this workspace's home instead.
        if (path.Length == 0 || path.Equals("/admin", StringComparison.OrdinalIgnoreCase))
            return StandaloneNavigationDestination.Home;
        if (StandaloneWorkspaceRoutes.IsSentinelAlias(key, path))
            return StandaloneNavigationDestination.SentinelEditor;
        return StandaloneWorkspaceRoutes.CanNavigate(key, path)
            ? StandaloneNavigationDestination.Allow
            : StandaloneNavigationDestination.Block;
    }

    private static bool IsSignInDashboard(string baseUrl, Uri uri) =>
        IsSameOrigin(baseUrl, uri)
        && uri.AbsolutePath.TrimEnd('/').Equals("/admin", StringComparison.OrdinalIgnoreCase);

    public static bool ShouldReturnAfterSignIn(string baseUrl, Uri current, Uri destination) =>
        IsSignInDashboard(baseUrl, current) && !IsSignInDashboard(baseUrl, destination);

    // Sign in with Touch ID (18-12-26, Grant: "automatically pop Touch ID right away" when the
    // session has expired). Once per visit to the sign-in page, on this server, with Touch ID set
    // up, and not straight after Touch ID itself was refused (error=touchid) or the app's own
    // hand-off failed (error=device): then the password form is the way in.
    public static bool ShouldPromptTouchIdOnLoginPage(string baseUrl, string? url, bool touchIdSetUp, bool alreadyPrompted) =>
        touchIdSetUp
        && !alreadyPrompted
        && Uri.TryCreate(url, UriKind.Absolute, out var uri)
        && IsSameOrigin(baseUrl, uri)
        && uri.AbsolutePath.TrimEnd('/').Equals("/admin/login", StringComparison.OrdinalIgnoreCase)
        && !uri.Query.Contains("error=touchid", StringComparison.OrdinalIgnoreCase)
        && !uri.Query.Contains("error=device", StringComparison.OrdinalIgnoreCase);

    // Where the sign-in page was sending the person (its ReturnUrl), when that's a local path.
    public static string? LoginReturnPath(string? url)
    {
        if (!Uri.TryCreate(url, UriKind.Absolute, out var uri)) return null;
        foreach (var pair in uri.Query.TrimStart('?').Split('&', StringSplitOptions.RemoveEmptyEntries))
        {
            var separator = pair.IndexOf('=');
            if (separator <= 0 || !pair[..separator].Equals("returnUrl", StringComparison.OrdinalIgnoreCase)) continue;
            var value = Uri.UnescapeDataString(pair[(separator + 1)..].Replace('+', ' '));
            return value.StartsWith('/') && !value.StartsWith("//", StringComparison.Ordinal) && !value.StartsWith("/\\", StringComparison.Ordinal)
                ? value
                : null;
        }
        return null;
    }

    public static string? SafeLocation(string baseUrl, MacWorkspaceKind kind, string? location)
    {
        if (!Uri.TryCreate(location, UriKind.Absolute, out var uri) || !IsSameOrigin(baseUrl, uri))
            return null;
        if (!IsWorkspacePath(kind, uri.AbsolutePath)) return null;
        return kind == MacWorkspaceKind.Sentinel
            && uri.AbsolutePath.TrimEnd('/').Equals(SentinelWindowNavigation.WindowPath, StringComparison.OrdinalIgnoreCase)
                ? SentinelWindowNavigation.WindowUrl(baseUrl, uri.Query) + uri.Fragment
                : uri.AbsoluteUri;
    }

    // Restore only this workspace, never a login handoff or an external URL.
    public static string StartUrl(string baseUrl, MacWorkspaceKind kind, string? location, string? sentinelQuery = null) =>
        SafeLocation(baseUrl, kind, location)
        ?? (kind == MacWorkspaceKind.Sentinel
            ? SentinelWindowNavigation.WindowUrl(baseUrl, sentinelQuery)
            : baseUrl.TrimEnd('/') + Path(kind));

    public static bool IsSameOrigin(string baseUrl, Uri uri) =>
        Uri.TryCreate(baseUrl, UriKind.Absolute, out var origin)
        && uri.Scheme == Uri.UriSchemeHttps
        && uri.Scheme == origin.Scheme
        && string.Equals(uri.Host, origin.Host, StringComparison.OrdinalIgnoreCase)
        && uri.Port == origin.Port
        && string.IsNullOrEmpty(uri.UserInfo);
}
