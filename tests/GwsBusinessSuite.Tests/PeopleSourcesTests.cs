using DocumentFormat.OpenXml;
using DocumentFormat.OpenXml.Packaging;
using DocumentFormat.OpenXml.Spreadsheet;
using FluentAssertions;
using GwsBusinessSuite.Application.Intelligence;
using GwsBusinessSuite.Infrastructure.Services;
using GwsBusinessSuite.Infrastructure.Services.Intelligence;

namespace GwsBusinessSuite.Tests;

// People search unit A: the UN, Canadian and Swiss sanctions lists, FBI wanted posters, Wikidata
// offices and employers, OpenAlex, UK Parliament and the US Congress.
public sealed class PeopleSourcesTests
{
    [Fact]
    public void ReadUn_TakesPeopleEntitiesAndAliases()
    {
        const string xml = """
            <CONSOLIDATED_LIST>
              <INDIVIDUALS>
                <INDIVIDUAL>
                  <FIRST_NAME>ALI</FIRST_NAME><SECOND_NAME>HASSAN</SECOND_NAME>
                  <UN_LIST_TYPE>DPRK</UN_LIST_TYPE><REFERENCE_NUMBER>KPi.001</REFERENCE_NUMBER>
                  <INDIVIDUAL_ALIAS><ALIAS_NAME>Ali Hasan</ALIAS_NAME></INDIVIDUAL_ALIAS>
                  <INDIVIDUAL_ALIAS><ALIAS_NAME></ALIAS_NAME></INDIVIDUAL_ALIAS>
                </INDIVIDUAL>
              </INDIVIDUALS>
              <ENTITIES>
                <ENTITY><FIRST_NAME>NORTHERN TRADING CO</FIRST_NAME><UN_LIST_TYPE>DPRK</UN_LIST_TYPE><REFERENCE_NUMBER>KPe.002</REFERENCE_NUMBER></ENTITY>
              </ENTITIES>
            </CONSOLIDATED_LIST>
            """;
        var entries = SanctionsService.ReadUn(new StringReader(xml)).Entries;

        entries.Select(e => e.Name).Should().Equal("ALI HASSAN", "Ali Hasan", "NORTHERN TRADING CO");
        entries.Should().OnlyContain(e => e.List == "UN");
        entries[0].Reference.Should().Be("KPi.001");
        entries[0].Programme.Should().Be("DPRK");
    }

    [Fact]
    public void ReadSwiss_SkipsDelistedTargetsAndPutsTheFamilyNameLast()
    {
        const string xml = """
            <swiss-sanctions-list>
              <sanctions-program>
                <program-key lang="eng">Ukraine</program-key>
                <sanctions-set ssid="7">Annex 8</sanctions-set>
              </sanctions-program>
              <target ssid="101">
                <sanctions-set-id>7</sanctions-set-id>
                <modification modification-type="listed" enactment-date="2022-03-01"/>
                <individual>
                  <identity>
                    <name>
                      <name-part name-part-type="family-name" order="1"><value>Petrov</value></name-part>
                      <name-part name-part-type="given-name" order="2"><value>Ivan</value></name-part>
                    </name>
                  </identity>
                </individual>
              </target>
              <target ssid="102">
                <sanctions-set-id>7</sanctions-set-id>
                <modification modification-type="listed" enactment-date="2022-03-01"/>
                <modification modification-type="de-listed" enactment-date="2024-05-01"/>
                <individual><identity><name><name-part name-part-type="given-name" order="1"><value>Gone</value></name-part></name></identity></individual>
              </target>
            </swiss-sanctions-list>
            """;
        var entries = SanctionsService.ReadSwiss(new StringReader(xml)).Entries;

        entries.Should().ContainSingle();
        entries[0].Name.Should().Be("Ivan Petrov");
        entries[0].Programme.Should().Be("Ukraine");
        entries[0].Reference.Should().Be("SECO 101");
        entries[0].Type.Should().Be("Individual");
    }

