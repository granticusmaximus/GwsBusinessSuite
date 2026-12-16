namespace GwsBusinessSuite.Application.Growth;

public sealed record SocialPostOptions(
    string? MediaUrl = null,
    string? MediaAltText = null,
    string? MediaType = null,
    string? UtmSource = null,
    string? UtmMedium = null,
    string? UtmCampaign = null,
    bool RequireApproval = false,
    string? RequestedBy = null);

public sealed record SocialEngagementInput(
    int LikesCount,
    int CommentsCount,
    int SharesCount,
    int ImpressionsCount,
    int ClicksCount);

public sealed record SocialCampaignTemplateInput(
    Guid? Id,
    string Name,
    string Category,
    string DefaultPrompt,
    string DefaultSourceUrl,
    string DefaultUtmCampaign,
    string DefaultNetworksCsv);

public sealed record SocialCampaignTemplateView(
    Guid Id,
    string Name,
    string Category,
    string DefaultPrompt,
    string DefaultSourceUrl,
    string DefaultUtmCampaign,
    string DefaultNetworksCsv);

public sealed record SocialInboxItemInput(
    Guid? SocialAccountId,
    Guid? SocialPostTargetId,
    string Network,
    string ExternalItemId,
    string AuthorName,
    string Body);

public sealed record SocialInboxItemView(
    Guid Id,
    Guid? SocialAccountId,
    Guid? SocialPostTargetId,
    string Network,
    string ExternalItemId,
    string AuthorName,
    string Body,
    string Status,
    string ReplyText,
    DateTimeOffset? RepliedAt,
    DateTimeOffset ReceivedAt);

public sealed record SocialOAuthResult(bool IsSuccess, string Message, Guid? AccountId = null);

public interface ISocialOAuthService
{
    bool IsConfigured(string network);
    string CreateAuthorizationUrl(string network, string state, string? codeChallenge = null);
    Task<SocialOAuthResult> CompleteAuthorizationAsync(string network, string code, string? codeVerifier = null, CancellationToken cancellationToken = default);
    Task<int> RefreshExpiringTokensAsync(CancellationToken cancellationToken = default);
}

public static class SocialUtmBuilder
{
    public static string BuildUrl(
        string? baseUrl,
        string? source,
        string? medium,
        string? campaign,
        string? content = null,
        string? term = null)
    {
        if (string.IsNullOrWhiteSpace(baseUrl)) return string.Empty;
        if (!Uri.TryCreate(baseUrl.Trim(), UriKind.Absolute, out var uri)
            || (uri.Scheme != Uri.UriSchemeHttps && uri.Scheme != Uri.UriSchemeHttp))
            return baseUrl.Trim();

        var existing = new List<(string Key, string Value)>();
        var rawQuery = uri.Query.TrimStart('?');
        if (!string.IsNullOrEmpty(rawQuery))
        {
            foreach (var pair in rawQuery.Split('&', StringSplitOptions.RemoveEmptyEntries))
            {
                var idx = pair.IndexOf('=');
                var k = idx >= 0 ? Uri.UnescapeDataString(pair[..idx]) : Uri.UnescapeDataString(pair);
                var v = idx >= 0 ? Uri.UnescapeDataString(pair[(idx + 1)..]) : string.Empty;
                if (!k.StartsWith("utm_", StringComparison.OrdinalIgnoreCase))
                    existing.Add((k, v));
            }
        }

        void AddIfSet(string key, string? val)
        {
            var trimmed = val?.Trim();
            if (!string.IsNullOrEmpty(trimmed)) existing.Add((key, trimmed));
        }

        AddIfSet("utm_source", source);
        AddIfSet("utm_medium", medium);
        AddIfSet("utm_campaign", campaign);
        AddIfSet("utm_content", content);
        AddIfSet("utm_term", term);

        var builder = new UriBuilder(uri)
        {
            Query = string.Join("&", existing.Select(kv => $"{Uri.EscapeDataString(kv.Key)}={Uri.EscapeDataString(kv.Value)}"))
        };
        return builder.Uri.AbsoluteUri;
    }
}
