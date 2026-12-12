using System.Threading.Channels;
using GwsBusinessSuite.Application.Abstractions;
using GwsBusinessSuite.Application.Billing;
using GwsBusinessSuite.Application.DockerHealth;
using GwsBusinessSuite.Application.Intelligence;
using GwsBusinessSuite.Application.SentinelAgent;
using GwsBusinessSuite.Application.Support;
using GwsBusinessSuite.Application.ThreatIntel;
using GwsBusinessSuite.Domain.Entities;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;

namespace GwsBusinessSuite.Infrastructure.Services;

// The app's events, kept once per DedupeKey (12-12-26, SentinelGPT operator plan 1.1). Its own scope per
// event, so a notifier raised from anywhere (a circuit, a background job) never shares a DbContext.
public sealed class SentinelEventBus(IServiceScopeFactory scopes, TimeProvider time, ILogger<SentinelEventBus> logger) : ISentinelEventBus
{
    public event Action? Published;

    public async Task<bool> PublishAsync(SentinelEventInput input, CancellationToken cancellationToken = default)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(input.Kind);
        ArgumentException.ThrowIfNullOrWhiteSpace(input.DedupeKey);
        var key = Clip(input.DedupeKey, 200);
        await using var scope = scopes.CreateAsyncScope();
        var db = scope.ServiceProvider.GetRequiredService<IAppDbContext>();
        if (await db.SentinelEvents.AnyAsync(item => item.DedupeKey == key, cancellationToken)) return false;
        var now = time.GetUtcNow();
        db.SentinelEvents.Add(new SentinelEvent
        {
            Kind = Clip(input.Kind, 60), DedupeKey = key,
            Audience = input.Audience is null ? null : SentinelCommandLibrary.Owner(input.Audience),
            Title = Clip(input.Title, 300), Detail = input.Detail is null ? null : Clip(input.Detail, 1000),
            Link = input.Link is null ? null : Clip(input.Link, 500), AtUnixMs = now.ToUnixTimeMilliseconds(), CreatedAt = now
        });
        try
        {
            await db.SaveChangesAsync(cancellationToken);
        }
        catch (DbUpdateException)
        {
            // Told twice at the same moment: the unique key kept one.
            return false;
        }
        try { Published?.Invoke(); }
        catch (Exception ex) when (ex is InvalidOperationException or ObjectDisposedException) { logger.LogDebug(ex, "A SentinelGPT event listener failed"); }
        return true;
    }

    // Events past SentinelTriggers.KeepEventsFor; the number removed.
    public async Task<int> PruneAsync(CancellationToken cancellationToken = default)
    {
        var before = (time.GetUtcNow() - SentinelTriggers.KeepEventsFor).ToUnixTimeMilliseconds();
        await using var scope = scopes.CreateAsyncScope();
        return await scope.ServiceProvider.GetRequiredService<IAppDbContext>().SentinelEvents
            .Where(item => item.AtUnixMs < before).ExecuteDeleteAsync(cancellationToken);
    }

    private static string Clip(string value, int max) => value.Length <= max ? value : value[..(max - 1)] + "…";
}