    // The real files have no whitespace between records: each one must still be read, not every
    // other one (an XmlReader positioned by XNode.ReadFrom is already on the next record).
    [Fact]
    public void ReadUn_And_ReadSwiss_ReadRecordsThatFollowStraightOn()
    {
        var un = SanctionsService.ReadUn(new StringReader(
            "<L><INDIVIDUALS><INDIVIDUAL><FIRST_NAME>A</FIRST_NAME><SECOND_NAME>ONE</SECOND_NAME></INDIVIDUAL><INDIVIDUAL><FIRST_NAME>B</FIRST_NAME><SECOND_NAME>TWO</SECOND_NAME></INDIVIDUAL><INDIVIDUAL><FIRST_NAME>C</FIRST_NAME><SECOND_NAME>THREE</SECOND_NAME></INDIVIDUAL></INDIVIDUALS></L>")).Entries;
        un.Select(e => e.Name).Should().Equal("A ONE", "B TWO", "C THREE");

        static string Target(int id, string given) =>
            $"<target ssid=\"{id}\"><sanctions-set-id>7</sanctions-set-id><individual><identity><name><name-part name-part-type=\"given-name\" order=\"1\"><value>{given}</value></name-part></name></identity></individual><modification modification-type=\"listed\" enactment-date=\"2022-01-01\"/></target>";
        var swiss = SanctionsService.ReadSwiss(new StringReader(
            "<swiss-sanctions-list><sanctions-program><program-key lang=\"eng\">A</program-key><sanctions-set ssid=\"7\">x</sanctions-set></sanctions-program><sanctions-program><program-key lang=\"eng\">B</program-key></sanctions-program>"
            + Target(1, "First") + Target(2, "Second") + Target(3, "Third") + "</swiss-sanctions-list>")).Entries;
        swiss.Select(e => e.Name).Should().Equal("First", "Second", "Third");
        swiss.Should().OnlyContain(e => e.Programme == "A");
    }

    [Fact]
    public void ReadCanada_ReadsPeopleShipsAndAliases()
    {
        using var workbook = Workbook(
            ["Country / Programme", "Entity", "Title", "Last Name", "Given Name", "Aliases", "Ship IMO", "", "", "Item"],
            ["Russia / Regulations", "", "", "Petrov", "Ivan", "Ivan Petroff; I. Petrov", "", "", "", "12"],
            ["Iran", "Ocean Star", "", "", "", "", "9123453", "", "", "3"]);

        var entries = SanctionsService.ReadCanada(workbook).Entries;

        entries.Select(e => e.Name).Should().Equal("Ivan Petrov", "Ivan Petroff", "I. Petrov", "Ocean Star");
        entries[0].Type.Should().Be("Individual");
        entries[0].Programme.Should().Be("Russia");
        entries[0].Reference.Should().Be("Russia 12");
        entries[3].Type.Should().Be("Vessel");
        entries[3].Imo.Should().Be(9123453);
    }

    [Fact]
    public void ParseWanted_KeepsWantedPostersOnlyAndFbiLinks()
    {
        const string json = """
            {"items":[
              {"title":"JOHN QUINCY EXAMPLE","url":"https://www.fbi.gov/wanted/topten/john-example","uid":"u1",
               "subjects":["Ten Most Wanted Fugitives"],"poster_classification":"ten","publication":"2025-04-01T12:00:00"},
              {"title":"JANE MISSING","url":"https://www.fbi.gov/wanted/kidnap/jane","uid":"u2","poster_classification":"missing"},
              {"title":"VICTIM PERSON","url":"https://www.fbi.gov/wanted/vicap/v","uid":"u3","person_classification":"Victim"},
              {"title":"ELSEWHERE","url":"https://example.com/x","uid":"u4"}
            ]}
            """;
        var hits = PeopleSearchService.ParseWanted(json);

        hits.Should().ContainSingle();
        hits[0].Name.Should().Be("John Quincy Example");
        hits[0].Role.Should().Be("Wanted by the FBI (Ten Most Wanted Fugitives)");
        hits[0].SourceKey.Should().Be("fbi:u1");
        hits[0].Date!.Value.Year.Should().Be(2025);
    }

