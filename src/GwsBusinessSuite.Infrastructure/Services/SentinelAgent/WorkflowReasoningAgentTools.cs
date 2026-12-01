using System.Globalization;
using System.Text.Json.Nodes;
using GwsBusinessSuite.Application.Abstractions;
using GwsBusinessSuite.Application.SentinelAgent;
using GwsBusinessSuite.Domain.Entities;
using Microsoft.EntityFrameworkCore;

namespace GwsBusinessSuite.Infrastructure.Services.SentinelAgent;

public sealed class WorkflowReasoningAgentTools(IAppDbContext db) : ISentinelAgentToolset
{
    private const int PerKind = 12;

    public SentinelAgentArea Area { get; } = new("workflow evidence",
        "linked records and exact calculations across GWS",
        ["related", "linked", "trace", "customer", "total", "average", "calculate", "percentage", "ratio"]);

    public IEnumerable<ISentinelAgentTool> Tools =>
    [
        new SentinelAgentTool("linked_contact_records",
            "Find CRM deals, invoices and support tickets explicitly linked to a contact by its ID. Use links as evidence in your answer.",
            SentinelAgentJson.Schema(("contactId", "string", "Contact ID from CRM search", true)),
            SentinelAgentRisk.Read, [AppRoles.Admin], _ => "Following the contact's record links",
            LinkedContactAsync, ownerAdminOnly: true),
        new SentinelAgentTool("calculate_from_values",
            "Calculate an exact decimal sum, average, difference, ratio or percentage from values already gathered. Use a common unit and cite source records separately.",
            SentinelAgentJson.Schema(("operation", "string", "sum, average, difference, ratio, or percentage", true),
                ("values", "string", "Comma-separated invariant decimal values without grouping separators or currency symbols", true),
                ("unit", "string", "Shared input unit such as USD or hours, where applicable", false)),
            SentinelAgentRisk.Read, [AppRoles.Admin], _ => "Calculating from the supplied values",
            CalculateAsync, ownerAdminOnly: true)
    ];

    private async Task RequireOwnerAsync(SentinelAgentToolContext context, CancellationToken ct)
    {
        if (!context.User.IsOwnerAdmin || !await db.AppUsers.AsNoTracking().AnyAsync(user =>
                user.Username == SentinelAgentUser.OwnerAdminUsername && user.IsActive && user.Role == AppRoles.Admin, ct))
            throw new SentinelAgentToolException("This action requires the active grantwatson Admin account.");
    }

    private async Task<SentinelAgentToolResult> LinkedContactAsync(JsonObject args, SentinelAgentToolContext context, CancellationToken ct)
    {
        await RequireOwnerAsync(context, ct);
        var id = args.Id("contactId");
        var contact = await db.Contacts.AsNoTracking().OrderBy(item => item.Id)
            .Where(item => item.Id == id && item.TrashedAt == null).Select(item => item.FullName).FirstOrDefaultAsync(ct)
            ?? throw new SentinelAgentToolException("That contact could not be found.");
        var deals = await db.Deals.AsNoTracking().Where(item => item.ContactId == id)
            .OrderByDescending(item => item.CreatedAtUnixSeconds).ThenBy(item => item.Id).Take(PerKind + 1)
            .Select(item => new { item.Id, item.Title, item.Stage, item.ValueUsd }).ToListAsync(ct);
        var invoices = await db.Invoices.AsNoTracking().Where(item => item.ContactId == id)
            .OrderBy(item => item.Id).Take(PerKind + 1)
            .Select(item => new { item.Id, item.Title, item.Status, item.Currency }).ToListAsync(ct);
        var tickets = await db.SupportTickets.AsNoTracking().Where(item => item.ContactId == id)
            .OrderBy(item => item.Id).Take(PerKind + 1)
            .Select(item => new { item.Id, item.Subject, item.Status, item.Priority }).ToListAsync(ct);

        return SentinelAgentToolResult.Of(new
        {
            contact, link = $"/admin/crm/contacts/{id}",
            deals = deals.Take(PerKind).Select(item => new { item.Id, item.Title, item.Stage, item.ValueUsd, link = "/admin/crm" }),
            invoices = invoices.Take(PerKind).Select(item => new { item.Id, item.Title, item.Status, item.Currency, link = $"/admin/billing?invoice={item.Id}" }),
            tickets = tickets.Take(PerKind).Select(item => new { item.Id, item.Subject, item.Status, item.Priority, link = $"/admin/support?ticket={item.Id}" }),
            truncated = new { deals = deals.Count > PerKind, invoices = invoices.Count > PerKind, tickets = tickets.Count > PerKind }
        });
    }

    private async Task<SentinelAgentToolResult> CalculateAsync(JsonObject args, SentinelAgentToolContext context, CancellationToken ct)
    {
        await RequireOwnerAsync(context, ct);
        var operation = args.Text("operation").ToLowerInvariant();
        var values = SentinelDecimalMath.Parse(args.Text("values"));
        var result = SentinelDecimalMath.Calculate(operation, values);
        var unit = operation == "percentage" ? "%" : operation == "ratio" ? null : args.OptionalText("unit");
        return SentinelAgentToolResult.Of(new { operation, values, result, unit });
    }
}
