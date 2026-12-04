using GwsBusinessSuite.Application.NativeApp;

namespace GwsBusinessSuite.App;

internal enum MacWorkspaceKind
{
    Sentinel,
    Kanban,
    Overwatch,
    WorldNews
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
        _ => throw new ArgumentOutOfRangeException(nameof(kind))
    };

    public static string Title(MacWorkspaceKind kind) => kind switch
    {
        MacWorkspaceKind.Sentinel => "Sentinel",
        MacWorkspaceKind.Kanban => "Kanban",
        MacWorkspaceKind.Overwatch => "Overwatch",
        MacWorkspaceKind.WorldNews => "World News",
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
        _ => null
    };

    public static MacWorkspaceKind? FromBundleId(string? bundleId) =>
        bundleId is not null && bundleId.StartsWith(BundlePrefix, StringComparison.Ordinal)
            ? FromKey(bundleId[BundlePrefix.Length..])
            : null;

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
