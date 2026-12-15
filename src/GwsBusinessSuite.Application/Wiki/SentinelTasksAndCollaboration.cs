using System.Globalization;
using System.Net;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using System.Text.RegularExpressions;
using GwsBusinessSuite.Application.AdminPortal;
using GwsBusinessSuite.Domain.Entities;

namespace GwsBusinessSuite.Application.Wiki;

/// <summary>
/// Tasks, Calendar, Collaboration &amp; Public Site P2 capabilities (15-12-26):
/// - F-105 Goals and portfolios (OKR hierarchy + multi-project portfolio rollup)
/// - F-106 Multi-project task membership (multi-homing rows across boards/projects)
/// - F-110 Planner (daily/weekly time-block planner with conflict detection)
/// - F-393 Calendar command menu (quick-jump, view switch, timezone &amp; quick-create)
/// - F-397 Calendar event notifications (pre-event reminder sweep)
/// - F-399 Video meeting join (Zoom / Google Meet / Teams / Jitsi / Webex URL detection)
/// - F-124 Public website customization, F-327 Site themes, F-328 SEO title &amp; description
/// - F-641 Incorrect answer feedback (flag wrong Ask answers back to cited page owners)
/// </summary>

// F-105: Goals & Portfolios.
public sealed record SentinelKeyResult(string Id, string Title, decimal CurrentValue, decimal TargetValue);

public sealed record SentinelGoal(
    Guid Id,
    string Title,
    string OwnerUsername,
    Guid? ParentGoalId,
    IReadOnlyList<SentinelKeyResult> KeyResults,
    IReadOnlyList<Guid> LinkedDatabaseIds);

public sealed record SentinelPortfolioProjectSummary(
    Guid DatabaseId,
    string Title,
    int TotalItems,
    int CompletedItems,
    int OverdueItems,
    decimal PercentComplete,
    string HealthStatus);

public static class SentinelGoalsAndPortfolios
{
    public static decimal ComputeGoalProgress(SentinelGoal goal, IReadOnlyList<SentinelGoal>? childGoals = null)
    {
        var scores = new List<decimal>();
        foreach (var kr in goal.KeyResults)
        {
            if (kr.TargetValue <= 0) continue;
            scores.Add(Math.Clamp(kr.CurrentValue / kr.TargetValue * 100m, 0m, 100m));
        }
        foreach (var child in (childGoals ?? []).Where(g => g.ParentGoalId == goal.Id))
        {
            scores.Add(ComputeGoalProgress(child, childGoals));
        }
        return scores.Count == 0 ? 0m : Math.Round(scores.Average(), 1);
    }

    public static SentinelPortfolioProjectSummary SummarizeProject(
        WikiDatabase database,
        DateOnly? today = null)
    {
        var effectiveToday = today ?? DateOnly.FromDateTime(DateTime.UtcNow);
        var activeRows = database.Rows.Where(r => r.TrashedAt == null).ToList();
        var statusProp = database.Properties.FirstOrDefault(p => p.Type == WikiDatabasePropertyTypes.Status);
        var dueProp = database.Properties.FirstOrDefault(p => p.Type == WikiDatabasePropertyTypes.Date);
        var doneOptionIds = statusProp is null
            ? new HashSet<string>(StringComparer.OrdinalIgnoreCase)
            : WikiDatabasePropertyConfig.GetOptions(statusProp)
                .Where(o => string.Equals(o.Group, WikiDatabaseStatusGroups.Complete, StringComparison.OrdinalIgnoreCase))
                .Select(o => o.Id)
                .ToHashSet(StringComparer.OrdinalIgnoreCase);

        var completed = 0;
        var overdue = 0;
        foreach (var row in activeRows)
        {
            var values = WikiPropertyValues.ParseObject(row.PropertyValuesJson);
            var statusValue = statusProp is not null ? WikiPropertyValues.GetText(values, statusProp.Id) : null;
            var isDone = statusValue is not null && doneOptionIds.Contains(statusValue);
            if (isDone)
            {
                completed++;
                continue;
            }
            if (dueProp is not null
                && DateOnly.TryParse(WikiPropertyValues.GetText(values, dueProp.Id), CultureInfo.InvariantCulture, DateTimeStyles.None, out var dueDate)
                && dueDate < effectiveToday)
            {
                overdue++;
            }
        }

        var pct = activeRows.Count == 0 ? 0m : Math.Round((decimal)completed / activeRows.Count * 100m, 1);
        var health = overdue >= 3 || (activeRows.Count > 0 && overdue * 3 >= activeRows.Count)
            ? "at-risk"
            : overdue > 0
                ? "needs-attention"
                : "on-track";
        return new SentinelPortfolioProjectSummary(database.Id, database.Title, activeRows.Count, completed, overdue, pct, health);
    }
}

