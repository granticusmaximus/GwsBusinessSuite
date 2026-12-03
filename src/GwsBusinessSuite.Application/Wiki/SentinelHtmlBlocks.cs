namespace GwsBusinessSuite.Application.Wiki;

// F-205 / F-027 custom HTML blocks (03-12-26). The markup is the page author's own, so it never
// runs inside Sentinel's pages: Sentinel shows it in an <iframe sandbox="allow-scripts"> whose
// document comes from RoutePrefix with ContentSecurityPolicy below. "sandbox" in the policy gives
// the document an opaque origin even when opened directly, so its scripts can't read this app's
// cookies, storage or pages; connect-src 'none' stops it calling anything; frame-ancestors keeps
// other sites from framing it. Only people who can view the page get the document at all.
public static class SentinelHtmlBlocks
{
    public const string RoutePrefix = "/admin/sentinel/html-block";
    public const int MaxLength = 50_000;

    public const string ContentSecurityPolicy =
        "sandbox allow-scripts allow-popups; default-src 'none'; script-src 'unsafe-inline'; style-src 'unsafe-inline'; " +
        "img-src https: data:; media-src https: data:; font-src https: data:; connect-src 'none'; form-action 'none'; " +
        "base-uri 'none'; frame-ancestors 'self'";

    public static string Url(Guid pageId, Guid blockId, string html) =>
        $"{RoutePrefix}/{pageId}/{blockId}?v={Version(html)}";

    // Changes with the markup, so a saved edit loads fresh instead of from cache.
    public static string Version(string? html)
    {
        var hash = System.Security.Cryptography.SHA256.HashData(System.Text.Encoding.UTF8.GetBytes(html ?? string.Empty));
        return Convert.ToHexString(hash, 0, 6).ToLowerInvariant();
    }

    // The saved markup for one block of a page, or null when there's no such HTML block.
    public static string? Find(IReadOnlyList<WikiBlock> blocks, Guid blockId)
    {
        foreach (var block in blocks)
        {
            if (block.Id == blockId) return block.Type == WikiBlockTypes.Html ? block.Props.GetValueOrDefault("html") ?? string.Empty : null;
        }
        return null;
    }

    // The document served into the frame: the markup as written, inside a minimal page.
    public static string Document(string html) =>
        "<!doctype html><html><head><meta charset=\"utf-8\"><meta name=\"viewport\" content=\"width=device-width, initial-scale=1\">" +
        "<style>body{margin:0;font-family:system-ui,-apple-system,sans-serif}</style></head><body>" + Truncate(html) + "</body></html>";

    public static string Truncate(string? html) => html is null ? string.Empty : html.Length > MaxLength ? html[..MaxLength] : html;
}
