using System.Globalization;
using System.Text.Json;
using GwsBusinessSuite.Application.Abstractions;
using GwsBusinessSuite.Application.Diagnostics;
using GwsBusinessSuite.Application.Operations;
using GwsBusinessSuite.Domain.Entities;
using Microsoft.EntityFrameworkCore;

namespace GwsBusinessSuite.Application.SentinelAgent;

// ---- Phase 3: earned trust (12-12-26) ----
// Per person and per kind of action (a tool name): propose (0), act with Undo (1), act quietly and list it
// in the morning summary (2). Approvals without an edit or Undo promote it; one revert drops it a level.
// Anything that publishes, sends, deletes or touches money stays at propose for good: the tap on its card
// is the person's Confirm.
public static class SentinelTrustLevels
{
    public const int Propose = 0;
    public const int ActWithUndo = 1;
    public const int Quiet = 2;
    // Approvals in a row needed to go up from each level.
    public static readonly int[] PromoteAfter = [5, 10];
    // The night-shift switch is kept as a trust row of this kind (on = level 1).
    public const string NightShiftSwitch = "setting:night-shift";

    public static string Label(int level) => level switch
    {
        ActWithUndo => "acts, with Undo",
        Quiet => "acts quietly (in the morning summary)",
        _ => "proposes"
    };

    // How far a kind may ever go.
    public static int Cap(SentinelAgentRisk? risk, string tool) =>
        risk is SentinelAgentRisk.Change && !IsHighStakes(tool) ? Quiet : Propose;

    public static bool IsHighStakes(string? tool) =>
        tool is not null && (tool.StartsWith("send_", StringComparison.Ordinal) || tool.StartsWith("publish_", StringComparison.Ordinal)
            || tool.StartsWith("delete_", StringComparison.Ordinal) || tool.StartsWith("trash_", StringComparison.Ordinal)
            || tool.StartsWith("void_", StringComparison.Ordinal) || tool.StartsWith("reply_", StringComparison.Ordinal)
            || tool.Contains("invoice", StringComparison.Ordinal) || tool.Contains("security", StringComparison.Ordinal)
            || tool.Contains("setting", StringComparison.Ordinal) || tool.StartsWith("run_", StringComparison.Ordinal));

    // An approval: counts up, and promotes when enough have come in a row (never past the cap).
    public static string? Approve(SentinelTrust trust, int cap, DateTimeOffset at)
    {
        trust.Approvals++;
        if (trust.Level >= cap || trust.Level >= PromoteAfter.Length || trust.Approvals < PromoteAfter[trust.Level]) return null;
        trust.Level++;
        trust.Approvals = 0;
        trust.ChangedAtUnixMs = at.ToUnixTimeMilliseconds();
        trust.LastReason = $"{PromoteAfter[trust.Level - 1]} approvals in a row";
        return $"now {Label(trust.Level)}";
    }

    // An Undo, an edit or a rejection: one level down, and the count starts again.
    public static string? Revert(SentinelTrust trust, string why, DateTimeOffset at)
    {
        trust.Reverts++;
        trust.Approvals = 0;
        if (trust.Level == Propose) return null;
        trust.Level--;
        trust.ChangedAtUnixMs = at.ToUnixTimeMilliseconds();
        trust.LastReason = why;
        return $"back to {Label(trust.Level)}";
    }

    public static async Task<SentinelTrust> GetAsync(IAppDbContext db, string username, string kind, DateTimeOffset at, CancellationToken ct)
    {
        var trust = await db.SentinelTrusts.FirstOrDefaultAsync(row => row.OwnerUsername == username && row.ActionKind == kind, ct);
        if (trust is not null) return trust;
        trust = new SentinelTrust { OwnerUsername = username, ActionKind = kind, ChangedAtUnixMs = at.ToUnixTimeMilliseconds(), CreatedAt = at, CreatedBy = username };
        db.SentinelTrusts.Add(trust);
        return trust;
    }

