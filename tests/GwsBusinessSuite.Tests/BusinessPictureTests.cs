using FluentAssertions;
using GwsBusinessSuite.Application.Abstractions;
using GwsBusinessSuite.Application.Operations;
using GwsBusinessSuite.Application.SentinelAgent;
using GwsBusinessSuite.Domain.Entities;
using GwsBusinessSuite.Infrastructure.Data;
using GwsBusinessSuite.Infrastructure.Services;
using GwsBusinessSuite.Infrastructure.Services.SentinelAgent;
using Microsoft.Data.Sqlite;
using Microsoft.EntityFrameworkCore;

namespace GwsBusinessSuite.Tests;

// The business picture (12-12-26, SentinelGPT operator plan 1.3): the numbers, and the flags that only
// show when parts of the business are read together.
public sealed class BusinessPictureTests
{
    private static readonly TimeZoneInfo Eastern = TimeZoneInfo.CreateCustomTimeZone("picture-test", TimeSpan.FromHours(-5), "picture-test", "picture-test");
    private static readonly DateTimeOffset Now = new(2026, 12, 12, 9, 0, 0, TimeSpan.FromHours(-5));

    private sealed record World(List<Contact> Contacts, List<Deal> Deals, List<ContactActivity> Activities, List<Invoice> Invoices,
        List<SupportTicket> Tickets, List<Booking> Bookings, Dictionary<Guid, string> BookingTitles, List<ThreatFinding> Findings)
    {
        public Contact Acme => Contacts[0];
        public Contact Brick => Contacts[1];
        public Contact Gmail => Contacts[2];
    }

    private static World Sample()
    {
        var acme = new Contact { FullName = "Dana Smith", Company = "Acme", Email = "dana@acme.example" };
        var brick = new Contact { FullName = "Bo Brick", Company = "Brick Co", Email = "bo@brick.example" };
        var gmail = new Contact { FullName = "Gail Mail", Email = "gail@gmail.com" };
        var gone = new Contact { FullName = "Trashed", Email = "x@trashed.example", TrashedAt = Now.AddDays(-1) };
        var meetingType = Guid.NewGuid();
        return new World(
            [acme, brick, gmail, gone],
            [
                new Deal { Title = "Roof", ContactId = acme.Id, Stage = DealStages.Negotiation, ValueUsd = 20000, CreatedAt = Now.AddDays(-60) },
                new Deal { Title = "Gutters", ContactId = brick.Id, Stage = DealStages.Qualified, ValueUsd = 5000, CreatedAt = Now.AddDays(-2) },
                new Deal { Title = "Old win", ContactId = brick.Id, Stage = DealStages.Won, ValueUsd = 3000, ClosedAt = Now.AddDays(-5), CreatedAt = Now.AddDays(-40) }
            ],
            [new ContactActivity { ContactId = brick.Id, Note = "Called", CreatedAt = Now.AddDays(-1) }],
            [
                Invoice(acme.Id, "Roof deposit", InvoiceStatuses.Sent, 1200, due: Now.AddDays(-10)),
                Invoice(brick.Id, "Gutters", InvoiceStatuses.Sent, 800, due: Now.AddDays(5)),
                Invoice(brick.Id, "Survey", InvoiceStatuses.Paid, 300, paid: Now.AddDays(-3)),
                Invoice(gmail.Id, "Old", InvoiceStatuses.Paid, 999, paid: Now.AddDays(-90))
            ],
            [
                new SupportTicket { Subject = "Leak", ContactId = acme.Id, Status = SupportTicketStatuses.Open, FirstResponseDueAt = Now.AddHours(-2) },
                new SupportTicket { Subject = "Question", ContactId = brick.Id, Status = SupportTicketStatuses.Pending, LastRepliedAt = Now.AddHours(-1) },
                new SupportTicket { Subject = "Done", ContactId = brick.Id, Status = SupportTicketStatuses.Closed }
            ],
            [
                Booking(meetingType, "Dana", Now.AddHours(5)),
                Booking(meetingType, "Bo", Now.AddDays(1)),
                Booking(meetingType, "Cancelled", Now.AddHours(6), cancelled: true),
                Booking(meetingType, "Next week", Now.AddDays(7))
            ],
            new Dictionary<Guid, string> { [meetingType] = "Site visit" },
            [
                Finding("brick.example exposes an open admin panel", ThreatFindingSeverities.Critical, "brick.example"),
                Finding("gmail.com is in a breach list", ThreatFindingSeverities.High, "gmail.com"),
                Finding("Low-grade thing", ThreatFindingSeverities.Low, "acme.example"),
                Finding("Fixed already", ThreatFindingSeverities.Critical, "acme.example", resolved: true)
            ]);
    }

