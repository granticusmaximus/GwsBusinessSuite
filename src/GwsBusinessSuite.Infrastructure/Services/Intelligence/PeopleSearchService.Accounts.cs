using System.Globalization;
using System.Net;
using System.Text.Json;
using System.Text.RegularExpressions;
using GwsBusinessSuite.Application.Intelligence;
using Microsoft.Extensions.Logging;

namespace GwsBusinessSuite.Infrastructure.Services.Intelligence;

// Unit A, usernames: beyond "an account exists" on a site, a GitHub profile and a Fediverse
// account (user@server, found by WebFinger) are read for what they say about themselves, and
// the accounts they link to are followed one step. A location, email or phone number a profile
// carries is never read. The private-person gate in front of every username check still applies.
public sealed partial class PeopleSearchService
{
    public const string GitHubUsers = "https://api.github.com/users/";
    public const string LinkedCategory = UsernameSiteHit.LinkedCategory;

    internal sealed record Handle(string User, string? Host);

    // "name", "@name", "name@server.social" or "@name@server.social".
    internal static Handle ParseHandle(string username)
    {
        var text = (username ?? string.Empty).Trim().TrimStart('@');
        var at = text.IndexOf('@', StringComparison.Ordinal);
        if (at <= 0) return new Handle(text, null);
        var host = text[(at + 1)..].ToLowerInvariant();
        return Regex.IsMatch(host, @"^(?=.{4,253}$)([a-z0-9](?:[a-z0-9-]{0,61}[a-z0-9])?\.)+[a-z]{2,63}$")
            ? new Handle(text[..at], host)
            : throw new ArgumentException("A Fediverse handle is name@server, for example name@mastodon.social.");
    }

    private async Task<IReadOnlyList<UsernameSiteHit>> SafeAccounts(Func<Task<IReadOnlyList<UsernameSiteHit>>> run, string what)
    {
        try { return await run(); }
        catch (Exception ex) when (ex is HttpRequestException or TaskCanceledException or JsonException or InvalidOperationException)
        {
            logger.LogInformation(ex, "People search: the {What} profile couldn't be read", what);
            return [];
        }
    }

    private async Task<IReadOnlyList<UsernameSiteHit>> GitHubProfileAsync(string user, CancellationToken ct)
    {
        if (!Regex.IsMatch(user, "^[A-Za-z0-9](?:[A-Za-z0-9]|-(?=[A-Za-z0-9])){0,38}$")) return [];
        using var request = new HttpRequestMessage(HttpMethod.Get, GitHubUsers + Uri.EscapeDataString(user));
        request.Headers.TryAddWithoutValidation("Accept", "application/vnd.github+json");
        using var response = await http.SendAsync(request, ct);
        if (response.StatusCode != HttpStatusCode.OK) return [];
        return ParseGitHubUser(await response.Content.ReadAsStringAsync(ct));
    }

    internal static IReadOnlyList<UsernameSiteHit> ParseGitHubUser(string json)
    {
        using var doc = JsonDocument.Parse(json);
        var u = doc.RootElement;
        if (Str(u, "html_url") is not { } url || !url.StartsWith("https://github.com/", StringComparison.Ordinal)) return [];
        var detail = string.Join(" · ", new[]
        {
            Str(u, "name"),
            Str(u, "company"),
            Int(u, "public_repos") is { } repos ? $"{repos.ToString(CultureInfo.InvariantCulture)} public repositories" : null,
            YearOf(Str(u, "created_at")) is { } since ? $"since {since.ToString(CultureInfo.InvariantCulture)}" : null,
        }.Where(x => !string.IsNullOrWhiteSpace(x)));
        var hits = new List<UsernameSiteHit> { new("GitHub profile", url, "coding", detail.Length == 0 ? null : detail) };
        if (WebLink(Str(u, "blog")) is { } blog) hits.Add(new UsernameSiteHit("Website (linked from GitHub)", blog, LinkedCategory));
        if (Str(u, "twitter_username") is { } x && Regex.IsMatch(x, "^[A-Za-z0-9_]{1,15}$"))
            hits.Add(new UsernameSiteHit("X (linked from GitHub)", "https://x.com/" + x, LinkedCategory));
        return hits;
    }

