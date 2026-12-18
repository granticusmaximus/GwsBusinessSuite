using System.IO.Compression;
using System.Text;
using FluentAssertions;
using GwsBusinessSuite.Application.Intelligence;
using GwsBusinessSuite.Infrastructure.Services.Intelligence;
using SkiaSharp;

namespace GwsBusinessSuite.Tests;

// Phase C Autonomous People Intelligence Engine tests (18-12-26):
//   - OmniQueryClassifier (multi-clue parsing: Name + Email + Phone + Handle + Domain + Location)
//   - Probabilistic Identity Clustering & Cross-Source Contradiction / Scrubbed-Page Auditor
//   - SkiaSharp 64-bit Perceptual Avatar dHash fingerprinting
//   - Pure C# Document Forensics (DOCX/PDF metadata + entity extraction)
//   - New official free registries (Interpol Red Notices, SEC Form D, FCC ULS, FINRA BrokerCheck, Wayback CDX, crt.sh)
//   - Email Intelligence parsers (OpenPGP machine-readable, GitHub commit forensics + UTC timezone, permutations)
//   - Standalone IC Intelligence Dossier HTML export.
public sealed class PeopleAutonomousEngineTests
{
    [Fact]
    public void OmniQueryClassifier_ExtractsAllClueTypesFromSingleInput()
    {
        var parsed = OmniQueryClassifier.Classify("Jane Doe jane.doe@acme.io (314) 555-0199 @janedoe in St. Louis");
        parsed.PrimaryName.Should().Be("Jane Doe");
        parsed.LocationHint.Should().Be("St. Louis");
        parsed.Emails.Should().Contain("jane.doe@acme.io");
        parsed.Phones.Should().Contain("+13145550199");
        parsed.Usernames.Should().Contain("janedoe");
        parsed.Domains.Should().Contain("acme.io");

        var byId = OmniQueryClassifier.Classify("Q42");
        byId.Identifier.Should().Be("wikidata:Q42");
    }

    [Fact]
    public void IdentityClustering_SplitsConflictingBirthYears_AndContradictionAuditorFlagsScrubbedWayback()
    {
        var records = new List<PersonRecord>
        {
            new(Guid.NewGuid(), PeopleSourceNames.Fec, "John Smith", "Donor", "Acme Labs", "US", 1985, "https://fec.gov/1", "Engineer · Saint Louis, MO", null, "fec:1", Guid.NewGuid(), "sha1"),
            new(Guid.NewGuid(), PeopleSourceNames.GitHub, "John Smith", "Profile", "Acme Labs", "US", 1985, "https://github.com/jsmith", "@jsmith", null, "github:jsmith", Guid.NewGuid(), "sha2"),
            new(Guid.NewGuid(), PeopleSourceNames.UkParliament, "John Smith", "MP", "UK Parliament", "GB", 1952, "https://parliament.uk/1", "London", null, "ukp:1", Guid.NewGuid(), "sha3"),
        };

        var clusters = PeopleIdentityClustering.Cluster(records, targetLocation: "Saint Louis", targetOrg: "Acme Labs");
        clusters.Should().HaveCount(2, "conflicting birth years (1985 vs 1952) must separate into distinct identity clusters");
        clusters[0].PrimaryOrganisation.Should().Be("Acme Labs");
        clusters[0].CohesionScore.Should().BeGreaterThan(clusters[1].CohesionScore);

        var wayback = new List<WaybackSnapshotView>
        {
            new("https://example.dev/bio", "https://web.archive.org/web/20210101000000/https://example.dev/bio", new DateTimeOffset(2021, 1, 1, 0, 0, 0, TimeSpan.Zero), 200, "text/html"),
            new("https://example.dev/bio", "https://web.archive.org/web/20261001000000/https://example.dev/bio", new DateTimeOffset(2026, 10, 1, 0, 0, 0, TimeSpan.Zero), 404, "text/html"),
        };
        var contradictions = PeopleIdentityClustering.DetectContradictions(records, wayback, []);
        contradictions.Should().Contain(c => c.Kind == "birth_year_conflict")
            .And.Contain(c => c.Kind == "scrubbed_page");
    }

