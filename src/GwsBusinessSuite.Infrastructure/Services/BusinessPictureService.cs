using GwsBusinessSuite.Application.Abstractions;
using GwsBusinessSuite.Application.Operations;
using GwsBusinessSuite.Application.SentinelAgent;
using GwsBusinessSuite.Domain.Entities;
using Microsoft.EntityFrameworkCore;

namespace GwsBusinessSuite.Infrastructure.Services;

// The business picture (12-12-26, SentinelGPT operator plan 1.3), loaded and cached. The business part
// is the same for every admin, so it's kept for CacheFor and thrown away the moment an app event
// arrives (a ticket, an invoice, a finding: ISentinelEventBus). The viewer's own commitments are added on
// every read, never cached across people. Admins only: the caller checks.
public sealed class BusinessPictureService
{
    public static readonly TimeSpan CacheFor = TimeSpan.FromMinutes(5);

    private readonly IAppDbContextFactory _contexts;
    private readonly TimeProvider _time;
    private readonly SemaphoreSlim _load = new(1, 1);
    private Cached? _cached;

    private sealed record Cached(BusinessPictureSnapshot Picture, IReadOnlyList<Contact> Contacts, IReadOnlyList<Invoice> Overdue, DateTimeOffset At);

    public BusinessPictureService(IAppDbContextFactory contexts, TimeProvider time, ISentinelEventBus? events = null)
    {
        _contexts = contexts;
        _time = time;
        if (events is not null) events.Published += Forget;
    }

    public void Forget() => Volatile.Write(ref _cached, null);

    public async Task<BusinessPictureSnapshot> GetAsync(string viewer, CancellationToken ct = default)
    {
        var business = await BusinessAsync(ct);
        await using var db = await _contexts.CreateDbContextAsync(ct);
        var commitments = await SentinelCommitments.ListAsync(db, viewer, includeClosed: false, ct);
        return BusinessPicture.ForViewer(business.Picture, commitments, business.Contacts, business.Overdue, _time.GetUtcNow(), _time.LocalTimeZone);
    }

    private async Task<Cached> BusinessAsync(CancellationToken ct)
    {
        if (Volatile.Read(ref _cached) is { } fresh && _time.GetUtcNow() - fresh.At < CacheFor) return fresh;
        await _load.WaitAsync(ct);
        try
        {
            if (Volatile.Read(ref _cached) is { } again && _time.GetUtcNow() - again.At < CacheFor) return again;
            await using var db = await _contexts.CreateDbContextAsync(ct);
            var contacts = await db.Contacts.AsNoTracking().OrderBy(row => row.Id).ToListAsync(ct);
            var deals = await db.Deals.AsNoTracking().OrderBy(row => row.Id).ToListAsync(ct);
            var activities = await db.ContactActivities.AsNoTracking().OrderBy(row => row.Id).ToListAsync(ct);
            var invoices = await db.Invoices.AsNoTracking().Include(invoice => invoice.LineItems).AsSplitQuery().OrderBy(row => row.Id).ToListAsync(ct);
            var tickets = await db.SupportTickets.AsNoTracking().OrderBy(row => row.Id).ToListAsync(ct);
            var bookings = await db.Bookings.AsNoTracking().Where(row => row.Status == BookingStatuses.Confirmed).OrderBy(row => row.Id).ToListAsync(ct);
            var titles = await db.BookingTypes.AsNoTracking().OrderBy(row => row.Id).ToDictionaryAsync(row => row.Id, row => row.Title, ct);
            var findings = await db.ThreatFindings.AsNoTracking().Where(row => row.ResolvedAt == null).OrderBy(row => row.Id).ToListAsync(ct);
            var now = _time.GetUtcNow();
            var picture = BusinessPicture.Build(contacts, deals, activities, invoices, tickets, bookings, titles, findings, now, _time.LocalTimeZone);
            var cached = new Cached(picture, contacts, invoices.Where(invoice => BusinessPicture.IsOverdue(invoice, now)).ToList(), now);
            Volatile.Write(ref _cached, cached);
            return cached;
        }
        finally
        {
            _load.Release();
        }
    }
}
