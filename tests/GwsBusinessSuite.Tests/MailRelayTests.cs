using System.Net;
using System.Net.Sockets;
using FluentAssertions;
using GwsBusinessSuite.Application.Abstractions;
using GwsBusinessSuite.Application.Users;
using GwsBusinessSuite.Domain.Entities;
using GwsBusinessSuite.Infrastructure.Data;
using GwsBusinessSuite.Infrastructure.Services;
using MailKit.Net.Smtp;
using MailKit.Security;
using Microsoft.Data.Sqlite;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging.Abstractions;
using Xunit;

namespace GwsBusinessSuite.Tests;

// Mail with nothing to set up (13-12-26, Grant): SMTP leaves through the Mac relay while DigitalOcean
// blocks mail ports, and account/notice emails fall back to the owner's own connected mailbox.
public sealed class MailRelayTests
{
    [Fact]
    public void TheRelay_ShouldBeTheAiMac_UnlessSetOrTurnedOff()
    {
        static SmtpRelay From(params (string Key, string Value)[] pairs) =>
            SmtpRelay.From(new ConfigurationBuilder().AddInMemoryCollection(pairs.Select(p => new KeyValuePair<string, string?>(p.Key, p.Value))).Build());

        var derived = From(("ServerAi:PrimaryOllamaUrl", "http://100.64.0.9:11434"));
        (derived.Host, derived.Port).Should().Be(("100.64.0.9", SmtpRelay.DefaultPort));
        var set = From(("ServerAi:PrimaryOllamaUrl", "http://100.64.0.9:11434"), ("Mail:SmtpRelay", "relay.example:2080"));
        (set.Host, set.Port).Should().Be(("relay.example", 2080));
        From(("ServerAi:PrimaryOllamaUrl", "http://100.64.0.9:11434"), ("Mail:SmtpRelay", "off")).IsConfigured.Should().BeFalse();
        From().IsConfigured.Should().BeFalse("no Mac, no relay: mail connects directly as before");
    }

    [Fact]
    public async Task AnSmtpConnection_ShouldAskTheRelayForTheMailServerByName_SoTlsChecksTheRealServer()
    {
        using var listener = new TcpListener(IPAddress.Loopback, 0);
        listener.Start();
        var port = ((IPEndPoint)listener.LocalEndpoint).Port;
        var asked = Task.Run(async () =>
        {
            // The relay's probe connects and closes first; the SOCKS5 conversation comes next.
            while (true)
            {
                using var socket = await listener.AcceptTcpClientAsync();
                var stream = socket.GetStream();
                var greeting = new byte[3];
                if (await stream.ReadAtLeastAsync(greeting, 3, throwOnEndOfStream: false) < 3) continue;
                await stream.WriteAsync(new byte[] { 5, 0 });
                var head = new byte[5];
                await stream.ReadExactlyAsync(head);
                var name = new byte[head[4] + 2];
                await stream.ReadExactlyAsync(name);
                await stream.WriteAsync(new byte[] { 5, 2, 0, 1, 0, 0, 0, 0, 0, 0 }); // refused: enough for the test
                return (Type: head[3], Host: System.Text.Encoding.ASCII.GetString(name, 0, head[4]), Port: name[^2] << 8 | name[^1]);
            }
        });

        using var client = new SmtpClient { Timeout = 10_000 };
        var connect = () => new SmtpRelay("127.0.0.1", port).ConnectThroughAsync(client, "smtp.mail.example", 587, SecureSocketOptions.StartTls, default);
        await connect.Should().ThrowAsync<Exception>();

        var request = await asked.WaitAsync(TimeSpan.FromSeconds(10));
        request.Should().Be(((byte)3, "smtp.mail.example", 587), "the relay is handed the server's name (TLS is still checked against it), not a resolved address");
    }

    [Fact]
    public async Task OnlyTheOwnersMailbox_ShouldCarryAccountEmails_AndOnlyThose()
    {
        await using var connection = new SqliteConnection("Data Source=:memory:");
        await connection.OpenAsync();
        var services = new ServiceCollection();
        services.AddDbContextFactory<ApplicationDbContext>(options => options.UseSqlite(connection));
        services.AddScoped<IAppDbContext>(sp => sp.GetRequiredService<IDbContextFactory<ApplicationDbContext>>().CreateDbContext());
        services.AddSingleton<ISecretProtector, PlainProtector>();
        await using var provider = services.BuildServiceProvider();
        await using (var db = await provider.GetRequiredService<IDbContextFactory<ApplicationDbContext>>().CreateDbContextAsync())
        {
            await db.Database.EnsureCreatedAsync();
            db.AppUsers.AddRange(
                new AppUser { Username = "grant", Role = AppRoles.Admin, CreatedAt = DateTimeOffset.UtcNow.AddYears(-2) },
                new AppUser { Username = "ana", Role = AppRoles.Admin, CreatedAt = DateTimeOffset.UtcNow.AddYears(-1) });
            db.MailAccounts.AddRange(
                new MailAccount { Username = "ana", Address = "ana@example.com", SmtpHost = "smtp.ana.example", LoginUsername = "ana@example.com", PasswordProtected = "ana-secret", LastUsedAt = DateTimeOffset.UtcNow },
                new MailAccount { Username = "grant", Address = "grant@example.com", SmtpHost = "smtp.gmail.com", LoginUsername = "grant@example.com", PasswordProtected = "app-password" });
            await db.SaveChangesAsync();
        }

        var owner = new OwnerMailbox(provider.GetRequiredService<IServiceScopeFactory>(), new AppOwnerSetting(null), NullLogger<OwnerMailbox>.Instance);
        await owner.ReloadAsync();
        owner.Current!.FromAddress.Should().Be("grant@example.com", "the longest-standing Admin owns the app; Ana's mailbox is hers alone");
        owner.Current.Password.Should().Be("app-password");

        var transport = new MailTransport(provider.GetRequiredService<IServiceScopeFactory>(), new NoHttp(), NullLogger<MailTransport>.Instance, ownerMailbox: owner);
        var nothingSetUp = new GrowthReportEmailOptions();
        transport.DescribeNotices(nothingSetUp).Should().Match<MailRoute>(route => route.CanSend && route.OwnAddress && route.Description.Contains("grant@example.com"));
        transport.Describe(nothingSetUp).CanSend.Should().BeFalse("campaigns, alerts and the rest never go through someone's own mailbox");
    }

    private sealed class PlainProtector : ISecretProtector
    {
        public string Protect(string plaintext) => plaintext;
        public string Unprotect(string protectedValue) => protectedValue;
    }

    private sealed class NoHttp : IHttpClientFactory
    {
        public HttpClient CreateClient(string name) => throw new InvalidOperationException("No HTTP in this test.");
    }
}
