using System.Net;
using FluentAssertions;
using GwsBusinessSuite.Application.Intelligence;
using GwsBusinessSuite.Infrastructure.Services;
using Microsoft.Extensions.Caching.Memory;
using Microsoft.Extensions.Logging.Abstractions;

namespace GwsBusinessSuite.Tests;

// Overwatch's People layers came up empty (12-12-26): Canada's list never answered the server, so every
// load waited out the timeout, and Switzerland's file was thrown away when it carried a DOCTYPE.
public sealed class SanctionsLoadingTests
{
    [Fact]
    public async Task AListWhoseServerCantBeReached_IsLeftOutUntilLater_NotTriedOnEveryLoad()
    {
        var handler = new Unreachable();
        var service = new SanctionsService(new HttpClient(handler), new MemoryCache(new MemoryCacheOptions()), NullLogger<SanctionsService>.Instance);

        (await service.SearchAsync("Ivan Petrov")).Should().BeEmpty();
        var first = handler.Calls;
        first.Should().BeGreaterThan(0);

        (await service.SearchAsync("Ivan Petrov")).Should().BeEmpty();
        handler.Calls.Should().Be(first, "every list that couldn't be reached waits 12 hours before it's tried again");
    }

    [Fact]
    public void ReadSwiss_ReadsAFileThatStartsWithADoctype_WithoutFetchingAnything()
    {
        const string xml = """
            <?xml version="1.0" encoding="UTF-8"?>
            <!DOCTYPE swiss-sanctions-list SYSTEM "http://example.invalid/never-fetched.dtd">
            <swiss-sanctions-list>
              <sanctions-program><program-key lang="eng">Ukraine</program-key><sanctions-set ssid="7">Annex 8</sanctions-set></sanctions-program>
              <target ssid="101"><sanctions-set-id>7</sanctions-set-id><modification modification-type="listed" enactment-date="2022-03-01"/>
                <individual><identity><name><name-part name-part-type="given-name" order="1"><value>Ivan</value></name-part><name-part name-part-type="family-name" order="2"><value>Petrov</value></name-part></name></identity></individual>
              </target>
            </swiss-sanctions-list>
            """;

        SanctionsService.ReadSwiss(new StringReader(xml)).Entries.Should().ContainSingle()
            .Which.Name.Should().Be("Ivan Petrov");
    }

    [Fact]
    public void EmptyPeopleLayers_SayWhatWouldFillThem_AndSanctionsSaysItIsReading()
    {
        var reasons = PeopleCountryLayers.All.Select(l => PeopleCountryLayers.EmptyReason(l.Key)).ToList();
        reasons.Should().OnlyHaveUniqueItems().And.NotContain("NOTHING TO SHOW YET");
        PeopleCountryLayers.EmptyReason(PeopleCountryLayers.Footprint).Should().Contain("PUBLIC RECORDS");
        PeopleCountryLayers.LoadingText(PeopleCountryLayers.Find(PeopleCountryLayers.Sanctions)!).Should().Contain("READING THE SANCTIONS LISTS");
        PeopleCountryLayers.LoadingText(PeopleCountryLayers.Find(PeopleCountryLayers.News)!).Should().EndWith("LOADING…");
    }

    private sealed class Unreachable : HttpMessageHandler
    {
        private int _calls;
        public int Calls => _calls;

        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
        {
            Interlocked.Increment(ref _calls);
            throw new HttpRequestException("no route", new System.Net.Sockets.SocketException((int)System.Net.Sockets.SocketError.HostUnreachable), HttpStatusCode.ServiceUnavailable);
        }
    }
}