    [Fact]
    public void Wikidata_ReadsOfficesWithYearsAndEmployers_AndMarksPublicOffice()
    {
        const string json = """
            {"entities":{"Q1":{"labels":{"en":{"value":"Ann Example"}},"claims":{
              "P31":[{"mainsnak":{"datavalue":{"value":{"id":"Q5"}}}}],
              "P39":[
                {"mainsnak":{"datavalue":{"value":{"id":"Q100"}}},
                 "qualifiers":{"P580":[{"datavalue":{"value":{"time":"+2010-01-01T00:00:00Z"}}}],"P582":[{"datavalue":{"value":{"time":"+2015-06-01T00:00:00Z"}}}]}},
                {"mainsnak":{"datavalue":{"value":{"id":"Q101"}}},"qualifiers":{"P580":[{"datavalue":{"value":{"time":"+2019-01-01T00:00:00Z"}}}]}}],
              "P108":[{"mainsnak":{"datavalue":{"value":{"id":"Q200"}}}}]}}}}
            """;
        var people = PeopleSearchService.ParseWikidataPeople(json, 2026);

        people.Should().ContainSingle();
        people[0].Role.Should().Be("Holds or held public office (Wikidata)");
        people[0].Posts!.Select(p => (p.Title, p.Kind, p.From, p.To)).Should().Equal(
            ("Q101", PersonPost.Office, 2019, (int?)null),
            ("Q100", PersonPost.Office, 2010, 2015),
            ("Q200", PersonPost.Employer, (int?)null, (int?)null));

        var labelled = PeopleSearchService.ApplyWikidataLabels(people,
            new Dictionary<string, string> { ["Q100"] = "Mayor of Springfield", ["Q101"] = "Senator" });
        labelled[0].Posts!.Select(p => p.Title).Should().Equal(["Senator", "Mayor of Springfield"], "an employer with no label is dropped, not shown as an id");
    }

    [Fact]
    public void PersonPost_SaysItsYearsAndMakesARecordPoliticallyExposed()
    {
        new PersonPost("Mayor", PersonPost.Office, 2010, 2015).Years.Should().Be("2010-2015");
        new PersonPost("Mayor", PersonPost.Office, 2019, null).Years.Should().Be("from 2019");
        new PersonPost("Mayor", PersonPost.Office, null, 2001).Years.Should().Be("until 2001");
        new PersonPost("Mayor", PersonPost.Office, 2020, 2020).Years.Should().Be("2020");
        new PersonPost("Mayor", PersonPost.Office, null, null).Years.Should().BeEmpty();

        Record(null).PoliticallyExposed.Should().BeFalse();
        Record([new PersonPost("Acme", PersonPost.Employer, null, null)]).PoliticallyExposed.Should().BeFalse();
        Record([new PersonPost("Mayor", PersonPost.Office, null, null)]).PoliticallyExposed.Should().BeTrue();
    }

    [Theory]
    [InlineData("P102")] // political party
    [InlineData("P140")] // religion
    [InlineData("P21")]  // sex or gender
    public void Wikidata_StillNeverReadsSensitiveCategories(string property) =>
        FluentActions.Invoking(() => PeopleSafeguards.EnsureWikidataProperty(property))
            .Should().Throw<InvalidOperationException>().WithMessage("*sensitive category*");

    [Fact]
    public void ParseOpenAlex_KeepsInstitutionCountryAndCounts()
    {
        const string json = """
            {"results":[
              {"id":"https://openalex.org/A5067184382","display_name":"Jennifer A. Doudna","orcid":"https://orcid.org/0000-0001-9161-999X",
               "works_count":727,"cited_by_count":133529,
               "last_known_institutions":[{"display_name":"University of California, Berkeley","country_code":"US"}]},
              {"id":"https://example.org/A1","display_name":"Not OpenAlex"}
            ]}
            """;
        var hits = PeopleSearchService.ParseOpenAlex(json);

        hits.Should().ContainSingle();
        hits[0].Name.Should().Be("Jennifer A. Doudna");
        hits[0].Organisation.Should().Be("University of California, Berkeley");
        hits[0].Country.Should().Be("US");
        hits[0].Detail.Should().Be("727 works · cited 133,529 times · ORCID 0000-0001-9161-999X");
        hits[0].SourceKey.Should().Be("openalex:A5067184382");
        PeopleSafeguards.PublicRoleSources.Should().NotContain(PeopleSourceNames.OpenAlex, "publishing papers isn't a public role on its own");
        PeopleSafeguards.SearchSources.Should().Contain(PeopleSourceNames.OpenAlex, "retention covers its reads");
    }

