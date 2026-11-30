using GwsBusinessSuite.Application.Abstractions;
using GwsBusinessSuite.Application.Diagnostics;
using GwsBusinessSuite.Application.DockerHealth;
using GwsBusinessSuite.Application.SentinelAgent;
using GwsBusinessSuite.Domain.Entities;
using Microsoft.EntityFrameworkCore;
using System.Text.Json.Nodes;

namespace GwsBusinessSuite.Infrastructure.Services.SentinelAgent;

public sealed class OperationsAgentTools(IAppDbContext db, ILogIssueService logs, IDockerHealthService health)
    : ISentinelAgentToolset
{
    public SentinelAgentArea Area { get; } = new("operations",
        "application logs, container health, users, security audit, podcasts and affiliate offers",
        ["logs", "health", "users", "security", "audit", "podcast", "affiliate", "what broke"]);

    public IEnumerable<ISentinelAgentTool> Tools =>
    [
        Read("list_log_issues", "List recent grouped app warnings and errors. Open Logs to inspect or copy a trace.",
            async ct => new { issues = (await logs.ListAsync(new LogIssueQuery(Take: 12), ct))
                .Select(item => new { item.Id, item.Title, item.Level, item.Origin, item.Count, item.LastSeen, item.Status }), link = "/admin/logs" }),
        new SentinelAgentTool("set_log_issue_status", "Set the triage status of a log issue. Requires confirmation.",
            SentinelAgentJson.Schema(("issueId", "string", "Issue ID from list_log_issues", true),
                ("status", "string", "Open, Expected, or Resolved", true), ("note", "string", "Triage note", false)),
            SentinelAgentRisk.Confirm, [AppRoles.Admin], _ => "Changing a log issue's status",
            async (args, context, ct) =>
            {
                var issue = await OwnerIssueAsync(args, context, ct);
                var status = IssueStatus(args);
                await logs.SetStatusAsync(issue.Id, status, args.OptionalText("note"), ct);
                return SentinelAgentToolResult.Of(new { issue.Id, status },
                    new SentinelAgentChange($"Marked {issue.Title} {status}", "log issue",
                        issue.Id.ToString(), issue.Title, "/admin/logs", null));
            },
            preview: async (args, context, ct) =>
            {
                var issue = await OwnerIssueAsync(args, context, ct);
                return $"Set '{issue.Title}' from {issue.Status} to {IssueStatus(args)}" +
                    (args.OptionalText("note") is { } note ? $" with note: {note}" : ".");
            }, ownerAdminOnly: true),
        Read("container_health", "Check container state, health and restart counts.",
            async ct =>
            {
                var result = await health.ListContainersAsync(ct);
                return new { result.Available, containers = result.Containers.Take(20)
                    .Select(item => new { item.Name, item.State, item.Health, item.RestartCount }) };
            }),
        Read("user_security_overview", "Count user accounts and list recent security audit outcomes.",
            async ct => new
            {
                userCount = await db.AppUsers.CountAsync(ct),
                events = await db.SecurityAuditEvents.AsNoTracking().OrderByDescending(item => item.ChainSequence)
                    .Take(12).Select(item => new { item.OccurredAtUnixSeconds, item.Category, item.Action, item.Outcome, item.Severity })
                    .ToListAsync(ct)
            }),
        Read("list_podcast_episodes", "List a sample of podcast episodes by title.",
            async ct => await db.PodcastEpisodes.AsNoTracking().OrderBy(item => item.Title).ThenBy(item => item.Id)
                .Take(12).Select(item => new { item.Title, item.PublishedAt, item.DurationSeconds }).ToListAsync(ct)),
        Read("list_affiliate_offers", "List affiliate offers with their advertiser, category and relationship status.",
            async ct => await db.AffiliateOffers.AsNoTracking().OrderBy(item => item.AdvertiserName).ThenBy(item => item.Id)
                .Take(12).Select(item => new { item.AdvertiserName, item.LinkName, item.Network, item.Category, item.RelationshipStatus })
                .ToListAsync(ct))
    ];

    private async Task<LogIssueSummary> OwnerIssueAsync(JsonObject args, SentinelAgentToolContext context, CancellationToken ct)
    {
        if (!context.User.IsOwnerAdmin || !await db.AppUsers.AsNoTracking().AnyAsync(
                user => user.Username == SentinelAgentUser.OwnerAdminUsername && user.IsActive && user.Role == AppRoles.Admin, ct))
            throw new SentinelAgentToolException("This action requires the active grantwatson Admin account.");
        return (await logs.GetAsync(args.Id("issueId"), ct))?.Issue
            ?? throw new SentinelAgentToolException("That issue no longer exists.");
    }

    private static string IssueStatus(JsonObject args) => args.Text("status").ToLowerInvariant() switch
    {
        "open" => LogIssueStatuses.Open,
        "expected" => LogIssueStatuses.Expected,
        "resolved" => LogIssueStatuses.Resolved,
        _ => throw new SentinelAgentToolException("Choose Open, Expected, or Resolved.")
    };

    private static SentinelAgentTool Read(string name, string description, Func<CancellationToken, Task<object>> run) =>
        new(name, description, SentinelAgentJson.Schema(), SentinelAgentRisk.Read, [AppRoles.Admin],
            _ => description, async (_, _, ct) => SentinelAgentToolResult.Of(await run(ct)));
}
