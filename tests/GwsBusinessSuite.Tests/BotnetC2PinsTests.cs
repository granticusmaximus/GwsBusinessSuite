using FluentAssertions;
using GwsBusinessSuite.Application.Hazards;
using GwsBusinessSuite.Application.ThreatIntel;
using GwsBusinessSuite.Infrastructure.Services;

namespace GwsBusinessSuite.Tests;

// Overwatch's botnet C2 layer (04-12-26): one pin per hosting country.
public sealed class BotnetC2PinsTests
{
    private static BotnetC2Server Server(string ip, string country, bool online, string malware = "QakBot") =>
        new(ip, 443, online, malware, country, "EXAMPLE-AS", DateTimeOffset.UtcNow.AddDays(-3), null);

    [Fact]
    public void Pins_GroupByCountry_WithFamiliesAndDefangedServers()
    {
        var pins = BotnetC2Pins.Pins(
        [
            Server("45.133.1.20", "DE", true, "Emotet"), Server("45.133.1.21", "de", false, "Emotet"), Server("45.133.1.22", "DE", true),
            Server("198.51.100.7", "US", false),
            Server("192.0.2.1", "ZZ", true),
            new BotnetC2Server("192.0.2.2", 80, true, "Dridex", null, null, null, null),
        ], WorldNewsPlaces.Instance);

        pins.Should().HaveCount(2, "an unknown or missing country can't be placed");
        var germany = pins.Single(p => p.Id == "c2-DE");
        germany.Kind.Should().Be(HazardKinds.C2);
        germany.Title.Should().EndWith(": 3 botnet C2 servers");
        germany.Severity.Should().Be("moderate");
        germany.Detail.Should().StartWith("2 online. Malware: Emotet ×2, QakBot.").And.Contain("45[.]133[.]1[.]20:443");
        pins.Single(p => p.Id == "c2-US").Severity.Should().Be("minor");
    }
}
