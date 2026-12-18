using System.Net;
using System.Text;
using FluentAssertions;
using GwsBusinessSuite.Application.Abstractions;
using GwsBusinessSuite.Application.Intelligence;
using GwsBusinessSuite.Application.ThreatIntel;
using GwsBusinessSuite.Domain.Entities;
using GwsBusinessSuite.Infrastructure.Data;
using GwsBusinessSuite.Infrastructure.Services;
using GwsBusinessSuite.Infrastructure.Services.Intelligence;
using Microsoft.Data.Sqlite;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Caching.Memory;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;

namespace GwsBusinessSuite.Tests;

// Phase A People Intelligence Upgrade tests (18-12-26):
//   - OSINT Toolbox (35 tools from People-Search-OSINT + official NSOPW/Companies House + Privacy-Opt-Out)
//   - Ethical safeguards (permissible purpose, minor hard-block, masked phones, audited reveal, 30-day TTL, purge)
//   - Reverse Phone Intelligence (local E.164/NANP/UK decoder, SearXNG mentions, Twilio/Abstract/Numverify parsers)
//   - Sherlock MIT catalog merge alongside WhatsMyName & Maigret
//   - Modern Social OSINT (Twint-style X Query Builder, Bluesky & X API v2 parsers)
//   - Expanded live registries (ProPublica 990, Google Fact Check, UK Companies House), passive broker index & 6-axis Risk Matrix.
public sealed class PeopleIntelligenceUpgradeTests : IAsyncDisposable
{
    private static readonly DateTimeOffset Now = new(2026, 12, 18, 16, 0, 0, TimeSpan.Zero);
    private readonly SqliteConnection _connection = new("Data Source=:memory:");
    private readonly FakeTime _time = new(Now);

    [Fact]
    public void OsintToolbox_ContainsAllCuratedToolsAndPrivacyPortals_AndBuildsSafePrefilledUrls()
    {
        PeopleOsintToolbox.Tools.Count.Should().BeGreaterThanOrEqualTo(37);
        PeopleOsintToolbox.PrivacyResources.Count.Should().BeGreaterThanOrEqualTo(15);

        // Verify key tools from The-Osint-Toolbox/People-Search-OSINT + official counterparts.
        foreach (var id in new[] { "truepeoplesearch", "fastpeoplesearch", "192com", "btphonebook", "ukphonebook",
            "numlookup", "spytox", "lullar", "socialsearcher", "peekyou", "webmii", "foller", "factcheckexplorer",
            "offendersearch", "nsopw", "ukcompanieshouse", "reversepp", "manhom", "familysearch", "classmates", "finalnotes" })
        {
            PeopleOsintToolbox.FindById(id).Should().NotBeNull($"tool '{id}' should exist in catalog");
        }

        // Verify every URL in catalog is strictly https.
        PeopleOsintToolbox.Tools.Should().OnlyContain(t => t.BaseUrl.StartsWith("https://", StringComparison.Ordinal));
        PeopleOsintToolbox.PrivacyResources.Should().OnlyContain(p => p.Url.StartsWith("https://", StringComparison.Ordinal));

        var sightings = new Dictionary<string, BrokerSighting>(StringComparer.OrdinalIgnoreCase)
        {
            ["fastpeoplesearch.com"] = new("FastPeopleSearch", "fastpeoplesearch.com", "https://www.fastpeoplesearch.com/name/jane-doe", "Jane Doe", "https://www.fastpeoplesearch.com/removal")
        };
        var launches = PeopleOsintToolbox.BuildLaunches(
            new PeopleOsintQuery(Name: "Jane Doe", Phone: "(314) 555-0199", Country: "US"),
            sightings: sightings);

        launches.First().Tool.Id.Should().Be("fastpeoplesearch", "passively indexed broker sightings sort first");
        launches.First().IsIndexedInSearch.Should().BeTrue();
        launches.First().LaunchUrl.Should().Be("https://www.fastpeoplesearch.com/314-555-0199");

        var ukLaunches = PeopleOsintToolbox.BuildLaunches(new PeopleOsintQuery(Name: "Jane Doe", Country: "GB"));
        ukLaunches.Should().Contain(l => l.Tool.Id == "192com").And.Contain(l => l.Tool.Id == "ukcompanieshouse");
        ukLaunches.Should().NotContain(l => l.Tool.Id == "truepeoplesearch", "US-only brokers filter out for GB region");
    }