    public static async Task<int> LevelAsync(IAppDbContext db, string username, string kind, CancellationToken ct) =>
        (await db.SentinelTrusts.AsNoTracking().Where(row => row.OwnerUsername == username && row.ActionKind == kind)
            .Select(row => (int?)row.Level).FirstOrDefaultAsync(ct)) ?? Propose;
}

public static class SentinelDecisionKinds
{
    public const string MailReply = "mail reply";
    public const string InvoiceChase = "invoice reminder";
    public const string MeetingPrep = "meeting prep";
    public const string PromiseDue = "promise due";
    public const string WatchBrief = "watch brief";
    public const string PostDraft = "post draft";
    public const string MissionStep = "mission step";
    public const string Rehearsal = "rehearsal";
}

public static class SentinelDecisionStatuses
{
    public const string Pending = "pending";
    public const string Approved = "approved";
    public const string Rejected = "rejected";
    // Done overnight under earned trust; Undo still works.
    public const string DoneOvernight = "done overnight";
    public const string Undone = "undone";
    public const string Failed = "failed";
    public const string Expired = "expired";
}

// ---- Phase 2: the night shift and the morning decision deck (12-12-26) ----
// Overnight, for each person who has it on: replies their unread mail needs, reminders for overdue
// invoices, prep for tomorrow's meetings and nudges for promises due, each drafted by the model and staged
// as one card with its evidence. In the morning: approve, edit or reject, one tap or a swipe. A card left
// for three days expires. Nothing leaves the app without its card being approved.
public static class SentinelNightShift
{
    public const int CardsPerKind = 5;
    public const int MaxCardsPerNight = 15;
    public static readonly TimeSpan ExpireAfter = TimeSpan.FromDays(3);
    public const int OverdueDaysBeforeChase = 3;

    public static string Deck(DateTimeOffset localNow) => localNow.ToString("yyyy-MM-dd", CultureInfo.InvariantCulture);

    public const string ReplySystem =
        "You triage one email for a busy small-business owner. Decide whether it needs a reply from them (not newsletters, receipts, " +
        "notifications or marketing). If it does, write the reply in their voice: brief, warm, specific, no promises they didn't make, " +
        "no placeholders like [name]. Answer only JSON: {\"needsReply\": true|false, \"why\": \"one short reason\", \"body\": \"the reply\"}.";

    public static string ReplyUser(string from, string subject, string text, string? playbook) =>
        (string.IsNullOrWhiteSpace(playbook) ? string.Empty : $"Their playbook:\n{playbook}\n\n") +
        $"From: {from}\nSubject: {subject}\n\n{Clip(text, 3000)}";

    public const string ChaseSystem =
        "Write a short, polite payment reminder email for an overdue invoice, from a small-business owner to their client. " +
        "Friendly and firm, no threats, no placeholders. Answer only JSON: {\"subject\": \"...\", \"body\": \"...\"}.";

    public static string ChaseUser(string client, string title, string amount, int daysOverdue, int remindersSent, string? link) =>
        $"Client: {client}\nInvoice: {title}\nAmount: {amount}\nDays overdue: {daysOverdue}\nReminders already sent: {remindersSent}" +
        (link is null ? string.Empty : $"\nPayment link: {link}");

    public const string PrepSystem =
        "Prepare a one-page brief for a meeting tomorrow from what the app knows. Sections: Who and why, What's open with them, " +
        "Questions to ask, What to bring. Markdown, concise, only facts given. Answer only JSON: {\"title\": \"...\", \"content\": \"markdown\"}.";

    public static string PrepUser(string meeting, string when, IReadOnlyList<string> context) =>
        $"Meeting: {meeting}\nWhen: {when}\n\nWhat the app knows:\n" + (context.Count == 0 ? "- Nothing else on record." : string.Join("\n", context.Select(line => "- " + line)));

    // Watch refresh (12-12-26): a watched topic's new stories overnight as one brief page.
    public const int WatchMinimumStories = 2;
    public const int WatchHeadlines = 12;

