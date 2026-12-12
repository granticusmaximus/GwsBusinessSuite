using GwsBusinessSuite.Application.Abstractions;
using GwsBusinessSuite.Application.SentinelAgent;
using GwsBusinessSuite.Domain.Entities;

namespace GwsBusinessSuite.Application.Operations;

public sealed record BusinessMoney(decimal OwedUsd, int OpenInvoices, decimal OverdueUsd, int OverdueInvoices, decimal PaidLast30Usd);

public sealed record BusinessDeals(int Open, decimal OpenValueUsd, int Quiet, int WonLast30, decimal WonLast30Usd);

public sealed record BusinessTickets(int Open, int Unanswered, int Breaching);

public sealed record BusinessThreats(int Open, IReadOnlyList<string> Top);

public sealed record BusinessAgendaItem(DateTimeOffset StartsAt, string Title, string Link);

// The viewer's own commitments (they're private); null for a picture without a viewer.
public sealed record BusinessCommitments(int MineOpen, int MineOverdue, int TheirsOverdue, IReadOnlyList<string> Next);

// Something that only shows when two parts of the business are read together.
public sealed record BusinessFlag(string Kind, string Client, string Detail, string Link);

public sealed record BusinessPictureSnapshot(
    DateTimeOffset At, BusinessMoney Money, BusinessDeals Deals, BusinessTickets Tickets,
    IReadOnlyList<BusinessAgendaItem> Today, IReadOnlyList<BusinessAgendaItem> Tomorrow,
    BusinessThreats Threats, IReadOnlyList<BusinessFlag> Flags, BusinessCommitments? Commitments);

public static class BusinessFlagKinds
{
    public const string OwesAndWaiting = "Owes money and is waiting on us";
    public const string Exposed = "Client domain in an exposure finding";
    public const string QuietDeal = "Big deal gone quiet";
    public const string PromisedPayment = "Promised to pay, still overdue";
    public static readonly IReadOnlyList<string> All = [PromisedPayment, OwesAndWaiting, Exposed, QuietDeal];
}

// The business picture (12-12-26, SentinelGPT operator plan 1.3): money, deals, tickets, today and
// tomorrow, open threats, and flags across them, from records the caller has loaded (SQLite can't
// compare DateTimeOffset). Admin data: only admins are shown it. Commitments are added per viewer.
public static class BusinessPicture
{
    public const int FlagsShown = 12;
    public const int QuietDealsFlagged = 3;
    public static readonly TimeSpan Recent = TimeSpan.FromDays(30);

    // Mail providers anyone can sign up to: a client on one shares a domain with millions.
    private static readonly HashSet<string> SharedDomains = new(StringComparer.OrdinalIgnoreCase)
    {
        "gmail.com", "googlemail.com", "outlook.com", "hotmail.com", "live.com", "msn.com", "yahoo.com", "icloud.com", "me.com", "mac.com",
        "aol.com", "proton.me", "protonmail.com", "gmx.com", "mail.com", "zoho.com", "yandex.com", "comcast.net", "att.net", "verizon.net"
    };

    public static decimal Total(Invoice invoice) => invoice.LineItems.Sum(item => item.Quantity * item.UnitPriceUsd);

    public static bool IsOverdue(Invoice invoice, DateTimeOffset now) =>
        invoice.Status == InvoiceStatuses.Sent && invoice.PaidAt is null && invoice.DueDate is { } due && due < now;

    public static string? Domain(string? email)
    {
        var at = email?.LastIndexOf('@') ?? -1;
        if (at < 0 || at == email!.Length - 1) return null;
        var domain = email[(at + 1)..].Trim().TrimEnd('.').ToLowerInvariant();
        return domain.Contains('.') && !SharedDomains.Contains(domain) ? domain : null;
    }

