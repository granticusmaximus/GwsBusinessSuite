using System.Net.Sockets;
using MailKit.Net.Proxy;
using MailKit.Net.Smtp;
using MailKit.Security;
using Microsoft.Extensions.Configuration;

namespace GwsBusinessSuite.Infrastructure.Services;

// DigitalOcean blocks outgoing mail ports on the droplet (25, 465, 587), and Grant (13-12-26) wants
// mail to work with nothing for him to set up. So SMTP leaves through his Mac, which isn't blocked:
// a SOCKS5 relay there (scripts/smtp-relay-gate.py) that Tailscale Serve offers on the tailnet only.
// The relay just carries bytes: TLS runs end to end between the app and the mail server, so the
// Mac never sees a message or a password. It only connects to mail ports (465, 587).
//
// Where: the Mac from ServerAi:PrimaryOllamaUrl (the same Mac the AI requests go to), port 1587.
// Mail:SmtpRelay overrides that with host:port, or "off" turns it off. While the relay doesn't
// answer (the Mac asleep or offline) a connection goes direct, as before.
public sealed class SmtpRelay(string? host, int port)
{
    public const int DefaultPort = 1587;
    private static readonly TimeSpan ProbeTimeout = TimeSpan.FromSeconds(3);
    private static readonly TimeSpan ProbeFor = TimeSpan.FromSeconds(30);
    private long _checkedAtTicks;
    private volatile bool _reachable;

    public static SmtpRelay None { get; } = new(null, 0);

    // Set once at startup (AddInfrastructure); every SMTP connection in the app reads it.
    public static SmtpRelay Current { get; set; } = None;

    public string? Host { get; } = string.IsNullOrWhiteSpace(host) ? null : host.Trim();
    public int Port { get; } = port;
    public bool IsConfigured => Host is not null && Port > 0;

    public static SmtpRelay From(IConfiguration configuration)
    {
        var setting = configuration["Mail:SmtpRelay"]?.Trim();
        if (string.Equals(setting, "off", StringComparison.OrdinalIgnoreCase)) return None;
        if (!string.IsNullOrEmpty(setting))
        {
            var text = setting.Contains("://", StringComparison.Ordinal) ? setting : "socks5://" + setting;
            return Uri.TryCreate(text, UriKind.Absolute, out var explicitRelay)
                ? new SmtpRelay(explicitRelay.Host, explicitRelay.IsDefaultPort || explicitRelay.Port <= 0 ? DefaultPort : explicitRelay.Port)
                : None;
        }
        return Uri.TryCreate(configuration["ServerAi:PrimaryOllamaUrl"], UriKind.Absolute, out var mac) && mac.Host.Length > 0
            ? new SmtpRelay(mac.Host, DefaultPort)
            : None;
    }

    // Connects through the relay when it answers, otherwise directly.
    public static Task ConnectAsync(SmtpClient client, string host, int port, SecureSocketOptions security, CancellationToken cancellationToken) =>
        Current.ConnectThroughAsync(client, host, port, security, cancellationToken);

    public async Task ConnectThroughAsync(SmtpClient client, string host, int port, SecureSocketOptions security, CancellationToken cancellationToken)
    {
        if (await IsReachableAsync(cancellationToken))
            client.ProxyClient = new Socks5Client(Host!, Port);
        await client.ConnectAsync(host, port, security, cancellationToken);
    }

    // Said after a blocked port, so the reason mail waits is clear.
    public static string WaitingNote() =>
        Current.IsConfigured
            ? $" Mail goes out through the Mac relay ({Current.Host}:{Current.Port}) while those ports are blocked, and it isn't answering: the Mac is asleep or offline. It sends again once the Mac is back."
            : string.Empty;

    public async Task<bool> IsReachableAsync(CancellationToken cancellationToken)
    {
        if (!IsConfigured) return false;
        var now = DateTime.UtcNow.Ticks;
        if (now - Interlocked.Read(ref _checkedAtTicks) < ProbeFor.Ticks) return _reachable;
        using var timeout = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        timeout.CancelAfter(ProbeTimeout);
        bool reachable;
        try
        {
            using var probe = new TcpClient();
            await probe.ConnectAsync(Host!, Port, timeout.Token);
            reachable = true;
        }
        catch (OperationCanceledException) when (!cancellationToken.IsCancellationRequested)
        {
            reachable = false;
        }
        catch (SocketException)
        {
            reachable = false;
        }
        _reachable = reachable;
        Interlocked.Exchange(ref _checkedAtTicks, DateTime.UtcNow.Ticks);
        return reachable;
    }
}
