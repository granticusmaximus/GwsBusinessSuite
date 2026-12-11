using System.Text;
using System.Text.Json.Nodes;

namespace GwsBusinessSuite.Application.AdminPortal;

// One alert engine (11-12-26, intelligence unit 18): every watch already lands in the bell (and Web
// Push sends what the bell shows). The digest is the bell by email: one message per person, daily or
// weekly at 07:00, holding what's still unread and not done, minus the kinds they turned off.
// Stored per person under UserPreferenceRules.AlertDigest as {"every":"daily","to":"…","sentAt":unix}.
public sealed record AlertDigestSettings(string Every, string? To, long? SentAtUnix)
{
    public static readonly AlertDigestSettings Off = new(AlertDigestFrequencies.Off, null, null);
    public bool IsOn => Every != AlertDigestFrequencies.Off && !string.IsNullOrWhiteSpace(To);
}

public static class AlertDigestFrequencies
{
    public const string Off = "off";
    public const string Daily = "daily";
    public const string Weekly = "weekly";
    public static readonly IReadOnlyList<string> All = [Off, Daily, Weekly];
}

public static class AlertDigest
{
    public const int SendHour = 7;
    public const int MaxItems = 60;

    public static AlertDigestSettings Parse(string? json)
    {
        try
        {
            if (JsonNode.Parse(string.IsNullOrWhiteSpace(json) ? "{}" : json) is not JsonObject root) return AlertDigestSettings.Off;
            var every = root["every"]?.GetValueKind() == System.Text.Json.JsonValueKind.String ? root["every"]!.GetValue<string>() : AlertDigestFrequencies.Off;
            if (!AlertDigestFrequencies.All.Contains(every)) every = AlertDigestFrequencies.Off;
            var to = root["to"]?.GetValueKind() == System.Text.Json.JsonValueKind.String ? root["to"]!.GetValue<string>().Trim() : null;
            long? sentAt = root["sentAt"]?.GetValueKind() == System.Text.Json.JsonValueKind.Number ? root["sentAt"]!.GetValue<long>() : null;
            return new AlertDigestSettings(every, string.IsNullOrWhiteSpace(to) ? null : to, sentAt);
        }
        catch (System.Text.Json.JsonException) { return AlertDigestSettings.Off; }
        catch (InvalidOperationException) { return AlertDigestSettings.Off; }
    }

    public static string Serialize(AlertDigestSettings settings)
    {
        var root = new JsonObject { ["every"] = settings.Every };
        if (!string.IsNullOrWhiteSpace(settings.To)) root["to"] = settings.To.Trim();
        if (settings.SentAtUnix is { } sent) root["sentAt"] = sent;
        return root.ToJsonString();
    }

    // Daily: once a local day at or after 07:00. Weekly: Mondays, at most once in 6 days.
    public static bool IsDue(AlertDigestSettings settings, DateTimeOffset nowLocal)
    {
        if (!settings.IsOn || nowLocal.Hour < SendHour) return false;
        var last = settings.SentAtUnix is { } unix ? DateTimeOffset.FromUnixTimeSeconds(unix).ToOffset(nowLocal.Offset) : (DateTimeOffset?)null;
        if (settings.Every == AlertDigestFrequencies.Weekly)
            return nowLocal.DayOfWeek == DayOfWeek.Monday && (last is null || nowLocal - last.Value >= TimeSpan.FromDays(6));
        return last is null || last.Value.Date < nowLocal.Date;
    }

    // What goes in: showing (not done, not snoozed), unread, not muted, newer than the last digest
    // (or the period it covers when there wasn't one), newest first.
    public static IReadOnlyList<InboxItem> Select(AlertDigestSettings settings, IEnumerable<InboxItem> items, IEnumerable<InboxItemState> states,
        IReadOnlySet<string> muted, DateTimeOffset now)
    {
        var since = settings.SentAtUnix is { } unix
            ? DateTimeOffset.FromUnixTimeSeconds(unix)
            : now - (settings.Every == AlertDigestFrequencies.Weekly ? TimeSpan.FromDays(7) : TimeSpan.FromDays(1));
        var view = NotificationInboxRules.Apply(items.Where(item => !muted.Contains(item.Kind)), states, now);
        return view.Visible.Select(entry => entry.Item)
            .Where(item => !item.IsRead && item.ActivityAt > since)
            .OrderByDescending(item => item.ActivityAt.ToUnixTimeMilliseconds())
            .Take(MaxItems)
            .ToList();
    }

    public static string Subject(IReadOnlyList<InboxItem> items) =>
        $"[GWS] {items.Count} new alert{(items.Count == 1 ? "" : "s")}";

    // Grouped by source, as the bell's filter names them; times as dd-MM-yy HH:mm in the server's zone.
    public static string Text(IReadOnlyList<InboxItem> items, string baseUrl, Func<string, string> kindLabel, TimeZoneInfo zone)
    {
        var text = new StringBuilder();
        foreach (var group in items.GroupBy(item => item.Kind))
        {
            text.Append(kindLabel(group.Key)).Append('\n');
            foreach (var item in group)
            {
                text.Append("- ").Append(When(item.ActivityAt, zone)).Append("  ").Append(item.Title).Append('\n');
                if (!string.IsNullOrWhiteSpace(item.Message)) text.Append("  ").Append(item.Message).Append('\n');
                text.Append("  ").Append(Link(baseUrl, item.NavigateTo)).Append('\n');
            }
            text.Append('\n');
        }
        text.Append("Change or turn off this digest from the bell's settings in the app.\n");
        return text.ToString();
    }

    public static string Html(IReadOnlyList<InboxItem> items, string baseUrl, Func<string, string> kindLabel, TimeZoneInfo zone)
    {
        static string E(string value) => System.Net.WebUtility.HtmlEncode(value);
        var html = new StringBuilder("<div style=\"font-family:-apple-system,Segoe UI,sans-serif;font-size:14px;color:#1f2933\">");
        foreach (var group in items.GroupBy(item => item.Kind))
        {
            html.Append("<h3 style=\"margin:16px 0 6px\">").Append(E(kindLabel(group.Key))).Append("</h3><ul style=\"padding-left:18px;margin:0\">");
            foreach (var item in group)
            {
                html.Append("<li style=\"margin-bottom:8px\"><a href=\"").Append(E(Link(baseUrl, item.NavigateTo))).Append("\">")
                    .Append(E(item.Title)).Append("</a> <span style=\"color:#6b7280\">").Append(E(When(item.ActivityAt, zone))).Append("</span>");
                if (!string.IsNullOrWhiteSpace(item.Message)) html.Append("<br>").Append(E(item.Message));
                html.Append("</li>");
            }
            html.Append("</ul>");
        }
        html.Append("<p style=\"color:#6b7280;margin-top:18px\">Change or turn off this digest from the bell's settings in the app.</p></div>");
        return html.ToString();
    }

    private static string When(DateTimeOffset at, TimeZoneInfo zone) => TimeZoneInfo.ConvertTime(at, zone).ToString("dd-MM-yy HH:mm", System.Globalization.CultureInfo.InvariantCulture);

    private static string Link(string baseUrl, string path) =>
        path.StartsWith("http", StringComparison.OrdinalIgnoreCase) ? path : baseUrl.TrimEnd('/') + "/" + path.TrimStart('/');
}
