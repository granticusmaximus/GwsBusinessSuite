using System.Net;
using System.Reflection;
using FluentAssertions;
using GwsBusinessSuite.Application.Abstractions;
using GwsBusinessSuite.Application.Mail;
using GwsBusinessSuite.Application.ThreatIntel;
using GwsBusinessSuite.Infrastructure.Data;
using GwsBusinessSuite.Infrastructure.Services;
using Microsoft.Data.Sqlite;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Caching.Memory;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;
using MimeKit;

namespace GwsBusinessSuite.Tests;

// Identity watch (05-12-26): checks run only on identities their owner verified; the watch records
// what it finds and alerts only on what's new.
public sealed class IdentityWatchTests : IAsyncLifetime
{
    private readonly SqliteConnection _connection = new("Data Source=:memory:");
    private ApplicationDbContext _db = null!;
    private readonly ManualTime _time = new(new DateTimeOffset(2026, 12, 5, 12, 0, 0, TimeSpan.Zero));
    private readonly StubHandler _http = new();
    private readonly CapturingTransport _mail = new();

    public async Task InitializeAsync()
    {
        await _connection.OpenAsync();
        _db = new ApplicationDbContext(new DbContextOptionsBuilder<ApplicationDbContext>().UseSqlite(_connection).Options);
        await _db.Database.EnsureCreatedAsync();
    }

    public async Task DisposeAsync()
    {
        await _db.DisposeAsync();
        await _connection.DisposeAsync();
    }

    private readonly IdentityWatchNotifier _notifier = new();

    private IdentityExposureService Service(IMailService? mailboxes = null, IOllamaWebSearchService? web = null) =>
        new(_db, new HttpClient(_http), null!, null!, new MemoryCache(new MemoryCacheOptions()), _time, NullLogger<IdentityExposureService>.Instance,
            clients: null, mailTransport: _mail,
            smtpOptions: Options.Create(new GrowthReportEmailOptions { FromAddress = "alerts@example.net" }),
            mailboxes: mailboxes, webSearch: web, notifier: _notifier);

    [Fact]
    public async Task AnUnverifiedIdentity_IsNeverChecked()
    {
        var service = Service();
        var added = await service.AddIdentityAsync("someone@example.com", null, "grant");

        added!.IsVerified.Should().BeFalse();
        (await service.CheckIdentityAsync(added.Id, "grant")).Should().BeNull("nothing is looked up until the owner proves it's theirs");
        _http.Requests.Should().BeEmpty();
    }

    [Fact]
    public async Task AnAddressOfAConnectedMailbox_IsVerifiedAtOnce()
    {
        var service = Service(mailboxes: MailboxesProxy.With("Grant@Example.com"));
        var added = await service.AddIdentityAsync("grant@example.com", null, "grant");

        var step = await service.StartVerificationAsync(added!.Id, "grant");

        step.Verified.Should().BeTrue();
        (await service.ListIdentitiesAsync("grant")).Single().VerifiedHow.Should().Be("mailbox");
        _mail.Sent.Should().BeEmpty();
    }