    [Fact]
    public void PhoneNumberAnalyzer_DecodesUsNanp_TollFree_UkMobile_AndInternational()
    {
        var us = PhoneNumberAnalyzer.Analyze("(314) 555-0199")!;
        us.Should().NotBeNull();
        us.NormalizedE164.Should().Be("+13145550199");
        us.CountryCode.Should().Be("US");
        us.RegionOrState.Should().Be("Missouri");
        us.MaskedDisplay.Should().Be("(***) ***-0199");
        us.SearchVariants.Should().Contain("314-555-0199").And.Contain("(314) 555-0199");

        var tf = PhoneNumberAnalyzer.Analyze("1-800-555-0142")!;
        tf.IsTollFree.Should().BeTrue();
        tf.LineClass.Should().Be("Toll-Free");

        var uk = PhoneNumberAnalyzer.Analyze("07700 900123")!;
        uk.NormalizedE164.Should().Be("+447700900123");
        uk.CountryCode.Should().Be("GB");
        uk.LineClass.Should().Be("UK Mobile");

        var de = PhoneNumberAnalyzer.Analyze("+49 30 1234567")!;
        de.CountryCode.Should().Be("DE");
        de.CountryName.Should().Be("Germany");

        PhoneNumberAnalyzer.Analyze("not-a-phone").Should().BeNull();
    }

    [Fact]
    public void PhoneCarrierParsers_ParseTwilioAbstractAndNumverifyJson()
    {
        var twilio = PhoneIntelService.ParseTwilioLookup("""
            {"valid":true,"line_type_intelligence":{"carrier_name":"Verizon Wireless","type":"nonFixedVoip"},"caller_name":{"caller_name":"ACME CORP"}}
            """);
        twilio.CarrierName.Should().Be("Verizon Wireless");
        twilio.CallerName.Should().Be("ACME CORP");
        twilio.IsVoip.Should().BeTrue();
        twilio.IsValid.Should().BeTrue();

        var abs = PhoneIntelService.ParseAbstractLookup("""{"valid":true,"carrier":"AT&T","type":"mobile"}""");
        abs.CarrierName.Should().Be("AT&T");
        abs.IsVoip.Should().BeFalse();

        var numv = PhoneIntelService.ParseNumverifyLookup("""{"valid":true,"carrier":"T-Mobile USA","line_type":"mobile"}""");
        numv.CarrierName.Should().Be("T-Mobile USA");
    }

    [Fact]
    public async Task PhoneIntelService_SeparatesPublicAndSpamMentions_DropsBrokers_AndLogsMasked()
    {
        var factory = await FactoryAsync();
        var ledger = new IntelLedgerService(factory, _time);
        var fakeWeb = new FakeWebSearch([
            new("Acme Support Contact", "https://acme.example.com/contact", "Reach our desk at (314) 555-0199."),
            new("314-555-0199 Spam Caller", "https://800notes.com/Phone.aspx/1-314-555-0199", "Reported robocall scam."),
            new("Jane Doe on Whitepages", "https://www.whitepages.com/phone/1-314-555-0199", "Broker page should not appear in public mentions"),
        ]);
        var svc = new PhoneIntelService(new HttpClient(new StubHandler()), factory, Options.Create(new PeopleRecordsOptions()),
            _time, NullLogger<PhoneIntelService>.Instance, fakeWeb, ledger);

        var result = await svc.LookupAsync(new PhoneLookupRequest("(314) 555-0199", "Checking an inbound vendor callback number",
            PeoplePermissiblePurposes.IncidentTriage), "grant");

        result.PublicMentions.Should().ContainSingle(m => m.Host == "acme.example.com");
        result.SpamMentions.Should().ContainSingle(m => m.Host == "800notes.com");
        result.DirectoryPivots.Should().Contain(p => p.Tool.Id == "numlookup");

        await using var db = await factory.CreateDbContextAsync();
        var log = await db.IntelSearchLogs.SingleAsync();
        log.Query.Should().Contain("(***) ***-0199").And.NotContain("314-555-0199");
        (await ledger.VerifyAsync("grant")).Intact.Should().BeTrue();
    }

