using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using GwsBusinessSuite.Application.Abstractions;
using GwsBusinessSuite.Application.SecurityAudit;
using GwsBusinessSuite.Domain.Entities;
using Microsoft.EntityFrameworkCore;

namespace GwsBusinessSuite.Application.Automation;

public sealed class AutomationCredentialService(
    IAppDbContext db,
    ISecretProtector secretProtector,
    TimeProvider timeProvider,
    // Optional, same pattern as SentinelAiService's wikiDatabaseService/accessService - only
    // RefreshOAuthCredentialAsync/RefreshExpiringOAuthCredentialsAsync need it, and every
    // existing call site (production DI and tests) predates OAuth2 refresh and passes just the
    // first three arguments.
    IAutomationHttpClient? httpClient = null,
    ISecurityAuditService? securityAudit = null) : IAutomationCredentialService
{
    public const string OAuth2TypeKey = "oauth2";

    // Grant (12-12-26): "If the owner has not granted access, another user cannot access that data."
    // A credential belongs to the person who saved or connected it, and only that person's own
    // workflows can use it. One saved before owners were kept ("user", or another app name)
    // belongs to the longest-standing Admin, the same fallback Sentinel uses for app-made pages.
    public const string NoOwnerMessage = "This step uses a credential that belongs to someone else. The workflow's owner can pick one of their own in the editor.";

    public async Task<IReadOnlyList<AutomationCredentialSummary>> ListOwnedAsync(string username, CancellationToken cancellationToken = default)
    {
        var owners = await OwnerResolverAsync(cancellationToken);
        var rows = await db.AutomationCredentials.AsNoTracking()
            .OrderBy(item => item.Name)
            .Select(item => new { item.Id, item.Name, item.TypeKey, item.Description, item.LastUsedAt, Updated = item.UpdatedAt ?? item.CreatedAt, item.CreatedBy })
            .ToListAsync(cancellationToken);
        return rows.Where(item => SameUser(owners(item.CreatedBy), username))
            .Select(item => new AutomationCredentialSummary(item.Id, item.Name, item.TypeKey, item.Description, item.LastUsedAt, item.Updated))
            .ToList();
    }

    public async Task<bool> IsOwnedByAsync(Guid credentialId, string? username, CancellationToken cancellationToken = default)
    {
        var createdBy = await db.AutomationCredentials.AsNoTracking().Where(item => item.Id == credentialId).Select(item => item.CreatedBy).FirstOrDefaultAsync(cancellationToken);
        if (createdBy is null) return false;
        return SameUser((await OwnerResolverAsync(cancellationToken))(createdBy), username);
    }

    public async Task<string?> GetDecryptedDataForOwnerAsync(Guid credentialId, string? workflowOwner, CancellationToken cancellationToken = default)
    {
        if (!await db.AutomationCredentials.AsNoTracking().AnyAsync(item => item.Id == credentialId, cancellationToken)) return null;
        if (!await IsOwnedByAsync(credentialId, await OwnerOfAsync(workflowOwner, cancellationToken), cancellationToken))
            throw new UnauthorizedAccessException(NoOwnerMessage);
        return await GetDecryptedDataAsync(credentialId, cancellationToken);
    }

    // The person a workflow's CreatedBy stands for (an app-made workflow: the longest-standing Admin).
    private async Task<string?> OwnerOfAsync(string? createdBy, CancellationToken cancellationToken) =>
        (await OwnerResolverAsync(cancellationToken))(createdBy ?? string.Empty);

    private async Task<Func<string, string?>> OwnerResolverAsync(CancellationToken cancellationToken)
    {
        var users = await db.AppUsers.AsNoTracking().Select(item => new { item.Username, item.Role, item.CreatedAt }).ToListAsync(cancellationToken);
        var canonical = users.GroupBy(item => item.Username, StringComparer.OrdinalIgnoreCase)
            .ToDictionary(group => group.Key, group => group.First().Username, StringComparer.OrdinalIgnoreCase);
        // SQLite can't order DateTimeOffset: sorted here, in memory.
        var fallback = users.Where(item => item.Role == AppRoles.Admin).OrderBy(item => item.CreatedAt).ThenBy(item => item.Username).FirstOrDefault()?.Username;
        return createdBy => canonical.TryGetValue(createdBy, out var owner) ? owner : fallback;
    }

    private static bool SameUser(string? a, string? b) =>
        a is not null && b is not null && string.Equals(a.Trim(), b.Trim(), StringComparison.OrdinalIgnoreCase);

    // Every credential, for the app's own use (the server's mail account, the token refresh sweep).
    // Never show this list to a person: they get ListOwnedAsync.
    public async Task<IReadOnlyList<AutomationCredentialSummary>> ListAsync(CancellationToken cancellationToken = default) =>
        await db.AutomationCredentials.AsNoTracking()
            .OrderBy(item => item.Name)
            .Select(item => new AutomationCredentialSummary(
                item.Id, item.Name, item.TypeKey, item.Description, item.LastUsedAt, item.UpdatedAt ?? item.CreatedAt))
            .ToListAsync(cancellationToken);

    public async Task<Guid> SaveAsync(
        Guid? id,
        string name,
        string typeKey,
        string credentialJson,
        string description = "",
        CancellationToken cancellationToken = default,
        string? owner = null)
    {
        if (string.IsNullOrWhiteSpace(name)) throw new ArgumentException("Credential name is required.", nameof(name));
        if (string.IsNullOrWhiteSpace(typeKey)) throw new ArgumentException("Credential type is required.", nameof(typeKey));
        try { System.Text.Json.JsonDocument.Parse(credentialJson).Dispose(); }
        catch (System.Text.Json.JsonException ex) { throw new ArgumentException($"Credential data must be valid JSON: {ex.Message}", nameof(credentialJson)); }

        AutomationCredential credential;
        if (id.HasValue)
        {
            credential = await db.AutomationCredentials.FirstOrDefaultAsync(item => item.Id == id.Value, cancellationToken)
                ?? throw new KeyNotFoundException("Credential was not found.");
            if (owner is not null && !await IsOwnedByAsync(credential.Id, owner, cancellationToken))
                throw new UnauthorizedAccessException("Only the person who saved this credential can change it.");
        }
        else
        {
            credential = new AutomationCredential { Name = name.Trim(), TypeKey = typeKey.Trim(), CreatedBy = owner?.Trim() is { Length: > 0 } me ? me : "user" };
            db.AutomationCredentials.Add(credential);
        }

        credential.Name = name.Trim();
        credential.TypeKey = typeKey.Trim();
        credential.ProtectedData = secretProtector.Protect(credentialJson);
        credential.Description = description?.Trim() ?? string.Empty;
        credential.UpdatedAt = timeProvider.GetUtcNow();
        credential.UpdatedBy = owner ?? "user";
        await db.SaveChangesAsync(cancellationToken);
        if (securityAudit is not null)
        {
            await securityAudit.RecordAsync(new SecurityAuditInput(
                SecurityAuditCategories.DataLifecycle,
                id.HasValue ? "AutomationCredentialRotated" : "AutomationCredentialCreated",
                SecurityAuditOutcomes.Succeeded,
                TargetType: "AutomationCredential",
                TargetId: credential.Id.ToString(),
                Details: new Dictionary<string, string?> { ["typeKey"] = credential.TypeKey, ["name"] = credential.Name },
                ActorUsername: owner), cancellationToken);
        }
        return credential.Id;
    }

    public async Task<string?> GetDecryptedDataAsync(Guid credentialId, CancellationToken cancellationToken = default)
    {
        var credential = await db.AutomationCredentials.FirstOrDefaultAsync(item => item.Id == credentialId, cancellationToken);
        if (credential is null) return null;
        credential.LastUsedAt = timeProvider.GetUtcNow();
        credential.UpdatedAt = credential.LastUsedAt;
        credential.UpdatedBy = "automation-engine";
        await db.SaveChangesAsync(cancellationToken);
        return secretProtector.Unprotect(credential.ProtectedData);
    }

    public async Task<bool> RefreshOAuthCredentialAsync(Guid credentialId, CancellationToken cancellationToken = default)
    {
        var credential = await db.AutomationCredentials.FirstOrDefaultAsync(item => item.Id == credentialId, cancellationToken)
            ?? throw new KeyNotFoundException("Credential was not found.");
        if (!string.Equals(credential.TypeKey, OAuth2TypeKey, StringComparison.OrdinalIgnoreCase)) return false;

        var data = JsonNode.Parse(secretProtector.Unprotect(credential.ProtectedData)) as JsonObject ?? [];
        var refreshToken = data["refreshToken"]?.GetValue<string>();
        var tokenEndpoint = data["tokenEndpoint"]?.GetValue<string>();
        if (string.IsNullOrWhiteSpace(refreshToken) || string.IsNullOrWhiteSpace(tokenEndpoint)) return false;
        if (httpClient is null) throw new InvalidOperationException("OAuth2 credential refresh is not available right now.");

        var headers = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase) { ["Content-Type"] = "application/x-www-form-urlencoded" };
        var clientId = data["clientId"]?.GetValue<string>();
        var clientSecret = data["clientSecret"]?.GetValue<string>();
        if (!string.IsNullOrWhiteSpace(clientId) && !string.IsNullOrWhiteSpace(clientSecret))
        {
            headers["Authorization"] = "Basic " + Convert.ToBase64String(Encoding.UTF8.GetBytes($"{clientId}:{clientSecret}"));
        }
        var body = $"grant_type=refresh_token&refresh_token={Uri.EscapeDataString(refreshToken)}";

        var response = await httpClient.SendAsync(
            new AutomationHttpRequest(HttpMethod.Post, tokenEndpoint, body, headers), cancellationToken);
        if (response.StatusCode is < 200 or >= 300)
            throw new InvalidOperationException($"OAuth2 token refresh failed with status {response.StatusCode}.");

        var token = JsonNode.Parse(response.Body) as JsonObject
            ?? throw new InvalidOperationException("OAuth2 token refresh returned an unreadable response.");
        var newAccessToken = token["access_token"]?.GetValue<string>();
        if (string.IsNullOrWhiteSpace(newAccessToken))
            throw new InvalidOperationException("OAuth2 token refresh response did not include an access_token.");

        data["accessToken"] = newAccessToken;
        // Not every provider rotates the refresh token on every refresh - only overwrite the
        // stored one when a new one was actually returned, same "preserveExistingRefreshToken"
        // rule NotionOAuthService.StoreOAuthConnectionAsync already uses.
        var newRefreshToken = token["refresh_token"]?.GetValue<string>();
        if (!string.IsNullOrWhiteSpace(newRefreshToken)) data["refreshToken"] = newRefreshToken;
        if (token["expires_in"] is JsonValue expiresIn && expiresIn.TryGetValue<double>(out var seconds))
            data["expiresAt"] = timeProvider.GetUtcNow().AddSeconds(seconds).ToString("O");

        credential.ProtectedData = secretProtector.Protect(data.ToJsonString());
        credential.LastUsedAt = timeProvider.GetUtcNow();
        credential.UpdatedAt = credential.LastUsedAt;
        credential.UpdatedBy = "automation-oauth-refresh";
        await db.SaveChangesAsync(cancellationToken);
        if (securityAudit is not null)
        {
            await securityAudit.RecordAsync(new SecurityAuditInput(
                SecurityAuditCategories.DataLifecycle,
                "AutomationCredentialOAuthRefreshed",
                SecurityAuditOutcomes.Succeeded,
                TargetType: "AutomationCredential",
                TargetId: credential.Id.ToString(),
                Details: new Dictionary<string, string?> { ["typeKey"] = credential.TypeKey, ["name"] = credential.Name }),
                cancellationToken);
        }
        return true;
    }

    public async Task<int> RefreshExpiringOAuthCredentialsAsync(TimeSpan within, CancellationToken cancellationToken = default)
    {
        var candidateIds = await db.AutomationCredentials.AsNoTracking()
            .Where(item => item.TypeKey == OAuth2TypeKey)
            .Select(item => item.Id)
            .ToListAsync(cancellationToken);

        var refreshed = 0;
        var cutoff = timeProvider.GetUtcNow().Add(within);
        foreach (var id in candidateIds)
        {
            var credential = await db.AutomationCredentials.AsNoTracking().FirstAsync(item => item.Id == id, cancellationToken);
            var data = JsonNode.Parse(secretProtector.Unprotect(credential.ProtectedData)) as JsonObject;
            var expiresAtText = data?["expiresAt"]?.GetValue<string>();
            var dueForRefresh = string.IsNullOrWhiteSpace(expiresAtText)
                || (DateTimeOffset.TryParse(expiresAtText, out var expiresAt) && expiresAt <= cutoff);
            if (!dueForRefresh) continue;

            if (await RefreshOAuthCredentialAsync(id, cancellationToken)) refreshed++;
        }
        return refreshed;
    }
}
