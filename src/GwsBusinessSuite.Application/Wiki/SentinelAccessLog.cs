namespace GwsBusinessSuite.Application.Wiki;

// "User A gets to see exactly what user B looks at" (12-12-26, Grant). Every place that shows a
// person something of someone else's Sentinel (a page, database or board opened, a preview, an
// export or offline copy, a download, SentinelGPT or the Developer API reading it) records it
// here, and only the owner reads the log. Looking at your own things is never recorded.
public interface ISentinelAccessLog
{
    Task RecordAsync(string? viewer, IReadOnlyCollection<SentinelAccessTarget> targets, string action, CancellationToken cancellationToken = default);

    // The owner's own log, newest first; one page, database or board when a target is given.
    Task<IReadOnlyList<SentinelAccessLogView>> ForOwnerAsync(string owner, SentinelAccessTarget? target = null, int take = 200, CancellationToken cancellationToken = default);
}

public static class SentinelAccessLogExtensions
{
    public static Task RecordAsync(this ISentinelAccessLog log, string? viewer, Guid targetId, bool isDatabase, string action, CancellationToken cancellationToken = default) =>
        log.RecordAsync(viewer, [new SentinelAccessTarget(targetId, isDatabase)], action, cancellationToken);
}

public sealed record SentinelAccessLogView(Guid Id, string Viewer, Guid TargetId, bool IsDatabase, string Title, string Action, DateTimeOffset At)
{
    public string ActionLabel => SentinelAccessLogActions.Label(Action);
}

public static class SentinelAccessLogActions
{
    public const string Opened = "opened";
    public const string Previewed = "previewed";
    public const string Presented = "presented";
    public const string Exported = "exported";
    public const string SavedOffline = "saved-offline";
    public const string Downloaded = "downloaded";
    public const string ReadBySentinelGpt = "sentinelgpt";
    public const string ReadByApi = "api";
    public const string Searched = "search";

    public static string Label(string action) => action switch
    {
        Opened => "Opened",
        Previewed => "Previewed",
        Presented => "Presented",
        Exported => "Exported",
        SavedOffline => "Saved for offline",
        Downloaded => "Downloaded a file from",
        ReadBySentinelGpt => "Asked SentinelGPT, which read",
        ReadByApi => "Read through the Developer API",
        Searched => "Saw in search results",
        _ => action
    };
}
