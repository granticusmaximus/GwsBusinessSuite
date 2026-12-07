using FluentAssertions;

namespace GwsBusinessSuite.Tests;

public sealed class SslBlacklistTests
{
    [Fact]
    public async Task TheSslBlacklist_IsRead()
    {
        const string csv = "# abuse.ch SSLBL\n# Listingdate,SHA1,Listingreason\n2026-12-02 10:33:06,50651A66977ae38a8f2c99440d2d80d11f691eb4,PureRAT C&C\nbad,line\n";
        var certificates = await GwsBusinessSuite.Infrastructure.Services.MalwareFeedService.ParseSslBlacklistAsync(
            new MemoryStream(System.Text.Encoding.UTF8.GetBytes(csv)), CancellationToken.None);
        certificates.Should().ContainSingle().Which.Should().Match<GwsBusinessSuite.Infrastructure.Services.MalwareFeedService.BlacklistedCertificate>(c =>
            c.Sha1 == "50651a66977ae38a8f2c99440d2d80d11f691eb4" && c.Reason == "PureRAT C&C" && c.ListedAt != null);
    }
}