// F-106: Multi-project task membership (multi-homing a single row across multiple boards).
public static class SentinelMultiProjectTasks
{
    public const string LinkedBoardsKey = "__linkedBoardIds";

    public static IReadOnlyList<Guid> GetLinkedBoardIds(WikiDatabaseRow row)
    {
        var obj = WikiPropertyValues.ParseObject(row.PropertyValuesJson);
        if (obj[LinkedBoardsKey] is not JsonArray arr) return [];
        var ids = new List<Guid>();
        foreach (var item in arr)
        {
            if (Guid.TryParse(item?.GetValue<string>(), out var id) && !ids.Contains(id))
                ids.Add(id);
        }
        return ids;
    }

    public static string AddBoardMembership(string propertyValuesJson, Guid boardDatabaseId)
    {
        var obj = WikiPropertyValues.ParseObject(propertyValuesJson);
        var existing = obj[LinkedBoardsKey] is JsonArray arr
            ? arr.Select(n => n?.GetValue<string>()).Where(s => !string.IsNullOrWhiteSpace(s)).Select(s => s!).ToList()
            : [];
        var idText = boardDatabaseId.ToString();
        if (!existing.Contains(idText, StringComparer.OrdinalIgnoreCase)) existing.Add(idText);
        obj[LinkedBoardsKey] = new JsonArray(existing.Select(s => (JsonNode?)JsonValue.Create(s)).ToArray());
        return WikiPropertyValues.Serialize(obj);
    }

    public static string RemoveBoardMembership(string propertyValuesJson, Guid boardDatabaseId)
    {
        var obj = WikiPropertyValues.ParseObject(propertyValuesJson);
        if (obj[LinkedBoardsKey] is not JsonArray arr) return propertyValuesJson;
        var remaining = arr.Select(n => n?.GetValue<string>())
            .Where(s => !string.IsNullOrWhiteSpace(s) && !s!.Equals(boardDatabaseId.ToString(), StringComparison.OrdinalIgnoreCase))
            .ToList();
        if (remaining.Count == 0) obj.Remove(LinkedBoardsKey);
        else obj[LinkedBoardsKey] = new JsonArray(remaining.Select(s => (JsonNode?)JsonValue.Create(s)).ToArray());
        return WikiPropertyValues.Serialize(obj);
    }

    public static IReadOnlyList<WikiDatabaseRow> CollectRowsForBoard(
        Guid boardDatabaseId,
        IReadOnlyList<WikiDatabaseRow> allAccessibleRows) =>
        allAccessibleRows.Where(row =>
            row.TrashedAt == null
            && (row.WikiDatabaseId == boardDatabaseId || GetLinkedBoardIds(row).Contains(boardDatabaseId)))
            .ToList();
}

// F-110: Time-block daily/weekly Planner.
public sealed record SentinelTimeBlock(
    string Id,
    string Title,
    DateTimeOffset Start,
    DateTimeOffset End,
    Guid? LinkedRowId = null,
    string? Category = null)
{
    public TimeSpan Duration => End > Start ? End - Start : TimeSpan.Zero;
}

public static class SentinelTimeBlockPlanner
{
    public static IReadOnlyList<SentinelTimeBlock> Schedule(
        IReadOnlyList<SentinelTimeBlock> existing,
        SentinelTimeBlock block)
    {
        if (block.End <= block.Start) throw new ArgumentException("End time must be after start time.");
        var id = string.IsNullOrWhiteSpace(block.Id) ? Guid.NewGuid().ToString("N")[..12] : block.Id;
        var list = existing.Where(b => !string.Equals(b.Id, id, StringComparison.Ordinal)).ToList();
        list.Add(block with { Id = id });
        return list.OrderBy(b => b.Start).ThenBy(b => b.End).ToList();
    }

