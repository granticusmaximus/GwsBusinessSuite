namespace GwsBusinessSuite.Application.Intelligence;

// An ongoing watch on a person (people search unit C, 11-12-26): a tripwire on their record (and
// what's one link from it), plus a re-check every RecheckDays: their sources are searched again
// under the purpose given, and adverse news is looked for. Whatever is new reaches the alert
// engine like any other new fact, so a statement already known never alerts twice.
public interface IPersonWatchService
{
    Task<PersonWatchView?> GetAsync(string owner, Guid entityId, CancellationToken cancellationToken = default);
    Task<PersonWatchView> StartAsync(string owner, Guid entityId, string purpose, CancellationToken cancellationToken = default);
    Task StopAsync(string owner, Guid entityId, CancellationToken cancellationToken = default);
    // Searches again now; returns what was found.
    Task<PersonRecheck> RecheckAsync(string owner, Guid entityId, CancellationToken cancellationToken = default);
    // The background re-check: every watched person whose re-check is due. Returns how many ran.
    Task<int> RecheckDueAsync(CancellationToken cancellationToken = default);
}

public sealed record PersonWatchView(Guid WatchId, Guid EntityId, string Name, string Purpose, DateTimeOffset Since,
    DateTimeOffset? LastCheckedAt, DateTimeOffset NextCheckAt, int AlertCount);

public sealed record PersonRecheck(int Records, int NewsMentions, string? Note);

public static class PersonWatch
{
    public const int RecheckDays = 7;
    // At most this many re-checks a background pass, so one pass never floods the sources.
    public const int MaxPerPass = 20;
    public const string NewsRelation = "mentioned in news";

    public static DateTimeOffset NextCheck(DateTimeOffset createdAt, DateTimeOffset? lastCheckedAt) =>
        (lastCheckedAt ?? createdAt).AddDays(RecheckDays);

    public static bool IsDue(DateTimeOffset createdAt, DateTimeOffset? lastCheckedAt, DateTimeOffset now) =>
        lastCheckedAt is null || NextCheck(createdAt, lastCheckedAt) <= now;

    // How a news mention is kept as a fact: the headline, the outlet and date, and the words that
    // made it adverse. Dates are dd-MM-yy like everywhere else.
    public static string NewsFact(NewsMention mention) =>
        $"{mention.Title} ({mention.Outlet}{(mention.At is { } at ? ", " + at.ToString("dd-MM-yy", System.Globalization.CultureInfo.InvariantCulture) : "")}): "
        + string.Join(", ", mention.Terms) + " " + mention.Url;
}
