using System.Net;
using System.Text;
using FluentAssertions;
using GwsBusinessSuite.Application.Abstractions;
using GwsBusinessSuite.Application.Growth;
using GwsBusinessSuite.Domain.Entities;
using GwsBusinessSuite.Infrastructure.Data;
using GwsBusinessSuite.Infrastructure.Services;
using Microsoft.Data.Sqlite;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.Logging.Abstractions;

namespace GwsBusinessSuite.Tests;

public sealed class SocialPublishingPhase2Tests
{
    [Fact]
    public void UtmBuilder_ShouldAppendUtmParamsWithoutDroppingExistingQueryParams()
    {
        var built = SocialUtmBuilder.BuildUrl(
            "https://grantwatson.dev/blog/gws-1-0?ref=home&utm_source=old",
            "linkedin", "social", "gws-1-0-launch", "card-a", "suite");

        built.Should().Contain("ref=home");
        built.Should().Contain("utm_source=linkedin");
        built.Should().Contain("utm_medium=social");
        built.Should().Contain("utm_campaign=gws-1-0-launch");
        built.Should().Contain("utm_content=card-a");
        built.Should().Contain("utm_term=suite");
        built.Should().NotContain("utm_source=old");
    }

    [Fact]
    public async Task ApprovalWorkflow_MediaPublishing_EngagementSync_Templates_AndInbox_ShouldWorkEndToEnd()
    {
        await using var connection = new SqliteConnection("Data Source=:memory:");
        await connection.OpenAsync();
        var options = new DbContextOptionsBuilder<ApplicationDbContext>().UseSqlite(connection).Options;
        await using var db = new ApplicationDbContext(options);
        await db.Database.EnsureCreatedAsync();

        var requests = new List<(string Method, string Url, string Body)>();
        var handler = new StubHttpHandler(async req =>
        {
            var body = req.Content is null ? string.Empty : await req.Content.ReadAsStringAsync();
            requests.Add((req.Method.Method, req.RequestUri!.AbsoluteUri, body));
            if (req.Method == HttpMethod.Post && req.RequestUri.AbsoluteUri.Contains("/photos", StringComparison.Ordinal))
                return JsonResponse("""{"id":"fb-photo-999"}""");
            if (req.Method == HttpMethod.Get && req.RequestUri.AbsoluteUri.Contains("fb-photo-999", StringComparison.Ordinal))
                return JsonResponse("""{"likes":{"summary":{"total_count":42}},"comments":{"summary":{"total_count":7}},"shares":{"count":5}}""");
            return JsonResponse("""{"id":"ok"}""");
        });

        var service = new SocialPublishingService(
            db,
            new PassThroughProtector(),
            new DummyOllama(),
            new HttpClient(handler),
            NullLogger<SocialPublishingService>.Instance);

        await service.SaveAccountAsync(new SocialAccountInput(null, SocialNetworks.Facebook, "GWS Page", "123456789", "page-tok", true));
        var account = (await service.GetAccountsAsync()).Single();

        // Save post requiring approval with image media + UTM parameters
        var postId = await service.SaveDraftAsync(
            "GWS 1.0 Launch",
            "https://grantwatson.dev/blog/gws-1-0",
            [new SocialTargetDraft(account.Id, "GWS 1.0 is now active!")],
            scheduledFor: null,
            options: new SocialPostOptions(
                MediaUrl: "https://grantwatson.dev/img/launch.png",
                MediaAltText: "GWS 1.0 dashboard",
                MediaType: "image",
                UtmSource: "facebook",
                UtmMedium: "social",
                UtmCampaign: "gws-1-0",
                RequireApproval: true,
                RequestedBy: "author1"));

        // Publishing must be blocked while PendingApproval
        var blocked = await service.PublishAsync(postId);
        blocked.IsSuccess.Should().BeFalse();
        blocked.Message.Should().Contain("PendingApproval");

        // Reject then re-submit and approve
        await service.RejectPostAsync(postId, "grantwatson", "Tighten headline");
        (await service.PublishAsync(postId)).IsSuccess.Should().BeFalse();
        await service.SubmitForApprovalAsync(postId, "author1");
        await service.ApprovePostAsync(postId, "grantwatson", "Looks great");

        // Publish uses Facebook /photos endpoint for image media
        var published = await service.PublishAsync(postId);
        published.IsSuccess.Should().BeTrue();
        requests.Should().Contain(r => r.Method == "POST" && r.Url.Contains("/123456789/photos", StringComparison.Ordinal));

        // Engagement sync imports likes/comments/shares
        var synced = await service.SyncEngagementAsync(postId);
        synced.Should().Be(1);
        var loadedPost = (await service.GetPostsAsync()).Single(p => p.Id == postId);
        loadedPost.SourceUrl.Should().Contain("utm_campaign=gws-1-0");
        loadedPost.Targets.Single().LikesCount.Should().Be(42);
        loadedPost.Targets.Single().CommentsCount.Should().Be(7);
        loadedPost.Targets.Single().SharesCount.Should().Be(5);

        // Campaign templates CRUD
        var tplId = await service.SaveTemplateAsync(new SocialCampaignTemplateInput(
            null, "Release Announcement", "Product", "Announce key wins", "https://grantwatson.dev", "release", "Facebook,LinkedIn"));
        (await service.GetTemplatesAsync()).Should().ContainSingle(t => t.Id == tplId && t.Name == "Release Announcement");
        await service.DeleteTemplateAsync(tplId);
        (await service.GetTemplatesAsync()).Should().BeEmpty();

        // Inbox triage CRUD
        var inboxId = await service.AddInboxItemAsync(new SocialInboxItemInput(
            account.Id, loadedPost.Targets.Single().Id, SocialNetworks.Facebook, "cmt-1", "Jordan", "Congrats on 1.0!"));
        await service.ReplyInboxItemAsync(inboxId, "Thank you Jordan!", "grantwatson");
        var inbox = await service.GetInboxAsync(SocialInboxStatuses.Replied);
        inbox.Should().ContainSingle(i => i.Id == inboxId && i.ReplyText == "Thank you Jordan!");
    }

