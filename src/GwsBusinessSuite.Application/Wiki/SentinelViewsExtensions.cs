using System.Globalization;
using System.Text.Json;
using System.Text.Json.Nodes;
using GwsBusinessSuite.Domain.Entities;

namespace GwsBusinessSuite.Application.Wiki;

/// <summary>
/// Views P2/P3 capabilities (15-12-26):
/// - F-076 Custom interface designer (composed multi-widget pages/dashboards over databases)
/// - F-086 Gantt baseline comparison (planned vs. actual schedule variance)
/// </summary>
public sealed record SentinelInterfacePanel(
    string Id,
    string Kind,
    string Title,
    int ColumnSpan,
    Guid? DatabaseId = null,
    Guid? ViewId = null,
    string? MetricPropertyId = null,
    string? MarkdownBody = null);

public sealed record SentinelInterfaceLayout(
    string Title,
    int Columns,
    IReadOnlyList<SentinelInterfacePanel> Panels)
{
    public static SentinelInterfaceLayout Empty(string title = "Custom Interface") => new(title, 12, []);
}

public static class SentinelInterfaceDesigner
{
    public static readonly IReadOnlySet<string> AllowedKinds = new HashSet<string>(StringComparer.OrdinalIgnoreCase)
    {
        "kpi", "table", "chart", "form", "markdown", "record-detail"
    };

    public static SentinelInterfaceLayout AddPanel(SentinelInterfaceLayout layout, SentinelInterfacePanel panel)
    {
        var kind = AllowedKinds.Contains(panel.Kind) ? panel.Kind.ToLowerInvariant() : "markdown";
        var span = Math.Clamp(panel.ColumnSpan, 2, Math.Max(2, layout.Columns));
        var normalized = panel with
        {
            Id = string.IsNullOrWhiteSpace(panel.Id) ? Guid.NewGuid().ToString("N")[..10] : panel.Id,
            Kind = kind,
            Title = string.IsNullOrWhiteSpace(panel.Title) ? "Panel" : panel.Title.Trim(),
            ColumnSpan = span
        };
        return layout with { Panels = [.. layout.Panels, normalized] };
    }

    public static SentinelInterfaceLayout RemovePanel(SentinelInterfaceLayout layout, string panelId) =>
        layout with { Panels = layout.Panels.Where(p => !string.Equals(p.Id, panelId, StringComparison.Ordinal)).ToList() };

    public static SentinelInterfaceLayout MovePanel(SentinelInterfaceLayout layout, string panelId, int offset)
    {
        var list = layout.Panels.ToList();
        var idx = list.FindIndex(p => string.Equals(p.Id, panelId, StringComparison.Ordinal));
        var target = idx + offset;
        if (idx < 0 || target < 0 || target >= list.Count) return layout;
        (list[idx], list[target]) = (list[target], list[idx]);
        return layout with { Panels = list };
    }

    public static SentinelInterfaceLayout Parse(string? json)
    {
        if (string.IsNullOrWhiteSpace(json)) return SentinelInterfaceLayout.Empty();
        try
        {
            if (JsonNode.Parse(json) is not JsonObject root) return SentinelInterfaceLayout.Empty();
            var title = root["title"]?.GetValue<string>() ?? "Custom Interface";
            var cols = Math.Clamp(root["columns"]?.GetValue<int>() ?? 12, 4, 12);
            var panels = new List<SentinelInterfacePanel>();
            if (root["panels"] is JsonArray arr)
            {
                foreach (var obj in arr.OfType<JsonObject>())
                {
                    panels.Add(new SentinelInterfacePanel(
                        obj["id"]?.GetValue<string>() ?? Guid.NewGuid().ToString("N")[..10],
                        obj["kind"]?.GetValue<string>() ?? "markdown",
                        obj["title"]?.GetValue<string>() ?? "Panel",
                        Math.Clamp(obj["columnSpan"]?.GetValue<int>() ?? 6, 2, cols),
                        Guid.TryParse(obj["databaseId"]?.GetValue<string>(), out var dbId) ? dbId : null,
                        Guid.TryParse(obj["viewId"]?.GetValue<string>(), out var vId) ? vId : null,
                        obj["metricPropertyId"]?.GetValue<string>(),
                        obj["markdownBody"]?.GetValue<string>()));
                }
            }
            return new SentinelInterfaceLayout(title, cols, panels);
        }
        catch (JsonException) { return SentinelInterfaceLayout.Empty(); }
    }