    [Fact]
    public void ParseUkParliament_ReadsTheSeatAndYearsButNeverTheParty()
    {
        const string json = """
            {"items":[{"value":{"id":4514,"nameDisplayAs":"Sir Keir Starmer","gender":"M",
              "latestParty":{"name":"Labour"},
              "latestHouseMembership":{"membershipFrom":"Holborn and St Pancras","house":1,
                "membershipStartDate":"2015-05-07T00:00:00","membershipEndDate":null}}}]}
            """;
        var hits = PeopleSearchService.ParseUkParliament(json);

        hits.Should().ContainSingle();
        var hit = hits[0];
        hit.Role.Should().Be("Member of the House of Commons");
        hit.Url.Should().Be("https://members.parliament.uk/member/4514/career");
        hit.Posts.Should().ContainSingle().Which.Should().Be(
            new PersonPost("Member of the House of Commons, Holborn and St Pancras", PersonPost.Office, 2015, null));
        string.Join("|", hit.Role, hit.Organisation, hit.Detail, hit.Posts![0].Title).Should().NotContain("Labour");
        PeopleSafeguards.PublicRoleSources.Should().Contain(PeopleSourceNames.UkParliament);
    }

    [Fact]
    public void ParseLegislators_MatchesTheNameAndJoinsTermsPerChamber()
    {
        const string json = """
            [
              {"id":{"bioguide":"C000127"},"name":{"first":"Maria","last":"Cantwell","official_full":"Maria Cantwell"},
               "bio":{"birthday":"1958-10-13","gender":"F"},
               "terms":[
                 {"type":"rep","start":"1993-01-05","end":"1995-01-03","state":"WA","party":"Democrat","phone":"202-555-0100"},
                 {"type":"sen","start":"2001-01-03","end":"2007-01-03","state":"WA","party":"Democrat"},
                 {"type":"sen","start":"2025-01-03","end":"2031-01-03","state":"WA","party":"Democrat","address":"511 Hart"}]},
              {"id":{"bioguide":"S000001"},"name":{"official_full":"Someone Else"},"terms":[]}
            ]
            """;
        var hits = PeopleSearchService.ParseLegislators(json, "maria cantwell", 2026);

        hits.Should().ContainSingle();
        var hit = hits[0];
        hit.Role.Should().Be("US Senator");
        hit.BirthYear.Should().Be(1958);
        hit.Url.Should().Be("https://bioguide.congress.gov/search/bio/C000127");
        hit.Posts!.Select(p => (p.Title, p.From, p.To)).Should().Equal(
            ("US Representative, WA", 1993, 1995),
            ("US Senator, WA", 2001, 2031));
        var shown = string.Join("|", hit.Role, hit.Organisation, hit.Detail, string.Join(",", hit.Posts!.Select(p => p.Title)));
        shown.Should().NotContain("Democrat").And.NotContain("202-").And.NotContain("Hart");
    }

    [Fact]
    public void ParseOffshoreLeaks_KeepsOfficersWithTheLeakAndIcijsCaveat()
    {
        const string json = """
            {"q0":{"result":[
              {"id":"49522","name":"ILHAM EXAMPLE","description":"Officer node extracted from the Pandora Papers - SFM Corporate Services data.",
               "types":[{"id":"https://offshoreleaks.icij.org/schema/oldb/officer","name":"Officer"}]},
              {"id":"77","name":"Some Address","types":[{"name":"Address"}]},
              {"id":"x1","name":"Bad Id","types":[{"name":"Officer"}]}
            ]}}
            """;
        var hits = PeopleSearchService.ParseOffshoreLeaks(json);

        hits.Should().ContainSingle();
        hits[0].Name.Should().Be("Ilham Example");
        hits[0].Organisation.Should().Be("Pandora Papers - SFM Corporate Services");
        hits[0].Url.Should().Be("https://offshoreleaks.icij.org/nodes/49522");
        hits[0].Detail.Should().Be(PeopleSearchService.OffshoreLeaksCaveat);
        PeopleSafeguards.PublicRoleSources.Should().NotContain(PeopleSourceNames.OffshoreLeaks, "being named in a leak isn't a public role");
    }

