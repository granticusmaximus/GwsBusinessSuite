using System.Text.RegularExpressions;

namespace GwsBusinessSuite.Application.NativeApp;

/// <summary>Document routes shared by the Mac WebView, the web host and the Blazor guard.</summary>
public static class StandaloneWorkspaceRoutes
{
    public const string UserAgentPrefix = "GWSStandalone/";
    private const string Id = "[0-9a-f]{8}(?:-[0-9a-f]{4}){3}-[0-9a-f]{12}";
    // Touch ID / Face ID sign-in is back (18-12-26): the Mac app's key and a passkey.
    private const string SignIn = "admin/(?:login|access-denied)"
        + "|auth/(?:login|logout|device-login(?:/web)?|touchid/(?:challenge|web-login)|passkey/(?:options|login))";

    public static string? Home(string key) => key switch
    {
        "sentinel" => "/admin/sentinel/window",
        "kanban" => "/admin/boards",
        "overwatch" => "/admin/osint",
        "world-news" => "/admin/world-news",
        // 12-12-26 (Grant): Threat Intelligence as its own app, like the others.
        "threat-intel" => "/admin/threat-intel",
        _ => null
    };

    private static string Workspace(string key) => key switch
    {
        "sentinel" => "admin/sentinel/(?:window|present/" + Id + ")",
        "kanban" => "admin/(?:boards(?:/[^/]+)?|shared-boards)",
        "overwatch" => "admin/(?:osint(?:/.*)?|field-kit/" + Id + ")",
        "world-news" => "admin/world-news(?:/.*)?|world-news/(?:live|corrections)(?:/[^/]+)?|tip",
        "threat-intel" => "admin/threat-intel(?:/.*)?",
        _ => throw new ArgumentOutOfRangeException(nameof(key))
    };

    private static string? Download(string key) => key switch
    {
        "sentinel" => "admin/sentinel/(?:files/" + Id + "|pages/" + Id + @"/export\.(?:md|pdf|docx)"
            + "|databases/" + Id + @"/export\.csv)",
        "overwatch" => "admin/api/overwatch/incident-report",
        "world-news" => @"admin/world-news/events/[^/]+/(?:document|dossier)\.pdf|world-news/shared/[^/]+\.pdf",
        "threat-intel" => "admin/threat-intel/cases/" + Id + "/(?:evidence/" + Id + @"|report\.[a-z]+)",
        _ => null
    };

    public static bool IsSentinelAlias(string key, string path) =>
        key == "sentinel" && Matches("admin/(?:sentinel|wiki)", path);

    public static bool IsWorkspacePath(string key, string path) =>
        Home(key) is not null && Matches(Workspace(key), path);

    public static bool IsSignInPath(string path) => Matches(SignIn, path);

    public static bool IsDownloadPath(string key, string path) =>
        Download(key) is { } download && Matches(download, path);

    public static bool IsFormAction(string key, string path) =>
        key == "world-news" && Matches("api/world-news/tips", path);

    public static bool CanNavigate(string key, string path) =>
        IsWorkspacePath(key, path) || IsSignInPath(path) || IsDownloadPath(key, path) || IsSentinelAlias(key, path);

    // The same pattern runs in JavaScript. All matching is against the URL's path only.
    public static string NavigationPattern(string key)
    {
        var routes = Workspace(key) + "|" + SignIn;
        if (key == "sentinel") routes += "|admin/(?:sentinel|wiki)";
        if (key == "world-news") routes += "|api/world-news/tips";
        if (Download(key) is { } download) routes += "|" + download;
        return Anchor(routes);
    }

    private static string Anchor(string routes) => "^/(?:" + routes + ")/*$";

    private static bool Matches(string routes, string path) =>
        Regex.IsMatch(path, Anchor(routes), RegexOptions.IgnoreCase | RegexOptions.CultureInvariant);
}
