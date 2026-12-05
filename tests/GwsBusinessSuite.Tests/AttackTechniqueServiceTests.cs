using FluentAssertions;
using GwsBusinessSuite.Infrastructure.Services;

namespace GwsBusinessSuite.Tests;

// The Toolbox's ATT&CK lookup (04-12-26); the fixture is trimmed from the live MISP galaxy cluster
// (05-12-26: an invented "mitre-attack:" kill chain had hidden that the real one matched nothing).
public sealed class AttackTechniqueServiceTests
{
    private const string Json = """
        {"values":[
          {"value":"Command and Scripting Interpreter - T1059","description":"Adversaries may abuse command interpreters. (Citation: Example) See [PowerShell](https://attack.mitre.org/techniques/T1059/001).","meta":{"external_id":"T1059","kill_chain":["attack-Linux:execution","attack-macOS:execution","attack-Windows:execution"]}},
          {"value":"PowerShell - T1059.001","description":"Adversaries may abuse PowerShell.","meta":{"external_id":"T1059.001","kill_chain":["attack-Windows:execution","attack-Linux:execution","attack-macOS:execution"]}},
          {"value":"Phishing - T1566","description":"Adversaries may send phishing messages.","meta":{"external_id":"T1566","kill_chain":["attack-Identity-Provider:initial-access","attack-Windows:initial-access"]}},
          {"value":"Old one - T1393","description":"This object is deprecated as its content has been merged.","meta":{"external_id":"T1393","kill_chain":["pre-attack:test"]}},
          {"value":"Mobile only - T1400","description":"Mobile.","meta":{"external_id":"T1400","kill_chain":["mobile-attack-Android:persistence"]}}
        ]}
        """;

    [Fact]
    public void Parse_KeepsEnterpriseTechniques_InPlainText()
    {
        var techniques = AttackTechniqueService.Parse(Json);
        techniques.Select(t => t.Id).Should().Equal("T1059", "T1059.001", "T1566");
        var first = techniques[0];
        first.Name.Should().Be("Command and Scripting Interpreter");
        first.Description.Should().Be("Adversaries may abuse command interpreters.  See PowerShell.");
        first.Tactics.Should().Equal("Execution");
        first.Platforms.Should().Equal("Linux", "macOS", "Windows");
        techniques[1].Url.Should().Be("https://attack.mitre.org/techniques/T1059/001/");
        techniques[2].Tactics.Should().Equal("Initial Access");
        techniques[2].Platforms.Should().Equal("Identity Provider", "Windows");
    }

    [Fact]
    public void Search_ByIdIncludesSubTechniques_AndByName()
    {
        var techniques = AttackTechniqueService.Parse(Json);
        AttackTechniqueService.Search(techniques, "t1059").Select(t => t.Id).Should().Equal("T1059", "T1059.001");
        AttackTechniqueService.Search(techniques, "phish").Select(t => t.Id).Should().Equal("T1566");
    }
}