    [Theory]
    [InlineData("octocat", "octocat", null)]
    [InlineData("@octocat", "octocat", null)]
    [InlineData("@alice@mastodon.social", "alice", "mastodon.social")]
    [InlineData("alice@Fosstodon.org", "alice", "fosstodon.org")]
    public void ParseHandle_SplitsAFediverseHandle(string input, string user, string? host) =>
        PeopleSearchService.ParseHandle(input).Should().Be(new PeopleSearchService.Handle(user, host));

    [Theory]
    [InlineData("alice@localhost")]
    [InlineData("alice@10.0.0.1")]
    [InlineData("alice@bad_host.com")]
    public void ParseHandle_RefusesAServerThatIsntAPublicName(string input) =>
        FluentActions.Invoking(() => PeopleSearchService.ParseHandle(input)).Should().Throw<ArgumentException>();

    [Fact]
    public void ParseGitHubUser_ReadsTheProfileAndItsLinksButNeverLocationOrEmail()
    {
        const string json = """
            {"login":"octocat","html_url":"https://github.com/octocat","name":"The Octocat","company":"@github",
             "blog":"octocat.dev","location":"San Francisco","email":"octo@example.com","twitter_username":"octo_cat",
             "public_repos":8,"created_at":"2011-01-25T18:44:36Z"}
            """;
        var hits = PeopleSearchService.ParseGitHubUser(json);

        hits.Select(h => (h.Site, h.Url, h.Category)).Should().Equal(
            ("GitHub profile", "https://github.com/octocat", "coding"),
            ("Website (linked from GitHub)", "https://octocat.dev/", PeopleSearchService.LinkedCategory),
            ("X (linked from GitHub)", "https://x.com/octo_cat", PeopleSearchService.LinkedCategory));
        hits[0].Detail.Should().Be("The Octocat · @github · 8 public repositories · since 2011");
        string.Join("|", hits.Select(h => h.Detail + h.Url)).Should().NotContain("San Francisco").And.NotContain("octo@example.com");
    }

    [Fact]
    public void Fediverse_FindsTheProfileAndOnlyVerifiedLinks()
    {
        PeopleSearchService.ParseWebFinger("""
            {"links":[{"rel":"self","type":"application/activity+json","href":"https://mastodon.social/users/alice"},
                      {"rel":"http://webfinger.net/rel/profile-page","href":"https://mastodon.social/@alice"}]}
            """).Should().Be("https://mastodon.social/@alice");
        PeopleSearchService.ParseWebFinger("""{"links":[{"rel":"self","type":"application/activity+json","href":"https://x.example/users/a"}]}""")
            .Should().Be("https://x.example/users/a");
        PeopleSearchService.ParseWebFinger("""{"links":[{"rel":"http://webfinger.net/rel/profile-page","href":"javascript:alert(1)"}]}""").Should().BeNull();

        var hits = PeopleSearchService.ParseFediverseAccount("""
            {"url":"https://mastodon.social/@alice","display_name":"Alice","followers_count":1200,"created_at":"2017-04-01T00:00:00Z",
             "fields":[{"name":"Site","value":"<a href=\"https://alice.example/\" rel=\"me\">alice.example</a>","verified_at":"2024-01-01T00:00:00Z"},
                       {"name":"Claimed","value":"<a href=\"https://not-proven.example/\">x</a>","verified_at":null}]}
            """, "mastodon.social");

        hits.Select(h => (h.Site, h.Url)).Should().Equal(
            ("Fediverse (mastodon.social)", "https://mastodon.social/@alice"),
            ("Site (verified on mastodon.social)", "https://alice.example/"));
        hits[0].Detail.Should().Be("Alice · 1,200 followers · since 2017");
    }

