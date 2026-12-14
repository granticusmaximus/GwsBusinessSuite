using GwsBusinessSuite.Application.AdminPortal;
using GwsBusinessSuite.Application.Boards;
using GwsBusinessSuite.Application.Community;
using GwsBusinessSuite.Application.DockerHealth;
using GwsBusinessSuite.Application.Growth;
using GwsBusinessSuite.Application.SentinelAgent;
using GwsBusinessSuite.Application.ThreatIntel;
using GwsBusinessSuite.WorldNewsKit;

namespace GwsBusinessSuite.Infrastructure.Services;

// Each notification source as an inbox entry, shared by the bell (NotificationBell) and Web Push
// (WebPushDispatcher), so a push says what the bell says and opens the same page (07-11-26).
public static class NotificationInboxItems
{
    public static InboxItem From(DockerHealthAlertView alert) => new(
        "docker", alert.Id, alert.ContainerName, alert.Message, alert.IsRead, alert.CreatedAt,
        $"/admin/docker-health/{Uri.EscapeDataString(alert.ContainerName)}");

    public static InboxItem From(SocialPostAlertView alert) => new(
        "social", alert.Id, alert.PostTitle, alert.Message, alert.IsRead, alert.CreatedAt, "/admin/growth");

    public static InboxItem From(OverwatchAreaAlertView alert) => new(
        "overwatch", alert.Id, alert.Title, alert.Message, alert.IsRead, alert.CreatedAt, alert.LinkUrl ?? $"/admin/osint?area={alert.AreaId}");

    public static InboxItem From(WorldNewsAlert alert) => new(
        "world-news", alert.Id, alert.Title, alert.Message, alert.IsRead, alert.CreatedAt,
        $"/admin/world-news?situation={Uri.EscapeDataString(alert.SituationId)}");

    public static InboxItem From(BoardNotificationView note) => new(
        "board", note.Id, note.Title, note.Message, note.IsRead, note.CreatedAt, note.Url);

    // A SentinelGPT job that finished after its tab closed (05-11-26, background jobs).
    public static InboxItem From(SentinelAgentTurns.FinishedJob job) => new(
        "sentinelgpt", job.TurnId, "SentinelGPT finished: " + (job.Request.Length <= 60 ? job.Request : job.Request[..60] + "…"),
        job.Outcome, false, job.FinishedAt, "/admin/sentinelgpt/activity");

    // A new chat message: in a group it says who sent it.
    public static InboxItem From(ChatMessageNotice notice) => new(
        "chat", notice.ThreadId, notice.ThreadTitle, notice.IsGroup ? $"{notice.SenderDisplayName}: {notice.Preview}" : notice.Preview,
        false, notice.SentAt, $"/admin/community/messages/{notice.ThreadId}");

    // F-295: someone asked for access to a page or database this person manages.
    public static InboxItem From(GwsBusinessSuite.Application.Wiki.SentinelAccessRequestView request) => new(
        "access", request.Id, $"{request.Requester} asked for access", request.TargetTitle + (string.IsNullOrWhiteSpace(request.Message) ? string.Empty : $" - “{request.Message}”"),
        false, request.CreatedAt, request.Url);

    // Something new the identity watch found for one of your verified identities (05-12-26).
    public static InboxItem From(IdentityHitView hit) => new(
        "identity", hit.Id, $"Identity watch: {hit.IdentityValue}", hit.Title, hit.IsRead, hit.FirstSeenAt, "/admin/threat-intel?view=exposure");

    // A tripwire caught something (G4, 11-12-26): what changed, then why it fired.
    public static InboxItem From(GwsBusinessSuite.Application.Intelligence.IntelAlertView alert) => new(
        "intel", alert.Id, alert.Title, alert.Explanation, alert.IsRead, alert.CreatedAt, "/admin/threat-intel?view=watch");

    // The night shift wrote the morning brief (G5, 11-12-26).
    public static InboxItem From(GwsBusinessSuite.Application.Intelligence.IntelBriefView brief) => new(
        "intel", brief.Id, "Morning brief", brief.Bluf, false, brief.CreatedAt, "/admin/threat-intel?view=watch");

    // A new high or critical "My exposure" finding (unit 18, 11-12-26). Read = acknowledged.
    public static InboxItem From(ThreatFindingView finding) => new(
        "exposure", finding.Id, finding.Title, $"{SeverityWord(finding.Severity)} · {finding.Subject}", finding.AcknowledgedAt is not null,
        finding.FirstSeenAt, "/admin/threat-intel?view=exposure");

    // An indicator in one of your cases turned up on a threat feed (unit 18). Read = marked done.
    public static InboxItem From(CaseIndicatorHit hit) => new(
        "case", hit.EntryId, $"{hit.Indicator} is on {hit.Feed}", $"Case: {hit.CaseTitle}", false, hit.FoundAt,
        $"/admin/threat-intel?view=cases&case={hit.CaseId}");

    private static string SeverityWord(string severity) => severity.Length == 0 ? severity : char.ToUpperInvariant(severity[0]) + severity[1..];

    // Every kind the bell can show, for the notification settings list.
    public static readonly IReadOnlyList<string> AllKinds = ["chat", "board", "access", "overwatch", "world-news", "identity", "intel", "case", "exposure", "sentinelgpt", "docker", "social", "rewire"];
    // Business-wide kinds: only admins see them, or can mark them read for everyone.
    public static readonly IReadOnlySet<string> AdminKinds = new HashSet<string>(StringComparer.Ordinal) { "docker", "social", "exposure" };

    // Kinds with no read flag of their own (12-12-26): reading one marks it done.
    public static readonly IReadOnlySet<string> DoneWhenRead = new HashSet<string>(StringComparer.Ordinal) { "case", "ai-models", "decisions", "missions", "incident", "rewire" };

    public static string KindLabel(string kind) => kind switch
    {
        "access" => "Access requests",
        "docker" => "Containers",
        "social" => "Social posts",
        "chat" => "Messages",
        "overwatch" => "Overwatch",
        "board" => "Boards",
        "world-news" => "World News",
        "identity" => "Identity watch",
        "intel" => "Intelligence",
        "case" => "Case watch",
        "exposure" => "My exposure",
        "sentinelgpt" => "SentinelGPT",
        "ai-models" => "AI models",
        "decisions" => "Decisions",
        "missions" => "Missions",
        "incident" => "Incidents",
        "rewire" => "Project Rewire",
        _ => kind
    };
}