    private static BusinessPictureSnapshot Build(World world) =>
        BusinessPicture.Build(world.Contacts, world.Deals, world.Activities, world.Invoices, world.Tickets, world.Bookings, world.BookingTitles, world.Findings, Now, Eastern);

    [Fact]
    public void Build_ShouldAddUpTheBusiness()
    {
        var picture = Build(Sample());
        picture.Money.Should().Be(new BusinessMoney(2000, 2, 1200, 1, 300));
        picture.Deals.Should().Be(new BusinessDeals(2, 25000, 1, 1, 3000), "the roof deal hasn't been touched in 60 days");
        picture.Tickets.Should().Be(new BusinessTickets(2, 1, 1));
        picture.Today.Should().ContainSingle().Which.Title.Should().Be("Site visit with Dana", "a cancelled booking doesn't count");
        picture.Tomorrow.Should().ContainSingle().Which.Title.Should().Be("Site visit with Bo");
        picture.Threats.Open.Should().Be(2, "low and resolved findings aren't counted");
        picture.Threats.Top[0].Should().StartWith("critical");
    }

    [Fact]
    public void Build_ShouldFlagWhatOnlyShowsAcrossTheBusiness()
    {
        var picture = Build(Sample());
        picture.Flags.Select(flag => (flag.Kind, flag.Client)).Should().Equal(
            (BusinessFlagKinds.OwesAndWaiting, "Dana Smith (Acme)"),
            (BusinessFlagKinds.Exposed, "Bo Brick (Brick Co)"),
            (BusinessFlagKinds.QuietDeal, "Dana Smith (Acme)"));
        picture.Flags[0].Detail.Should().Contain(GwsMoney.Usd(1200)).And.Contain("answer the ticket");
        picture.Flags.Should().NotContain(flag => flag.Client.Contains("Gail"), "a gmail.com address shares its domain with millions");

        BusinessPicture.Domain("Dana@Acme.Example").Should().Be("acme.example");
        BusinessPicture.Domain("someone@outlook.com").Should().BeNull();
        BusinessPicture.Domain("not-an-email").Should().BeNull();
    }

    [Fact]
    public void ForViewer_ShouldAddOnlyTheirCommitments_AndAPromisedPaymentStillOverdue()
    {
        var world = Sample();
        var picture = Build(world);
        var due = SentinelCommitments.Due("2026-12-11", Now, Eastern);
        SentinelCommitment Promise(string what, string? who, string direction, long? dueAt) => new()
        {
            OwnerUsername = "grant", What = what, Who = who, Direction = direction, DueUnixMs = dueAt, Key = Guid.NewGuid().ToString()
        };
        var mine = new[]
        {
            Promise("Pay the roof deposit", "Acme", SentinelCommitments.Theirs, due),
            Promise("Send the quote", "Brick Co", SentinelCommitments.Mine, due),
            Promise("Book the van", null, SentinelCommitments.Mine, SentinelCommitments.Due("2026-12-20", Now, Eastern)),
            Promise("Call back", "Brick Co", SentinelCommitments.Mine, null)
        };
        var overdue = world.Invoices.Where(invoice => BusinessPicture.IsOverdue(invoice, Now)).ToList();
        var viewed = BusinessPicture.ForViewer(picture, mine, world.Contacts, overdue, Now, Eastern);

        viewed.Commitments.Should().BeEquivalentTo(new BusinessCommitments(3, 1, 1, [
            SentinelCommitments.Describe(mine[1], Eastern), SentinelCommitments.Describe(mine[2], Eastern)]));
        viewed.Flags[0].Should().Match<BusinessFlag>(flag => flag.Kind == BusinessFlagKinds.PromisedPayment && flag.Client == "Acme"
            && flag.Detail.Contains("Roof deposit") && flag.Link == SentinelCommitments.Link);
        picture.Commitments.Should().BeNull("the cached business part carries nobody's commitments");
        picture.Flags.Should().NotContain(flag => flag.Kind == BusinessFlagKinds.PromisedPayment);
    }

