using FluentAssertions;
using GwsBusinessSuite.Application.Intelligence;
using GwsBusinessSuite.Domain.Entities;
using GwsBusinessSuite.Infrastructure.Data;
using GwsBusinessSuite.Infrastructure.Services;
using GwsBusinessSuite.Infrastructure.Services.Intelligence;
using Microsoft.Data.Sqlite;
using Microsoft.EntityFrameworkCore;

namespace GwsBusinessSuite.Tests;

// People search unit F: Overwatch's People intelligence country layers.
public sealed class PeopleCountryLayersTests : IAsyncDisposable
{
    private readonly SqliteConnection _connection = new("Data Source=:memory:");

    [Theory]
    [InlineData("RUSSIA-EO14024] [UKRAINE-EO13660", "RU,UA")]
    [InlineData("IRAN-HR", "IR")]
    [InlineData("Russia", "RU")]
    [InlineData("South Sudan", "SS")]
    [InlineData("Democratic People's Republic of Korea", "KP")]
    [InlineData("SYR", "SY")]
    [InlineData("SDGT] [FTO", "")]
    [InlineData("Global Human Rights", "")]
    [InlineData(null, "")]
    public void ProgrammeCountries_ReadTheCountryAProgrammeIsAbout(string? programme, string expected) =>
        PeopleCountryLayers.ProgrammeCountries(programme).Order(StringComparer.Ordinal)
            .Should().Equal(expected.Split(',', StringSplitOptions.RemoveEmptyEntries));

    [Fact]
    public void Shade_StepsByLogScale_DropsZerosAndUnknownCountries_AndPutsTheMostFirst()
    {
        var names = new Dictionary<string, string> { ["RU"] = "Russia", ["IR"] = "Iran", ["SY"] = "Syria" };
        var shades = PeopleCountryLayers.Shade(new Dictionary<string, int> { ["RU"] = 1000, ["IR"] = 30, ["SY"] = 1, ["XX"] = 50, ["CU"] = 0 },
            code => names.GetValueOrDefault(code));

        shades.Select(s => s.Code).Should().Equal("RU", "IR", "SY");
        shades[0].Step.Should().Be(PeopleCountryLayers.Steps);
        shades[1].Step.Should().BeInRange(2, 3);
        shades[2].Step.Should().Be(1);
        PeopleCountryLayers.Shade(new Dictionary<string, int>(), _ => "x").Should().BeEmpty();
    }

    [Fact]
    public void Codes_ReadCodeListsAndNames()
    {
        var byName = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase)
        {
            ["Marshall Islands"] = "MH", ["United Kingdom"] = "GB", ["Korea, Republic of"] = "KR"
        };
        string? Lookup(string name) => byName.GetValueOrDefault(name);