    public const string WatchSystem =
        "Write a short morning brief of what's new on one watched news topic, from the headlines given. Group related reports, " +
        "lead with what matters most, one line each with its source, no invented facts. Markdown. " +
        "Answer only JSON: {\"title\": \"...\", \"content\": \"markdown\"}.";

    public static string WatchUser(string topic, IReadOnlyList<string> headlines) =>
        $"Topic: {topic}\n\nNew since yesterday:\n" + string.Join("\n", headlines.Select(line => "- " + line));

    // A topic's items new since a moment, newest first, as "headline (source)" lines.
    public static IReadOnlyList<string> NewHeadlines(IEnumerable<(string Title, string Source, DateTimeOffset At)> items, DateTimeOffset since, int max) =>
        items.Where(item => item.At >= since && !string.IsNullOrWhiteSpace(item.Title))
            .OrderByDescending(item => item.At.UtcTicks)
            .Select(item => $"{item.Title.Trim()} ({item.Source})")
            .Distinct(StringComparer.OrdinalIgnoreCase)
            .Take(max)
            .ToList();

    // Post drafts (12-12-26): one blog post draft a night from the most-covered watched story. It
    // only ever makes a Draft; publishing stays a person's call in the post editor.
    public const string PostSystem =
        "Draft a blog post for the site's own blog about a news story the owner watches: what happened, why it matters to " +
        "the readers, and what to watch next. Credit the reporting outlets by name, quote nothing you weren't given, no placeholders. " +
        "Markdown, 300 to 500 words. Answer only JSON: {\"title\": \"...\", \"description\": \"one sentence\", \"body\": \"markdown\"}.";

    public static string PostUser(string headline, string source, string summary, IReadOnlyList<string> otherReports, string? playbook) =>
        $"Story: {headline} ({source})\nSummary: {summary}\n" +
        (otherReports.Count == 0 ? "" : "Also reported by:\n" + string.Join("\n", otherReports.Select(line => "- " + line)) + "\n") +
        (string.IsNullOrWhiteSpace(playbook) ? "" : "\nThe owner's rules:\n" + playbook);

    public static string PostArguments(string title, string body, string? description) =>
        JsonSerializer.Serialize(new Dictionary<string, string?> { ["title"] = title, ["body"] = body, ["description"] = description }
            .Where(pair => pair.Value is not null).ToDictionary());

    public const string PromiseSystem =
        "Write a short email that either delivers on or gives a status update about a promise the person made, due tomorrow. " +
        "Honest, brief, no placeholders. Answer only JSON: {\"subject\": \"...\", \"body\": \"...\"}.";

    // A JSON object from the model's answer (it may wrap it in text or a code fence).
    public static JsonElement? Json(string answer)
    {
        var start = answer.IndexOf('{');
        var end = answer.LastIndexOf('}');
        if (start < 0 || end <= start) return null;
        try
        {
            using var doc = JsonDocument.Parse(answer[start..(end + 1)]);
            return doc.RootElement.Clone();
        }
        catch (JsonException)
        {
            return null;
        }
    }

    public static string? Text(JsonElement? json, string name) =>
        json is { ValueKind: JsonValueKind.Object } element && element.TryGetProperty(name, out var value) && value.ValueKind == JsonValueKind.String
            && value.GetString() is { Length: > 0 } text ? text.Trim() : null;

    public static bool? Flag(JsonElement? json, string name) =>
        json is { ValueKind: JsonValueKind.Object } element && element.TryGetProperty(name, out var value)
            ? value.ValueKind switch { JsonValueKind.True => true, JsonValueKind.False => false, _ => null }
            : null;

    // The tool call an approved card runs, as JSON for its arguments.
    public static string MailArguments(string to, string subject, string body, string? replyTo) =>
        JsonSerializer.Serialize(new Dictionary<string, object?>
        {
            ["to"] = new[] { to }, ["subject"] = subject, ["body"] = body, ["replyToMessageId"] = replyTo
        }.Where(pair => pair.Value is not null).ToDictionary());

    public static string PageArguments(string title, string content) =>
        JsonSerializer.Serialize(new Dictionary<string, string> { ["title"] = title, ["content"] = content });