    [Fact]
    public async Task PeopleOsintService_EnforcesOwnerPrivacy_MinorBlock_AuditedReveal_AndPurge()
    {
        var factory = await FactoryAsync();
        var ledger = new IntelLedgerService(factory, _time);
        var graph = new IntelGraphService(factory, _time, ledger: ledger);
        var svc = new PeopleOsintService(factory, graph, _time, ledger);

        // Opt-out tracking is strictly owner-private.
        var optOut = await svc.UpsertOptOutAsync("grant", new BrokerOptOutUpdate("Jane Doe", "fastpeoplesearch.com", "FastPeopleSearch", IntelBrokerOptOutStatus.Requested));
        optOut.RequestedAt.Should().Be(Now);
        (await svc.ListOptOutsAsync("grant", "Jane Doe")).Should().ContainSingle();
        (await svc.ListOptOutsAsync("other-user", "Jane Doe")).Should().BeEmpty();

        // Minors (<18) are hard-blocked.
        var minorAct = () => svc.RecordVerifiedLeadAsync("grant", new VerifiedLeadRequest(
            "Young Person", VerifiedLeadKinds.Phone, "(314) 555-0199", "truepeoplesearch",
            PeoplePermissiblePurposes.PrivacyAudit, KnownBirthYear: 2012));
        await minorAct.Should().ThrowAsync<InvalidOperationException>().WithMessage("*under 18*");

        // Verified lead stores masked display & Admiralty E5 for broker sources.
        var lead = await svc.RecordVerifiedLeadAsync("grant", new VerifiedLeadRequest(
            "Jane Doe", VerifiedLeadKinds.Phone, "(314) 555-0199", "truepeoplesearch",
            PeoplePermissiblePurposes.PrivacyAudit, KnownBirthYear: 1988));
        lead.MaskedDisplay.Should().Be("(***) ***-0199");
        lead.Grade.Should().StartWith("E");

        // Audited click-to-reveal returns full number to owner only and writes ContactReveal entry to proof ledger.
        await using var db = await factory.CreateDbContextAsync();
        var fact = await db.IntelFacts.SingleAsync(f => f.Relation == "contact_phone");
        (await svc.RevealContactAsync("other-user", fact.Id)).Should().BeNull();
        var revealed = await svc.RevealContactAsync("grant", fact.Id);
        revealed.Should().NotBeNull();
        revealed!.Value.Should().Be("+1 (314) 555-0199");
        var entries = await ledger.ListAsync("grant");
        entries.Should().Contain(e => e.Kind == IntelLedgerKinds.ContactReveal && !e.Summary.Contains("314"));
        (await ledger.VerifyAsync("grant")).Intact.Should().BeTrue();

        // Purge removes private contacts & opt-outs for that subject.
        var purged = await svc.PurgePrivateContactsAsync("grant", "Jane Doe");
        purged.FactsRemoved.Should().Be(1);
        purged.ReadsRemoved.Should().Be(1);
        purged.OptOutsRemoved.Should().Be(1);
        (await svc.ListOptOutsAsync("grant", "Jane Doe")).Should().BeEmpty();
    }

    [Fact]
    public async Task Retention_PurgesPrivateContactLeadsAt30Days_WhileKeepingPublicRecords()
    {
        var factory = await FactoryAsync();
        var graph = new IntelGraphService(factory, _time);

        await graph.RecordAsync("grant", new IntelReadInput(PeopleSourceNames.OsintLead, null, "{}", Now.AddDays(-45)),
            [new IntelEntityInput("p", IntelEntityKinds.Person, "Jane Doe", IdentityKey: "osint-lead:doe jane")],
            [new IntelFactInput("p", "contact_phone", Value: "+1 (314) 555-0199", Confidence: 0.15)]);
        await graph.RecordAsync("grant", new IntelReadInput(PeopleSourceNames.Wikidata, null, "{}", Now.AddDays(-45)),
            [new IntelEntityInput("p", IntelEntityKinds.Person, "Jane Doe", IdentityKey: "wikidata:Q999")],
            [new IntelFactInput("p", "role", Value: "Public figure")]);

        var retention = new PeopleRetentionService(factory, _time, NullLogger<PeopleRetentionService>.Instance);
        var removed = await retention.RunAsync();

        removed.Should().Be(1);
        await using var db = await factory.CreateDbContextAsync();
        (await db.IntelReads.Select(r => r.Source).ToListAsync()).Should().Equal(PeopleSourceNames.Wikidata);
    }

