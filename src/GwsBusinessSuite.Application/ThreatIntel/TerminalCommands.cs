using System.Net;
using System.Text.RegularExpressions;

namespace GwsBusinessSuite.Application.ThreatIntel;

// The Threat Intelligence terminal's one-click commands (04-12-26, from the plan): passive lookups
// of a domain or IP, run from the web droplet. Registration uses RDAP over curl (the droplet has
// no whois). The target must be a plain hostname or IP address, so nothing else reaches the shell.
public static partial class TerminalCommands
{
    public sealed record Command(string Label, string Text);

    public static IReadOnlyList<Command> For(string? target)
    {
        var host = (target ?? string.Empty).Trim().TrimEnd('.').ToLowerInvariant();
        var isIp = IPAddress.TryParse(host, out _) && (host.Contains(':') || host.Count(c => c == '.') == 3);
        if (!isIp && !Hostname().IsMatch(host)) return [];
        var rdap = isIp ? $"https://rdap.org/ip/{host}" : $"https://rdap.org/domain/{host}";
        var commands = new List<Command>
        {
            new("DNS records", isIp ? $"dig +noall +answer -x {host}" : $"dig +noall +answer {host} A {host} AAAA {host} MX {host} NS {host} TXT"),
            new("Registration (RDAP)", $"curl -sL --max-time 15 {rdap} | head -c 4000; echo"),
            new("Route (mtr)", $"mtr -rwc 5 {host}"),
        };
        if (!isIp)
        {
            commands.Insert(2, new("HTTP headers", $"curl -sIL --max-time 15 https://{host}"));
            commands.Insert(3, new("TLS certificate", $"echo | openssl s_client -connect {host}:443 -servername {host} 2>/dev/null | openssl x509 -noout -subject -issuer -dates -ext subjectAltName"));
        }
        return commands;
    }

    [GeneratedRegex(@"^(?=.{1,253}$)([a-z0-9](?:[a-z0-9-]{0,61}[a-z0-9])?\.)+[a-z][a-z0-9-]{0,61}[a-z0-9]$")]
    private static partial Regex Hostname();
}