    [Fact]
    public async Task AnEmailCode_VerifiesOnlyWithTheRightCode_AndLocksAfterFiveMisses()
    {
        var service = Service();
        var added = await service.AddIdentityAsync("me@example.com", null, "grant");

        var sent = await service.StartVerificationAsync(added!.Id, "grant");
        sent.EmailCodeSent.Should().BeTrue();
        var message = _mail.Sent.Single();
        message.To.Mailboxes.Single().Address.Should().Be("me@example.com");
        var code = System.Text.RegularExpressions.Regex.Match(message.Subject ?? "", @"\d{6}").Value;
        (await _db.ThreatWatchIdentities.AsNoTracking().SingleAsync()).VerificationCodeHash.Should().NotContain(code, "only a hash is kept");

        (await service.StartVerificationAsync(added.Id, "grant")).Message.Should().Contain("Wait a minute", "a resend right away isn't sent");
        (await service.ConfirmEmailCodeAsync(added.Id, code, "someone-else")).Verified.Should().BeFalse("another person can't confirm it");
        (await service.ConfirmEmailCodeAsync(added.Id, "000000" == code ? "111111" : "000000", "grant")).Verified.Should().BeFalse();
        (await service.ConfirmEmailCodeAsync(added.Id, code, "grant")).Verified.Should().BeTrue();

        var second = await service.AddIdentityAsync("other@example.com", null, "grant");
        _time.Advance(TimeSpan.FromMinutes(2));
        await service.StartVerificationAsync(second!.Id, "grant");
        var secondCode = System.Text.RegularExpressions.Regex.Match(_mail.Sent.Last().Subject ?? "", @"\d{6}").Value;
        var wrong = secondCode == "123456" ? "654321" : "123456";
        for (var i = 0; i < IdentityExposureService.MaxCodeAttempts; i++) await service.ConfirmEmailCodeAsync(second.Id, wrong, "grant");
        (await service.ConfirmEmailCodeAsync(second.Id, secondCode, "grant")).Verified.Should().BeFalse("five misses use the code up");
    }

    [Theory]
    [InlineData("https://github.com/grantw", true)]
    [InlineData("https://www.github.com/GrantW/", true)]
    [InlineData("https://www.reddit.com/user/grantw", true)]
    [InlineData("http://github.com/grantw", false)]
    [InlineData("https://github.com/someoneelse", false)]
    [InlineData("https://evil.example/grantw", false)]
    [InlineData("https://github.com.evil.example/grantw", false)]
    [InlineData("https://user@github.com/grantw", false)]
    public void OnlyAKnownSitesOwnProfilePageForTheName_Counts(string url, bool counts)
    {
        string[] patterns = ["https://github.com/{account}", "https://www.reddit.com/user/{account}"];
        (IdentityExposureService.MatchProfileUrl(new Uri(url), "grantw", patterns) is not null).Should().Be(counts);
    }

    [Fact]
    public async Task AUsername_IsVerifiedByTheCodeOnItsProfilePage()
    {
        var service = Service();
        var added = await service.AddIdentityAsync("grantw", null, "grant");
        var step = await service.StartVerificationAsync(added!.Id, "grant");
        step.ProfileCode.Should().StartWith("gws-");
        (await service.StartVerificationAsync(added.Id, "grant")).ProfileCode.Should().Be(step.ProfileCode, "the same code is shown until it's used");

        _http.Respond("raw.githubusercontent.com", HttpStatusCode.OK, """{"sites":[]}""");
        _http.Respond("github.com", HttpStatusCode.OK, "<html><div class=\"bio\">Just me</div></html>");
        (await service.ConfirmProfileAsync(added.Id, "https://evil.example/grantw", "grant")).Verified.Should().BeFalse();
        (await service.ConfirmProfileAsync(added.Id, "https://github.com/grantw", "grant")).Verified.Should().BeFalse("the code isn't on the page yet");

        _http.Respond("github.com", HttpStatusCode.OK, $"<html><div class=\"bio\">Just me {step.ProfileCode}</div></html>");
        (await service.ConfirmProfileAsync(added.Id, "https://github.com/grantw", "grant")).Verified.Should().BeTrue();
        (await service.ListIdentitiesAsync("grant")).Single().VerifiedHow.Should().Be("profile:https://github.com/grantw");
    }