    // An edited draft goes into the arguments the card runs with.
    public static string WithDraft(string argumentsJson, string? tool, string draft)
    {
        var arguments = System.Text.Json.Nodes.JsonNode.Parse(argumentsJson) as System.Text.Json.Nodes.JsonObject ?? [];
        arguments[tool == "create_sentinel_page" ? "content" : "body"] = draft;
        return arguments.ToJsonString();
    }

    public static string Reply(string subject) => subject.StartsWith("Re:", StringComparison.OrdinalIgnoreCase) ? subject : "Re: " + subject;

    public static string Clip(string text, int max) => text.Length <= max ? text : text[..(max - 1)] + "…";
}

// ---- Phase 3: second opinions (12-12-26) ----
// A high-stakes card (money, a client message, a deletion, security) is put to both machines' models on
// their own; when they disagree the card says so, with each one's reason.
public static class SentinelSecondOpinion
{
    public const string System =
        "You review one action an assistant prepared for a small-business owner before they approve it. Judge only from what's given: " +
        "is it accurate, appropriate in tone, sent to the right person, and safe to do? Answer only JSON: {\"go\": true|false, \"why\": \"one sentence\"}.";

    public static string User(SentinelDecision card) =>
        $"Kind: {card.Kind}\nTitle: {card.Title}\nEvidence: {SentinelNightShift.Clip(card.Evidence, 1500)}\nDraft:\n{SentinelNightShift.Clip(card.Draft ?? "(none)", 2500)}";

    public sealed record Opinion(string Machine, bool Go, string Why);

    public static Opinion? Parse(string machine, string answer)
    {
        var json = SentinelNightShift.Json(answer);
        return SentinelNightShift.Flag(json, "go") is { } go ? new Opinion(machine, go, SentinelNightShift.Text(json, "why") ?? string.Empty) : null;
    }

    public static (string Text, bool? Agree) Describe(IReadOnlyList<Opinion> opinions)
    {
        if (opinions.Count == 0) return ("No second opinion: neither machine answered.", null);
        var line = string.Join(" ", opinions.Select(opinion => $"{AiMachines.Label(opinion.Machine)}: {(opinion.Go ? "go" : "hold")} ({opinion.Why})"));
        bool? agree = opinions.Count < 2 ? null : opinions.All(opinion => opinion.Go == opinions[0].Go);
        return (agree == false ? "The two models disagree. " + line : line, agree);
    }
}

// ---- Phase 4: missions (12-12-26) ----
// A standing goal with a number, measured from the business picture: weekly it's measured, a plan is
// written (steps become cards in the morning deck), and a report says how it's going.
public static class SentinelMissions
{
    public sealed record Measure(string Key, string Label, string Unit, bool AdminOnly, Func<BusinessPictureSnapshot, double?> Read);

    public static IReadOnlyList<Measure> Measures { get; } =
    [
        new("overdue-invoices", "Overdue invoices", "invoices", true, picture => picture.Money.OverdueInvoices),
        new("overdue-usd", "Money overdue", "USD", true, picture => (double)picture.Money.OverdueUsd),
        new("open-tickets", "Open support tickets", "tickets", true, picture => picture.Tickets.Open),
        new("breaching-tickets", "Tickets past their response time", "tickets", true, picture => picture.Tickets.Breaching),
        new("unanswered-tickets", "Tickets waiting on us", "tickets", true, picture => picture.Tickets.Unanswered),
        new("quiet-deals", "Deals gone quiet", "deals", true, picture => picture.Deals.Quiet),
        new("open-threats", "Open threat findings", "findings", true, picture => picture.Threats.Open),
        new("my-overdue-promises", "My overdue promises", "promises", false, picture => picture.Commitments?.MineOverdue),
    ];

    public static readonly TimeSpan ReviewEvery = TimeSpan.FromDays(7);
    public const int MaxPerPerson = 10;

    public static Measure? Find(string key) => Measures.FirstOrDefault(measure => string.Equals(measure.Key, key, StringComparison.OrdinalIgnoreCase));