// Turns what the app's notifiers already announce into events (12-12-26). Notifier handlers only queue,
// so a slow database never holds up whoever raised the notice; this service writes them in order. An
// invoice going overdue has no notice of its own, so it's looked for every OverdueEvery.
public sealed class SentinelEventBridge(
    ISentinelEventBus bus,
    SupportTicketNotifier support,
    BillingNotifier billing,
    DockerHealthNotifier docker,
    ThreatAlertNotifier threats,
    IdentityWatchNotifier identityWatch,
    IntelAlertNotifier intel,
    IServiceScopeFactory scopes,
    TimeProvider time,
    ILogger<SentinelEventBridge> logger) : BackgroundService
{
    public static readonly TimeSpan OverdueEvery = TimeSpan.FromHours(1);
    // A notice about something older than this (an old ticket edited, an old invoice re-saved) isn't news.
    public static readonly TimeSpan Fresh = TimeSpan.FromMinutes(30);

    private readonly Channel<SentinelEventInput> _queue = Channel.CreateUnbounded<SentinelEventInput>(new UnboundedChannelOptions { SingleReader = true });

    public override Task StartAsync(CancellationToken cancellationToken)
    {
        support.Changed += OnTicket;
        billing.Changed += OnInvoice;
        docker.OnAlert += OnContainer;
        threats.OnFinding += OnFinding;
        threats.OnCaseHit += OnCaseHit;
        identityWatch.OnHit += OnIdentityHit;
        intel.OnAlert += OnIntelAlert;
        return base.StartAsync(cancellationToken);
    }

    public override async Task StopAsync(CancellationToken cancellationToken)
    {
        support.Changed -= OnTicket;
        billing.Changed -= OnInvoice;
        docker.OnAlert -= OnContainer;
        threats.OnFinding -= OnFinding;
        threats.OnCaseHit -= OnCaseHit;
        identityWatch.OnHit -= OnIdentityHit;
        intel.OnAlert -= OnIntelAlert;
        _queue.Writer.TryComplete();
        await base.StopAsync(cancellationToken);
    }

    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        var sweeps = SweepLoopAsync(stoppingToken);
        await foreach (var input in _queue.Reader.ReadAllAsync(stoppingToken))
        {
            try { await bus.PublishAsync(input, stoppingToken); }
            catch (Exception ex) when (ex is not OperationCanceledException)
            {
                logger.LogWarning(ex, "Couldn't keep a SentinelGPT event ({Kind})", input.Kind);
            }
        }
        await sweeps;
    }

    private async Task SweepLoopAsync(CancellationToken stoppingToken)
    {
        using var timer = new PeriodicTimer(OverdueEvery, time);
        do
        {
            try
            {
                await PublishOverdueInvoicesAsync(stoppingToken);
                if (bus is SentinelEventBus kept) await kept.PruneAsync(stoppingToken);
            }
            catch (Exception ex) when (ex is not OperationCanceledException)
            {
                logger.LogWarning(ex, "The overdue-invoice check for SentinelGPT events failed");
            }
        } while (await timer.WaitForNextTickAsync(stoppingToken));
    }

    // Each sent invoice past its due date, once per due date (a new due date can go overdue again).
    public async Task<int> PublishOverdueInvoicesAsync(CancellationToken cancellationToken)
    {
        var now = time.GetUtcNow();
        List<(Guid Id, string Title, DateTimeOffset Due, string Contact)> overdue;
        await using (var scope = scopes.CreateAsyncScope())
        {
            var db = scope.ServiceProvider.GetRequiredService<IAppDbContext>();
            var sent = await db.Invoices.AsNoTracking().Where(invoice => invoice.Status == InvoiceStatuses.Sent && invoice.DueDate != null)
                .OrderBy(invoice => invoice.Id).Select(invoice => new { invoice.Id, invoice.Title, invoice.DueDate, invoice.ContactId }).ToListAsync(cancellationToken);
            var late = sent.Where(invoice => invoice.DueDate < now).ToList();
            var contactIds = late.Select(invoice => invoice.ContactId).Distinct().ToList();
            var names = await db.Contacts.AsNoTracking().Where(contact => contactIds.Contains(contact.Id))
                .OrderBy(contact => contact.Id).Select(contact => new { contact.Id, contact.FullName }).ToDictionaryAsync(contact => contact.Id, contact => contact.FullName, cancellationToken);
            overdue = late.Select(invoice => (invoice.Id, invoice.Title, invoice.DueDate!.Value, names.GetValueOrDefault(invoice.ContactId) ?? "a client")).ToList();
        }
        var published = 0;
        foreach (var (id, title, due, contact) in overdue)
        {
            if (await bus.PublishAsync(Overdue(id, title, due, contact), cancellationToken)) published++;
        }
        return published;
    }

    public static SentinelEventInput Overdue(Guid id, string title, DateTimeOffset due, string contact) => new(
        SentinelTriggers.InvoiceOverdue, $"invoice-overdue:{id:N}:{due:yyyyMMdd}", null, $"Invoice overdue: {title}",
        $"{contact}, due {due:dd-MM-yy}", "/admin/billing");

    // A new ticket, and a customer's reply, from the Support notice (it's raised on every change).
    public static SentinelEventInput? FromTicket(SupportTicketView ticket, DateTimeOffset now)
    {
        var last = ticket.Messages.OrderBy(message => message.CreatedAt.UtcTicks).LastOrDefault();
        if (ticket.Messages.Count <= 1 && now - ticket.CreatedAt <= Fresh)
            return new(SentinelTriggers.TicketOpened, $"ticket-opened:{ticket.Id:N}", null, $"Ticket opened: {ticket.Subject}",
                $"{ticket.ContactName} · {ticket.Priority}" + (last is null ? string.Empty : $" · \"{Excerpt(last.Body)}\""), "/admin/support");
        if (last is { AuthorType: SupportTicketAuthorTypes.Contact } && ticket.Messages.Count > 1 && now - last.CreatedAt <= Fresh)
            return new(SentinelTriggers.CustomerReplied, $"ticket-reply:{last.Id:N}", null, $"{ticket.ContactName} replied: {ticket.Subject}",
                $"\"{Excerpt(last.Body)}\"", "/admin/support");
        return null;
    }

    public static SentinelEventInput? FromInvoice(InvoiceView invoice, DateTimeOffset now) =>
        invoice.Status == InvoiceStatuses.Paid && invoice.PaidAt is { } paid && now - paid <= TimeSpan.FromDays(1)
            ? new(SentinelTriggers.InvoicePaid, $"invoice-paid:{invoice.Id:N}", null, $"Invoice paid: {invoice.Title}",
                $"{invoice.ContactName}, {invoice.TotalText}", "/admin/billing")
            : null;

    private void OnTicket(SupportTicketView ticket) => Queue(FromTicket(ticket, time.GetUtcNow()));

    private void OnInvoice(InvoiceView invoice) => Queue(FromInvoice(invoice, time.GetUtcNow()));

    private void OnContainer(DockerHealthAlertView alert)
    {
        var item = NotificationInboxItems.From(alert);
        Queue(new(SentinelTriggers.ContainerAlert, $"docker:{alert.Id:N}", null, $"Container: {item.Title}", item.Message, item.NavigateTo));
    }

    private void OnFinding(ThreatFindingView finding)
    {
        if (!ThreatAlertNotifier.Alerts(finding.Severity)) return;
        var item = NotificationInboxItems.From(finding);
        Queue(new(SentinelTriggers.ThreatFinding, $"finding:{finding.Id:N}", null, item.Title, item.Message, item.NavigateTo));
    }

    private void OnCaseHit(string owner, CaseIndicatorHit hit)
    {
        var item = NotificationInboxItems.From(hit);
        Queue(new(SentinelTriggers.CaseHit, $"case-hit:{hit.EntryId:N}", owner, item.Title, $"{item.Message} · {hit.Description}", item.NavigateTo));
    }

    private void OnIdentityHit(string username, IdentityHitView hit)
    {
        var item = NotificationInboxItems.From(hit);
        Queue(new(SentinelTriggers.IdentityHit, $"identity-hit:{hit.Id:N}", username, item.Title, item.Message, item.NavigateTo));
    }

    private void OnIntelAlert(string owner, IntelAlertView alert)
    {
        var item = NotificationInboxItems.From(alert);
        Queue(new(SentinelTriggers.IntelAlert, $"intel-alert:{alert.Id:N}", owner, item.Title, item.Message, item.NavigateTo));
    }

    private void Queue(SentinelEventInput? input)
    {
        if (input is not null) _queue.Writer.TryWrite(input);
    }

    private static string Excerpt(string text)
    {
        var flat = string.Join(' ', (text ?? string.Empty).Split((char[])['\r', '\n', '\t'], StringSplitOptions.RemoveEmptyEntries)).Trim();
        return flat.Length <= 200 ? flat : flat[..199] + "…";
    }
}