    public static BusinessPictureSnapshot Build(IReadOnlyList<Contact> contacts, IReadOnlyList<Deal> deals, IReadOnlyList<ContactActivity> activities,
        IReadOnlyList<Invoice> invoices, IReadOnlyList<SupportTicket> tickets, IReadOnlyList<Booking> bookings, IReadOnlyDictionary<Guid, string> bookingTitles,
        IReadOnlyList<ThreatFinding> findings, DateTimeOffset now, TimeZoneInfo zone)
    {
        var live = contacts.Where(contact => contact.TrashedAt is null).ToDictionary(contact => contact.Id);
        string Name(Guid id) => live.TryGetValue(id, out var c) ? (string.IsNullOrWhiteSpace(c.Company) ? c.FullName : $"{c.FullName} ({c.Company})") : "Unknown contact";
        var since = now - Recent;

        var unpaid = invoices.Where(invoice => invoice.Status == InvoiceStatuses.Sent && invoice.PaidAt is null).ToList();
        var overdue = unpaid.Where(invoice => IsOverdue(invoice, now)).ToList();
        var money = new BusinessMoney(unpaid.Sum(Total), unpaid.Count, overdue.Sum(Total), overdue.Count,
            invoices.Where(invoice => invoice.PaidAt is { } paid && paid >= since).Sum(Total));

        var lastActivity = activities.GroupBy(activity => activity.ContactId).ToDictionary(group => group.Key, group => group.Max(activity => activity.CreatedAt));
        var open = deals.Where(deal => deal.ClosedAt is null && deal.Stage is not (DealStages.Won or DealStages.Lost)).ToList();
        var quiet = open.Where(deal => now - new[] { deal.UpdatedAt ?? deal.CreatedAt, lastActivity.GetValueOrDefault(deal.ContactId) }.Max() >= LooseEnds.QuietDealAfter).ToList();
        var won = deals.Where(deal => deal.Stage == DealStages.Won && (deal.ClosedAt ?? deal.UpdatedAt ?? deal.CreatedAt) >= since).ToList();
        var dealPicture = new BusinessDeals(open.Count, open.Sum(deal => deal.ValueUsd), quiet.Count, won.Count, won.Sum(deal => deal.ValueUsd));

        var openTickets = tickets.Where(ticket => ticket.Status is SupportTicketStatuses.Open or SupportTicketStatuses.Pending).ToList();
        var ticketPicture = new BusinessTickets(openTickets.Count, openTickets.Count(ticket => ticket.LastRepliedAt is null),
            openTickets.Count(ticket => ticket.LastRepliedAt is null && ticket.FirstResponseDueAt is { } due && due < now));

        var today = DateOnly.FromDateTime(TimeZoneInfo.ConvertTime(now, zone).DateTime);
        IReadOnlyList<BusinessAgendaItem> Day(DateOnly day) => bookings
            .Where(booking => booking.Status == BookingStatuses.Confirmed && booking.CancelledAt is null
                && DateOnly.FromDateTime(TimeZoneInfo.ConvertTime(booking.StartsAt, zone).DateTime) == day)
            .OrderBy(booking => booking.StartsAt.UtcTicks)
            .Select(booking => new BusinessAgendaItem(booking.StartsAt,
                $"{bookingTitles.GetValueOrDefault(booking.BookingTypeId) ?? "Booking"} with {booking.AttendeeName}", "admin/scheduling"))
            .ToList();

        var openFindings = findings.Where(finding => finding.ResolvedAt is null && finding.Severity is ThreatFindingSeverities.High or ThreatFindingSeverities.Critical).ToList();
        var threats = new BusinessThreats(openFindings.Count, openFindings
            .OrderBy(finding => finding.Severity == ThreatFindingSeverities.Critical ? 0 : 1).ThenByDescending(finding => finding.LastSeenAt.UtcTicks)
            .Take(3).Select(finding => $"{finding.Severity}: {finding.Title}").ToList());

        var flags = new List<BusinessFlag>();
        var waiting = openTickets.Select(ticket => ticket.ContactId).ToHashSet();
        foreach (var group in overdue.GroupBy(invoice => invoice.ContactId).Where(group => waiting.Contains(group.Key)))
            flags.Add(new(BusinessFlagKinds.OwesAndWaiting, Name(group.Key),
                $"{GwsMoney.Usd(group.Sum(Total))} overdue while their ticket is open: answer the ticket before chasing the money.", $"admin/crm/contacts/{group.Key}"));

        foreach (var contact in live.Values)
        {
            if (Domain(contact.Email) is not { } domain) continue;
            var hit = openFindings.FirstOrDefault(finding => $"{finding.Subject} {finding.Title}".Contains(domain, StringComparison.OrdinalIgnoreCase));
            if (hit is null) continue;
            flags.Add(new(BusinessFlagKinds.Exposed, Name(contact.Id), $"{hit.Severity}: {hit.Title} ({domain}).", "admin/threat-intel"));
        }

        foreach (var deal in quiet.OrderByDescending(deal => deal.ValueUsd).Take(QuietDealsFlagged).Where(deal => deal.ValueUsd > 0))
            flags.Add(new(BusinessFlagKinds.QuietDeal, Name(deal.ContactId), $"{deal.Title}: {deal.Stage}, {GwsMoney.Usd(deal.ValueUsd)}, nothing logged for {LooseEnds.QuietDealAfter.Days}+ days.",
                $"admin/crm/contacts/{deal.ContactId}"));

        return new BusinessPictureSnapshot(now, money, dealPicture, ticketPicture, Day(today), Day(today.AddDays(1)), threats,
            flags.OrderBy(flag => BusinessFlagKinds.All.ToList().IndexOf(flag.Kind)).Take(FlagsShown).ToList(), null);
    }

