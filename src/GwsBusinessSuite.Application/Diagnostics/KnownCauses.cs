namespace GwsBusinessSuite.Application.Diagnostics;

// Logging Phase 2, part 1 (13-11-26): warnings whose cause is already known and expected, closed by
// rule with no AI. Each reason says why it isn't a bug (the traps listed in AGENTS.md).
public static class KnownCauses
{
    public static string? Match(string? exceptionType, string? source, string? title, string? stack)
    {
        var text = string.Join('\n', exceptionType, source, title, stack);
        bool Has(string s) => text.Contains(s, StringComparison.OrdinalIgnoreCase);

        if (Has("ServerAiUnavailableException"))
            return "No AI model was reachable at that moment. Expected: background AI waits and retries (AGENTS.md: ServerAiUnavailableException means wait).";
        if (Has("RefusedHostPause") || Has("refused this server"))
            return "A site refused the server (403/405), so it's left alone for a day. Expected: refusals are respected, never worked around (AGENTS.md).";
        if (Has("smtp") && (Has("timed out") || Has("timeout") || Has("Unable to connect") || Has("SocketException") || Has("ports 25")))
            return "Outgoing SMTP is blocked on the droplet by DigitalOcean (ports 25, 465, 587). Expected: mail from the server goes through the Gmail API (AGENTS.md).";
        if (Has("congress.gov") && (Has("429") || Has("DEMO_KEY") || Has("rate limit") || Has("rate-limit")))
            return "congress.gov's shared DEMO_KEY allows about 50 requests a day. Expected: the Federal Civic feed slows to fit it; CongressApi__ApiKey lifts the limit.";
        // 06-12-26: the issue list's biggest repeat offenders that are known and handled.
        if (Has("AiBusyException"))
            return "Optional AI work found the AI busy and was skipped. Expected: extras run only when the AI is free (one AI budget).";
        if (Has("Email delivery") && Has("NOT SET UP"))
            return "No mail route is set up on the server. Expected while DigitalOcean blocks SMTP: connect a Google account under Automation > Credentials to send through the Gmail API.";
        if (Has("Mac stopped answering") || Has("Mac has been unreachable") || Has("Mac is back"))
            return "Grant's Mac was asleep, busy or offline, so the AI droplet answered instead. Expected; it switches back on its own.";
        if (Has("429") && Has("Too Many Requests"))
            return "A source asked the server to slow down (429), so it waits before asking again. Expected; respected, never worked around.";
        return null;
    }

    // What an open issue most likely means and what happens next, without closing it (06-12-26).
    public static string? LikelyCause(string? exceptionType, string? source, string? title, string? stack)
    {
        var text = string.Join('\n', exceptionType, source, title, stack);
        bool Has(string s) => text.Contains(s, StringComparison.OrdinalIgnoreCase);

        if ((Has("Ollama") || Has("SentinelGPT")) && (Has("TaskCanceledException") || Has("timed out") || Has("canceled")))
            return "Likely cause: the AI droplet was too busy to answer in time. Background items wait and retry later (AiRetryBackoff); if this grows, the droplet is overloaded.";
        if (Has("HttpClient.Timeout") || (Has("TaskCanceledException") && Has("Timeout")))
            return "Likely cause: an outside site was slow to answer. It's tried again next cycle; if it never recovers, the site may be down or have moved.";
        if (Has("404") || Has("Not Found"))
            return "Likely cause: an outside address no longer exists (moved or removed). World News pauses feeds that stay not-found for 3 days.";
        if (Has("XmlException") || Has("Root element is missing") || Has("invalid character"))
            return "Likely cause: a feed sent something that isn't valid XML (an error page, a block page, or a broken feed).";
        return null;
    }
}