    private async Task<IReadOnlyList<UsernameSiteHit>> FediverseAsync(string user, string host, CancellationToken ct)
    {
        var finger = $"https://{host}/.well-known/webfinger?resource={Uri.EscapeDataString($"acct:{user}@{host}")}";
        using var response = await http.GetAsync(finger, ct);
        if (response.StatusCode != HttpStatusCode.OK) return [];
        var profile = ParseWebFinger(await response.Content.ReadAsStringAsync(ct));
        if (profile is null) return [];
        // Mastodon-compatible servers also say which links the owner proved are theirs.
        using var lookup = await http.GetAsync($"https://{host}/api/v1/accounts/lookup?acct={Uri.EscapeDataString(user)}", ct);
        var account = lookup.StatusCode == HttpStatusCode.OK ? ParseFediverseAccount(await lookup.Content.ReadAsStringAsync(ct), host) : [];
        return account.Count > 0 ? account : [new UsernameSiteHit($"Fediverse ({host})", profile, "social")];
    }

    // The profile page WebFinger names (an https link on any server).
    internal static string? ParseWebFinger(string json)
    {
        using var doc = JsonDocument.Parse(json);
        if (!doc.RootElement.TryGetProperty("links", out var links) || links.ValueKind != JsonValueKind.Array) return null;
        string? self = null;
        foreach (var link in links.EnumerateArray())
        {
            var rel = Str(link, "rel");
            var href = WebLink(Str(link, "href"));
            if (href is null) continue;
            if (rel == "http://webfinger.net/rel/profile-page") return href;
            if (rel == "self" && Str(link, "type") is "application/activity+json" or "application/ld+json; profile=\"https://www.w3.org/ns/activitystreams\"") self ??= href;
        }
        return self;
    }

    // The account and each link on it the server marked verified (rel="me" proven both ways).
    internal static IReadOnlyList<UsernameSiteHit> ParseFediverseAccount(string json, string host)
    {
        using var doc = JsonDocument.Parse(json);
        var a = doc.RootElement;
        if (WebLink(Str(a, "url")) is not { } url) return [];
        var detail = string.Join(" · ", new[]
        {
            Str(a, "display_name"),
            Int(a, "followers_count") is { } f ? $"{f.ToString("N0", CultureInfo.InvariantCulture)} followers" : null,
            YearOf(Str(a, "created_at")) is { } since ? $"since {since.ToString(CultureInfo.InvariantCulture)}" : null,
        }.Where(x => !string.IsNullOrWhiteSpace(x)));
        var hits = new List<UsernameSiteHit> { new($"Fediverse ({host})", url, "social", detail.Length == 0 ? null : detail) };
        if (a.TryGetProperty("fields", out var fields) && fields.ValueKind == JsonValueKind.Array)
            foreach (var field in fields.EnumerateArray())
            {
                if (Str(field, "verified_at") is null) continue;
                var href = Regex.Match(Str(field, "value") ?? string.Empty, "href=\"([^\"]+)\"") is { Success: true } m ? WebLink(WebUtility.HtmlDecode(m.Groups[1].Value)) : null;
                if (href is not null) hits.Add(new UsernameSiteHit($"{Clip(Str(field, "name") ?? "Link", 40)} (verified on {host})", href, LinkedCategory));
            }
        return hits;
    }

    private static string? WebLink(string? text)
    {
        if (string.IsNullOrWhiteSpace(text)) return null;
        var value = text.Trim();
        if (!value.Contains("://", StringComparison.Ordinal)) value = "https://" + value;
        return Uri.TryCreate(value, UriKind.Absolute, out var uri) && uri.Scheme is "https" or "http" && !string.IsNullOrEmpty(uri.Host) && uri.Host.Contains('.')
            ? uri.ToString()
            : null;
    }
}