    [Fact]
    public async Task TheWatch_AlertsOnlyOnWhatsNew()
    {
        var pushed = new List<(string User, IdentityHitView Hit)>();
        _notifier.OnHit += (user, hit) => pushed.Add((user, hit));
        var web = new StubWebSearch();
        var service = Service(web: web);
        var identity = await VerifiedAsync(service, "grantw");
        _http.Respond("raw.githubusercontent.com", HttpStatusCode.OK, """{"sites":[]}""");
        web.Results = [new("Grant's page", "https://blog.example/about", "Find grantw here")];

        (await service.RunWatchAsync()).Should().Be(1);
        (await service.ListHitsAsync("grant")).Should().ContainSingle().Which.IsRead.Should().BeTrue("the first check is the baseline");
        (await service.RunWatchAsync()).Should().Be(0, "it was checked less than a day ago");

        _time.Advance(IdentityExposureService.WatchInterval);
        web.Results = [.. web.Results, new("A forum post", "https://forum.example/t/1", "posted by grantw"), new("Unrelated", "https://other.example", "nothing")];
        await service.RunWatchAsync();

        var unread = await service.ListUnreadHitsAsync("grant");
        unread.Should().ContainSingle().Which.Url.Should().Be("https://forum.example/t/1");
        (await service.ListUnreadHitsAsync("someone-else")).Should().BeEmpty();
        NotificationInboxItems.From(unread[0]).NavigateTo.Should().Be("/admin/threat-intel?view=exposure");
        pushed.Should().ContainSingle("only the background watch's new find goes to the phone, not the first check's baseline")
            .Which.Should().Match<(string User, IdentityHitView Hit)>(p => p.User == "grant" && p.Hit.Url == "https://forum.example/t/1");

        await service.MarkAllHitsReadAsync("grant");
        (await service.ListUnreadHitsAsync("grant")).Should().BeEmpty();

        await service.RemoveIdentityAsync(identity, "grant");
        (await _db.ThreatWatchIdentityHits.CountAsync()).Should().Be(0, "removing an identity removes what was found for it");
    }

    [Theory]
    [InlineData("555-010-0199", "+15550100199")]
    [InlineData("(555) 010-0199", "+15550100199")]
    [InlineData("555.010.0199", "+15550100199")]
    [InlineData("+44 20 7946 0958", "+442079460958")]
    [InlineData("hello", null)]
    [InlineData("12345", null)]
    public void PhoneNumbers_AreNormalized(string input, string? expected) =>
        PhoneNumbers.Normalize(input).Should().Be(expected);

    [Fact]
    public async Task APhoneNumber_IsVerifiedByACodeTextedThroughTheCarrier()
    {
        var service = Service();
        var added = await service.AddIdentityAsync("(555) 010-0199", null, "grant");
        added!.Kind.Should().Be(WatchedIdentityKinds.Phone);
        added.Value.Should().Be("+15550100199");

        (await service.StartPhoneVerificationAsync(added.Id, "att", "grant")).Message.Should().Contain("only through Verizon");
        var sent = await service.StartPhoneVerificationAsync(added.Id, "verizon", "grant");
        sent.EmailCodeSent.Should().BeTrue();
        var message = _mail.Sent.Single();
        message.To.Mailboxes.Single().Address.Should().Be("5550100199@vtext.com");
        var code = System.Text.RegularExpressions.Regex.Match(message.TextBody ?? "", @"\d{6}").Value;
        (await service.ConfirmEmailCodeAsync(added.Id, code, "grant")).Verified.Should().BeTrue();

        PhoneNumbers.WrittenForms("+15550100199").Should().Contain(["555-010-0199", "(555) 010-0199", "555.010.0199", "5550100199"]);
        PasteMatcher.FindIdentity("call 555-010-0199 now", "555-010-0199").Should().NotBeEmpty();
    }

    [Theory]
    [InlineData("leaked: grant.watson@example.com:hunter2", "grant.watson@example.com", true)]
    [InlineData("contact xgrant.watson@example.com", "grant.watson@example.com", false)]
    [InlineData("user grantw99 logged in", "grantw99", true)]
    [InlineData("user grantw999 logged in", "grantw99", false)]
    [InlineData("user bob logged in", "bob", false)]
    public void APaste_MatchesAnIdentityExactly(string text, string identity, bool matches) =>
        (PasteMatcher.FindIdentity(text, identity).Count > 0).Should().Be(matches);

