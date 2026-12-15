using FluentAssertions;
using GwsBusinessSuite.Application.Abstractions;
using GwsBusinessSuite.Infrastructure.Services.Intelligence;

namespace GwsBusinessSuite.Tests;

// People search over records about anyone (15-12-26): FEC donors, CourtListener, ORCID, GitHub and
// web mentions. Shapes are the live ones (FEC, ORCID, GitHub probed 15-12-26; CourtListener v4 docs).
public sealed class PeopleRecordsSourcesTests
{
    [Fact]
    public void Fec_GroupsGiftsPerDonor_AndNeverReadsStreetOrZip()
    {
        const string json = """
            {"results":[
              {"entity_type":"IND","contributor_name":"WATSON, GRANT","contributor_city":"SAINT PETERS","contributor_state":"MO",
               "contributor_street_1":"1 MAIN ST","contributor_zip":"633760000","contributor_employer":"EVERNORTH",
               "contributor_occupation":"BUSINESS ANALYST","contribution_receipt_amount":21.07,"contribution_receipt_date":"2024-12-30",
               "committee":{"name":"WINRED"}},
              {"entity_type":"IND","contributor_name":"WATSON, GRANT","contributor_city":"SAINT PETERS","contributor_state":"MO",
               "contributor_employer":"EVERNORTH","contributor_occupation":"BUSINESS ANALYST","contribution_receipt_amount":50,
               "contribution_receipt_date":"2024-10-01T00:00:00","committee":{"name":"WINRED"}},
              {"entity_type":"ORG","contributor_name":"WATSON GRANT LLC","contribution_receipt_amount":500}
            ]}
            """;

        var hits = PeopleSearchService.ParseFec(json);

        var donor = hits.Should().ContainSingle().Subject;
        donor.Name.Should().Be("Grant Watson");
        donor.Organisation.Should().Be("Evernorth");
        donor.Country.Should().Be("US");
        donor.Detail.Should().Contain("Business Analyst").And.Contain("Saint Peters, MO").And.Contain("2 contributions")
            .And.Contain("$21.07 to Winred on 30-12-24");
        donor.Detail.Should().NotContain("MAIN ST").And.NotContain("63376");
        donor.Url.Should().StartWith("https://www.fec.gov/data/receipts/individual-contributions/").And.NotContain("api_key");
        donor.Date.Should().Be(new DateTimeOffset(2024, 12, 30, 0, 0, 0, TimeSpan.Zero));
    }

    [Theory]
    [InlineData("WATSON, GRANT A", "Grant A Watson")]
    [InlineData("WATSON, GRANT MR.", "Grant Watson")]
    [InlineData("GRANT WATSON", "Grant Watson")]
    public void FecName_ReadsLastCommaFirst(string raw, string expected) =>
        PeopleSearchService.FecName(raw).Should().Be(expected);

    [Fact]
    public void CourtListener_OneRecordPerOpinion_NamedAsAsked()
    {
        const string json = """
            {"count":1,"results":[{"caseName":"Smith v. Acme Corp","court":"Court of Appeals for the Eighth Circuit",
              "dateFiled":"2021-05-04","docketNumber":"20-1234","absolute_url":"/opinion/123/smith-v-acme-corp/"},
              {"caseName":"","absolute_url":"/opinion/9/"},
              {"caseName":"Watson v. Emard","dateFiled":"2011-12-28","docketNumber":"No. 41367-1-II","absolute_url":"/opinion/7/watson-v-emard/"}]}
            """;

        var hits = PeopleSearchService.ParseCourtListener(json, "Grant Watson");
        hits.Should().HaveCount(2);
        hits[1].Detail.Should().Be("Watson v. Emard (No. 41367-1-II), filed 28-12-11", "a docket number that already says No. isn't doubled");
        var hit = hits[0];
        hit.Name.Should().Be("Grant Watson");
        hit.Url.Should().Be("https://www.courtlistener.com/opinion/123/smith-v-acme-corp/");
        hit.Organisation.Should().Be("Court of Appeals for the Eighth Circuit");
        hit.Detail.Should().Be("Smith v. Acme Corp (No. 20-1234), filed 04-05-21");
    }

