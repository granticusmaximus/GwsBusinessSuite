using FluentAssertions;
using GwsBusinessSuite.Application.ThreatIntel;
using GwsBusinessSuite.Infrastructure.Data;
using GwsBusinessSuite.Infrastructure.Services;
using Microsoft.Data.Sqlite;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Caching.Memory;
using Microsoft.Extensions.Logging.Abstractions;

namespace GwsBusinessSuite.Tests;

// OSINT expansion phase 4 (04-12-26): self-checks under My exposure.
public sealed class ThreatIntelPhase4Tests
{
    [Fact]
    public void Lookalikes_CoverTheTyposquattingTechniques()
    {
        var names = LookalikeDomains.Generate("gwsapp.net").ToDictionary(c => c.Domain, c => c.Technique);

        names.Should().Contain("gwsap.net", "letter left out").And.Contain("gwsappp.net", "letter doubled")
            .And.Contain("gswapp.net", "letters swapped").And.Contain("gwsapp.com", "other TLD")
            .And.Contain("gws-app.net", "hyphen added").And.Contain("gwsapp-login.net", "word added");
        names.Should().NotContainKey("gwsapp.net");
        names.Count.Should().BeLessThanOrEqualTo(LookalikeDomains.MaxCandidates);
        LookalikeDomains.Generate("modern.com").Select(c => c.Domain).Should().Contain("rnodern.com", "rn looks like m");
        LookalikeDomains.Generate("localhost").Should().BeEmpty();
    }

    [Theory]
    [InlineData(0, 0, false, false, 100)]
    [InlineData(3, 0, false, false, 76)]
    [InlineData(20, 40, true, true, 5)]
    public void ExposureScore_WeighsBreachesMost(int breaches, int accounts, bool pgp, bool gravatar, int expected) =>
        ExposureScore.Compute(breaches, accounts, pgp, gravatar).Should().Be(expected);

    [Fact]
    public void Parsers_ReadXposedOrNotAndWhatsMyName()
    {
        IdentityExposureService.ParseXposedOrNot("""{"breaches":[["Trello","Chegg","Trello"]]}""").Should().Equal("Chegg", "Trello");

        var sites = IdentityExposureService.ParseWhatsMyName("""
            {"sites": [
              {"name": "GitHub", "uri_check": "https://api.github.com/users/{account}", "uri_pretty": "https://github.com/{account}", "e_code": 200, "e_string": "\"login\":", "m_code": 404, "m_string": "Not Found", "cat": "coding"},
              {"name": "Posty", "uri_check": "https://posty.example/check", "post_body": "u={account}", "e_code": 200, "e_string": "taken"},
              {"name": "Plain", "uri_check": "http://insecure.example/{account}", "e_code": 200, "e_string": "x"},
              {"name": "Broken", "uri_check": "https://broken.example/{account}", "valid": false, "e_code": 200, "e_string": "x"}
            ]}
            """);
        var github = sites.Single();
        github.Name.Should().Be("GitHub");
        IdentityExposureService.Judge(github, 200, "{\"login\": \"grant\"}").Should().BeTrue();
        IdentityExposureService.Judge(github, 404, "{\"message\": \"Not Found\"}").Should().BeFalse();
        IdentityExposureService.Judge(github, 429, "rate limited").Should().BeNull("an unclear answer is unknown, never clear");
    }

    [Theory]
    [InlineData(new string[0], false)]
    [InlineData(new[] { "127.0.0.2" }, true)]
    [InlineData(new[] { "127.255.255.254" }, null)]
    public void MailBlocklists_ReadTheAnswerCodes(string[] answers, bool? listed) =>
        IdentityExposureService.InterpretBlocklistAnswer(answers).Should().Be(listed);

    [Fact]
    public async Task Identities_ArePrivateAndValidated()
    {
        await using var connection = new SqliteConnection("Data Source=:memory:");
        await connection.OpenAsync();
        await using var db = new ApplicationDbContext(new DbContextOptionsBuilder<ApplicationDbContext>().UseSqlite(connection).Options);
        await db.Database.EnsureCreatedAsync();
        var service = new IdentityExposureService(db, new HttpClient(), null!, null!, new MemoryCache(new MemoryCacheOptions()), TimeProvider.System,
            NullLogger<IdentityExposureService>.Instance);

        var email = await service.AddIdentityAsync("Grant@Example.com", "work", "grant");
        var name = await service.AddIdentityAsync("grantw", null, "grant");
        (await service.AddIdentityAsync("not a name!", null, "grant")).Should().BeNull();
        (await service.AddIdentityAsync("grant@example.com", null, "grant"))!.Id.Should().Be(email!.Id, "adding it again returns the same one");

        email.Value.Should().Be("grant@example.com");
        email.Kind.Should().Be(WatchedIdentityKinds.Email);
        name!.Kind.Should().Be(WatchedIdentityKinds.Username);
        (await service.ListIdentitiesAsync("someone-else")).Should().BeEmpty();
        (await service.CheckIdentityAsync(email.Id, "someone-else")).Should().BeNull();
        (await service.RemoveIdentityAsync(email.Id, "someone-else")).Should().BeFalse();
        (await service.ListIdentitiesAsync("grant")).Should().HaveCount(2);
    }
}
