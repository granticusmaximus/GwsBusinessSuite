namespace GwsBusinessSuite.Application.AdminPortal;

// Per-person admin settings (shell redesign R4): today only the layout density. Each key has a
// fixed set of values, and an unset or unknown stored value reads as the key's default.
public interface IUserPreferenceService
{
    Task<string> GetAsync(string username, string key, CancellationToken ct = default);
    Task SetAsync(string username, string key, string value, CancellationToken ct = default);
}

public static class UserPreferenceKeys
{
    public const string Density = "density";
    // Whether the person has answered the one-time compact-layout offer (T5, 06-11-26).
    public const string DensityOffer = "density-offer";
    // Which intelligence view the person works in (11-12-26): The Brief, Watch Floor or Atlas.
    public const string IntelView = "intel-view";
    // Admin color theme synced between browsers and the Mac app (16-12-26).
    public const string Theme = "theme";
}

public static class ThemePreferences
{
    public const string System = "system";
    public const string Dark = "dark";
    public const string Light = "light";
}

public static class IntelViews
{
    public const string Brief = "brief";
    public const string Floor = "floor";
    public const string Atlas = "atlas";
}

public static class DensityOffers
{
    public const string Unanswered = "unanswered";
    public const string Answered = "answered";
}

public static class Densities
{
    public const string Comfortable = "comfortable";
    public const string Compact = "compact";
}

public static class UserPreferenceRules
{
    // The first value of each key is its default.
    private static readonly Dictionary<string, string[]> Values = new(StringComparer.Ordinal)
    {
        [UserPreferenceKeys.Density] = [Densities.Comfortable, Densities.Compact],
        [UserPreferenceKeys.DensityOffer] = [DensityOffers.Unanswered, DensityOffers.Answered],
        [UserPreferenceKeys.IntelView] = [IntelViews.Brief, IntelViews.Floor, IntelViews.Atlas],
        [UserPreferenceKeys.Theme] = [ThemePreferences.System, ThemePreferences.Dark, ThemePreferences.Light]
    };

    // A family of keys whose values can't be listed: each board's filters (Boards K3), a small JSON
    // object per board, defaulting to "{}".
    private const string BoardFiltersPrefix = "boards:filters:";
    private const int MaxBoardFiltersLength = 2000;

    public static string BoardFilters(Guid databaseId) => BoardFiltersPrefix + databaseId.ToString("N");

    // Sentinel's own per-person layout (03-12-26): F-283 sidebar sections, F-012 open tabs and
    // F-011 saved layouts, each a JSON object defaulting to "{}".
    public const string SentinelSidebar = "sentinel:sidebar";
    public const string SentinelTabs = "sentinel:tabs";
    public const string SentinelLayouts = "sentinel:layouts";
    public const string SentinelPageWidgets = "sentinel:page-widgets";
    public const string SentinelCustomEmojis = "sentinel:custom-emojis";
    public const string SentinelWidgetLibrary = "sentinel:widget-library";
    public const string SentinelSmartFolders = "sentinel:smart-folders";
    public const string SentinelSchemaTrash = "sentinel:schema-trash";
    public const string SentinelGovernance = "sentinel:governance";
    public const string SentinelArtifacts = "sentinel:artifacts";
    public const string SentinelPlanner = "sentinel:planner";
    // F-410 (03-12-26): the notification kinds a person turned off, {"muted":[...]}.
    public const string Notifications = "notifications";
    // The alert digest email (11-12-26): AlertDigest's {"every","to","sentAt"}.
    public const string AlertDigest = "notifications:digest";
    // Email notifications (12-12-26): NotificationEmails' {"now","privacy","looks","looksSentAt"}.
    public const string NotificationEmail = "notifications:email";
    private static readonly HashSet<string> SentinelJsonKeys =
    [
        SentinelSidebar, SentinelTabs, SentinelLayouts, SentinelPageWidgets,
        SentinelCustomEmojis, SentinelWidgetLibrary, SentinelSmartFolders,
        SentinelSchemaTrash, SentinelGovernance, SentinelArtifacts, SentinelPlanner,
        Notifications, AlertDigest, NotificationEmail
    ];
    private const int MaxSentinelJsonLength = 16000;

    private static bool IsJsonKey(string key) => key.StartsWith(BoardFiltersPrefix, StringComparison.Ordinal) || SentinelJsonKeys.Contains(key);

    public static string DefaultFor(string key) => IsJsonKey(key) ? "{}" : ValuesFor(key)[0];

    public static bool IsAllowed(string key, string value) => IsJsonKey(key)
        ? value.Length <= (SentinelJsonKeys.Contains(key) ? MaxSentinelJsonLength : MaxBoardFiltersLength) && IsJsonObject(value)
        : ValuesFor(key).Contains(value, StringComparer.Ordinal);

    private static bool IsJsonObject(string value)
    {
        try { return System.Text.Json.Nodes.JsonNode.Parse(value) is System.Text.Json.Nodes.JsonObject; }
        catch (System.Text.Json.JsonException) { return false; }
    }

    private static string[] ValuesFor(string key) =>
        Values.TryGetValue(key, out var values) ? values : throw new ArgumentException($"Unknown preference '{key}'.");
}

// F-410 notification settings (03-12-26): kinds (InboxItem.Kind) a person doesn't want in the
// bell or as phone/desktop pushes.
public static class NotificationMutes
{
    public static IReadOnlySet<string> Parse(string? json)
    {
        try
        {
            if (System.Text.Json.Nodes.JsonNode.Parse(string.IsNullOrWhiteSpace(json) ? "{}" : json) is System.Text.Json.Nodes.JsonObject root
                && root["muted"] is System.Text.Json.Nodes.JsonArray muted)
                return muted.Where(item => item?.GetValueKind() == System.Text.Json.JsonValueKind.String).Select(item => item!.GetValue<string>()).ToHashSet(StringComparer.Ordinal);
        }
        catch (System.Text.Json.JsonException) { }
        return new HashSet<string>(StringComparer.Ordinal);
    }

    public static string Serialize(IEnumerable<string> muted) =>
        new System.Text.Json.Nodes.JsonObject { ["muted"] = new System.Text.Json.Nodes.JsonArray(muted.Distinct(StringComparer.Ordinal).Order(StringComparer.Ordinal).Select(kind => (System.Text.Json.Nodes.JsonNode?)kind).ToArray()) }.ToJsonString();
}