        PeopleCountryLayers.Codes("mh ZA GB", Lookup).Should().Equal("MH", "ZA", "GB");
        PeopleCountryLayers.Codes("UK", Lookup).Should().Equal("GB");
        PeopleCountryLayers.Codes("Marshall Islands, United Kingdom", Lookup).Should().Equal("MH", "GB");
        PeopleCountryLayers.Codes("Korea, Republic of", Lookup).Should().Equal("KR");
        PeopleCountryLayers.Codes("Atlantis", Lookup).Should().BeEmpty();
        PeopleCountryLayers.Codes(null, Lookup).Should().BeEmpty();
    }

    [Fact]
    public void Pin_IsACountCardThatLinksToPeopleSearch_NeverAPlace()
    {
        var layer = PeopleCountryLayers.Find(PeopleCountryLayers.Sanctions)!;
        var pin = PeopleCountryLayers.Pin(layer, new PeopleCountryShade("RU", "Russia", 1234, 4), 61.5, 105.3, DateTimeOffset.UnixEpoch);

        pin.Kind.Should().Be(PeopleCountryLayers.PinKind);
        pin.Title.Should().Be("Russia: 1,234");
        pin.Url.Should().Be("admin/threat-intel?view=people&country=RU");
        pin.Severity.Should().Be("major");
        pin.Detail.Should().Contain(PeopleCountryLayers.Caveat);
        PeopleCountryLayers.All.Select(l => l.Key).Should().Equal(PeopleCountryLayers.Sanctions, PeopleCountryLayers.News,
            PeopleCountryLayers.Footprint, PeopleCountryLayers.Offshore);
        PeopleCountryLayers.All.Where(l => l.OwnerOnly).Select(l => l.Key).Should().Equal(PeopleCountryLayers.Footprint, PeopleCountryLayers.Offshore);
        PeopleCountryLayers.Find("nope").Should().BeNull();
    }

    [Fact]
    public void SanctionsTally_CountsEachListedPersonOncePerProgrammeCountry_NotCompaniesOrAliases()
    {
        static SanctionsService.Entry E(string list, string name, string? type, string? programme, string reference) =>
            new(list, name, [], type, programme, reference, "https://example.org");

        var tally = SanctionsService.TallyByProgrammeCountry([
            E("OFAC", "Ivan Petrov", "individual", "RUSSIA-EO14024", "1"),
            E("OFAC", "I. Petrov", "individual", "RUSSIA-EO14024", "1"),
            E("OFAC", "Ali Rezaei", "Individual", "IRAN] [SDGT", "2"),
            E("UK", "Ivan Petrov", "Individual", "Russia", "RUS0001"),
            E("OFAC", "Petrov Holdings", "Entity", "RUSSIA-EO14024", "3"),
            E("OFAC", "Some One", "individual", "SDGT", "4")]);

        tally.Should().BeEquivalentTo(new Dictionary<string, int> { ["RU"] = 2, ["IR"] = 1 },
            "an alias shares its record's reference, a company isn't a person, and a list entry on each list counts there");
    }

    [Fact]
    public void OffshoreCountries_AreReadAsNames_AndBlankCodesSkipped()
    {
        var countries = PeopleSearchService.ParseOffshoreCountries(
            """{"rows":{"1":{"country_codes":[{"str":"MH"},{"str":"gb"}]},"2":{"country_codes":[{"str":""}]},"3":{"country_codes":[]}}}""");

        countries.Should().ContainSingle().Which.Value.Should().Be("Marshall Islands, United Kingdom");
    }

    [Fact]
    public async Task GraphLayers_CountOnlyTheOwnersPeople_ByNameOrCode_AndOffshoreOnlyIcijRecords()
    {
        if (_connection.State != System.Data.ConnectionState.Open) await _connection.OpenAsync();
        var factory = new Factory(_connection);
        await using (var db = factory.CreateDbContext())
        {
            await db.Database.EnsureCreatedAsync();
            db.IntelEntities.AddRange(
                Person("grant", "ana|1", """{"country":"United Kingdom"}""", "wikidata:Q1"),
                Person("grant", "eve|5", """{"country":"GB"}""", "openalex:A1"),
                Person("grant", "ben|2", """{"country":"Marshall Islands, United Kingdom"}""", "icij:9"),
                Person("grant", "cy|3", """{"born":"1970"}""", "wikidata:Q3"),
                Person("someone-else", "dee|4", """{"country":"France"}""", "icij:10"));
            await db.SaveChangesAsync();
        }
        var service = new PeopleCountryLayerService(new NoTally(), new WorldNewsMapService(new WorldNewsTestStore().Store), factory,
            TimeProvider.System);

        (await service.CountsAsync(PeopleCountryLayers.Footprint, "grant"))
            .Should().BeEquivalentTo(new Dictionary<string, int> { ["GB"] = 3, ["MH"] = 1 }, "a country given as a name or a code counts the same");
        (await service.CountsAsync(PeopleCountryLayers.Offshore, "grant"))
            .Should().BeEquivalentTo(new Dictionary<string, int> { ["GB"] = 1, ["MH"] = 1 });
        (await service.CountsAsync(PeopleCountryLayers.Footprint, "someone-else")).Should().ContainKey("FR").And.HaveCount(1);
        var unknown = () => service.CountsAsync("nope", "grant");
        await unknown.Should().ThrowAsync<ArgumentException>();
    }

    [Fact]
    public async Task NewsLayer_CountsOnlyStoriesAboutWrongdoing_ByTheirCountry()
    {
        using var news = new WorldNewsTestStore();
        news.SeedSituation("fraud", "Former minister charged with fraud in Paris, France", "Fraud charges in Paris, France");
        news.SeedSituation("fair", "Paris, France hosts a book fair", "Book fair opens in Paris, France");
        var service = new PeopleCountryLayerService(new NoTally(), new WorldNewsMapService(news.Store), new Factory(_connection),
            TimeProvider.System);

        (await service.CountsAsync(PeopleCountryLayers.News, "grant"))
            .Should().BeEquivalentTo(new Dictionary<string, int> { ["FR"] = 1 });
    }

    private static IntelEntity Person(string owner, string key, string attributes, string sourceKey) => new()
    {
        Kind = IntelEntityKinds.Person, Name = key, Key = key, AttributesJson = attributes, SourceKey = sourceKey, CreatedBy = owner
    };

    public async ValueTask DisposeAsync() => await _connection.DisposeAsync();

    private sealed class NoTally : ISanctionsCountryTally
    {
        public Task<IReadOnlyDictionary<string, int>> PeopleByProgrammeCountryAsync(CancellationToken cancellationToken = default) =>
            Task.FromResult<IReadOnlyDictionary<string, int>>(new Dictionary<string, int>());
    }

    private sealed class Factory(SqliteConnection connection) : IDbContextFactory<ApplicationDbContext>
    {
        public ApplicationDbContext CreateDbContext() => new(new DbContextOptionsBuilder<ApplicationDbContext>().UseSqlite(connection).Options);
        public Task<ApplicationDbContext> CreateDbContextAsync(CancellationToken cancellationToken = default) => Task.FromResult(CreateDbContext());
    }
}
