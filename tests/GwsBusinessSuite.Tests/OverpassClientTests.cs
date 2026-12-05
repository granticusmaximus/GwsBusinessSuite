using System.Net;
using FluentAssertions;
using GwsBusinessSuite.Application.Overwatch;

namespace GwsBusinessSuite.Tests;

// 04-12-26: overpass-api.de answered 502 and timed out, and two mirrors answered 200 with an HTML
// "runtime error" page, so Overwatch's mapped CCTV came back empty. Each server is tried in turn.
public sealed class OverpassClientTests
{
    private sealed class Servers : HttpMessageHandler
    {
        public List<string> Asked { get; } = [];
        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
        {
            var url = request.RequestUri!.ToString();
            Asked.Add(url);
            var (status, body) = url.Contains("overpass-api.de") ? (HttpStatusCode.BadGateway, "<html>502</html>")
                : url.Contains("mail.ru") ? (HttpStatusCode.OK, "<?xml version=\"1.0\"?><html><p>runtime error: open64</p></html>")
                : (HttpStatusCode.OK, """{"elements":[{"type":"node","id":1}]}""");
            return Task.FromResult(new HttpResponseMessage(status) { Content = new StringContent(body) });
        }
    }

    [Fact]
    public async Task Query_SkipsFailingAndHtmlAnsweringServers_AndRemembersTheOneThatWorked()
    {
        var servers = new Servers();
        using var http = new HttpClient(servers);

        var json = await OverpassClient.QueryAsync(http, "[out:json];node(1);out;", TimeSpan.FromSeconds(5), CancellationToken.None);

        json.Should().Contain("\"elements\"");
        servers.Asked.Should().HaveCountGreaterThanOrEqualTo(1);
        var asked = servers.Asked.Count;
        await OverpassClient.QueryAsync(http, "[out:json];node(1);out;", TimeSpan.FromSeconds(5), CancellationToken.None);
        servers.Asked.Count.Should().Be(asked + 1, "the server that answered last time is asked first");
    }

    [Theory]
    [InlineData("""{"elements":[],"remark":"runtime error: Query timed out in \"query\" at line 1 after 26 seconds."}""", true)]
    [InlineData("""{"elements":[{"type":"node"}]}""", false)]
    [InlineData("""{"elements":[],"remark":"Note: results are limited"}""", false)]
    public void ReportsError_CatchesAnErrorRemark(string body, bool expected) => OverpassClient.ReportsError(body).Should().Be(expected);

    [Theory]
    [InlineData("  {\"elements\":[]}", true)]
    [InlineData("<?xml version=\"1.0\"?><html/>", false)]
    [InlineData("", false)]
    public void IsJson_AcceptsOnlyAJsonObject(string body, bool expected) => OverpassClient.IsJson(body).Should().Be(expected);
}