    [Fact]
    public async Task Service_ShouldCache_ForgetOnEvents_AndKeepCommitmentsPerViewer()
    {
        await using var connection = new SqliteConnection("Data Source=:memory:");
        await connection.OpenAsync();
        var options = new DbContextOptionsBuilder<ApplicationDbContext>().UseSqlite(connection).Options;
        var contact = new Contact { FullName = "Dana", Company = "Acme" };
        await using (var db = new ApplicationDbContext(options))
        {
            await db.Database.EnsureCreatedAsync();
            db.Contacts.Add(contact);
            db.Invoices.Add(Invoice(contact.Id, "Deposit", InvoiceStatuses.Sent, 500, due: Now.AddDays(-3)));
            await SentinelCommitments.AddAsync(db, "grant", "Send the plans", "Acme", SentinelCommitments.Mine, null, null, null, Now, default);
            await db.SaveChangesAsync();
        }
        var events = new Bus();
        var service = new BusinessPictureService(new Factory(options), new Clock(), events);

        var grants = await service.GetAsync("grant");
        grants.Money.OverdueUsd.Should().Be(500);
        grants.Commitments!.MineOpen.Should().Be(1);
        (await service.GetAsync("writer")).Commitments!.MineOpen.Should().Be(0, "commitments are the viewer's own");

        await using (var db = new ApplicationDbContext(options))
        {
            db.Invoices.Add(Invoice(contact.Id, "Balance", InvoiceStatuses.Sent, 700, due: Now.AddDays(-1)));
            await db.SaveChangesAsync();
        }
        (await service.GetAsync("grant")).Money.OverdueUsd.Should().Be(500, "cached");
        events.Raise();
        (await service.GetAsync("grant")).Money.OverdueUsd.Should().Be(1200, "an app event throws the cache away");

        var tools = new BusinessPictureAgentTools(service);
        tools.Tools.Should().ContainSingle().Which.Roles.Should().Equal(AppRoles.Admin);
        new SentinelAgentUser("writer", [AppRoles.Author]).MayUse(tools.Tools.Single()).Should().BeFalse("business data is for admins");
    }

    private static Invoice Invoice(Guid contactId, string title, string status, decimal amount, DateTimeOffset? due = null, DateTimeOffset? paid = null) => new()
    {
        ContactId = contactId, Title = title, Status = status, DueDate = due, PaidAt = paid,
        LineItems = [new InvoiceLineItem { Description = title, Quantity = 1, UnitPriceUsd = amount }]
    };

    private static Booking Booking(Guid type, string name, DateTimeOffset at, bool cancelled = false) => new()
    {
        BookingTypeId = type, AttendeeName = name, AttendeeEmail = $"{name.Replace(' ', '.')}@example.com", ManageTokenHash = Guid.NewGuid().ToString(),
        StartsAt = at, EndsAt = at.AddHours(1), Status = cancelled ? BookingStatuses.Cancelled : BookingStatuses.Confirmed, CancelledAt = cancelled ? at : null
    };

    private static ThreatFinding Finding(string title, string severity, string subject, bool resolved = false) => new()
    {
        Key = Guid.NewGuid().ToString(), Source = "test", Subject = subject, Severity = severity, Title = title, LastSeenAt = Now,
        ResolvedAt = resolved ? Now : null
    };

    private sealed class Clock : TimeProvider
    {
        public override DateTimeOffset GetUtcNow() => Now.ToUniversalTime();
        public override TimeZoneInfo LocalTimeZone => Eastern;
    }

    private sealed class Bus : ISentinelEventBus
    {
        public event Action? Published;
        public Task<bool> PublishAsync(SentinelEventInput input, CancellationToken cancellationToken = default) => Task.FromResult(true);
        public void Raise() => Published?.Invoke();
    }

    private sealed class Factory(DbContextOptions<ApplicationDbContext> options) : IAppDbContextFactory
    {
        public Task<IAppDbContext> CreateDbContextAsync(CancellationToken cancellationToken = default) =>
            Task.FromResult<IAppDbContext>(new ApplicationDbContext(options));
    }
}
