using FluentAssertions;

namespace GwsBusinessSuite.Tests;

public sealed class FederalAwardsTests
{
    [Fact]
    public void UsaSpendingRecipients_AreRead()
    {
        const string json = """{"results":[{"id":"b97d19b0-833c-8d8f-3a2c-157d04ea55ef-P","uei":"ZFN2JJXBLZT3","name":"LOCKHEED MARTIN CORP","recipient_level":"P","amount":48766013789.55},{"id":"../x","name":"Bad"}]}""";
        var recipients = GwsBusinessSuite.Infrastructure.Services.FederalAwardsService.Parse(json);
        recipients.Should().ContainSingle().Which.Should().Match<GwsBusinessSuite.Application.ThreatIntel.FederalRecipient>(r =>
            r.Name == "LOCKHEED MARTIN CORP" && r.Level == "P" && r.Amount == 48766013789.55m
            && r.Url == "https://www.usaspending.gov/recipient/b97d19b0-833c-8d8f-3a2c-157d04ea55ef-P/latest");
    }
}
