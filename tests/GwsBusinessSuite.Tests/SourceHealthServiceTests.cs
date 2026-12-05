using System.Net;
using FluentAssertions;
using GwsBusinessSuite.Infrastructure.Services;

namespace GwsBusinessSuite.Tests;

// Threat Intelligence's source health card (04-12-26).
public sealed class SourceHealthServiceTests
{
    private sealed class Answers : HttpMessageHandler
    {
        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
        {
            var host = request.RequestUri!.Host;
            if (host.Contains("crt.sh")) throw new HttpRequestException("Connection refused");
            var status = host.Contains("greynoise") || host.Contains("gleif") ? HttpStatusCode.NotFound : HttpStatusCode.OK;
            return Task.FromResult(new HttpResponseMessage(status));
        }
    }

    [Fact]
    public async Task Check_ReportsEachSource_TreatingAKnownNotFoundAsAnAnswer()
    {
        var results = await new SourceHealthService(new HttpClient(new Answers())).CheckAsync();

        results.Should().HaveCount(SourceHealthService.Sources.Length);
        results.Single(r => r.Name == "GreyNoise Community").Up.Should().BeTrue("404 means GreyNoise hasn't seen the IP");
        results.Single(r => r.Name == "GLEIF").Should().Match<GwsBusinessSuite.Application.ThreatIntel.SourceHealth>(r => !r.Up && r.Problem == "HTTP 404");
        results.Single(r => r.Name == "crt.sh").Problem.Should().Be("Connection refused");
        results.Single(r => r.Name == "Shodan InternetDB").Up.Should().BeTrue();
    }
}