    public static IReadOnlyList<(SentinelTimeBlock First, SentinelTimeBlock Second)> DetectConflicts(
        IReadOnlyList<SentinelTimeBlock> blocks)
    {
        var ordered = blocks.OrderBy(b => b.Start).ThenBy(b => b.End).ToList();
        var conflicts = new List<(SentinelTimeBlock, SentinelTimeBlock)>();
        for (var i = 0; i < ordered.Count; i++)
        {
            for (var j = i + 1; j < ordered.Count; j++)
            {
                if (ordered[j].Start < ordered[i].End)
                    conflicts.Add((ordered[i], ordered[j]));
                else
                    break;
            }
        }
        return conflicts;
    }

    public static IReadOnlyList<SentinelTimeBlock> ForDay(IReadOnlyList<SentinelTimeBlock> blocks, DateOnly day) =>
        blocks.Where(b => DateOnly.FromDateTime(b.Start.LocalDateTime) == day)
            .OrderBy(b => b.Start)
            .ToList();
}

// F-393: Calendar command menu (quick-jump, view switch, timezone switch, quick-create event).
public sealed record SentinelCalendarCommandResult(
    string Action,
    DateOnly? JumpToDate = null,
    string? ViewMode = null,
    string? TimeZoneId = null,
    string? NewEventTitle = null);

public static class SentinelCalendarCommands
{
    public static readonly IReadOnlyList<(string Command, string Description)> Catalog =
    [
        ("today", "Jump to today"),
        ("next week", "Jump to next Monday"),
        ("view month", "Switch calendar to Month view"),
        ("view week", "Switch calendar to Week view"),
        ("view day", "Switch calendar to Day view"),
        ("tz America/New_York", "Switch display time zone"),
        ("new <title>", "Quick-create a calendar event")
    ];

    public static SentinelCalendarCommandResult? Parse(string? input, DateOnly? today = null)
    {
        if (string.IsNullOrWhiteSpace(input)) return null;
        var clean = input.Trim();
        var d = today ?? DateOnly.FromDateTime(DateTime.Today);

        if (clean.Equals("today", StringComparison.OrdinalIgnoreCase))
            return new SentinelCalendarCommandResult("jump", JumpToDate: d);
        if (clean.Equals("tomorrow", StringComparison.OrdinalIgnoreCase))
            return new SentinelCalendarCommandResult("jump", JumpToDate: d.AddDays(1));
        if (clean.Equals("next week", StringComparison.OrdinalIgnoreCase))
        {
            var daysUntilMonday = ((int)DayOfWeek.Monday - (int)d.DayOfWeek + 7) % 7;
            return new SentinelCalendarCommandResult("jump", JumpToDate: d.AddDays(daysUntilMonday == 0 ? 7 : daysUntilMonday));
        }
        if (DateOnly.TryParse(clean, CultureInfo.InvariantCulture, DateTimeStyles.None, out var explicitDate))
            return new SentinelCalendarCommandResult("jump", JumpToDate: explicitDate);
        if (clean.StartsWith("view ", StringComparison.OrdinalIgnoreCase))
        {
            var mode = clean[5..].Trim().ToLowerInvariant();
            if (mode is "month" or "week" or "day" or "3day")
                return new SentinelCalendarCommandResult("view", ViewMode: mode);
        }
        if (clean.StartsWith("tz ", StringComparison.OrdinalIgnoreCase))
        {
            var tz = clean[3..].Trim();
            if (tz.Length > 0) return new SentinelCalendarCommandResult("timezone", TimeZoneId: tz);
        }
        if (clean.StartsWith("new ", StringComparison.OrdinalIgnoreCase))
        {
            var title = clean[4..].Trim();
            if (title.Length > 0) return new SentinelCalendarCommandResult("create", JumpToDate: d, NewEventTitle: title);
        }
        return null;
    }
}

// F-397: Pre-event calendar & booking reminder notifications.
public sealed record SentinelUpcomingCalendarEvent(
    Guid EventId,
    string Title,
    DateTimeOffset StartsAt,
    string OwnerUsername,
    string NavigateTo,
    string? JoinUrl = null);

public static class SentinelCalendarNotifications
{
    public const string ReminderKind = "calendar-event-reminder";

