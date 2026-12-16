using System.Net.Http.Headers;
using System.Text;
using System.Text.Json;
using GwsBusinessSuite.Application.Abstractions;
using GwsBusinessSuite.Application.Growth;
using GwsBusinessSuite.Application.SecurityAudit;
using GwsBusinessSuite.Domain.Entities;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.Logging;

namespace GwsBusinessSuite.Infrastructure.Services;

// Built-in OAuth 2.0 connect & refresh for Facebook, X, and LinkedIn (GWS 1.0 Social Phase 2).
// Tokens are encrypted at rest via ISecretProtector and never returned to the browser.
public sealed class SocialOAuthService(
    IAppDbContext db,
    ISecretProtector secretProtector,
    HttpClient http,
    IConfiguration configuration,
    ILogger<SocialOAuthService> logger,
    ISecurityAuditService? securityAudit = null) : ISocialOAuthService
{
    public bool IsConfigured(string network)
    {
        var (clientId, clientSecret, redirectUri) = ReadConfig(network);
        return !string.IsNullOrWhiteSpace(clientId)
            && !string.IsNullOrWhiteSpace(redirectUri)
            && (network == SocialNetworks.X || !string.IsNullOrWhiteSpace(clientSecret));
    }

    public string CreateAuthorizationUrl(string network, string state, string? codeChallenge = null)
    {
        var (clientId, _, redirectUri) = ReadConfig(network);
        if (string.IsNullOrWhiteSpace(clientId) || string.IsNullOrWhiteSpace(redirectUri))
            throw new InvalidOperationException($"OAuth is not configured for {network}.");

        return network switch
        {
            SocialNetworks.Facebook =>
                $"https://www.facebook.com/v24.0/dialog/oauth?client_id={Uri.EscapeDataString(clientId)}" +
                $"&redirect_uri={Uri.EscapeDataString(redirectUri)}" +
                $"&state={Uri.EscapeDataString(state)}" +
                $"&scope={Uri.EscapeDataString("pages_show_list,pages_read_engagement,pages_manage_posts")}" +
                $"&response_type=code",

            SocialNetworks.X =>
                $"https://x.com/i/oauth2/authorize?response_type=code" +
                $"&client_id={Uri.EscapeDataString(clientId)}" +
                $"&redirect_uri={Uri.EscapeDataString(redirectUri)}" +
                $"&scope={Uri.EscapeDataString("tweet.read tweet.write users.read offline.access")}" +
                $"&state={Uri.EscapeDataString(state)}" +
                $"&code_challenge={Uri.EscapeDataString(codeChallenge ?? string.Empty)}" +
                $"&code_challenge_method=S256",

            SocialNetworks.LinkedIn =>
                $"https://www.linkedin.com/oauth/v2/authorization?response_type=code" +
                $"&client_id={Uri.EscapeDataString(clientId)}" +
                $"&redirect_uri={Uri.EscapeDataString(redirectUri)}" +
                $"&state={Uri.EscapeDataString(state)}" +
                $"&scope={Uri.EscapeDataString("openid profile w_member_social")}",

            _ => throw new ArgumentException($"Unsupported social network: {network}", nameof(network))
        };
    }

    public async Task<SocialOAuthResult> CompleteAuthorizationAsync(
        string network,
        string code,
        string? codeVerifier = null,
        CancellationToken cancellationToken = default)
    {
        if (!SocialNetworks.All.Contains(network, StringComparer.Ordinal))
            return new SocialOAuthResult(false, "Choose Facebook, X, or LinkedIn.");
        if (string.IsNullOrWhiteSpace(code))
            return new SocialOAuthResult(false, "Authorization code is missing.");

        var (clientId, clientSecret, redirectUri) = ReadConfig(network);
        if (string.IsNullOrWhiteSpace(clientId) || string.IsNullOrWhiteSpace(redirectUri))
            return new SocialOAuthResult(false, $"OAuth is not configured for {network}.");

        try
        {
            var tokenResponse = await ExchangeCodeAsync(network, clientId, clientSecret, redirectUri, code.Trim(), codeVerifier, cancellationToken);
            if (!tokenResponse.IsSuccess)
                return new SocialOAuthResult(false, tokenResponse.Error!);

            var identity = await ResolveAccountIdentityAsync(network, tokenResponse.AccessToken!, cancellationToken);
            if (!identity.IsSuccess)
                return new SocialOAuthResult(false, identity.Error!);

            var finalAccessToken = identity.OverrideAccessToken ?? tokenResponse.AccessToken!;
            var existing = await db.SocialAccounts
                .OrderBy(a => a.Id)
                .FirstOrDefaultAsync(a => a.Network == network && a.ExternalAccountId == identity.ExternalAccountId, cancellationToken);

            var now = DateTimeOffset.UtcNow;
            var account = existing ?? new SocialAccount
            {
                Network = network,
                DisplayName = identity.DisplayName!,
                ExternalAccountId = identity.ExternalAccountId!
            };

            account.DisplayName = identity.DisplayName!;
            account.ProtectedAccessToken = secretProtector.Protect(finalAccessToken);
            if (!string.IsNullOrWhiteSpace(tokenResponse.RefreshToken))
                account.ProtectedRefreshToken = secretProtector.Protect(tokenResponse.RefreshToken);
            account.TokenExpiresAt = identity.NeverExpires ? null : tokenResponse.ExpiresAt;
            account.AuthMode = "OAuth2";
            account.OAuthScopes = tokenResponse.Scopes ?? string.Empty;
            account.IsEnabled = true;
            account.UpdatedAt = now;

            if (existing is null)
                await db.SocialAccounts.AddAsync(account, cancellationToken);
            await db.SaveChangesAsync(cancellationToken);

            if (securityAudit is not null)
            {
                await securityAudit.RecordAsync(new SecurityAuditInput(
                    Category: "SocialOAuth",
                    Action: "Connect",
                    Outcome: SecurityAuditOutcomes.Succeeded,
                    Severity: SecurityAuditSeverities.Information,
                    TargetType: "SocialAccount",
                    TargetId: account.Id.ToString(),
                    Details: new Dictionary<string, string?> { ["network"] = network, ["authMode"] = "OAuth2" }),
                    cancellationToken);
            }

            return new SocialOAuthResult(true, $"Connected {network} ({account.DisplayName}).", account.Id);
        }
        catch (Exception ex) when (ex is HttpRequestException or JsonException or InvalidOperationException)
        {
            logger.LogWarning(ex, "Social OAuth completion failed for {Network}.", network);
            return new SocialOAuthResult(false, $"{network} connection failed: {ex.Message}");
        }
    }

    public async Task<int> RefreshExpiringTokensAsync(CancellationToken cancellationToken = default)
    {
        var accounts = await db.SocialAccounts
            .Where(a => a.IsEnabled && a.AuthMode == "OAuth2" && a.ProtectedRefreshToken != string.Empty)
            .OrderBy(a => a.Id)
            .ToListAsync(cancellationToken);

        var cutoff = DateTimeOffset.UtcNow.AddHours(24);
        var refreshed = 0;

        foreach (var account in accounts)
        {
            if (account.TokenExpiresAt is null || account.TokenExpiresAt > cutoff) continue;
            var (clientId, clientSecret, _) = ReadConfig(account.Network);
            if (string.IsNullOrWhiteSpace(clientId)) continue;

            try
            {
                var refreshToken = secretProtector.Unprotect(account.ProtectedRefreshToken);
                var result = await RefreshTokenAsync(account.Network, clientId, clientSecret, refreshToken, cancellationToken);
                if (!result.IsSuccess || string.IsNullOrWhiteSpace(result.AccessToken))
                {
                    logger.LogWarning("Social OAuth token refresh failed for {Network} account {AccountId}: {Error}",
                        account.Network, account.Id, result.Error);
                    continue;
                }

                account.ProtectedAccessToken = secretProtector.Protect(result.AccessToken);
                if (!string.IsNullOrWhiteSpace(result.RefreshToken))
                    account.ProtectedRefreshToken = secretProtector.Protect(result.RefreshToken);
                account.TokenExpiresAt = result.ExpiresAt;
                account.UpdatedAt = DateTimeOffset.UtcNow;
                refreshed++;

                if (securityAudit is not null)
                {
                    await securityAudit.RecordAsync(new SecurityAuditInput(
                        Category: "SocialOAuth",
                        Action: "TokenRefresh",
                        Outcome: SecurityAuditOutcomes.Succeeded,
                        Severity: SecurityAuditSeverities.Information,
                        TargetType: "SocialAccount",
                        TargetId: account.Id.ToString(),
                        Details: new Dictionary<string, string?> { ["network"] = account.Network }),
                        cancellationToken);
                }
            }
            catch (Exception ex) when (ex is HttpRequestException or JsonException or InvalidOperationException)
            {
                logger.LogWarning(ex, "Social OAuth refresh threw for {Network} account {AccountId}.", account.Network, account.Id);
            }
        }

        if (refreshed > 0)
            await db.SaveChangesAsync(cancellationToken);
        return refreshed;
    }

    private (string ClientId, string ClientSecret, string RedirectUri) ReadConfig(string network)
    {
        var section = configuration.GetSection($"SocialOAuth:{network}");
        return (
            section["ClientId"]?.Trim() ?? string.Empty,
            section["ClientSecret"]?.Trim() ?? string.Empty,
            section["RedirectUri"]?.Trim() ?? string.Empty);
    }

    private async Task<TokenResult> ExchangeCodeAsync(
        string network,
        string clientId,
        string clientSecret,
        string redirectUri,
        string code,
        string? codeVerifier,
        CancellationToken ct)
    {
        using var req = network switch
        {
            SocialNetworks.Facebook => new HttpRequestMessage(HttpMethod.Post, "https://graph.facebook.com/v24.0/oauth/access_token")
            {
                Content = new FormUrlEncodedContent(new Dictionary<string, string>
                {
                    ["client_id"] = clientId,
                    ["client_secret"] = clientSecret,
                    ["redirect_uri"] = redirectUri,
                    ["code"] = code
                })
            },
            SocialNetworks.LinkedIn => new HttpRequestMessage(HttpMethod.Post, "https://www.linkedin.com/oauth/v2/accessToken")
            {
                Content = new FormUrlEncodedContent(new Dictionary<string, string>
                {
                    ["grant_type"] = "authorization_code",
                    ["code"] = code,
                    ["client_id"] = clientId,
                    ["client_secret"] = clientSecret,
                    ["redirect_uri"] = redirectUri
                })
            },
            SocialNetworks.X => BuildXTokenRequest(clientId, clientSecret, new Dictionary<string, string>
            {
                ["grant_type"] = "authorization_code",
                ["code"] = code,
                ["client_id"] = clientId,
                ["redirect_uri"] = redirectUri,
                ["code_verifier"] = codeVerifier ?? string.Empty
            }),
            _ => throw new InvalidOperationException($"Unsupported network {network}")
        };

        using var resp = await http.SendAsync(req, ct);
        var body = await resp.Content.ReadAsStringAsync(ct);
        if (!resp.IsSuccessStatusCode)
            return new TokenResult(false, null, null, null, null, $"Token exchange failed ({(int)resp.StatusCode}).");

        using var doc = JsonDocument.Parse(body);
        var root = doc.RootElement;
        var accessToken = root.TryGetProperty("access_token", out var at) ? at.GetString() : null;
        if (string.IsNullOrWhiteSpace(accessToken))
            return new TokenResult(false, null, null, null, null, "Provider did not return an access_token.");
        var refreshToken = root.TryGetProperty("refresh_token", out var rt) ? rt.GetString() : null;
        var scopes = root.TryGetProperty("scope", out var sc) ? sc.GetString() : null;
        DateTimeOffset? expiresAt = root.TryGetProperty("expires_in", out var exp) && exp.TryGetInt64(out var secs) && secs > 0
            ? DateTimeOffset.UtcNow.AddSeconds(secs)
            : null;
        return new TokenResult(true, accessToken, refreshToken, expiresAt, scopes, null);
    }

    private async Task<TokenResult> RefreshTokenAsync(
        string network,
        string clientId,
        string clientSecret,
        string refreshToken,
        CancellationToken ct)
    {
        using var req = network switch
        {
            SocialNetworks.LinkedIn => new HttpRequestMessage(HttpMethod.Post, "https://www.linkedin.com/oauth/v2/accessToken")
            {
                Content = new FormUrlEncodedContent(new Dictionary<string, string>
                {
                    ["grant_type"] = "refresh_token",
                    ["refresh_token"] = refreshToken,
                    ["client_id"] = clientId,
                    ["client_secret"] = clientSecret
                })
            },
            SocialNetworks.X => BuildXTokenRequest(clientId, clientSecret, new Dictionary<string, string>
            {
                ["grant_type"] = "refresh_token",
                ["refresh_token"] = refreshToken,
                ["client_id"] = clientId
            }),
            SocialNetworks.Facebook => new HttpRequestMessage(HttpMethod.Post, "https://graph.facebook.com/v24.0/oauth/access_token")
            {
                Content = new FormUrlEncodedContent(new Dictionary<string, string>
                {
                    ["grant_type"] = "fb_exchange_token",
                    ["client_id"] = clientId,
                    ["client_secret"] = clientSecret,
                    ["fb_exchange_token"] = refreshToken
                })
            },
            _ => throw new InvalidOperationException($"Unsupported network {network}")
        };

        using var resp = await http.SendAsync(req, ct);
        var body = await resp.Content.ReadAsStringAsync(ct);
        if (!resp.IsSuccessStatusCode)
            return new TokenResult(false, null, null, null, null, $"Refresh returned HTTP {(int)resp.StatusCode}.");

        using var doc = JsonDocument.Parse(body);
        var root = doc.RootElement;
        var accessToken = root.TryGetProperty("access_token", out var at) ? at.GetString() : null;
        var nextRefresh = root.TryGetProperty("refresh_token", out var rt) ? rt.GetString() : null;
        DateTimeOffset? expiresAt = root.TryGetProperty("expires_in", out var exp) && exp.TryGetInt64(out var secs) && secs > 0
            ? DateTimeOffset.UtcNow.AddSeconds(secs)
            : null;
        return new TokenResult(!string.IsNullOrWhiteSpace(accessToken), accessToken, nextRefresh, expiresAt, null, null);
    }

    private async Task<IdentityResult> ResolveAccountIdentityAsync(string network, string accessToken, CancellationToken ct)
    {
        if (network == SocialNetworks.Facebook)
        {
            using var req = new HttpRequestMessage(HttpMethod.Get,
                $"https://graph.facebook.com/v24.0/me/accounts?fields=id,name,access_token&access_token={Uri.EscapeDataString(accessToken)}");
            using var resp = await http.SendAsync(req, ct);
            var body = await resp.Content.ReadAsStringAsync(ct);
            if (!resp.IsSuccessStatusCode)
                return new IdentityResult(false, null, null, null, false, "Could not list Facebook Pages.");
            using var doc = JsonDocument.Parse(body);
            if (!doc.RootElement.TryGetProperty("data", out var data) || data.GetArrayLength() == 0)
                return new IdentityResult(false, null, null, null, false, "No Facebook Pages were returned for this account.");
            var first = data[0];
            var pageId = first.GetProperty("id").GetString() ?? string.Empty;
            var pageName = first.TryGetProperty("name", out var n) ? n.GetString() ?? pageId : pageId;
            var pageToken = first.TryGetProperty("access_token", out var pt) ? pt.GetString() : accessToken;
            return new IdentityResult(true, pageId, pageName, pageToken, true, null);
        }

        if (network == SocialNetworks.LinkedIn)
        {
            using var req = new HttpRequestMessage(HttpMethod.Get, "https://api.linkedin.com/v2/userinfo");
            req.Headers.Authorization = new AuthenticationHeaderValue("Bearer", accessToken);
            using var resp = await http.SendAsync(req, ct);
            var body = await resp.Content.ReadAsStringAsync(ct);
            if (!resp.IsSuccessStatusCode)
                return new IdentityResult(false, null, null, null, false, "Could not read LinkedIn profile identity.");
            using var doc = JsonDocument.Parse(body);
            var sub = doc.RootElement.TryGetProperty("sub", out var s) ? s.GetString() : null;
            if (string.IsNullOrWhiteSpace(sub))
                return new IdentityResult(false, null, null, null, false, "LinkedIn userinfo response did not contain a member sub.");
            var name = doc.RootElement.TryGetProperty("name", out var n) ? n.GetString() ?? "LinkedIn Member" : "LinkedIn Member";
            return new IdentityResult(true, $"urn:li:person:{sub}", name, null, false, null);
        }

        if (network == SocialNetworks.X)
        {
            using var req = new HttpRequestMessage(HttpMethod.Get, "https://api.x.com/2/users/me");
            req.Headers.Authorization = new AuthenticationHeaderValue("Bearer", accessToken);
            using var resp = await http.SendAsync(req, ct);
            var body = await resp.Content.ReadAsStringAsync(ct);
            if (!resp.IsSuccessStatusCode)
                return new IdentityResult(false, null, null, null, false, "Could not read X account identity.");
            using var doc = JsonDocument.Parse(body);
            var data = doc.RootElement.GetProperty("data");
            var id = data.GetProperty("id").GetString() ?? string.Empty;
            var username = data.TryGetProperty("username", out var u) ? "@" + u.GetString() : id;
            return new IdentityResult(true, id, username, null, false, null);
        }

        return new IdentityResult(false, null, null, null, false, $"Unsupported network: {network}");
    }

    private static HttpRequestMessage BuildXTokenRequest(string clientId, string clientSecret, Dictionary<string, string> form)
    {
        var req = new HttpRequestMessage(HttpMethod.Post, "https://api.x.com/2/oauth2/token")
        {
            Content = new FormUrlEncodedContent(form)
        };
        if (!string.IsNullOrWhiteSpace(clientSecret))
        {
            var basic = Convert.ToBase64String(Encoding.UTF8.GetBytes($"{clientId}:{clientSecret}"));
            req.Headers.Authorization = new AuthenticationHeaderValue("Basic", basic);
        }
        return req;
    }

    private sealed record TokenResult(bool IsSuccess, string? AccessToken, string? RefreshToken, DateTimeOffset? ExpiresAt, string? Scopes, string? Error);
    private sealed record IdentityResult(bool IsSuccess, string? ExternalAccountId, string? DisplayName, string? OverrideAccessToken, bool NeverExpires, string? Error);
}