    public static bool Met(SentinelMission mission, double value) => mission.AtMost ? value <= mission.Target : value >= mission.Target;

    public static string Trend(IReadOnlyList<double> values, bool atMost)
    {
        if (values.Count < 2) return "first reading";
        var change = values[^1] - values[^2];
        if (Math.Abs(change) < 0.0001) return "no change since last week";
        var better = atMost ? change < 0 : change > 0;
        return $"{(better ? "better" : "worse")} by {Math.Abs(change).ToString("0.##", CultureInfo.InvariantCulture)} since last week";
    }

    public const string PlanSystem =
        "You run a standing business goal for a small-business owner. From the goal, the latest readings and what the business picture " +
        "shows, write this week's plan: at most 3 concrete steps the assistant can prepare as drafts for approval (a reminder email, " +
        "a follow-up, a page of notes), and one sentence on how it's going. Answer only JSON: " +
        "{\"assessment\": \"...\", \"steps\": [{\"title\": \"...\", \"detail\": \"...\"}]}.";

    public static string PlanUser(SentinelMission mission, Measure measure, IReadOnlyList<SentinelMissionReading> readings, BusinessPictureSnapshot picture) =>
        $"Goal: {mission.Goal}\nMeasure: {measure.Label} ({(mission.AtMost ? "at most" : "at least")} {mission.Target.ToString("0.##", CultureInfo.InvariantCulture)} {measure.Unit})\n" +
        "Readings (oldest first): " + string.Join(", ", readings.OrderBy(reading => reading.AtUnixMs).TakeLast(8)
            .Select(reading => $"{DateTimeOffset.FromUnixTimeMilliseconds(reading.AtUnixMs).ToLocalTime():dd-MM-yy} {reading.Value.ToString("0.##", CultureInfo.InvariantCulture)}")) +
        $"\nFlags: {string.Join("; ", picture.Flags.Take(8).Select(flag => $"{flag.Kind}: {flag.Client} - {flag.Detail}"))}";
}

// ---- Phase 6: incident lead (12-12-26) ----
// From /admin/logs: an issue is an incident when it's new since the running release came out and already
// seen several times, or when a known issue suddenly comes back often. Each gets the trace to copy.
public static class SentinelIncidents
{
    public const int NewIssueSightings = 5;
    public const int ErrorSightings = 3;
    public static readonly TimeSpan Window = TimeSpan.FromHours(2);

    public sealed record Incident(LogIssueSummary Issue, string Why);

    public static IReadOnlyList<Incident> Find(IReadOnlyList<LogIssueSummary> issues, string release, DateTimeOffset now) =>
        issues.Where(issue => issue.Status == LogIssueStatuses.Open && now - issue.LastSeen <= Window)
            .Select(issue => (issue, why: Why(issue, release, now)))
            .Where(pair => pair.why is not null)
            .OrderByDescending(pair => pair.issue.Count)
            .Select(pair => new Incident(pair.issue, pair.why!))
            .ToList();

    private static string? Why(LogIssueSummary issue, string release, DateTimeOffset now)
    {
        var sinceDeploy = string.Equals(issue.FirstRelease, release, StringComparison.OrdinalIgnoreCase)
            && !string.Equals(release, "dev", StringComparison.OrdinalIgnoreCase);
        var error = string.Equals(issue.Level, "Error", StringComparison.OrdinalIgnoreCase) || string.Equals(issue.Level, "Fatal", StringComparison.OrdinalIgnoreCase);
        if (sinceDeploy && issue.Count >= (error ? ErrorSightings : NewIssueSightings))
            return $"new since the deploy of {Short(release)}, seen {issue.Count} times";
        if (now - issue.FirstSeen <= Window && issue.Count >= NewIssueSightings * 2)
            return $"new in the last {Window.TotalHours:0} hours, seen {issue.Count} times";
        return null;
    }

    public static string Short(string release) => release.Length > 8 ? release[..8] : release;

    public static string Key(Incident incident) => $"incident:{incident.Issue.Id:N}:{incident.Issue.LastRelease}";
}
