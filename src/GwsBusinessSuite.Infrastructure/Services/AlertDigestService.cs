using GwsBusinessSuite.Application.Abstractions;
using GwsBusinessSuite.Application.AdminPortal;
using GwsBusinessSuite.Application.CmsBuilder;
using GwsBusinessSuite.Application.ThreatIntel;
using GwsBusinessSuite.Domain.Entities;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;
using MimeKit;

namespace GwsBusinessSuite.Infrastructure.Services;

// The alert digest (one alert engine, 11-12-26, intelligence unit 18): for each person who asked
// for one in the bell's settings, one email at 07:00 (daily, or Mondays) with what the bell holds
// for them that's new, unread and not done. Does nothing for anyone who hasn't turned it on.
public sealed class AlertDigestService(
    IServiceScopeFactory scopes,
    NotificationInboxCollector collector,
    IMailTransport mailTransport,
    IOptions<GrowthReportEmailOptions> smtpOptions,
    IOptions<FormNotificationOptions> links,
    TimeProvider timeProvider,
    ILogger<AlertDigestService> logger) : BackgroundService
{
    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        try { await Task.Delay(TimeSpan.FromMinutes(3), timeProvider, stoppingToken); }
        catch (OperationCanceledException) { return; }

        using var timer = new PeriodicTimer(TimeSpan.FromMinutes(10), timeProvider);
        do
        {
            try { await RunAsync(stoppingToken); }
            catch (OperationCanceledException) when (stoppingToken.IsCancellationRequested) { return; }
            catch (Exception ex) { logger.LogWarning(ex, "The alert digest run failed."); }
        }
        while (await timer.WaitForNextTickAsync(stoppingToken));
    }

    // Sends every digest that's due. Returns how many went.
    public async Task<int> RunAsync(CancellationToken ct = default)
    {
        await using var scope = scopes.CreateAsyncScope();
        var db = scope.ServiceProvider.GetRequiredService<IAppDbContext>();
        var wanted = await db.UserPreferences.AsNoTracking()
            .Where(p => p.Key == UserPreferenceRules.AlertDigest)
            .OrderBy(p => p.Id)
            .Select(p => new { p.Username, p.Value })
            .ToListAsync(ct);
        var nowLocal = timeProvider.GetLocalNow();
        var sent = 0;
        foreach (var row in wanted)
        {
            var settings = AlertDigest.Parse(row.Value);
            if (!AlertDigest.IsDue(settings, nowLocal)) continue;
            var result = await SendAsync(row.Username, settings, ct);
            if (result.Sent) sent++;
            else logger.LogDebug("Alert digest for {Username}: {Message}", row.Username, result.Message);
        }
        return sent;
    }

    // Sends one person's digest now (the scheduler, or "Send now" in the bell). Nothing new = no
    // email, but the time still moves on, so the next one doesn't repeat this window.
    public async Task<DigestSendResult> SendAsync(string username, AlertDigestSettings settings, CancellationToken ct = default)
    {
        if (string.IsNullOrWhiteSpace(settings.To) || !MailboxAddress.TryParse(settings.To, out var to))
            return new(false, "Set an email address for the digest first.");
        var smtp = smtpOptions.Value;
        if (!mailTransport.Describe(smtp).CanSend || !MailboxAddress.TryParse(smtp.FromAddress, out var from))
            return new(false, "Email delivery isn't set up on this server (Settings > Email).");

        await using var scope = scopes.CreateAsyncScope();
        var db = scope.ServiceProvider.GetRequiredService<IAppDbContext>();
        var preferences = scope.ServiceProvider.GetRequiredService<IUserPreferenceService>();
        var states = scope.ServiceProvider.GetRequiredService<INotificationInboxStateService>();
        var role = await db.AppUsers.AsNoTracking().Where(u => u.Username == username && u.IsActive).Select(u => u.Role).FirstOrDefaultAsync(ct);
        if (role is null) return new(false, "That account isn't active.");

        var now = timeProvider.GetUtcNow();
        var muted = NotificationMutes.Parse(await preferences.GetAsync(username, UserPreferenceRules.Notifications, ct));
        var items = AlertDigest.Select(settings, await collector.CollectAsync(username, role == AppRoles.Admin, ct),
            await states.ListAsync(username, ct), muted, now);

        if (items.Count > 0)
        {
            var baseUrl = links.Value.AdminBaseUrl;
            var message = new MimeMessage { Subject = AlertDigest.Subject(items) };
            message.From.Add(from);
            message.To.Add(to);
            message.Body = new BodyBuilder
            {
                TextBody = AlertDigest.Text(items, baseUrl, NotificationInboxItems.KindLabel, TimeZoneInfo.Local),
                HtmlBody = AlertDigest.Html(items, baseUrl, NotificationInboxItems.KindLabel, TimeZoneInfo.Local)
            }.ToMessageBody();
            await mailTransport.SendAsync(message, smtp, "alert-digest", ct);
        }

        // Only the time moves on: "Send now" mustn't change how often (or whether) it's sent.
        var stored = AlertDigest.Parse(await preferences.GetAsync(username, UserPreferenceRules.AlertDigest, ct));
        await preferences.SetAsync(username, UserPreferenceRules.AlertDigest, AlertDigest.Serialize(stored with { SentAtUnix = now.ToUnixTimeSeconds() }), ct);
        return items.Count > 0
            ? new(true, $"Digest sent: {items.Count} alert{(items.Count == 1 ? "" : "s")}.")
            : new(false, "Nothing new since the last digest.");
    }
}
