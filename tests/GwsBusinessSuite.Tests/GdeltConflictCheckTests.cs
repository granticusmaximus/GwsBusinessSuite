using FluentAssertions;
using GwsBusinessSuite.Application.Hazards;

namespace GwsBusinessSuite.Tests;

// 29-11-26 (Grant: "Military force by A Us against American in Washington", linked to an article on
// farmers who "battle feds over prairie potholes"). The cases are real events GDELT coded as conflict
// on 29-11-26, with their actual article addresses.
public sealed class GdeltConflictCheckTests
{
    [Theory]
    // Figurative "battles", crashes, fires, sport and crime: no conflict in the article's words.
    [InlineData("https://wattsupwiththat.com/2026/11/28/farmers-in-upper-midwest-great-plains-battle-feds-over-prairie-potholes/", "USA", "USA", "", "")]
    [InlineData("https://example.com/sports/ohio-state-beats-michigan-in-annual-blood-battle-for-the-fifth-consecutive-year", "USA", "", "", "")]
    [InlineData("https://example.nz/news/firefighters-battle-large-blaze-on-southland-wetland", "", "", "GOV", "")]
    [InlineData("https://example.com/local/three-killed-including-child-in-four-vehicle-crash-on-east-side", "USA", "USA", "COP", "")]
    [InlineData("https://example.com/news/police-raid-sapporo-soapland-arrest-two-for-facilitating-prostitution", "", "JPN", "COP", "")]
    [InlineData("https://example.com/politics/offensive-launched-target-regs-gun-suppressors", "USA", "", "", "")]
    // No words in the address, and only police: nothing says this is conflict.
    [InlineData("https://www.nbcwashington.com/news/local/4188841/", "", "", "", "COP")]
    [InlineData("https://hometownsour.ce/sun_sailor/article_c26b9f2e-186f-5a76-a4ee-fb0e5a88ca73.html", "USA", "USA", "MIL", "")]
    [InlineData("https://example.com/wings-of-the-north-presents-talk-on-wwii-royal-air-force-fighter-pilots-and-air-strikes", "USA", "GBR", "MIL", "")]
    [InlineData("https://timesofindia.indiatimes.com/world/articleshow/136258054.cms", "IRN", "USA", "", "")]
    [InlineData("https://example.com/news/articles/a1842404.html", "YEM", "", "", "MIL")]
    public void Plausible_ShouldDropWhatIsntConflict(string url, string country1, string country2, string type1, string type2) =>
        GdeltConflictCheck.Plausible(url, country1, country2, type1, type2).Should().BeFalse();

    [Theory]
    // Clear conflict words keep it, whoever the actors are.
    [InlineData("https://example.com/world/saudi-arabia-intercepts-missiles-as-houthis-claim-attacks-on-riyadh", "YEM", "SAU", "", "")]
    [InlineData("https://example.com/news/un-relief-chief-condemns-killing-of-aid-workers-in-gaza-strike", "", "", "", "LAB")]
    [InlineData("https://example.com/world/israeli-settlers-shoot-palestinians-and-seize-homes-during-raids-across-west-bank", "ISR", "PSE", "", "")]
    // Looser words with an armed side or two countries.
    [InlineData("https://example.com/world/at-least-9-reported-killed-across-ukraine-while-russia-downs-near-record-number-of-drones", "RUS", "UKR", "", "")]
    [InlineData("https://example.com/world/armed-gang-killed-14-in-new-nigerian-village-raid", "", "NGA", "UAF", "CVL")]
    public void Plausible_ShouldKeepConflict(string url, string country1, string country2, string type1, string type2) =>
        GdeltConflictCheck.Plausible(url, country1, country2, type1, type2).Should().BeTrue();

    [Fact]
    public void Words_ShouldReadTheHeadlineInTheAddress_AndNotAnId()
    {
        GdeltConflictCheck.Words("https://example.com/explosion-afghan-school-mining-5hjdngz-2").Should().Equal("explosion", "afghan", "school", "mining");
        GdeltConflictCheck.Words("https://example.com/article_c26b9f2e-186f-5a76-a4ee-fb0e5a88ca73.html").Should().Equal("article");
        GdeltConflictCheck.Headline("https://example.com/2026/11/29/iran-used-musk-starlink-to-attack-us-forces-wapo/").Should().Be("Iran used musk starlink to attack us forces wapo");
        GdeltConflictCheck.Headline("https://example.com/world/articleshow/136258054.cms").Should().BeNull();
        GdeltConflictCheck.Words("not a url").Should().BeEmpty();
    }

    [Fact]
    public void Actor_ShouldReadGdeltsNamesAsWords()
    {
        ConflictEventService.Actor("A US").Should().Be("US", "GDELT's own leading article, and an initialism kept in capitals");
        ConflictEventService.Actor("RUSSIA").Should().Be("Russia");
        ConflictEventService.Actor("ARMED GANG").Should().Be("Armed Gang");
        ConflictEventService.Actor("ISIS").Should().Be("ISIS");
        ConflictEventService.Actor("").Should().BeEmpty();
    }

    [Fact]
    public void Reported_ShouldTakeAPinsWordsAndLinkFromTheSameArticle()
    {
        var seen = new DateTimeOffset(2026, 11, 29, 6, 0, 0, TimeSpan.Zero);
        // Three events GDELT placed at Washington: the newest has a vague address, the drone story says
        // what happened. The pin used to put one event's actors over another's link.
        var events = new[]
        {
            new ConflictEventService.GdeltEvent("190", "Washington, District of Columbia, United States", 38.895, -77.0366, 2, 10,
                "https://example.com/2026/11/29/iran-used-musk-starlink-to-attack-us-forces-wapo/", seen.AddHours(-3), "US", "American", "USA", "USA", "MIL", ""),
            new ConflictEventService.GdeltEvent("190", "Washington, District of Columbia, United States", 38.895, -77.0366, 2, 10,
                "https://example.com/world/us-forces-repel-suspected-iranian-drone-incursion-british-air-base", seen.AddHours(-2), "Fighter", "", "", "", "UAF", ""),
            new ConflictEventService.GdeltEvent("190", "Washington, District of Columbia, United States", 38.895, -77.0366, 2, 5,
                "https://timesofindia.indiatimes.com/world/articleshow/136258054.cms", seen, "Iran", "Washington", "IRN", "USA", "", "")
        };

        var pin = ConflictEventService.Reported(events).Should().ContainSingle().Subject;

        pin.Url.Should().Be("https://example.com/world/us-forces-repel-suspected-iranian-drone-incursion-british-air-base",
            "the article that names the conflict most clearly");
        pin.Detail.Should().StartWith("Military force by Fighter in Washington, District of Columbia, United States.")
            .And.Contain("From the article: “Us forces repel suspected iranian drone incursion british air base”")
            .And.Contain("3 reports in 25 news articles")
            .And.Contain("The article linked below is the one these words come from.");
        pin.ObservedAt.Should().Be(seen, "the pin is as recent as its newest report");
    }
}
