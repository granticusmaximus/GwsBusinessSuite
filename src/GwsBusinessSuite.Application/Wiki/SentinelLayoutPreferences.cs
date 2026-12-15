using System.Text.Json;
using System.Text.Json.Nodes;

namespace GwsBusinessSuite.Application.Wiki;

// F-283 (03-12-26): the sections above Sentinel's page tree, which a person can hide and reorder.
// Stored per person (UserPreferenceRules.SentinelSidebar) as {"order":[...],"hidden":[...]}.
public static class SentinelSidebarSections
{
    public const string Saved = "saved";
    public const string Favorites = "favorites";
    public const string Recent = "recent";
    public const string MyWork = "mywork";
    public const string Review = "review";
    public const string Mentions = "mentions";

    public static readonly IReadOnlyList<string> Default = [Saved, Favorites, Recent, MyWork, Review, Mentions];

    public static string Label(string section) => section switch
    {
        Saved => "Saved searches",
        Favorites => "Favorites",
        Recent => "Recent",
        MyWork => "My work",
        Review => "Needs review",
        Mentions => "Mentions",
        _ => section
    };

    public sealed record Layout(IReadOnlyList<string> Order, IReadOnlySet<string> Hidden)
    {
        public IEnumerable<string> Visible => Order.Where(section => !Hidden.Contains(section));
    }

    // Unknown sections are dropped and missing ones appended, so a section added later shows up.
    public static Layout Parse(string? json)
    {
        var order = new List<string>();
        var hidden = new HashSet<string>(StringComparer.Ordinal);
        try
        {
            if (JsonNode.Parse(string.IsNullOrWhiteSpace(json) ? "{}" : json) is JsonObject root)
            {
                if (root["order"] is JsonArray savedOrder)
                    foreach (var item in savedOrder)
                        if (item?.GetValueKind() == JsonValueKind.String && item.GetValue<string>() is { } section && Default.Contains(section) && !order.Contains(section))
                            order.Add(section);
                if (root["hidden"] is JsonArray savedHidden)
                    foreach (var item in savedHidden)
                        if (item?.GetValueKind() == JsonValueKind.String && item.GetValue<string>() is { } section && Default.Contains(section))
                            hidden.Add(section);
            }
        }
        catch (JsonException) { }
        order.AddRange(Default.Where(section => !order.Contains(section)));
        return new Layout(order, hidden);
    }

    public static string Serialize(Layout layout) => new JsonObject
    {
        ["order"] = new JsonArray(layout.Order.Select(section => (JsonNode?)section).ToArray()),
        ["hidden"] = new JsonArray(layout.Hidden.Order(StringComparer.Ordinal).Select(section => (JsonNode?)section).ToArray())
    }.ToJsonString();

    public static Layout Move(Layout layout, string section, int offset)
    {
        var order = layout.Order.ToList();
        var index = order.IndexOf(section);
        var target = index + offset;
        if (index < 0 || target < 0 || target >= order.Count) return layout;
        (order[index], order[target]) = (order[target], order[index]);
        return layout with { Order = order };
    }

    public static Layout Toggle(Layout layout, string section, bool visible)
    {
        var hidden = layout.Hidden.ToHashSet(StringComparer.Ordinal);
        if (visible) hidden.Remove(section); else hidden.Add(section);
        return layout with { Hidden = hidden };
    }
}

// F-012 / F-011 (03-12-26): the pages and databases a person has open as tabs, and the
// arrangements (tabs plus the page open to the side) they saved by name.
public sealed record SentinelTab(Guid Id, bool IsDatabase);

public sealed record SentinelSavedLayout(string Name, IReadOnlyList<SentinelTab> Tabs, Guid? SidePageId);

public static class SentinelTabs
{
    public const int MaxTabs = 12;
    public const int MaxLayouts = 20;
    public const int MaxLayoutNameLength = 60;

    // Opening an item adds a tab for it (newest last), unless it already has one. Past the limit
    // the oldest tab that isn't the active one closes.
    public static IReadOnlyList<SentinelTab> Open(IReadOnlyList<SentinelTab> tabs, SentinelTab tab)
    {
        if (tabs.Contains(tab)) return tabs;
        var next = tabs.Append(tab).ToList();
        while (next.Count > MaxTabs) next.RemoveAt(0);
        return next;
    }

    // Closing a tab; returns the tab to show next (its right-hand neighbour, else its left), or
    // null when none is left or the closed tab wasn't the active one.
    public static (IReadOnlyList<SentinelTab> Tabs, SentinelTab? Next) Close(IReadOnlyList<SentinelTab> tabs, SentinelTab tab, SentinelTab? active)
    {
        var index = tabs.ToList().IndexOf(tab);
        if (index < 0) return (tabs, null);
        var next = tabs.Where(item => item != tab).ToList();
        if (tab != active || next.Count == 0) return (next, null);
        return (next, next[Math.Min(index, next.Count - 1)]);
    }

    public static IReadOnlyList<SentinelTab> ParseTabs(string? json) =>
        ReadTabs(Root(json)?["tabs"] as JsonArray);