    [Fact]
    public async Task SocialOAuth_ShouldCompleteLinkedInAuthAndRefreshExpiringToken()
    {
        await using var connection = new SqliteConnection("Data Source=:memory:");
        await connection.OpenAsync();
        var options = new DbContextOptionsBuilder<ApplicationDbContext>().UseSqlite(connection).Options;
        await using var db = new ApplicationDbContext(options);
        await db.Database.EnsureCreatedAsync();

        var config = new ConfigurationBuilder().AddInMemoryCollection(new Dictionary<string, string?>
        {
            ["SocialOAuth:LinkedIn:ClientId"] = "li-client",
            ["SocialOAuth:LinkedIn:ClientSecret"] = "li-secret",
            ["SocialOAuth:LinkedIn:RedirectUri"] = "https://admin.gwsapp.net/auth/social/linkedin/callback"
        }).Build();

        var callCount = 0;
        var handler = new StubHttpHandler(req =>
        {
            callCount++;
            if (req.RequestUri!.AbsoluteUri.Contains("/oauth/v2/accessToken", StringComparison.Ordinal))
            {
                var tok = callCount == 1 ? "li-access-v1" : "li-access-v2";
                return Task.FromResult(JsonResponse($$"""{"access_token":"{{tok}}","refresh_token":"li-refresh-1","expires_in":3600,"scope":"openid profile w_member_social"}"""));
            }
            if (req.RequestUri.AbsoluteUri.Contains("/v2/userinfo", StringComparison.Ordinal))
                return Task.FromResult(JsonResponse("""{"sub":"abc987","name":"Grant Watson"}"""));
            return Task.FromResult(new HttpResponseMessage(HttpStatusCode.NotFound));
        });

        var protector = new PassThroughProtector();
        var oauth = new SocialOAuthService(db, protector, new HttpClient(handler), config, NullLogger<SocialOAuthService>.Instance);

        oauth.IsConfigured(SocialNetworks.LinkedIn).Should().BeTrue();
        oauth.CreateAuthorizationUrl(SocialNetworks.LinkedIn, "state-1").Should().Contain("w_member_social");

        var connected = await oauth.CompleteAuthorizationAsync(SocialNetworks.LinkedIn, "auth-code-1");
        connected.IsSuccess.Should().BeTrue();

        var account = await db.SocialAccounts.SingleAsync();
        account.ExternalAccountId.Should().Be("urn:li:person:abc987");
        account.AuthMode.Should().Be("OAuth2");
        protector.Unprotect(account.ProtectedAccessToken).Should().Be("li-access-v1");

        // Token expires within 24h (expires_in=3600) so refresh sweep rotates it cleanly
        var refreshed = await oauth.RefreshExpiringTokensAsync();
        refreshed.Should().Be(1);
        var updated = await db.SocialAccounts.AsNoTracking().SingleAsync();
        protector.Unprotect(updated.ProtectedAccessToken).Should().Be("li-access-v2");
    }

    private static HttpResponseMessage JsonResponse(string json) =>
        new(HttpStatusCode.OK) { Content = new StringContent(json, Encoding.UTF8, "application/json") };

    private sealed class StubHttpHandler(Func<HttpRequestMessage, Task<HttpResponseMessage>> respond) : HttpMessageHandler
    {
        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken) => respond(request);
    }

    private sealed class PassThroughProtector : ISecretProtector
    {
        public string Protect(string plaintext) => "enc:" + plaintext;
        public string Unprotect(string protectedData) => protectedData.StartsWith("enc:", StringComparison.Ordinal) ? protectedData[4..] : protectedData;
    }

    private sealed class DummyOllama : IOllamaService
    {
        public Task<string> GenerateAsync(string model, string systemPrompt, string userPrompt, CancellationToken ct = default) => Task.FromResult("{}");
        public async IAsyncEnumerable<string> GenerateStreamAsync(string model, string systemPrompt, string userPrompt, [System.Runtime.CompilerServices.EnumeratorCancellation] CancellationToken ct = default)
        {
            await Task.Yield();
            yield break;
        }
        public Task<IReadOnlyCollection<string>> ListModelsAsync(CancellationToken ct = default) => Task.FromResult<IReadOnlyCollection<string>>([]);
        public Task PullModelAsync(string model, CancellationToken ct = default) => Task.CompletedTask;
        public Task DeleteModelAsync(string model, CancellationToken ct = default) => Task.CompletedTask;
        public Task<string> GenerateImageAsync(string model, string prompt, CancellationToken ct = default) => Task.FromResult(string.Empty);
    }
}