    [Fact]
    public void AvatarFingerprint_ComputesIdenticalPerceptualDHashAcrossResizedCopies()
    {
        static byte[] MakeGradientPng(int size)
        {
            using var bmp = new SKBitmap(size, size);
            for (var y = 0; y < size; y++)
                for (var x = 0; x < size; x++)
                    bmp.SetPixel(x, y, new SKColor((byte)(x * 255 / size), (byte)(y * 255 / size), 120));
            using var img = SKImage.FromBitmap(bmp);
            using var data = img.Encode(SKEncodedImageFormat.Png, 100);
            return data.ToArray();
        }

        var (h1, w1, _) = AvatarFingerprint.ComputeDHash(MakeGradientPng(128));
        var (h2, w2, _) = AvatarFingerprint.ComputeDHash(MakeGradientPng(64));
        w1.Should().Be(128);
        w2.Should().Be(64);
        h1.Should().NotBeNull();
        AvatarFingerprint.SimilarityPercent(h1!, h2!).Should().BeGreaterThanOrEqualTo(95);
    }

    [Fact]
    public void DocumentForensics_ExtractsOfficeMetadataAndEntities()
    {
        using var ms = new MemoryStream();
        using (var zip = new ZipArchive(ms, ZipArchiveMode.Create, leaveOpen: true))
        {
            void Add(string name, string content)
            {
                var entry = zip.CreateEntry(name);
                using var w = new StreamWriter(entry.Open(), Encoding.UTF8);
                w.Write(content);
            }
            Add("docProps/core.xml", """<cp:coreProperties xmlns:cp="http://schemas.openxmlformats.org/package/2006/metadata/core-properties" xmlns:dc="http://purl.org/dc/elements/1.1/"><dc:creator>Grant Watson</dc:creator></cp:coreProperties>""");
            Add("docProps/app.xml", """<Properties xmlns="http://schemas.openxmlformats.org/officeDocument/2006/extended-properties"><Company>GWS Suite LLC</Company></Properties>""");
            Add("word/document.xml", """<w:document xmlns:w="http://schemas.openxmlformats.org/wordprocessingml/2006/main"><w:body><w:p>Prepared with Jane Doe (jane@acme.io) at https://acme.io/about</w:p></w:body></w:document>""");
        }

        var report = DocumentForensicsAnalyzer.Analyze("brief.docx", ms.ToArray());
        report.Metadata["creator"].Should().Be("Grant Watson");
        report.Metadata["Company"].Should().Be("GWS Suite LLC");
        report.ExtractedEmails.Should().Contain("jane@acme.io");
        report.ExtractedDomains.Should().Contain("acme.io");
    }