    public static IReadOnlyList<InboxItem> BuildDueReminders(
        IReadOnlyList<SentinelUpcomingCalendarEvent> events,
        DateTimeOffset now,
        int leadMinutes = 15,
        IReadOnlySet<Guid>? alreadyNotifiedIds = null)
    {
        var windowEnd = now.AddMinutes(Math.Clamp(leadMinutes, 1, 1440));
        var due = new List<InboxItem>();
        foreach (var ev in events.OrderBy(e => e.StartsAt))
        {
            if (alreadyNotifiedIds?.Contains(ev.EventId) == true) continue;
            if (ev.StartsAt <= now || ev.StartsAt > windowEnd) continue;
            var minutesAway = Math.Max(1, (int)Math.Round((ev.StartsAt - now).TotalMinutes));
            var startLocal = ev.StartsAt.ToLocalTime().ToString("HH:mm", CultureInfo.InvariantCulture);
            var msg = string.IsNullOrWhiteSpace(ev.JoinUrl)
                ? $"Starts in {minutesAway} min at {startLocal}."
                : $"Starts in {minutesAway} min at {startLocal} · Join link ready.";
            due.Add(new InboxItem(ReminderKind, ev.EventId, $"Upcoming: {ev.Title}", msg, false, now, ev.NavigateTo));
        }
        return due;
    }
}

// F-399: Video meeting join link detection & safe HTTPS normalization.
public sealed record SentinelVideoMeetingLink(string Provider, string JoinUrl);

public static partial class SentinelVideoMeetings
{
    public static SentinelVideoMeetingLink? ExtractJoinLink(params string?[] fields)
    {
        foreach (var field in fields)
        {
            if (string.IsNullOrWhiteSpace(field)) continue;
            foreach (Match match in UrlPattern().Matches(field))
            {
                var candidate = match.Value.TrimEnd('.', ',', ';', ')', ']');
                if (!Uri.TryCreate(candidate, UriKind.Absolute, out var uri) || uri.Scheme != Uri.UriSchemeHttps)
                    continue;
                var provider = DetectProvider(uri.Host);
                if (provider is not null)
                    return new SentinelVideoMeetingLink(provider, uri.AbsoluteUri);
            }
        }
        return null;
    }

    public static string? DetectProvider(string? host)
    {
        if (string.IsNullOrWhiteSpace(host)) return null;
        var h = host.Trim().ToLowerInvariant();
        if (h == "zoom.us" || h.EndsWith(".zoom.us", StringComparison.Ordinal)) return "Zoom";
        if (h == "meet.google.com") return "Google Meet";
        if (h == "teams.microsoft.com" || h == "teams.live.com") return "Microsoft Teams";
        if (h == "meet.jit.si" || h.EndsWith(".jit.si", StringComparison.Ordinal)) return "Jitsi Meet";
        if (h == "webex.com" || h.EndsWith(".webex.com", StringComparison.Ordinal)) return "Webex";
        return null;
    }

    [GeneratedRegex(@"https://[^\s<>""']+")]
    private static partial Regex UrlPattern();
}

// F-124 Public website customization, F-327 Site themes, F-328 SEO title & description.
public sealed record SentinelPublishedSiteCustomization(
    string Theme = "atlas",
    string? LogoUrl = null,
    string? FaviconUrl = null,
    string? HeaderText = null,
    string? FooterText = null,
    string? CustomCss = null,
    string? SeoTitle = null,
    string? SeoDescription = null,
    string? OgImageUrl = null)
{
    public static readonly IReadOnlyList<string> Themes = ["atlas", "editorial", "minimal", "slate"];
    public static SentinelPublishedSiteCustomization Default => new();
}

public static class SentinelPublishedSiteCustomizer
{
    public static SentinelPublishedSiteCustomization Normalize(SentinelPublishedSiteCustomization? input)
    {
        if (input is null) return SentinelPublishedSiteCustomization.Default;
        var theme = SentinelPublishedSiteCustomization.Themes.Contains(input.Theme, StringComparer.OrdinalIgnoreCase)
            ? input.Theme.ToLowerInvariant()
            : "atlas";
        return new SentinelPublishedSiteCustomization(
            Theme: theme,
            LogoUrl: SafeHttps(input.LogoUrl),
            FaviconUrl: SafeHttps(input.FaviconUrl),
            HeaderText: TrimMax(input.HeaderText, 200),
            FooterText: TrimMax(input.FooterText, 300),
            CustomCss: SanitizeCss(input.CustomCss),
            SeoTitle: TrimMax(input.SeoTitle, 120),
            SeoDescription: TrimMax(input.SeoDescription, 300),
            OgImageUrl: SafeHttps(input.OgImageUrl));
    }

