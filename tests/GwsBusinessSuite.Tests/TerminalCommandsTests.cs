using FluentAssertions;
using GwsBusinessSuite.Application.ThreatIntel;

namespace GwsBusinessSuite.Tests;

public sealed class TerminalCommandsTests
{
    [Fact]
    public void For_ADomain_BuildsThePassiveLookups()
    {
        var commands = TerminalCommands.For(" Example.COM. ");
        commands.Select(c => c.Label).Should().Equal("DNS records", "Registration (RDAP)", "HTTP headers", "TLS certificate", "Route (mtr)");
        commands.Should().OnlyContain(c => c.Text.Contains("example.com"));
    }

    [Fact]
    public void For_AnIp_SkipsTheWebChecks() =>
        TerminalCommands.For("8.8.8.8").Select(c => c.Text).Should().Contain("dig +noall +answer -x 8.8.8.8").And.Contain(t => t.Contains("rdap.org/ip/8.8.8.8"));

    [Theory]
    [InlineData("example.com; rm -rf /")]
    [InlineData("$(whoami).example.com")]
    [InlineData("example.com && curl evil")]
    [InlineData("443")]
    [InlineData("")]
    public void For_AnythingButAPlainHostOrIp_GivesNoCommands(string target) => TerminalCommands.For(target).Should().BeEmpty();
}