    [Fact]
    public void PhaseCRegistries_ParseInterpol_SecFormD_FccUls_Finra_Wayback_AndCrtSh()
    {
        var interpol = PeopleSearchService.ParseInterpolRed("""
            {"_embedded":{"notices":[{"entity_id":"2026/101","forename":"IVAN","name":"PETROV","date_of_birth":"1980/04/12","nationalities":["RU"]}]}}
            """);
        interpol.Should().ContainSingle(h => h.Name == "Ivan Petrov" && h.BirthYear == 1980 && h.Country == "RU");

        var formD = PeopleSearchService.ParseSecFormD("""
            {"hits":{"hits":[{"_id":"adsh1","_source":{"display_names":["Northstar Capital LP"],"form":"D","file_date":"2026-09-10","ciks":["0001999999"],"adsh":"0001999999-26-000001"}}]}}
            """, "Jane Doe");
        formD.Should().ContainSingle(h => h.Organisation == "Northstar Capital LP" && h.Detail!.Contains("Form D"));
        PeopleSearchService.ParseSecFormD("""
            {"hits":{"hits":[{"_source":{"display_names":["Apple Inc."],"file_date":"2026-11-02"}},{"_source":{"display_names":["Apple Inc."],"form":"4","file_date":"2026-11-02"}}]}}
            """, "Tim Cook").Should().BeEmpty("untyped and non-Form-D SEC rows must not be reported as Form D");

        var fcc = PeopleSearchService.ParseFccUls("""
            {"Licenses":{"License":[{"licName":"WATSON, GRANT","callsign":"W0GWS","serviceDesc":"Amateur","statusDesc":"Active","frn":"0012345678","licenseID":"42"}]}}
            """);
        fcc.Should().ContainSingle(h => h.Name == "Grant Watson" && h.Detail!.Contains("W0GWS"));

        var finra = PeopleSearchService.ParseFinraBrokerCheck("""
            {"hits":{"hits":[{"_source":{"ind_source_id":"554433","ind_firstname":"JANE","ind_lastname":"DOE","ind_bc_scope":"Active","ind_bc_disclosure_fl":"N","ind_current_employments":[{"firm_name":"APEX SECURITIES LLC"}]}}]}}
            """);
        finra.Should().ContainSingle(h => h.Name == "Jane Doe" && h.Detail!.Contains("CRD #554433"));

        var wb = PeopleSearchService.ParseWaybackCdx("""
            [["timestamp","original","mimetype","statuscode","digest"],["20240615120000","https://acme.io/team","text/html","200","ABC"]]
            """);
        wb.Should().ContainSingle(s => s.StatusCode == 200 && s.ArchiveUrl.Contains("20240615120000"));

        var crts = PeopleSearchService.ParseCertTransparency("""
            [{"name_value":"*.acme.io\napi.acme.io\nmail.acme.io"}]
            """, "acme.io");
        crts.Should().Contain(["acme.io", "api.acme.io", "mail.acme.io"]);
    }

    [Fact]
    public void EmailForensicsParsers_ParseOpenPgp_GitHubCommits_AndPermutations()
    {
        var pgp = PeopleAutonomousService.ParseOpenPgpMachineReadable("info:1:1\npub:ABC:1:4096:1700000000::\nuid:Jane%20Doe%20%3Cjane%40acme.io%3E:1700000000::\n");
        pgp.Should().ContainSingle(s => s.Contains("jane@acme.io"));

        var gh = PeopleAutonomousService.ParseGitHubCommitForensics("""
            {"items":[
              {"commit":{"author":{"name":"Jane Doe","email":"jane@acme.io","date":"2026-12-10T15:20:00Z"}},"repository":{"full_name":"acme/core"}},
              {"commit":{"author":{"name":"Jane Doe","email":"jane@acme.io","date":"2026-12-11T15:40:00Z"}},"repository":{"full_name":"acme/core"}},
              {"commit":{"author":{"name":"Jane Doe","email":"123+j@users.noreply.github.com","date":"2026-12-12T15:10:00Z"}},"repository":{"full_name":"acme/web"}}
            ]}
            """, "janedoe");
        gh.Should().NotBeNull();
        gh!.DiscoveredEmails.Should().Equal(["jane@acme.io"]);
        gh.EstimatedTimezoneWindow.Should().Contain("15:00 UTC");

        var perms = PeopleAutonomousService.GenerateEmailPermutations("Jane Doe", "acme.io");
        perms.Select(p => p.Email).Should().Contain(["jane.doe@acme.io", "jdoe@acme.io", "jane@acme.io"]);

        var aiFacts = PeopleAutonomousService.ParseAiFactArray("""Here is the JSON: [{"category":"Role","claim":"Jane Doe is CTO of Acme IO."}]""");
        aiFacts.Should().ContainSingle(f => f.Category == "Role" && f.Claim.Contains("CTO"));
    }
}
