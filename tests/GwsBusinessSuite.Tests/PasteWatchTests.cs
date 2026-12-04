using FluentAssertions;
using GwsBusinessSuite.Application.ThreatIntel;
using GwsBusinessSuite.Infrastructure.Services;

namespace GwsBusinessSuite.Tests;

// Paste watch for the Threat Intelligence exposure monitor (04-12-26).
public sealed class PasteWatchTests
{
    [Fact]
    public void Matcher_FindsHostsAndMaskedAddresses_NotLookalikes()
    {
        const string paste = """
            user: john.smith@Example.com pass: hunter2
            vpn.example.com:443 and https://intranet.corp.example.com/login
            notexample.com, example.com.evil.net, myexample.com, example.community
            again john.smith@example.com
            """;

        PasteMatcher.Find(paste, "example.com").Should().Equal("j***@example.com", "vpn.example.com", "intranet.corp.example.com");
        PasteMatcher.Find("nothing here", "example.com").Should().BeEmpty();
    }

    [Fact]
    public void Parsers_ReadGistsAndPasteGgAnswers()
    {
        const string gists = """
            [ { "id": "9db5", "html_url": "https://gist.github.com/u/9db5", "created_at": "2026-12-04T19:48:03Z",
                "files": { "a.txt": { "raw_url": "https://gist.githubusercontent.com/u/9db5/raw/a.txt", "size": 5434, "type": "text/plain" },
                           "b.png": { "raw_url": "https://gist.githubusercontent.com/u/9db5/raw/b.png", "size": 10, "type": "image/png" } } },
              { "id": "bad" } ]
            """;
        var gist = PasteWatchService.ParseGists(gists).Should().ContainSingle().Subject;
        gist.Files.Should().HaveCount(2);
        gist.Files.Where(f => PasteWatchService.IsText(f.Type)).Should().ContainSingle(f => f.RawUrl.EndsWith("a.txt"));

        const string list = """{"status":"success","result":[{"id":"70c1","visibility":"public","created_at":"2026-12-04T19:19:51.362Z"},{"id":"x","visibility":"unlisted","created_at":"2026-12-04T19:19:51Z"}]}""";
        PasteWatchService.ParsePasteGgList(list).Select(p => p.Id).Should().Equal("70c1");

        const string paste = """{"status":"success","result":{"id":"70c1","files":[{"content":{"format":"text","value":"admin@example.com"}},{"content":{"format":"base64","value":"eA=="}}]}}""";
        PasteWatchService.ParsePasteGgContent(paste).Trim().Should().Be("admin@example.com");
    }

    [Fact]
    public void Match_ReportsEachWatchedDomainSeparately()
    {
        var hits = PasteWatchService.Match("paste.gg", "70c1", "https://paste.gg/70c1", DateTimeOffset.UtcNow,
            "a@one.example and two.example", ["one.example", "two.example", "three.example"]).ToList();

        hits.Select(h => h.Domain).Should().Equal("one.example", "two.example");
    }
}
