namespace GwsBusinessSuite.App;

internal enum MacWorkspaceKind
{
    Sentinel,
    Kanban,
    Overwatch,
    WorldNews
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

    public static string Path(MacWorkspaceKind kind) => kind switch
    {
        MacWorkspaceKind.Sentinel => SentinelWindowNavigation.WindowPath,
        MacWorkspaceKind.Kanban => "/admin/boards",
        MacWorkspaceKind.Overwatch => "/admin/osint",
        MacWorkspaceKind.WorldNews => "/admin/world-news",
        _ => throw new ArgumentOutOfRangeException(nameof(kind))
    };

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

    private static bool IsSignInDashboard(string baseUrl, Uri uri) =>
        IsSameOrigin(baseUrl, uri)
        && uri.AbsolutePath.TrimEnd('/').Equals("/admin", StringComparison.OrdinalIgnoreCase);

    public static bool ShouldReturnAfterSignIn(string baseUrl, Uri current, Uri destination) =>
        IsSignInDashboard(baseUrl, current) && !IsSignInDashboard(baseUrl, destination);

    public static string? SafeLocation(string baseUrl, MacWorkspaceKind kind, string? location)
    {
        if (!Uri.TryCreate(location, UriKind.Absolute, out var uri) || !IsSameOrigin(baseUrl, uri))
            return null;
        if (kind == MacWorkspaceKind.Sentinel)
        {
            return uri.AbsolutePath.Equals(SentinelWindowNavigation.WindowPath, StringComparison.OrdinalIgnoreCase)
                ? SentinelWindowNavigation.WindowUrl(baseUrl, uri.Query)
                : null;
        }
        if ((uri.AbsolutePath.Equals("/admin", StringComparison.OrdinalIgnoreCase)
                || uri.AbsolutePath.StartsWith("/admin/", StringComparison.OrdinalIgnoreCase))
            && !uri.AbsolutePath.Equals("/admin/login", StringComparison.OrdinalIgnoreCase)
            && !uri.AbsolutePath.StartsWith("/admin/login/", StringComparison.OrdinalIgnoreCase))
            return uri.AbsoluteUri;
        return null;
    }

    // Restore only same-origin admin pages, never a login handoff or an external URL.
    public static string StartUrl(string baseUrl, MacWorkspaceKind kind, string? location, string? sentinelQuery = null) =>
        SafeLocation(baseUrl, kind, location)
        ?? (kind == MacWorkspaceKind.Sentinel
            ? SentinelWindowNavigation.WindowUrl(baseUrl, sentinelQuery)
            : baseUrl.TrimEnd('/') + Path(kind));

    private static bool IsSameOrigin(string baseUrl, Uri uri) =>
        Uri.TryCreate(baseUrl, UriKind.Absolute, out var origin)
        && uri.Scheme == Uri.UriSchemeHttps
        && uri.Scheme == origin.Scheme
        && string.Equals(uri.Host, origin.Host, StringComparison.OrdinalIgnoreCase)
        && uri.Port == origin.Port
        && string.IsNullOrEmpty(uri.UserInfo);
}
