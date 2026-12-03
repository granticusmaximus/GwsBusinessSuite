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
        [UserPreferenceKeys.DensityOffer] = [DensityOffers.Unanswered, DensityOffers.Answered]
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
    private static readonly HashSet<string> SentinelJsonKeys = [SentinelSidebar, SentinelTabs, SentinelLayouts];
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
