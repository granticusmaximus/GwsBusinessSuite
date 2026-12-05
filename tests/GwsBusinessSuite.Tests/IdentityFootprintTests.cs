using FluentAssertions;
using GwsBusinessSuite.Infrastructure.Services;

namespace GwsBusinessSuite.Tests;

// My exposure's GitHub and ORCID footprint (04-12-26); fixtures trimmed from each API's answer.
public sealed class IdentityFootprintTests
{
    [Fact]
    public void Parsers_ReadGitHubUsersCommitsProfileAndOrcid()
    {
        IdentityExposureService.ParseGitHubUsers("""{"total_count":1,"items":[{"login":"octo","html_url":"https://github.com/octo"}]}""")
            .Should().ContainSingle(h => h.Url == "https://github.com/octo" && h.Title.Contains("octo"));
        IdentityExposureService.ParseCommitCount("""{"total_count":1770,"items":[]}""").Should().Be(1770);

        var profile = IdentityExposureService.ParseGitHubProfile("""
            {"login":"octo","html_url":"https://github.com/octo","name":"Octo Cat","company":"Example","location":"Somewhere","email":null,"blog":"","public_repos":12}
            """).Should().ContainSingle().Subject;
        profile.Detail.Should().Be("Octo Cat · Example · Somewhere · 12 public repositories");

        IdentityExposureService.ParseOrcid("""{"expanded-result":[{"orcid-id":"0000-0002-1825-0097","given-names":"Josiah","family-names":"Carberry","institution-name":["Brown University"]}],"num-found":1}""")
            .Should().ContainSingle(h => h.Url == "https://orcid.org/0000-0002-1825-0097" && h.Detail == "Brown University");
        IdentityExposureService.ParseOrcid("""{"expanded-result":null,"num-found":0}""").Should().BeEmpty();
    }
}