    [Fact]
    public void Maigret_SkipsProtectedAndSpoofedSites_AndOnlyAddsHostsWhatsMyNameLacks()
    {
        const string json = """
            {"sites":{
              "GitHub":{"checkType":"status_code","url":"https://github.com/{username}","urlProbe":"https://api.github.com/users/{username}","alexaRank":10,"tags":["coding"],"regexCheck":"^[a-z0-9-]{1,39}$"},
              "Codeberg":{"checkType":"message","url":"https://codeberg.org/{username}","presenseStrs":["user profile"],"alexaRank":5000,"tags":["coding"]},
              "Kaggle":{"checkType":"message","url":"https://www.kaggle.com/{username}","presenseStrs":["x"],"headers":{"User-Agent":"Mozilla/5.0"}},
              "Reddit":{"checkType":"message","url":"https://www.reddit.com/user/{username}","presenseStrs":["x"],"protection":["ip_reputation"]},
              "Old":{"checkType":"status_code","url":"https://old.example/{username}","disabled":true},
              "Plain":{"checkType":"status_code","url":"http://plain.example/{username}"},
              "Forum":{"engine":"Discourse","url":"https://forum.example/u/{username}"}
            }}
            """;
        var maigret = IdentityExposureService.ParseMaigret(json);
        maigret.Select(s => s.Name).Should().Equal("GitHub", "Codeberg");
        maigret[0].CheckUrl.Should().Be("https://api.github.com/users/{account}");
        maigret[1].ExistsText.Should().Be("user profile");

        var wmn = new List<IdentityExposureService.WmnSite> { new("GitHub", "https://github.com/{account}", null, 200, "x", 404, null, "coding") };
        IdentityExposureService.MergeSites(wmn, maigret).Select(s => s.Name).Should().Equal("GitHub", "Codeberg");

        IdentityExposureService.Allows(maigret[0], "octocat").Should().BeTrue();
        IdentityExposureService.Allows(maigret[0], "Has Space").Should().BeFalse("GitHub's own username rule is applied");
        IdentityExposureService.Judge(maigret[0], 200, "{}").Should().BeTrue();
        IdentityExposureService.Judge(maigret[0], 404, "").Should().BeFalse();
    }

    private static PersonRecord Record(IReadOnlyList<PersonPost>? posts) =>
        new(Guid.NewGuid(), "Wikidata", "Ann", null, null, null, null, "https://www.wikidata.org/wiki/Q1", null, null, "Q1", Guid.NewGuid(), "abc", Posts: posts);

    // A one-sheet workbook of inline strings, as Canada's list arrives (an .xlsx at a .xml URL).
    private static MemoryStream Workbook(params string[][] rows)
    {
        var stream = new MemoryStream();
        using (var document = SpreadsheetDocument.Create(stream, SpreadsheetDocumentType.Workbook))
        {
            var workbook = document.AddWorkbookPart();
            workbook.Workbook = new Workbook();
            var sheetPart = workbook.AddNewPart<WorksheetPart>();
            var data = new SheetData();
            for (var r = 0; r < rows.Length; r++)
            {
                var row = new Row { RowIndex = (uint)(r + 1) };
                for (var c = 0; c < rows[r].Length; c++)
                {
                    if (rows[r][c].Length == 0) continue;
                    row.Append(new Cell
                    {
                        CellReference = $"{(char)('A' + c)}{r + 1}",
                        DataType = CellValues.String,
                        CellValue = new CellValue(rows[r][c]),
                    });
                }
                data.Append(row);
            }
            sheetPart.Worksheet = new Worksheet(data);
            workbook.Workbook.AppendChild(new Sheets(new Sheet { Id = workbook.GetIdOfPart(sheetPart), SheetId = 1, Name = "List" }));
        }
        stream.Position = 0;
        return stream;
    }
}
