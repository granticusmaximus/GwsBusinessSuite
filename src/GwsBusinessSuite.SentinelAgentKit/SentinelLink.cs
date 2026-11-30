namespace GwsBusinessSuite.SentinelAgentKit;

// A link that opens the Mac app's SentinelGPT tab with a question ready to send (30-11-26, plan
// sentinelgpt-model-intelligence unit 10): gwssuite://sentinelgpt?ask=... The menu-bar app's Services
// ("Ask SentinelGPT" on text selected in any app) builds one; the Mac app reads it. The question is put
// in the box, not sent, so the person always sees what goes.
public static class SentinelLink
{
    public const string Scheme = "gwssuite";
    public const string Host = "sentinelgpt";
    public const int MaxText = 8000;

    public static string Ask(string text)
    {
        var trimmed = (text ?? string.Empty).Trim();
        if (trimmed.Length > MaxText) trimmed = trimmed[..MaxText];
        return $"{Scheme}://{Host}?ask={Uri.EscapeDataString(trimmed)}";
    }

    public static string Summarize(string text) => Ask("Summarize this:\n\n" + text);

    // The question in a link, or null when it isn't one of these.
    public static string? Read(Uri? link)
    {
        if (link is null || !string.Equals(link.Scheme, Scheme, StringComparison.OrdinalIgnoreCase)
            || !string.Equals(link.Host, Host, StringComparison.OrdinalIgnoreCase)) return null;
        foreach (var part in link.Query.TrimStart('?').Split('&', StringSplitOptions.RemoveEmptyEntries))
        {
            var equals = part.IndexOf('=');
            if (equals > 0 && part[..equals] == "ask")
            {
                var text = Uri.UnescapeDataString(part[(equals + 1)..].Replace('+', ' ')).Trim();
                return text.Length == 0 ? null : text.Length <= MaxText ? text : text[..MaxText];
            }
        }
        return null;
    }
}
