using System.Text.Json.Nodes;
using GwsBusinessSuite.Application.Abstractions;
using GwsBusinessSuite.Application.SentinelAgent;
using GwsBusinessSuite.Domain.Entities;

namespace GwsBusinessSuite.Infrastructure.Services.SentinelAgent;

// "How's the business?" in one call (12-12-26, SentinelGPT operator plan 1.3): money owed and overdue,
// deals, tickets, today and tomorrow, open threats, the asker's own commitments, and the flags that only
// show when those are read together. Admins only (business data).
public sealed class BusinessPictureAgentTools(BusinessPictureService pictures) : ISentinelAgentToolset
{
    private static readonly string[] Roles = [AppRoles.Admin];

    public SentinelAgentArea Area { get; } = new("business", "the whole business at a glance: money, deals, tickets, agenda, threats and what needs attention across them",
        ["business", "how are we doing", "how's the business", "overview", "big picture", "what needs attention", "cash", "pipeline", "where do things stand"]);

    public IEnumerable<ISentinelAgentTool> Tools =>
    [
        new SentinelAgentTool(
            "business_picture",
            "The business in one call: money owed and overdue, paid in the last 30 days, open and quiet deals, open, unanswered and breaching tickets, " +
            "today's and tomorrow's bookings, open high or critical threat findings, the person's own commitments, and flags across them " +
            "(a client who owes money while waiting on a ticket, a client's domain in an exposure finding, a big deal gone quiet, a promised payment still overdue).",
            SentinelAgentJson.Schema(),
            SentinelAgentRisk.Read, Roles,
            _ => "Looking at the whole business",
            PictureAsync)
    ];

    private async Task<SentinelAgentToolResult> PictureAsync(JsonObject args, SentinelAgentToolContext context, CancellationToken ct)
    {
        var picture = await pictures.GetAsync(context.User.Username, ct);
        return SentinelAgentToolResult.Of(new
        {
            asOf = picture.At.ToLocalTime().ToGwsDateTime(),
            money = new
            {
                owed = GwsMoney.Usd(picture.Money.OwedUsd), openInvoices = picture.Money.OpenInvoices,
                overdue = GwsMoney.Usd(picture.Money.OverdueUsd), overdueInvoices = picture.Money.OverdueInvoices,
                paidLast30Days = GwsMoney.Usd(picture.Money.PaidLast30Usd)
            },
            deals = new
            {
                open = picture.Deals.Open, openValue = GwsMoney.Usd(picture.Deals.OpenValueUsd), quiet = picture.Deals.Quiet,
                wonLast30Days = picture.Deals.WonLast30, wonValueLast30Days = GwsMoney.Usd(picture.Deals.WonLast30Usd)
            },
            tickets = new { open = picture.Tickets.Open, unanswered = picture.Tickets.Unanswered, pastFirstResponseTime = picture.Tickets.Breaching },
            today = picture.Today.Select(item => new { at = item.StartsAt.ToLocalTime().ToString("HH:mm", System.Globalization.CultureInfo.InvariantCulture), item.Title }),
            tomorrow = picture.Tomorrow.Select(item => new { at = item.StartsAt.ToLocalTime().ToString("HH:mm", System.Globalization.CultureInfo.InvariantCulture), item.Title }),
            threats = new { openHighOrCritical = picture.Threats.Open, top = picture.Threats.Top },
            yourCommitments = picture.Commitments is { } mine
                ? new { open = mine.MineOpen, overdue = mine.MineOverdue, othersOverdueToYou = mine.TheirsOverdue, next = mine.Next }
                : null,
            needsAttention = picture.Flags.Select(flag => new { flag.Kind, flag.Client, flag.Detail, link = "/" + flag.Link.TrimStart('/') })
        });
    }
}
