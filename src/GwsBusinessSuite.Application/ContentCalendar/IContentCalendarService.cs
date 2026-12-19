namespace GwsBusinessSuite.Application.ContentCalendar;

public static class ContentCalendarKinds
{
    public const string Post = "post";
    public const string Page = "page";
    public const string Social = "social";
    public const string AlertEmail = "alert-email";
    public const string Drip = "drip";
    public const string LiveShow = "live";

    // What visitors see go out - the gap warning only counts these.
    public static readonly string[] Publishing = [Post, Page, Social];

    public static readonly string[] All = [Post, Page, Social, AlertEmail, Drip, LiveShow];

    public static string Label(string kind) => kind switch
    {
        Post => "Posts",
        Page => "Pages",
        Social => "Social",
        AlertEmail => "Article alerts",
        Drip => "Drip emails",
        LiveShow => "Live shows",
        _ => kind
    };
}

// One thing going out (or that went out). Upcoming is true for anything still in the future.
// CanReschedule marks the scheduled items the calendar can move: posts, pages and social posts
// not yet published - emails follow their campaign's own timing and live shows aren't scheduled.
public sealed record ContentCalendarItem(
    string Kind,
    Guid Id,
    string Title,
    DateTimeOffset At,
    string Status,
    string Link,
    bool Upcoming,
    bool CanReschedule);

public sealed record UnscheduledContentDraft(
    string Kind,
    Guid Id,
    string Title,
    string Status,
    string EditHref,
    DateTimeOffset UpdatedAt);

public interface IContentCalendarService
{
    Task<IReadOnlyList<ContentCalendarItem>> GetItemsAsync(DateTimeOffset fromUtc, DateTimeOffset toUtc, CancellationToken cancellationToken = default);

    // Moves a scheduled post, page or social post. Throws InvalidOperationException when the item
    // has already gone out or the new time isn't in the future.
    Task RescheduleAsync(string kind, Guid id, DateTimeOffset newTimeUtc, string actor, CancellationToken cancellationToken = default);

    // Unscheduled drafts (articles, CMS pages, social drafts) for the Calendar's drag-to-schedule dock.
    Task<IReadOnlyList<UnscheduledContentDraft>> GetUnscheduledDraftsAsync(CancellationToken cancellationToken = default) =>
        Task.FromResult<IReadOnlyList<UnscheduledContentDraft>>([]);

    // Schedules an unscheduled draft post, page, or social post for a future UTC timestamp.
    Task ScheduleDraftAsync(string kind, Guid id, DateTimeOffset publishAtUtc, string actor, CancellationToken cancellationToken = default) =>
        throw new NotSupportedException();

    // Quick-creates a new scheduled post or page directly from a calendar day cell.
    Task<(Guid Id, string EditHref)> QuickCreateScheduledAsync(string kind, string title, DateTimeOffset publishAtUtc, string actor, CancellationToken cancellationToken = default) =>
        throw new NotSupportedException();
}
