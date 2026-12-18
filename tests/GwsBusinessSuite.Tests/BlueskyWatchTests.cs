using FluentAssertions;
using GwsBusinessSuite.Application.Abstractions;
using GwsBusinessSuite.Application.NewsIntelligence;
using GwsBusinessSuite.Domain.Entities;
using GwsBusinessSuite.Infrastructure;
using GwsBusinessSuite.Infrastructure.Data;
using GwsBusinessSuite.Infrastructure.Services;
using Microsoft.Data.Sqlite;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging.Abstractions;

namespace GwsBusinessSuite.Tests;

// Bluesky keyword watch (11-12-26, intelligence unit 19).
public sealed class BlueskyWatchTests
{
    private const string Post = """
        {"did":"did:plc:abc123","time_us":1797000481083016,"kind":"commit","commit":{"rev":"x","operation":"create","collection":"app.bsky.feed.post","rkey":"3n4fn5pmyfs26","record":{"$type":"app.bsky.feed.post","createdAt":"2026-12-11T14:48:01.301Z","langs":["en"],"text":"New ransomware strain hits Houston County schools"},"cid":"c"}}
        """;

    [Fact]
    public void Parse_KeepsNewPostsOnly()
    {
        var post = BlueskyWatchRules.Parse(Post);
        post.Should().NotBeNull();
        post!.Did.Should().Be("did:plc:abc123");
        post.Uri.Should().Be("at://did:plc:abc123/app.bsky.feed.post/3n4fn5pmyfs26");
        post.Langs.Should().Equal("en");
        post.PostedAt.Should().Be(new DateTimeOffset(2026, 12, 11, 14, 48, 1, 301, TimeSpan.Zero));
        BlueskyWatchRules.WebUrl(post.Uri).Should().Be("https://bsky.app/profile/did:plc:abc123/post/3n4fn5pmyfs26");

        BlueskyWatchRules.Parse(Post.Replace("\"create\"", "\"delete\"")).Should().BeNull();
        BlueskyWatchRules.Parse(Post.Replace("app.bsky.feed.post\",\"rkey", "app.bsky.feed.like\",\"rkey")).Should().BeNull();
        BlueskyWatchRules.Parse("{\"kind\":\"identity\"}").Should().BeNull();
        BlueskyWatchRules.Parse("not json").Should().BeNull();
        BlueskyWatchRules.Parse(Post.Replace("3n4fn5pmyfs26", "../evil")).Should().BeNull("the rkey goes into a link");
        // A post claiming a far-future date is placed when it arrived.
        BlueskyWatchRules.Parse(Post.Replace("2026-12-11T14:48", "2030-01-01T00:00"))!.PostedAt.Year.Should().Be(2026);
    }

    [Fact]
    public void Match_IsWholeWordsCaseIgnoredAndSkipsShortKeywords()
    {
        var keywords = BlueskyWatchRules.Keywords("Houston County, ransom, \"zero day\", ai, ransomware");
        keywords.Should().Equal("Houston County", "ransom", "zero day", "ransomware");
        BlueskyWatchRules.Match("New RANSOMWARE strain", keywords).Should().Be("ransomware", "ransom isn't a whole word there");
        BlueskyWatchRules.Match("houston county commission", keywords).Should().Be("Houston County");
        BlueskyWatchRules.Match("a zero-day? no, a zero day", keywords).Should().Be("zero day");
        BlueskyWatchRules.Match("Houstonian countryside", keywords).Should().BeNull();
        BlueskyWatchRules.Match("", keywords).Should().BeNull();
    }

    [Fact]
    public async Task Save_KeepsOnePerTopicAndPostAndListsNewestFirst()
    {
        await using var connection = new SqliteConnection("Data Source=:memory:");
        await connection.OpenAsync();
        var options = new DbContextOptionsBuilder<ApplicationDbContext>().UseSqlite(connection).Options;
        await using (var db = new ApplicationDbContext(options))
        {
            await db.Database.EnsureCreatedAsync();
            db.WatchedTopics.Add(new WatchedTopic { Id = TopicId, Name = "Security", Keywords = "ransomware", ColorHex = "#ff0000" });
            await db.SaveChangesAsync();
        }
        var service = new BlueskyFirehoseService(new Factory(options), new FixedTime(new DateTimeOffset(2026, 12, 11, 15, 0, 0, TimeSpan.Zero)), NullLogger<BlueskyFirehoseService>.Instance);
        var post = BlueskyWatchRules.Parse(Post)!;
        var older = post with { Rkey = "older1", PostedAt = post.PostedAt.AddMinutes(-5) };

        await service.SaveAsync([(TopicId, "ransomware", post), (TopicId, "ransomware", older)], CancellationToken.None);
        await service.SaveAsync([(TopicId, "ransomware", post)], CancellationToken.None);

        var listed = await service.ListAsync(TopicId);
        listed.Should().HaveCount(2, "the same post isn't kept twice");
        listed[0].Text.Should().Contain("Houston County");
        listed[0].TopicName.Should().Be("Security");
        listed[0].WebUrl.Should().StartWith("https://bsky.app/profile/did:plc:abc123/post/");
        service.Status.Matched.Should().Be(2);

        await service.SetWatchAsync(TopicId, true);
        await using var check = new ApplicationDbContext(options);
        (await check.WatchedTopics.SingleAsync()).WatchBluesky.Should().BeTrue();
    }

    [Fact]
    public void MediaWatch_HasABlueskyPanel() =>
        MediaWatchPanels.Parse("bluesky").Should().Be(MediaWatchPanels.Bluesky);

    private static readonly Guid TopicId = Guid.NewGuid();

    // 11-12-26: the firehose is a singleton; built on the scoped IAppDbContextFactory, it stopped
    // the app starting in Development (scope validation), so the real container must build them.
    [Fact]
    public void BackgroundSingletons_DoNotCaptureScopedServices()
    {
        var configuration = new ConfigurationBuilder()
            .AddInMemoryCollection(new Dictionary<string, string?>
            {
                ["ConnectionStrings:DefaultConnection"] = "Data Source=:memory:",
                ["DataProtection:KeysPath"] = Path.Combine(Path.GetTempPath(), "gws-singleton-scope-tests")
            })
            .Build();
        var services = new ServiceCollection();
        services.AddLogging();
        services.AddSingleton<IConfiguration>(configuration);
        services.AddInfrastructure(configuration);
        using var provider = services.BuildServiceProvider(new ServiceProviderOptions { ValidateScopes = true });

        foreach (var type in new[] { typeof(BlueskyFirehoseService), typeof(IBlueskyWatchService), typeof(GwsBusinessSuite.Application.ThreatIntel.ThreatAlertNotifier) })
        {
            var resolve = () => provider.GetRequiredService(type);
            resolve.Should().NotThrow(type.Name + " is a singleton");
        }
    }

    private sealed class Factory(DbContextOptions<ApplicationDbContext> options) : IAppDbContextFactory
    {
        public Task<IAppDbContext> CreateDbContextAsync(CancellationToken cancellationToken = default) =>
            Task.FromResult<IAppDbContext>(new ApplicationDbContext(options));
    }

    private sealed class FixedTime(DateTimeOffset now) : TimeProvider
    {
        public override DateTimeOffset GetUtcNow() => now;
    }
}