    [Fact]
    public void SherlockCatalog_ParsesStatusAndMessageSites_SkipsNsfwAndHeaders_AndMergesCleanly()
    {
        const string json = """
            {
              "$schema": "https://example.org/schema.json",
              "Codeberg": {"errorType": "status_code", "url": "https://codeberg.org/{}", "regexCheck": "^[a-zA-Z0-9_-]+$"},
              "DevTo": {"errorType": "message", "errorMsg": ["Page not found", "404"], "url": "https://dev.to/{}"},
              "AdultSite": {"errorType": "status_code", "isNSFW": true, "url": "https://nsfw.example/{}"},
              "SpoofSite": {"errorType": "status_code", "headers": {"User-Agent": "Chrome"}, "url": "https://spoof.example/{}"}
            }
            """;

        var sherlock = IdentityExposureService.ParseSherlock(json);
        sherlock.Select(s => s.Name).Should().Equal("Codeberg", "DevTo");

        var devTo = sherlock.Single(s => s.Name == "DevTo");
        IdentityExposureService.Judge(devTo, 200, "<html>Welcome to profile</html>").Should().BeTrue();
        IdentityExposureService.Judge(devTo, 200, "<html>Page not found</html>").Should().BeFalse();
        IdentityExposureService.Judge(devTo, 404, "").Should().BeFalse();

        var existing = new List<IdentityExposureService.WmnSite>
        {
            new("DevTo-WMN", "https://dev.to/{account}", "https://dev.to/{account}", 200, "profile", 404, null, "coding", Catalog: "WhatsMyName")
        };
        var merged = IdentityExposureService.MergeSites(existing, sherlock, 250);
        merged.Select(s => s.Name).Should().Equal(["DevTo-WMN", "Codeberg"], "duplicate hosts from Sherlock are skipped while unique hosts are merged");
    }

    [Fact]
    public void SocialOsint_BuildsTwintStyleXQuery_AndParsesBlueskyAndXApi()
    {
        var req = new SocialOsintRequest("Jane Doe", "Investigating public statements", "janedoe", "Chicago",
            new DateOnly(2025, 1, 1), new DateOnly(2026, 12, 18), OnlyLinks: true, OnlyMedia: true, ExcludeReplies: true, ExcludeWords: "crypto spam");

        var xQuery = SocialOsintQueryBuilder.BuildXQuery(req);
        xQuery.Should().Be("\"Jane Doe\" from:janedoe near:\"Chicago\" within:25mi since:2025-01-01 until:2026-12-18 filter:links filter:media -filter:replies -crypto -spam");
        SocialOsintQueryBuilder.BuildPlatformLaunches(req).Should().Contain(l => l.Platform == "X / Twitter" && l.LaunchUrl.StartsWith("https://x.com/search?q=", StringComparison.Ordinal));

        var actors = SocialOsintService.ParseBlueskyActors("""
            {"actors":[{"handle":"janedoe.bsky.social","displayName":"Jane Doe","description":"Builder. Call 314-555-0199"}]}
            """);
        actors.Should().ContainSingle();
        actors[0].Bio.Should().Contain("[phone removed]").And.NotContain("555-0199");

        var posts = SocialOsintService.ParseBlueskyPosts("""
            {"posts":[{"uri":"at://did:plc:123/app.bsky.feed.post/abc99","author":{"handle":"janedoe.bsky.social","displayName":"Jane Doe"},
              "record":{"text":"Shipping OSINT updates","createdAt":"2026-12-18T12:00:00Z"},"likeCount":14,"repostCount":3}]}
            """);
        posts.Should().ContainSingle();
        posts[0].Url.Should().Be("https://bsky.app/profile/janedoe.bsky.social/post/abc99");

        var tweets = SocialOsintService.ParseXApiTweets("""
            {"data":[{"id":"12345","author_id":"u1","text":"Public note","created_at":"2026-12-18T12:00:00Z","public_metrics":{"like_count":7,"retweet_count":2}}],
             "includes":{"users":[{"id":"u1","username":"janedoe","name":"Jane Doe"}]}}
            """);
        tweets.Should().ContainSingle();
        tweets[0].Url.Should().Be("https://x.com/janedoe/status/12345");
    }