    [Fact]
    public void Orcid_ReadsNameInstitutionAndId()
    {
        const string json = """
            {"expanded-result":[{"orcid-id":"0000-0002-6839-9746","given-names":"Grant","family-names":"Watson","credit-name":"G. Watson",
              "institution-name":["University of Missouri","Washington University"]},
              {"orcid-id":"not-an-id","given-names":"X","family-names":"Y"}]}
            """;

        var hit = PeopleSearchService.ParseOrcidPeople(json).Should().ContainSingle().Subject;
        hit.Name.Should().Be("Grant Watson");
        hit.Organisation.Should().Be("University of Missouri");
        hit.Url.Should().Be("https://orcid.org/0000-0002-6839-9746");
        hit.Detail.Should().Contain("publishes as G. Watson").And.Contain("also Washington University");
    }

    [Fact]
    public void GitHub_ReadsNameCompanyAndBio_NeverLocationOrEmail()
    {
        PeopleSearchService.GitHubLogins("""{"items":[{"login":"granticusmaximus","type":"User"},{"login":"some-org","type":"Organization"}]}""")
            .Should().Equal("granticusmaximus");

        const string profile = """
            {"login":"granticusmaximus","html_url":"https://github.com/granticusmaximus","name":"Grant Watson","company":"@gwsapp",
             "bio":"Builder. Call 555-123-4567","location":"Saint Peters, MO","email":"g@example.com","blog":"https://example.com",
             "public_repos":42,"created_at":"2015-11-05T00:00:00Z"}
            """;
        var hit = PeopleSearchService.ParseGitHubPerson(profile).Should().ContainSingle().Subject;
        hit.Name.Should().Be("Grant Watson");
        hit.Organisation.Should().Be("gwsapp");
        hit.Detail.Should().Contain("@granticusmaximus").And.Contain("42 public repositories").And.Contain("since 2015")
            .And.Contain("[phone removed]").And.NotContain("555-123-4567").And.NotContain("Saint Peters").And.NotContain("g@example.com");
    }

    [Fact]
    public void WebMentions_KeepPagesNamingThePerson_DropBrokers_AndBlankPhones()
    {
        IReadOnlyList<OllamaWebSearchResult> results =
        [
            new("Grant Watson - Portfolio", "https://grantwatson.dev/portfolio", "Grant Watson builds software. Phone (314) 555-0199."),
            new("Grant Watson in Saint Peters, MO - Whitepages", "https://www.whitepages.com/name/Grant-Watson", "Grant Watson age 38"),
            new("Grant Watson profile", "https://people.spokeo.com/Grant-Watson", "Grant Watson"),
            new("Watson Grantham estate", "https://example.org/estate", "Mr Watson of Grantham"),
            new("Not a web page", "ftp://example.org/grant-watson", "Grant Watson"),
        ];

        var hit = PeopleSearchService.ParseWebMentions(results, "Grant Watson").Should().ContainSingle().Subject;
        hit.Url.Should().Be("https://grantwatson.dev/portfolio");
        hit.Organisation.Should().Be("grantwatson.dev");
        hit.Detail.Should().Contain("[phone removed]").And.NotContain("555-0199");
    }

    [Theory]
    [InlineData("whitepages.com", true)]
    [InlineData("people.spokeo.com", true)]
    [InlineData("notwhitepages.com", false)]
    [InlineData("github.com", false)]
    public void BrokerSites_AreRecognisedWithSubdomains(string host, bool broker) =>
        PeopleSearchService.IsBrokerSite(host).Should().Be(broker);

    [Theory]
    [InlineData("Call (314) 555-0199 now")]
    [InlineData("Call 314.555.0199 now")]
    [InlineData("Call +1 314 555 0199 now")]
    public void Phones_AreBlanked(string text) =>
        PeopleSearchService.RedactPhones(text).Should().Be("Call [phone removed] now");

    [Fact]
    public void Dates_AndYears_AreNotTakenForPhones() =>
        PeopleSearchService.RedactPhones("Filed 2024-12-30, active 2019 to 2024").Should().Be("Filed 2024-12-30, active 2019 to 2024");
}
