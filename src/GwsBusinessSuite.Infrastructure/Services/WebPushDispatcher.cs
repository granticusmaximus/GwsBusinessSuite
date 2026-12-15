using System.Collections.Concurrent;
using GwsBusinessSuite.Application.AdminPortal;
using GwsBusinessSuite.Application.Boards;
using GwsBusinessSuite.Application.Community;
using GwsBusinessSuite.Application.DockerHealth;
using GwsBusinessSuite.Application.Growth;
using GwsBusinessSuite.Application.SentinelAgent;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;

namespace GwsBusinessSuite.Infrastructure.Services;

// Sends the bell's notifications to people's devices as Web Push (PWA phase 2, 07-11-26): the same
// sources the bell listens to, the same words (NotificationInboxItems), to whoever the bell shows
// them to. Container and social-post alerts go to admins; the rest to the person they're for.
public sealed class WebPushDispatcher(
    IWebPushSender sender,
    DockerHealthNotifier docker,
    SocialPublishingNotifier social,
    ChatNotifier chat,
    OverwatchAreaNotifier overwatch,
    WorldNewsService worldNews,
    BoardNotificationNotifier boards,
    SentinelAgentTurns agentTurns,
    SentinelRoutineRunner routines,
    IServiceScopeFactory scopes,
    GwsBusinessSuite.Application.ThreatIntel.IdentityWatchNotifier identityWatch,
    GwsBusinessSuite.Application.Intelligence.IntelAlertNotifier intel,
    GwsBusinessSuite.Application.ThreatIntel.ThreatAlertNotifier threats,
    TimeProvider timeProvider,
    ILogger<WebPushDispatcher> logger,
    NotificationEmailService? emails = null,
    RewireReminderSweep? rewire = null) : IHostedService
{
    // What's been pushed (kind:id -> when), so an event that brings older items again (boards,
    // SentinelGPT jobs) doesn't push them twice.
    private readonly ConcurrentDictionary<string, long> _sent = new(StringComparer.Ordinal);
    private static readonly TimeSpan Remember = TimeSpan.FromDays(1);

    public Task StartAsync(CancellationToken cancellationToken)
    {
        docker.OnAlert += OnDocker;
        social.OnAlert += OnSocial;
        chat.OnMessage += OnChat;
        overwatch.OnAlert += OnOverwatch;
        worldNews.AlertCreated += OnWorldNews;
        boards.OnNotified += OnBoards;
        agentTurns.JobFinishedUnwatched += OnJobFinished;
        routines.Ran += OnRoutineRan;
        identityWatch.OnHit += OnIdentityHit;
        intel.OnAlert += OnIntelAlert;
        intel.OnBrief += OnIntelBrief;
        threats.OnFinding += OnThreatFinding;
        threats.OnCaseHit += OnCaseHit;
        if (rewire is not null) rewire.Due += OnRewireDue;
        return Task.CompletedTask;
    }

    public Task StopAsync(CancellationToken cancellationToken)
    {
        docker.OnAlert -= OnDocker;
        social.OnAlert -= OnSocial;
        chat.OnMessage -= OnChat;
        overwatch.OnAlert -= OnOverwatch;
        worldNews.AlertCreated -= OnWorldNews;
        boards.OnNotified -= OnBoards;
        agentTurns.JobFinishedUnwatched -= OnJobFinished;
        routines.Ran -= OnRoutineRan;
        identityWatch.OnHit -= OnIdentityHit;
        intel.OnAlert -= OnIntelAlert;
        intel.OnBrief -= OnIntelBrief;
        threats.OnFinding -= OnThreatFinding;
        threats.OnCaseHit -= OnCaseHit;
        if (rewire is not null) rewire.Due -= OnRewireDue;
        return Task.CompletedTask;
    }

    // The push for one inbox entry: the source in the title, as the bell's filter names it.
    public static PushNotice Notice(InboxItem item) =>
        new($"{NotificationInboxItems.KindLabel(item.Kind)}: {item.Title}", item.Message, item.NavigateTo, $"{item.Kind}:{item.Id}");

    private void OnDocker(DockerHealthAlertView alert) => SendToAdmins(NotificationInboxItems.From(alert));

    private void OnSocial(SocialPostAlertView alert) => SendToAdmins(NotificationInboxItems.From(alert));

    private void OnChat(ChatMessageNotice notice) => Send(
        _ => Task.FromResult<IReadOnlyCollection<string>>(notice.RecipientUsernames
            .Where(username => !string.Equals(username, notice.SenderUsername, StringComparison.OrdinalIgnoreCase)).ToList()),
        NotificationInboxItems.From(notice),
        // Each message, not once per conversation: the tag still replaces the last one on the phone.
        once: false);

    private void OnOverwatch(string username, OverwatchAreaAlertView alert) => Send(username, NotificationInboxItems.From(alert));

    private void OnIdentityHit(string username, GwsBusinessSuite.Application.ThreatIntel.IdentityHitView hit) => Send(username, NotificationInboxItems.From(hit));

    private void OnIntelAlert(string username, GwsBusinessSuite.Application.Intelligence.IntelAlertView alert) => Send(username, NotificationInboxItems.From(alert));

    private void OnIntelBrief(string username, GwsBusinessSuite.Application.Intelligence.IntelBriefView brief) => Send(username, NotificationInboxItems.From(brief));

    // My exposure is business-wide, like container alerts: every admin with a device.
    private void OnThreatFinding(GwsBusinessSuite.Application.ThreatIntel.ThreatFindingView finding) =>
        SendToAdmins(NotificationInboxItems.From(finding));

    private void OnCaseHit(string owner, GwsBusinessSuite.Application.ThreatIntel.CaseIndicatorHit hit) => Send(owner, NotificationInboxItems.From(hit));

    private void OnWorldNews(string username, GwsBusinessSuite.WorldNewsKit.WorldNewsAlert alert) => Send(username, NotificationInboxItems.From(alert));

    // A board told this person something: the newest unread note they haven't had pushed.
    private void OnBoards(string username) => _ = Task.Run(async () =>
    {
        try
        {
            await using var scope = scopes.CreateAsyncScope();
            var notes = await scope.ServiceProvider.GetRequiredService<IBoardNotificationService>().ListAsync(username);
            var newest = notes.Where(note => !note.IsRead).OrderByDescending(note => note.CreatedAt.ToUnixTimeSeconds()).FirstOrDefault();
            if (newest is not null) await SendNowAsync([username], NotificationInboxItems.From(newest), once: true, CancellationToken.None);
        }
        catch (Exception ex)
        {
            logger.LogWarning(ex, "Web Push: board notifications for {Username} weren't sent.", username);
        }
    });

    private void OnJobFinished(string username)
    {
        var newest = agentTurns.FinishedUnwatched(username).OrderByDescending(job => job.FinishedAt.ToUnixTimeSeconds()).FirstOrDefault();
        if (newest is not null) Send(username, NotificationInboxItems.From(newest));
    }

    private void OnRoutineRan(string username, InboxItem item) => Send(username, item);

    // A Project Rewire reminder that just came due: once per reminder (its id is per person, kind and day).
    private void OnRewireDue(string username, InboxItem item) => Send(username, item);

    // Business-wide alerts: pushed to Admins with a device; emailed to any active Admin who asked
    // for that kind by email (12-12-26), device or not. Same once-only rule for both.
    private void SendToAdmins(InboxItem item)
    {
        Send(async ct => await sender.AdminsWithDevicesAsync(ct), item);
        if (emails is null) return;
        _ = Task.Run(async () =>
        {
            try
            {
                await using var scope = scopes.CreateAsyncScope();
                var db = scope.ServiceProvider.GetRequiredService<GwsBusinessSuite.Application.Abstractions.IAppDbContext>();
                var admins = await Microsoft.EntityFrameworkCore.EntityFrameworkQueryableExtensions.ToListAsync(
                    db.AppUsers.Where(user => user.IsActive && user.Role == GwsBusinessSuite.Domain.Entities.AppRoles.Admin).OrderBy(user => user.Username).Select(user => user.Username));
                await emails.OfferAsync(admins, item);
            }
            catch (Exception ex)
            {
                logger.LogDebug(ex, "Email: {Kind} notification {Id} wasn't offered to Admins.", item.Kind, item.Id);
            }
        });
    }

    private void Send(string username, InboxItem item) =>
        Send(_ => Task.FromResult<IReadOnlyCollection<string>>([username]), item);

    // Off the event's own thread: the source (a background job, a chat send) never waits for push services.
    private void Send(Func<CancellationToken, Task<IReadOnlyCollection<string>>> recipients, InboxItem item, bool once = true) => _ = Task.Run(async () =>
    {
        try
        {
            await SendNowAsync(await recipients(CancellationToken.None), item, once, CancellationToken.None);
        }
        catch (Exception ex)
        {
            logger.LogWarning(ex, "Web Push: {Kind} notification {Id} wasn't sent.", item.Kind, item.Id);
        }
    });

    public async Task SendNowAsync(IReadOnlyCollection<string> recipients, InboxItem item, bool once, CancellationToken cancellationToken)
    {
        if (recipients.Count == 0) return;
        var now = timeProvider.GetUtcNow().ToUnixTimeSeconds();
        if (once)
        {
            if (!_sent.TryAdd($"{item.Kind}:{item.Id}", now)) return;
            if (_sent.Count > 2000)
                foreach (var old in _sent.Where(entry => entry.Value < now - (long)Remember.TotalSeconds).Select(entry => entry.Key).ToList())
                    _sent.TryRemove(old, out _);
        }
        // F-410: not to anyone who turned this kind off.
        await using (var scope = scopes.CreateAsyncScope())
        {
            var preferences = scope.ServiceProvider.GetService<GwsBusinessSuite.Application.AdminPortal.IUserPreferenceService>();
            if (preferences is not null)
            {
                var wanted = new List<string>();
                foreach (var recipient in recipients)
                {
                    string settings;
                    // Settings that can't be read mute nothing: a push isn't lost to a lookup.
                    try { settings = await preferences.GetAsync(recipient, GwsBusinessSuite.Application.AdminPortal.UserPreferenceRules.Notifications, cancellationToken); }
                    catch (Exception ex) when (ex is not OperationCanceledException)
                    {
                        logger.LogDebug(ex, "Web Push: notification settings for {Recipient} couldn't be read.", recipient);
                        settings = "{}";
                    }
                    if (!GwsBusinessSuite.Application.AdminPortal.NotificationMutes.Parse(settings).Contains(item.Kind)) wanted.Add(recipient);
                }
                recipients = wanted;
            }
        }
        if (recipients.Count == 0) return;
        // Whoever chose "email right away" for this kind gets it by email too (12-12-26).
        if (emails is not null) await emails.OfferAsync(recipients, item, cancellationToken);
        await sender.SendAsync(recipients, Notice(item), cancellationToken);
    }
}