    [Fact]
    public void ExpandedRegistries_PassiveBrokerSightings_AndRiskMatrix_WorkDeterministically()
    {
        IReadOnlyList<OllamaWebSearchResult> webResults =
        [
            new("Jane Doe - FastPeopleSearch", "https://www.fastpeoplesearch.com/name/jane-doe", "Jane Doe in St. Louis"),
            new("Jane Doe Mugshot", "https://arrests.org/jane-doe", "Jane Doe mugshot excluded"),
            new("Jane Doe Blog", "https://janedoe.dev/", "Jane Doe software engineer"),
        ];
        var sightings = PeopleSearchService.ExtractBrokerSightings(webResults, "Jane Doe");
        sightings.Should().ContainSingle(s => s.Domain == "fastpeoplesearch.com", "mugshot sites and non-brokers are excluded");

        var nonprofits = PeopleSearchService.ParseProPublica990("""
            {"organizations":[{"ein":123456789,"name":"JANE DOE FAMILY FOUNDATION","city":"SAINT LOUIS","state":"MO","ntee_code":"T20"}]}
            """, "Jane Doe");
        nonprofits.Should().ContainSingle(h => h.Organisation == "Jane Doe Family Foundation" && h.Detail!.Contains("EIN 123456789"));

        var factChecks = PeopleSearchService.ParseFactCheck("""
            {"claims":[{"text":"Claim about Jane Doe","claimant":"Social post","claimReview":[{"textualRating":"False","url":"https://snopes.com/fact-check/x","publisher":{"name":"Snopes"},"reviewDate":"2026-11-01T00:00:00Z"}]}]}
            """, "Jane Doe");
        factChecks.Should().ContainSingle(h => h.Detail!.Contains("Rating: False"));

        var uk = PeopleSearchService.ParseUkCompaniesHouse("""
            {"items":[{"title":"DOE, Jane","date_of_birth":{"year":1982},"appointment_count":3,"description":"Total number of appointments 3","links":{"self":"/officers/abc123/appointments"}}]}
            """);
        uk.Should().ContainSingle(h => h.Name == "Jane Doe" && h.BirthYear == 1982 && h.Country == "GB");

        var records = new List<PersonRecord>
        {
            new(Guid.NewGuid(), PeopleSourceNames.Sanctions, "Jane Doe", "Sanctioned", "OFAC SDN", "RU", 1980, "https://ofac.treasury.gov", "SDN", null, "ofac:1", Guid.NewGuid(), "sha1"),
            new(Guid.NewGuid(), PeopleSourceNames.OffshoreLeaks, "Jane Doe", "Director", "Shell Holdings", "VG", 1980, "https://offshoreleaks.icij.org", "Panama Papers", null, "icij:1", Guid.NewGuid(), "sha2"),
        };
        var secondDegree = new List<SecondDegreeExposure>
        {
            new("Shell Holdings", "Linked via ICIJ Offshore Leaks", PeopleSourceNames.Sanctions, "SHELL HOLDINGS LTD", "OFAC SDN", "https://ofac.treasury.gov")
        };
        var risk = PersonRiskMatrix.Evaluate(records, secondDegree, sightings);
        risk.Axes.Should().HaveCount(6);
        risk.OverallTier.Should().Be("Critical");
        risk.CompositeScore.Should().BeGreaterThanOrEqualTo(35);
    }

    private async Task<IDbContextFactory<ApplicationDbContext>> FactoryAsync()
    {
        await _connection.OpenAsync();
        var options = new DbContextOptionsBuilder<ApplicationDbContext>().UseSqlite(_connection).Options;
        await using (var db = new ApplicationDbContext(options)) await db.Database.EnsureCreatedAsync();
        return new PooledSqliteFactory(options);
    }

    public ValueTask DisposeAsync() => _connection.DisposeAsync();

    private sealed class PooledSqliteFactory(DbContextOptions<ApplicationDbContext> options) : IDbContextFactory<ApplicationDbContext>
    {
        public ApplicationDbContext CreateDbContext() => new(options);
        public Task<ApplicationDbContext> CreateDbContextAsync(CancellationToken cancellationToken = default) => Task.FromResult(new ApplicationDbContext(options));
    }

    private sealed class FakeTime(DateTimeOffset now) : TimeProvider
    {
        public override DateTimeOffset GetUtcNow() => now;
    }

    private sealed class FakeWebSearch(IReadOnlyList<OllamaWebSearchResult> results) : IOllamaWebSearchService
    {
        public bool IsConfigured => true;
        public Task<IReadOnlyList<OllamaWebSearchResult>> SearchAsync(string query, int? maxResults = null, CancellationToken ct = default) =>
            Task.FromResult(results);
        public Task<OllamaWebSearchResult> FetchAsync(string url, CancellationToken ct = default) =>
            Task.FromResult(new OllamaWebSearchResult(string.Empty, url, string.Empty));
    }

    private sealed class StubHandler : HttpMessageHandler
    {
        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken) =>
            Task.FromResult(new HttpResponseMessage(HttpStatusCode.OK) { Content = new StringContent("{}", Encoding.UTF8, "application/json") });
    }
}
