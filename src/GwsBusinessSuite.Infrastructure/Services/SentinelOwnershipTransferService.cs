using GwsBusinessSuite.Application.Abstractions;
using GwsBusinessSuite.Application.SecurityAudit;
using GwsBusinessSuite.Application.Users;
using GwsBusinessSuite.Application.Wiki;
using Microsoft.EntityFrameworkCore;

namespace GwsBusinessSuite.Infrastructure.Services;

// F-369 (15-12-26): AppOwner-only content ownership transfer when an account leaves or changes role.
public sealed class SentinelOwnershipTransferService(
    IAppDbContext dbContext,
    TimeProvider timeProvider,
    AppOwnerSetting? ownerSetting = null,
    ISecurityAuditService? securityAudit = null) : ISentinelOwnershipTransferService
{
    public async Task<SentinelOwnershipTransferResult> TransferAllAsync(
        string fromUsername,
        string toUsername,
        string performedBy,
        CancellationToken cancellationToken = default)
    {
        if (string.IsNullOrWhiteSpace(fromUsername) || string.IsNullOrWhiteSpace(toUsername))
        {
            throw new ArgumentException("Both the source and destination usernames are required.");
        }

        var from = Normalize(fromUsername);
        var to = Normalize(toUsername);
        if (string.Equals(from, to, StringComparison.OrdinalIgnoreCase))
        {
            throw new InvalidOperationException("Choose a different destination account for ownership transfer.");
        }

        var actor = Normalize(performedBy);
        if (!await AppOwner.MayManageAccountsAsync(dbContext, ownerSetting?.ConfiguredUsername, actor, cancellationToken))
        {
            throw new UnauthorizedAccessException("Only the application owner can transfer content ownership between accounts.");
        }

        var activeUsers = await dbContext.AppUsers.AsNoTracking()
            .Where(user => user.IsActive)
            .Select(user => user.Username)
            .ToListAsync(cancellationToken);
        if (!activeUsers.Any(name => Normalize(name) == to))
        {
            throw new InvalidOperationException($"\"{toUsername}\" isn't an active user.");
        }

        var now = timeProvider.GetUtcNow();

        var pages = await dbContext.WikiPages
            .Where(page => page.SystemKey == null)
            .ToListAsync(cancellationToken);
        var pagesTransferred = 0;
        foreach (var page in pages)
        {
            var createdMatch = !string.IsNullOrWhiteSpace(page.CreatedBy) && Normalize(page.CreatedBy) == from;
            var ownerMatch = !string.IsNullOrWhiteSpace(page.OwnerUsername) && Normalize(page.OwnerUsername) == from;
            if (!createdMatch && !ownerMatch) continue;
            if (createdMatch) page.CreatedBy = to;
            if (ownerMatch) page.OwnerUsername = to;
            page.UpdatedAt = now;
            page.UpdatedBy = actor;
            pagesTransferred++;
        }

        var databases = await dbContext.WikiDatabases.ToListAsync(cancellationToken);
        var databasesTransferred = 0;
        foreach (var database in databases)
        {
            if (string.IsNullOrWhiteSpace(database.CreatedBy) || Normalize(database.CreatedBy) != from) continue;
            database.CreatedBy = to;
            database.UpdatedAt = now;
            database.UpdatedBy = actor;
            databasesTransferred++;
        }

        var workspaces = await dbContext.SentinelWorkspaces
            .Where(workspace => !workspace.IsPersonal)
            .ToListAsync(cancellationToken);
        var workspacesTransferred = 0;
        foreach (var workspace in workspaces)
        {
            if (Normalize(workspace.OwnerUsername) != from) continue;
            workspace.OwnerUsername = to;
            workspace.UpdatedAt = now;
            workspace.UpdatedBy = actor;
            workspacesTransferred++;
        }

        var workflows = await dbContext.AutomationWorkflows.ToListAsync(cancellationToken);
        var workflowsTransferred = 0;
        foreach (var workflow in workflows)
        {
            if (string.IsNullOrWhiteSpace(workflow.CreatedBy) || Normalize(workflow.CreatedBy) != from) continue;
            workflow.CreatedBy = to;
            workflow.UpdatedAt = now;
            workflow.UpdatedBy = actor;
            workflowsTransferred++;
        }

        await dbContext.SaveChangesAsync(cancellationToken);

        if (securityAudit is not null)
        {
            await securityAudit.RecordAsync(new SecurityAuditInput(
                SecurityAuditCategories.AccountAdministration,
                "SentinelOwnershipTransfer",
                SecurityAuditOutcomes.Succeeded,
                SecurityAuditSeverities.High,
                "AppUser",
                from,
                new Dictionary<string, string?>
                {
                    ["from"] = from,
                    ["to"] = to,
                    ["pages"] = pagesTransferred.ToString(),
                    ["databases"] = databasesTransferred.ToString(),
                    ["workspaces"] = workspacesTransferred.ToString(),
                    ["workflows"] = workflowsTransferred.ToString()
                },
                ActorUsername: actor), cancellationToken);
        }

        return new SentinelOwnershipTransferResult(
            from,
            to,
            pagesTransferred,
            databasesTransferred,
            workspacesTransferred,
            workflowsTransferred,
            now);
    }

    private static string Normalize(string value) => value.Trim().ToLowerInvariant();
}
