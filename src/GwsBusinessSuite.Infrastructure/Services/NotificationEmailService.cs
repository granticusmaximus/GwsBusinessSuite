using System.Collections.Concurrent;
using System.Text;
using GwsBusinessSuite.Application.Abstractions;
using GwsBusinessSuite.Application.AdminPortal;
using GwsBusinessSuite.Application.Users;
using GwsBusinessSuite.Application.Wiki;
using GwsBusinessSuite.Domain.Entities;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;

namespace GwsBusinessSuite.Infrastructure.Services;

// Email notifications (12-12-26, Grant). Three things, all to the person's account address:
// - Bell kinds they chose "email right away" for: Web Push's dispatcher hands every new notification
//   here as it goes out; they're batched for a couple of minutes so a burst is one email.
// - Privacy: someone asking to see their data, or inviting them to someone's (on unless turned off).
// - Looks: someone else opening their data, as it happens or as a 07:00 summary (off by default).
// The digest (AlertDigestService) and account emails (AccountNotificationService) stay where they are.
public sealed class NotificationEmailService(
    IServiceScopeFactory scopes,
    AccountNotificationService mailer,
    SentinelAccessRequestNotifier requests,
    SentinelInviteNotifier invites,
    SentinelLookNotifier looks,
    TimeProvider timeProvider,
    ILogger<NotificationEmailService> logger) : BackgroundService
{
    public static readonly TimeSpan Batch = TimeSpan.FromMinutes(2);
    private const int MaxPerEmail = 40;
    private readonly ConcurrentDictionary<string, ConcurrentQueue<InboxItem>> _pending = new(StringComparer.OrdinalIgnoreCase);
    private readonly ConcurrentDictionary<string, long> _queued = new(StringComparer.Ordinal);

    public override Task StartAsync(CancellationToken cancellationToken)
    {
        requests.Requested += OnRequested;
        invites.Invited += OnInvited;
        looks.Looked += OnLooked;
        return base.StartAsync(cancellationToken);
    }

    public override Task StopAsync(CancellationToken cancellationToken)
    {
        requests.Requested -= OnRequested;
        invites.Invited -= OnInvited;
        looks.Looked -= OnLooked;
        return base.StopAsync(cancellationToken);
    }

    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        using var timer = new PeriodicTimer(Batch, timeProvider);
        var lastSummaryCheck = DateTimeOffset.MinValue;
        while (await timer.WaitForNextTickAsync(stoppingToken))
        {
            try
            {
                await FlushAsync(stoppingToken);
                if (timeProvider.GetUtcNow() - lastSummaryCheck >= TimeSpan.FromMinutes(10))
                {
                    lastSummaryCheck = timeProvider.GetUtcNow();
                    await SendLookSummariesAsync(stoppingToken);
                }
            }
            catch (OperationCanceledException) when (stoppingToken.IsCancellationRequested) { return; }
            catch (Exception ex) { logger.LogWarning(ex, "The notification email run failed."); }
        }
    }

    // From WebPushDispatcher: a notification going out now to these people.
    public async Task OfferAsync(IReadOnlyCollection<string> recipients, InboxItem item, CancellationToken cancellationToken = default)
    {
        if (recipients.Count == 0) return;
        await using var scope = scopes.CreateAsyncScope();
        var preferences = scope.ServiceProvider.GetRequiredService<IUserPreferenceService>();
        foreach (var recipient in recipients)
        {
            try
            {
                var settings = NotificationEmails.Parse(await preferences.GetAsync(recipient, UserPreferenceRules.NotificationEmail, cancellationToken));
                if (settings.Now.Contains(item.Kind)) Queue(recipient, item);
            }
            catch (Exception ex) when (ex is not OperationCanceledException)
            {
                logger.LogDebug(ex, "Email settings for {Recipient} couldn't be read.", recipient);
            }
        }
    }

    public void Queue(string username, InboxItem item)
    {
        var key = $"{username.ToLowerInvariant()}:{item.Kind}:{item.Id}";
        if (!_queued.TryAdd(key, timeProvider.GetUtcNow().ToUnixTimeSeconds())) return;
        _pending.GetOrAdd(username, _ => new ConcurrentQueue<InboxItem>()).Enqueue(item);
    }

    // Everything waiting, one email per person. Returns how many emails went.
    public async Task<int> FlushAsync(CancellationToken cancellationToken = default)
    {
        var sent = 0;
        foreach (var username in _pending.Keys.ToList())
        {
            if (!_pending.TryRemove(username, out var queue)) continue;
            var items = queue.OrderByDescending(item => item.ActivityAt.ToUnixTimeMilliseconds()).Take(MaxPerEmail).ToList();
            if (items.Count == 0) continue;
            await using var scope = scopes.CreateAsyncScope();
            var db = scope.ServiceProvider.GetRequiredService<IAppDbContext>();
            if (!await db.AppUsers.AsNoTracking().AnyAsync(u => u.Username == username && u.IsActive, cancellationToken)) continue;
            var address = await AccountNotificationService.AccountAddressAsync(db, username, cancellationToken);
            var subject = items.Count == 1 ? $"[GWS] {Label(items[0].Kind)}: {items[0].Title}" : $"[GWS] {items.Count} new notifications";
            var email = new AccountEmail(subject,
                AlertDigest.Text(items, mailer.AdminBaseUrl, Label, TimeZoneInfo.Local).Replace("this digest", "these emails", StringComparison.Ordinal),
                AlertDigest.Html(items, mailer.AdminBaseUrl, Label, TimeZoneInfo.Local).Replace("this digest", "these emails", StringComparison.Ordinal));
            if (await mailer.SendAsync(address, email, "notification", cancellationToken))
            {
                sent++;
                continue;
            }
            // Not sent though the person has an address (the Mac relay asleep, a mail server down):
            // kept for the next round, for up to a day, instead of being lost.
            if (string.IsNullOrWhiteSpace(address)) continue;
            var keepAfter = timeProvider.GetUtcNow().AddDays(-1);
            var retry = _pending.GetOrAdd(username, _ => new ConcurrentQueue<InboxItem>());
            foreach (var item in items.Where(item => item.ActivityAt > keepAfter)) retry.Enqueue(item);
        }
        var cutoff = timeProvider.GetUtcNow().AddDays(-1).ToUnixTimeSeconds();
        if (_queued.Count > 5000)
            foreach (var old in _queued.Where(pair => pair.Value < cutoff).Select(pair => pair.Key).ToList()) _queued.TryRemove(old, out _);
        return sent;
    }

    public static string Label(string kind) => kind == NotificationEmails.PrivacyKind ? "Your data" : NotificationInboxItems.KindLabel(kind);

    private void OnRequested(string owner) => Run(async ct =>
    {
        if (!(await SettingsAsync(owner, ct)).Privacy) return;
        await using var scope = scopes.CreateAsyncScope();
        var pending = await scope.ServiceProvider.GetRequiredService<ISentinelAccessRequestService>().ListForManagerAsync(owner, ct);
        foreach (var request in pending.OrderByDescending(item => item.CreatedAt.ToUnixTimeSeconds()).Take(5))
            Queue(owner, NotificationInboxItems.From(request));
    });

    private void OnInvited(SentinelInvite invite) => Run(async ct =>
    {
        if (!(await SettingsAsync(invite.Invitee, ct)).Privacy) return;
        var title = await TitleAsync(invite.TargetId, invite.IsDatabase, ct);
        var url = invite.IsDatabase ? $"/admin/sentinel?database={invite.TargetId}" : $"/admin/sentinel?page={invite.TargetId}";
        Queue(invite.Invitee, new InboxItem(NotificationEmails.PrivacyKind, Guid.NewGuid(), $"{invite.Owner} invited you to “{title}”",
            $"You can {LevelWords(invite.AccessLevel)} it. {invite.Owner} sees what you open of it.", false, timeProvider.GetUtcNow(), url));
    });

    private void OnLooked(SentinelLook look) => Run(async ct =>
    {
        if ((await SettingsAsync(look.Owner, ct)).Looks != NotificationLookEmails.Now) return;
        Queue(look.Owner, new InboxItem(NotificationEmails.PrivacyKind, Guid.NewGuid(), $"{look.Viewer} opened “{look.Title}”",
            $"{ActionWords(look.Action)}. Everything others open of yours is listed on the access log.", false, look.At, "/admin/sentinel/access-log"));
    });

    // The 07:00 summary for everyone who chose "daily": what others opened of theirs since the last one.
    public async Task<int> SendLookSummariesAsync(CancellationToken cancellationToken = default)
    {
        await using var scope = scopes.CreateAsyncScope();
        var db = scope.ServiceProvider.GetRequiredService<IAppDbContext>();
        var preferences = scope.ServiceProvider.GetRequiredService<IUserPreferenceService>();
        var rows = await db.UserPreferences.AsNoTracking().Where(p => p.Key == UserPreferenceRules.NotificationEmail)
            .OrderBy(p => p.Id).Select(p => new { p.Username, p.Value }).ToListAsync(cancellationToken);
        var nowLocal = timeProvider.GetLocalNow();
        var now = timeProvider.GetUtcNow();
        var sent = 0;
        foreach (var row in rows)
        {
            var settings = NotificationEmails.Parse(row.Value);
            if (!NotificationEmails.LooksSummaryDue(settings, nowLocal)) continue;
            var since = settings.LooksSentAtUnix is { } unix ? DateTimeOffset.FromUnixTimeSeconds(unix) : now.AddDays(-1);
            var owner = row.Username;
            // SQLite can't compare DateTimeOffset: the owner's rows, filtered in memory.
            var entries = (await db.SentinelAccessLog.AsNoTracking().Where(entry => entry.Owner == owner).OrderBy(entry => entry.Id).ToListAsync(cancellationToken))
                .Where(entry => entry.CreatedAt > since).OrderByDescending(entry => entry.CreatedAt.ToUnixTimeMilliseconds()).ToList();
            if (entries.Count > 0)
            {
                var address = await AccountNotificationService.AccountAddressAsync(db, owner, cancellationToken);
                if (await mailer.SendAsync(address, LookSummary(entries, mailer.AdminBaseUrl), "looks-summary", cancellationToken)) sent++;
            }
            var stored = NotificationEmails.Parse(await preferences.GetAsync(owner, UserPreferenceRules.NotificationEmail, cancellationToken));
            await preferences.SetAsync(owner, UserPreferenceRules.NotificationEmail, NotificationEmails.Serialize(stored with { LooksSentAtUnix = now.ToUnixTimeSeconds() }), cancellationToken);
        }
        return sent;
    }

    public static AccountEmail LookSummary(IReadOnlyList<SentinelAccessLogEntry> entries, string baseUrl)
    {
        static string E(string value) => System.Net.WebUtility.HtmlEncode(value);
        var link = baseUrl.TrimEnd('/') + "/admin/sentinel/access-log";
        var text = new StringBuilder();
        var html = new StringBuilder("<div style=\"font-family:-apple-system,Segoe UI,sans-serif;font-size:14px;color:#1f2933\">");
        foreach (var group in entries.GroupBy(entry => entry.Viewer, StringComparer.OrdinalIgnoreCase))
        {
            text.Append(group.Key).Append('\n');
            html.Append("<h3 style=\"margin:16px 0 6px\">").Append(E(group.Key)).Append("</h3><ul style=\"padding-left:18px;margin:0\">");
            foreach (var entry in group.Take(50))
            {
                var when = AccountEmails.When(entry.CreatedAt, TimeZoneInfo.Local);
                text.Append("- ").Append(when).Append("  ").Append(entry.Title).Append(" (").Append(ActionWords(entry.Action).ToLowerInvariant()).Append(")\n");
                html.Append("<li>").Append(E(entry.Title)).Append(" <span style=\"color:#6b7280\">").Append(E(when)).Append(" · ")
                    .Append(E(ActionWords(entry.Action).ToLowerInvariant())).Append("</span></li>");
            }
            text.Append('\n');
            html.Append("</ul>");
        }
        text.Append("All of it: ").Append(link).Append("\nChange these emails from the bell's settings in the app.\n");
        html.Append("<p><a href=\"").Append(E(link)).Append("\">Open the access log</a></p><p style=\"color:#6b7280\">Change these emails from the bell's settings in the app.</p></div>");
        var people = entries.Select(entry => entry.Viewer).Distinct(StringComparer.OrdinalIgnoreCase).Count();
        return new AccountEmail($"[GWS] {people} {(people == 1 ? "person" : "people")} opened your data", text.ToString(), html.ToString());
    }

    private static string ActionWords(string action) => action switch
    {
        SentinelAccessLogActions.Previewed => "Previewed it",
        SentinelAccessLogActions.Presented => "Presented it",
        SentinelAccessLogActions.Exported => "Exported it",
        SentinelAccessLogActions.SavedOffline => "Saved it for offline use",
        SentinelAccessLogActions.Downloaded => "Downloaded it",
        SentinelAccessLogActions.ReadBySentinelGpt => "Read it through SentinelGPT",
        SentinelAccessLogActions.ReadByApi => "Read it through the API",
        SentinelAccessLogActions.Searched => "Found it in a search",
        _ => "Opened it"
    };

    private static string LevelWords(string level) => level switch
    {
        SentinelAccessLevels.FullAccess => "view, edit and arrange",
        SentinelAccessLevels.Edit => "view and edit",
        SentinelAccessLevels.Comment => "view and comment on",
        _ => "view"
    };

    private async Task<NotificationEmailSettings> SettingsAsync(string username, CancellationToken cancellationToken)
    {
        await using var scope = scopes.CreateAsyncScope();
        return NotificationEmails.Parse(await scope.ServiceProvider.GetRequiredService<IUserPreferenceService>()
            .GetAsync(username, UserPreferenceRules.NotificationEmail, cancellationToken));
    }

    private async Task<string> TitleAsync(Guid id, bool isDatabase, CancellationToken cancellationToken)
    {
        await using var scope = scopes.CreateAsyncScope();
        var db = scope.ServiceProvider.GetRequiredService<IAppDbContext>();
        var title = isDatabase
            ? await db.WikiDatabases.AsNoTracking().Where(item => item.Id == id).Select(item => item.Title).FirstOrDefaultAsync(cancellationToken)
            : await db.WikiPages.AsNoTracking().Where(item => item.Id == id).Select(item => item.Title).FirstOrDefaultAsync(cancellationToken);
        return string.IsNullOrWhiteSpace(title) ? "Untitled" : title;
    }

    private void Run(Func<CancellationToken, Task> work) => _ = Task.Run(async () =>
    {
        try { await work(CancellationToken.None); }
        catch (Exception ex) { logger.LogWarning(ex, "A notification email wasn't queued."); }
    });
}