    public static string SerializeTabs(IReadOnlyList<SentinelTab> tabs) =>
        new JsonObject { ["tabs"] = WriteTabs(tabs) }.ToJsonString();

    public static IReadOnlyList<SentinelSavedLayout> ParseLayouts(string? json)
    {
        var layouts = new List<SentinelSavedLayout>();
        if (Root(json)?["layouts"] is not JsonArray items) return layouts;
        foreach (var item in items.OfType<JsonObject>())
        {
            var name = item["name"]?.GetValueKind() == JsonValueKind.String ? item["name"]!.GetValue<string>().Trim() : string.Empty;
            if (name.Length == 0 || layouts.Any(layout => string.Equals(layout.Name, name, StringComparison.OrdinalIgnoreCase))) continue;
            Guid? side = item["side"]?.GetValueKind() == JsonValueKind.String && Guid.TryParse(item["side"]!.GetValue<string>(), out var id) ? id : null;
            layouts.Add(new SentinelSavedLayout(name, ReadTabs(item["tabs"] as JsonArray), side));
            if (layouts.Count == MaxLayouts) break;
        }
        return layouts;
    }

    // Saving a layout under a name already used replaces it.
    public static IReadOnlyList<SentinelSavedLayout> SaveLayout(IReadOnlyList<SentinelSavedLayout> layouts, SentinelSavedLayout layout)
    {
        var name = layout.Name.Trim();
        if (name.Length == 0) throw new ArgumentException("Give the layout a name.");
        if (name.Length > MaxLayoutNameLength) throw new ArgumentException($"Keep the name to {MaxLayoutNameLength} characters.");
        var rest = layouts.Where(item => !string.Equals(item.Name, name, StringComparison.OrdinalIgnoreCase)).ToList();
        if (rest.Count >= MaxLayouts) throw new ArgumentException($"You can keep up to {MaxLayouts} layouts; delete one first.");
        rest.Add(layout with { Name = name, Tabs = layout.Tabs.Take(MaxTabs).ToList() });
        return rest;
    }

    public static string SerializeLayouts(IReadOnlyList<SentinelSavedLayout> layouts) => new JsonObject
    {
        ["layouts"] = new JsonArray(layouts.Select(layout => (JsonNode?)new JsonObject
        {
            ["name"] = layout.Name,
            ["tabs"] = WriteTabs(layout.Tabs),
            ["side"] = layout.SidePageId?.ToString()
        }).ToArray())
    }.ToJsonString();

    private static JsonObject? Root(string? json)
    {
        try { return JsonNode.Parse(string.IsNullOrWhiteSpace(json) ? "{}" : json) as JsonObject; }
        catch (JsonException) { return null; }
    }

    private static List<SentinelTab> ReadTabs(JsonArray? items)
    {
        var tabs = new List<SentinelTab>();
        if (items is null) return tabs;
        foreach (var item in items.OfType<JsonObject>())
        {
            if (item["id"]?.GetValueKind() != JsonValueKind.String || !Guid.TryParse(item["id"]!.GetValue<string>(), out var id)) continue;
            var tab = new SentinelTab(id, item["db"]?.GetValueKind() == JsonValueKind.True);
            if (!tabs.Contains(tab)) tabs.Add(tab);
            if (tabs.Count == MaxTabs) break;
        }
        return tabs;
    }

    private static JsonArray WriteTabs(IReadOnlyList<SentinelTab> tabs) =>
        new(tabs.Select(tab => (JsonNode?)new JsonObject { ["id"] = tab.Id.ToString(), ["db"] = tab.IsDatabase }).ToArray());
}

// F-573 metadata visibility and F-571 optional automatic widgets (15-12-26): per-person toggles
// controlling whether page metadata chrome and automatic context widgets (Backlinks, Connections,
// Dependencies) are shown on Sentinel pages.
public sealed record SentinelPageWidgetSettings(
    bool ShowMetadata = true,
    bool ShowAutomaticWidgets = true,
    bool ShowBacklinks = true,
    bool ShowConnections = true,
    bool ShowDependencies = true)
{
    public static SentinelPageWidgetSettings Default { get; } = new();

    public static SentinelPageWidgetSettings Parse(string? json)
    {
        if (string.IsNullOrWhiteSpace(json)) return Default;
        try
        {
            if (JsonNode.Parse(json) is not JsonObject root) return Default;
            bool Read(string key, bool fallback) =>
                root[key]?.GetValueKind() is JsonValueKind.True or JsonValueKind.False
                    ? root[key]!.GetValue<bool>()
                    : fallback;
            return new SentinelPageWidgetSettings(
                Read("showMetadata", true),
                Read("showAutomaticWidgets", true),
                Read("showBacklinks", true),
                Read("showConnections", true),
                Read("showDependencies", true));
        }
        catch (JsonException) { return Default; }
    }

    public static string Serialize(SentinelPageWidgetSettings settings) => new JsonObject
    {
        ["showMetadata"] = settings.ShowMetadata,
        ["showAutomaticWidgets"] = settings.ShowAutomaticWidgets,
        ["showBacklinks"] = settings.ShowBacklinks,
        ["showConnections"] = settings.ShowConnections,
        ["showDependencies"] = settings.ShowDependencies
    }.ToJsonString();
}