    public static string Serialize(SentinelInterfaceLayout layout)
    {
        var panels = new JsonArray();
        foreach (var p in layout.Panels)
        {
            var obj = new JsonObject
            {
                ["id"] = p.Id,
                ["kind"] = p.Kind,
                ["title"] = p.Title,
                ["columnSpan"] = p.ColumnSpan
            };
            if (p.DatabaseId is { } dbId) obj["databaseId"] = dbId.ToString();
            if (p.ViewId is { } vId) obj["viewId"] = vId.ToString();
            if (!string.IsNullOrWhiteSpace(p.MetricPropertyId)) obj["metricPropertyId"] = p.MetricPropertyId;
            if (!string.IsNullOrWhiteSpace(p.MarkdownBody)) obj["markdownBody"] = p.MarkdownBody;
            panels.Add(obj);
        }
        return new JsonObject
        {
            ["title"] = layout.Title,
            ["columns"] = layout.Columns,
            ["panels"] = panels
        }.ToJsonString();
    }
}

// F-086: Gantt baseline schedule variance (planned baseline vs. actual timeline dates).
public sealed record GanttBaselineVariance(
    Guid RowId,
    DateOnly? BaselineStart,
    DateOnly? BaselineEnd,
    DateOnly? ActualStart,
    DateOnly? ActualEnd,
    int StartVarianceDays,
    int EndVarianceDays,
    string Status);

public static class SentinelGanttBaseline
{
    public const string OnTrack = "on-track";
    public const string Ahead = "ahead";
    public const string Delayed = "delayed";

    public static GanttBaselineVariance Compute(
        Guid rowId,
        DateOnly? baselineStart,
        DateOnly? baselineEnd,
        DateOnly? actualStart,
        DateOnly? actualEnd)
    {
        var effBaselineEnd = baselineEnd ?? baselineStart;
        var effActualEnd = actualEnd ?? actualStart;

        var startDelta = baselineStart.HasValue && actualStart.HasValue
            ? actualStart.Value.DayNumber - baselineStart.Value.DayNumber
            : 0;
        var endDelta = effBaselineEnd.HasValue && effActualEnd.HasValue
            ? effActualEnd.Value.DayNumber - effBaselineEnd.Value.DayNumber
            : startDelta;

        var status = endDelta > 0 ? Delayed : endDelta < 0 ? Ahead : OnTrack;
        return new GanttBaselineVariance(rowId, baselineStart, effBaselineEnd, actualStart, effActualEnd, startDelta, endDelta, status);
    }

    public static GanttBaselineVariance? FromRow(
        WikiDatabaseRow row,
        WikiDatabaseViewConfig config)
    {
        if (!Guid.TryParse(config.BaselineStartPropertyId, out var baseStartId)) return null;
        var values = WikiPropertyValues.ParseObject(row.PropertyValuesJson);
        var baseStart = ParseDate(WikiPropertyValues.GetText(values, baseStartId));
        var baseEnd = Guid.TryParse(config.BaselineEndPropertyId, out var baseEndId)
            ? ParseDate(WikiPropertyValues.GetText(values, baseEndId))
            : null;
        var actualStart = Guid.TryParse(config.GroupByPropertyId, out var actStartId)
            ? ParseDate(WikiPropertyValues.GetText(values, actStartId))
            : null;
        var actualEnd = Guid.TryParse(config.TimelineEndPropertyId, out var actEndId)
            ? ParseDate(WikiPropertyValues.GetText(values, actEndId))
            : null;

        if (baseStart is null && baseEnd is null) return null;
        return Compute(row.Id, baseStart, baseEnd, actualStart, actualEnd);
    }

    private static DateOnly? ParseDate(string? text) =>
        DateOnly.TryParse(text, CultureInfo.InvariantCulture, DateTimeStyles.None, out var date) ? date : null;
}