    // The viewer's commitments, and the flag only they can see: a client who promised them payment and
    // still has an invoice overdue.
    public static BusinessPictureSnapshot ForViewer(BusinessPictureSnapshot picture, IReadOnlyList<SentinelCommitment> commitments,
        IReadOnlyList<Contact> contacts, IReadOnlyList<Invoice> overdueInvoices, DateTimeOffset now, TimeZoneInfo zone)
    {
        var open = commitments.Where(item => item.Status == SentinelCommitments.Open).ToList();
        var mine = open.Where(item => item.Direction == SentinelCommitments.Mine).ToList();
        var next = mine.Where(item => item.DueUnixMs is not null).OrderBy(item => item.DueUnixMs).Take(3).Select(item => SentinelCommitments.Describe(item, zone)).ToList();
        var mineCommitments = new BusinessCommitments(mine.Count, mine.Count(item => SentinelCommitments.IsOverdue(item, now)),
            open.Count(item => item.Direction == SentinelCommitments.Theirs && SentinelCommitments.IsOverdue(item, now)), next);

        var flags = picture.Flags.ToList();
        var byContact = contacts.Where(contact => contact.TrashedAt is null).ToDictionary(contact => contact.Id);
        foreach (var promise in open.Where(item => item.Direction == SentinelCommitments.Theirs && item.Who is { Length: > 1 }))
        {
            var invoice = overdueInvoices.FirstOrDefault(invoice => byContact.TryGetValue(invoice.ContactId, out var contact)
                && (Mentions(promise.Who!, contact.FullName) || Mentions(promise.Who!, contact.Company)));
            if (invoice is null || !promise.What.Contains("pay", StringComparison.OrdinalIgnoreCase)) continue;
            var who = byContact[invoice.ContactId];
            flags.Add(new(BusinessFlagKinds.PromisedPayment, string.IsNullOrWhiteSpace(who.Company) ? who.FullName : who.Company!,
                $"\"{promise.What}\" and {invoice.Title} ({GwsMoney.Usd(Total(invoice))}) is still overdue.", SentinelCommitments.Link));
        }
        return picture with
        {
            Commitments = mineCommitments,
            Flags = flags.DistinctBy(flag => (flag.Kind, flag.Client)).OrderBy(flag => BusinessFlagKinds.All.ToList().IndexOf(flag.Kind)).Take(FlagsShown).ToList()
        };
    }

    private static bool Mentions(string who, string? name) =>
        !string.IsNullOrWhiteSpace(name) && (who.Contains(name, StringComparison.OrdinalIgnoreCase) || name.Contains(who, StringComparison.OrdinalIgnoreCase));
}