    // F-328: Renders safe HTML meta tags (description + Open Graph) for a published Sentinel site page.
    public static string RenderSeoMetaTags(SentinelPublishedSiteCustomization customization, string fallbackTitle)
    {
        var normalized = Normalize(customization);
        var title = WebUtility.HtmlEncode(normalized.SeoTitle ?? fallbackTitle);
        var sb = new StringBuilder();
        sb.AppendLine($"<meta property=\"og:title\" content=\"{title}\" />");
        if (!string.IsNullOrWhiteSpace(normalized.SeoDescription))
        {
            var desc = WebUtility.HtmlEncode(normalized.SeoDescription);
            sb.AppendLine($"<meta name=\"description\" content=\"{desc}\" />");
            sb.AppendLine($"<meta property=\"og:description\" content=\"{desc}\" />");
        }
        if (!string.IsNullOrWhiteSpace(normalized.OgImageUrl))
        {
            sb.AppendLine($"<meta property=\"og:image\" content=\"{WebUtility.HtmlEncode(normalized.OgImageUrl)}\" />");
        }
        if (!string.IsNullOrWhiteSpace(normalized.FaviconUrl))
        {
            sb.AppendLine($"<link rel=\"icon\" href=\"{WebUtility.HtmlEncode(normalized.FaviconUrl)}\" />");
        }
        return sb.ToString();
    }

    // Strips unsafe CSS constructs (@import, expression, javascript:, url() external script injections, </style>).
    public static string? SanitizeCss(string? css)
    {
        if (string.IsNullOrWhiteSpace(css)) return null;
        var cleaned = css.Trim();
        if (cleaned.Length > 4000) cleaned = cleaned[..4000];
        if (cleaned.Contains("</style", StringComparison.OrdinalIgnoreCase)
            || cleaned.Contains("@import", StringComparison.OrdinalIgnoreCase)
            || cleaned.Contains("javascript:", StringComparison.OrdinalIgnoreCase)
            || cleaned.Contains("expression(", StringComparison.OrdinalIgnoreCase))
        {
            return null;
        }
        return cleaned;
    }

    private static string? SafeHttps(string? raw) =>
        Uri.TryCreate(raw?.Trim(), UriKind.Absolute, out var uri) && uri.Scheme == Uri.UriSchemeHttps
            ? uri.AbsoluteUri
            : null;

    private static string? TrimMax(string? value, int max)
    {
        var clean = value?.Trim();
        if (string.IsNullOrEmpty(clean)) return null;
        return clean.Length > max ? clean[..max] : clean;
    }
}

// F-641: Incorrect answer feedback linking Ask answers back to cited page owners.
public sealed record SentinelIncorrectAnswerFeedback(
    Guid Id,
    string Question,
    string ReporterUsername,
    string Note,
    IReadOnlyList<Guid> CitedPageIds,
    DateTimeOffset ReportedAt);

public static class SentinelAskFeedbackRules
{
    public const string IncorrectAnswerKind = "ask-incorrect-answer";

    public static InboxItem BuildOwnerAlert(
        SentinelIncorrectAnswerFeedback feedback,
        Guid citedPageId,
        string pageTitle)
    {
        var noteText = string.IsNullOrWhiteSpace(feedback.Note)
            ? $"Reported by {feedback.ReporterUsername} for question: \"{feedback.Question}\"."
            : $"Reported by {feedback.ReporterUsername}: {feedback.Note.Trim()} (Q: \"{feedback.Question}\")";
        return new InboxItem(
            IncorrectAnswerKind,
            feedback.Id,
            $"Answer flagged on {pageTitle}",
            noteText,
            IsRead: false,
            ActivityAt: feedback.ReportedAt,
            NavigateTo: $"/admin/sentinel?page={citedPageId}");
    }
}