    [Fact]
    public void IdentityPasteMatches_NeverShowAWholeAddress() =>
        PasteMatcher.FindIdentity("dump: grant@example.com", "grant@example.com").Should().Equal("g***@example.com");

    private async Task<Guid> VerifiedAsync(IdentityExposureService service, string value)
    {
        var added = await service.AddIdentityAsync(value, null, "grant");
        var entity = await _db.ThreatWatchIdentities.SingleAsync(i => i.Id == added!.Id);
        entity.VerifiedAt = _time.GetUtcNow();
        entity.VerifiedHow = "test";
        await _db.SaveChangesAsync();
        return entity.Id;
    }

    private sealed class ManualTime(DateTimeOffset now) : TimeProvider
    {
        private DateTimeOffset _now = now;
        public override DateTimeOffset GetUtcNow() => _now;
        public void Advance(TimeSpan by) => _now += by;
    }

    private sealed class StubHandler : HttpMessageHandler
    {
        private readonly Dictionary<string, (HttpStatusCode Status, string Body)> _byHost = [];
        public List<Uri> Requests { get; } = [];
        public void Respond(string host, HttpStatusCode status, string body) => _byHost[host] = (status, body);

        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
        {
            Requests.Add(request.RequestUri!);
            var host = request.RequestUri!.Host.StartsWith("www.", StringComparison.Ordinal) ? request.RequestUri.Host[4..] : request.RequestUri.Host;
            var (status, body) = _byHost.TryGetValue(host, out var r) ? r : (HttpStatusCode.NotFound, "");
            return Task.FromResult(new HttpResponseMessage(status) { Content = new StringContent(body) });
        }
    }

    private sealed class CapturingTransport : IMailTransport
    {
        public List<MimeMessage> Sent { get; } = [];
        public MailRoute Describe(ISmtpTransportOptions options) => new(MailRouteKind.GmailApi, "test");
        public Task SendAsync(MimeMessage message, ISmtpTransportOptions options, string filePrefix, CancellationToken cancellationToken = default)
        {
            Sent.Add(message);
            return Task.CompletedTask;
        }
        public Task RefreshGmailStatusAsync(CancellationToken cancellationToken = default) => Task.CompletedTask;
    }

    private sealed class StubWebSearch : IOllamaWebSearchService
    {
        public IReadOnlyList<OllamaWebSearchResult> Results { get; set; } = [];
        public bool IsConfigured => true;
        public Task<IReadOnlyList<OllamaWebSearchResult>> SearchAsync(string query, int? maxResults = null, CancellationToken ct = default) => Task.FromResult(Results);
        public Task<IReadOnlyList<OllamaWebSearchResult>> SearchRecentAsync(string query, int? maxResults = null, CancellationToken ct = default) => Task.FromResult(Results);
        public Task<OllamaWebSearchResult> FetchAsync(string url, CancellationToken ct = default) => throw new NotSupportedException();
    }

    // IMailService has many members; only the mailbox list matters here.
    public class MailboxesProxy : DispatchProxy
    {
        private string[] _addresses = [];

        public static IMailService With(params string[] addresses)
        {
            var proxy = Create<IMailService, MailboxesProxy>();
            ((MailboxesProxy)(object)proxy)._addresses = addresses;
            return proxy;
        }

        protected override object? Invoke(MethodInfo? targetMethod, object?[]? args)
        {
            if (targetMethod?.Name == nameof(IMailService.ListAccountsAsync))
                return Task.FromResult<IReadOnlyList<MailAccountView>>(
                    _addresses.Select(a => new MailAccountView(Guid.NewGuid(), "google", a, a, null, null)).ToList());
            throw new NotSupportedException(targetMethod?.Name);
        }
    }
}
