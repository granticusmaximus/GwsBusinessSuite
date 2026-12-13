using System.Text.Json;
using System.Text.Json.Nodes;

namespace GwsBusinessSuite.Application.AdminPortal;

// Email notifications (12-12-26, Grant): what a person wants by email, besides the digest.
// - Now: bell kinds emailed as they happen (a few minutes' batching, one email per batch).
// - Privacy: someone asking to see your data, or inviting you to theirs. On unless turned off.
// - Looks: someone you shared with opening your data (the access log): off, right away or daily.
// Stored under UserPreferenceRules.NotificationEmail as {"now":[...],"privacy":true,"looks":"off","looksSentAt":unix}.
// Account and security emails (set-your-password, new sign-in, access turned off) aren't here:
// they always go.
public sealed record NotificationEmailSettings(IReadOnlySet<string> Now, bool Privacy, string Looks, long? LooksSentAtUnix)
{
    public static readonly NotificationEmailSettings Default = new(new HashSet<string>(StringComparer.Ordinal), true, NotificationLookEmails.Off, null);
}

public static class NotificationLookEmails
{
    public const string Off = "off";
    public const string Now = "now";
    public const string Daily = "daily";
    public static readonly IReadOnlyList<string> All = [Off, Now, Daily];
}

public static class NotificationEmails
{
    // The bell kind privacy emails use, as the bell names it.
    public const string PrivacyKind = "privacy";

    public static NotificationEmailSettings Parse(string? json)
    {
        try
        {
            if (JsonNode.Parse(string.IsNullOrWhiteSpace(json) ? "{}" : json) is not JsonObject root) return NotificationEmailSettings.Default;
            var now = root["now"] is JsonArray kinds
                ? kinds.Where(item => item?.GetValueKind() == JsonValueKind.String).Select(item => item!.GetValue<string>()).ToHashSet(StringComparer.Ordinal)
                : new HashSet<string>(StringComparer.Ordinal);
            var privacy = root["privacy"]?.GetValueKind() is not JsonValueKind.False;
            var looks = root["looks"]?.GetValueKind() == JsonValueKind.String ? root["looks"]!.GetValue<string>() : NotificationLookEmails.Off;
            if (!NotificationLookEmails.All.Contains(looks)) looks = NotificationLookEmails.Off;
            long? sentAt = root["looksSentAt"]?.GetValueKind() == JsonValueKind.Number ? root["looksSentAt"]!.GetValue<long>() : null;
            return new NotificationEmailSettings(now, privacy, looks, sentAt);
        }
        catch (JsonException) { return NotificationEmailSettings.Default; }
        catch (InvalidOperationException) { return NotificationEmailSettings.Default; }
    }

    public static string Serialize(NotificationEmailSettings settings)
    {
        var root = new JsonObject
        {
            ["now"] = new JsonArray(settings.Now.Order(StringComparer.Ordinal).Select(kind => (JsonNode?)kind).ToArray()),
            ["privacy"] = settings.Privacy,
            ["looks"] = settings.Looks
        };
        if (settings.LooksSentAtUnix is { } sent) root["looksSentAt"] = sent;
        return root.ToJsonString();
    }

    // Daily: once a local day at or after 07:00 (the digest's hour).
    public static bool LooksSummaryDue(NotificationEmailSettings settings, DateTimeOffset nowLocal)
    {
        if (settings.Looks != NotificationLookEmails.Daily || nowLocal.Hour < AlertDigest.SendHour) return false;
        if (settings.LooksSentAtUnix is not { } unix) return true;
        return DateTimeOffset.FromUnixTimeSeconds(unix).ToOffset(nowLocal.Offset).Date < nowLocal.Date;
    }
}

// Raised when an owner invites someone to see their data (12-12-26): the invitee hears about it.
public sealed class SentinelInviteNotifier
{
    public event Action<SentinelInvite>? Invited;
    public void Notify(SentinelInvite invite) => Invited?.Invoke(invite);
}

public sealed record SentinelInvite(string Owner, string Invitee, Guid TargetId, bool IsDatabase, string AccessLevel);

// Raised for each look the access log keeps (someone else opening an owner's data).
public sealed class SentinelLookNotifier
{
    public event Action<SentinelLook>? Looked;
    public void Notify(SentinelLook look) => Looked?.Invoke(look);
}

public sealed record SentinelLook(string Owner, string Viewer, Guid TargetId, bool IsDatabase, string Title, string Action, DateTimeOffset At);
