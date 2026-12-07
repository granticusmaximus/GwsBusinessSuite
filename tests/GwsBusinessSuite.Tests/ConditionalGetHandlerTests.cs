using System.Net;
using FluentAssertions;
using GwsBusinessSuite.Infrastructure.Services;

namespace GwsBusinessSuite.Tests;

public sealed class ConditionalGetHandlerTests
{
    private sealed class Site : HttpMessageHandler
    {
        public int Full { get; private set; }
        public int NotModified { get; private set; }
        public string Body { get; set; } = "<rss>one</rss>";
        public string ETag { get; set; } = "\"v1\"";

        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
        {
            if (request.Headers.IfNoneMatch.Any(t => t.Tag == ETag))
            {
                NotModified++;
                return Task.FromResult(new HttpResponseMessage(HttpStatusCode.NotModified));
            }
            Full++;
            var response = new HttpResponseMessage(HttpStatusCode.OK) { Content = new StringContent(Body, System.Text.Encoding.UTF8, "application/rss+xml") };
            response.Headers.ETag = new System.Net.Http.Headers.EntityTagHeaderValue(ETag);
            return Task.FromResult(response);
        }
    }

    [Fact]
    public async Task AnUnchangedPage_IsAskedConditionally_AndTheCallerStillGetsItsBody()
    {
        var site = new Site();
        using var client = new HttpClient(new ConditionalGetHandler(new ConditionalGetCache()) { InnerHandler = site });

        (await client.GetStringAsync("https://example.gov/feed")).Should().Be("<rss>one</rss>");
        (await client.GetStringAsync("https://example.gov/feed")).Should().Be("<rss>one</rss>", "a 304 is handed back as the remembered page");
        site.Full.Should().Be(1);
        site.NotModified.Should().Be(1);

        site.Body = "<rss>two</rss>";
        site.ETag = "\"v2\"";
        (await client.GetStringAsync("https://example.gov/feed")).Should().Be("<rss>two</rss>", "a changed page is read in full");
        site.Full.Should().Be(2);
    }

    [Fact]
    public async Task PagesWithoutValidators_AreNotKept()
    {
        var site = new Site { ETag = "\"v1\"" };
        using var client = new HttpClient(new ConditionalGetHandler(new ConditionalGetCache()) { InnerHandler = site });
        using var request = new HttpRequestMessage(HttpMethod.Post, "https://example.gov/feed");
        (await client.SendAsync(request)).StatusCode.Should().Be(HttpStatusCode.OK);
        await client.GetStringAsync("https://example.gov/feed");
        site.NotModified.Should().Be(0, "a POST isn't cached, and the first GET has nothing to compare with");
    }
}
