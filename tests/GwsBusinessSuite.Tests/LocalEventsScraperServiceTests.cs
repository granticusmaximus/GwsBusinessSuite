using FluentAssertions;
using GwsBusinessSuite.Application.GovernmentIntelligence;
using GwsBusinessSuite.Infrastructure.Services;
using Microsoft.Playwright;

namespace GwsBusinessSuite.Tests;

// Feeds real markup samples captured from the Robins Region Chamber's GrowthZone event cards
// (Perry's FullCalendar widget was replaced by its iCal feed on 28-11-26) into the same extraction methods used in
// production (via Page.SetContentAsync, never a live network request), so this stays
// deterministic and never depends on those sites being reachable/unchanged during a test run.
[Collection("Playwright")]
public sealed class LocalEventsScraperServiceTests(PlaywrightBrowserFixture fixture)
{
    [Fact]
    public async Task ExtractChamberEventsAsync_ShouldParseTitleUrlStartEndAndImage()
    {
        await using var page = await fixture.Browser.NewPageAsync();
        await page.SetContentAsync("""
            <div class="card gz-events-card gz-has-logo">
                <div class="card-header">
                    <a href="https://chamber.robinsregion.com/events/details/8-30-am-leadership-robins-region-class-9079">
                        <span><img class="img-fluid gz-events-img" src="https://chambermaster.blob.core.windows.net/images/customers/2506/events/9079/200x200/LRR.png" alt="8:30 am - Leadership Robins Region Class"></span>
                    </a>
                </div>
                <div class="card-body gz-events-card-title">
                    <h5 class="card-title gz-card-title">
                        <a href="https://chamber.robinsregion.com/events/details/8-30-am-leadership-robins-region-class-9079">8:30 am - Leadership Robins Region Class</a>
                    </h5>
                    <ul class="list-group list-group-flush">
                        <li class="list-group-item gz-card-date">
                            <a href="https://chamber.robinsregion.com/events/details/8-30-am-leadership-robins-region-class-9079" class="card-link">
                                <i class="gz-fal gz-fa-calendar-alt"></i>
                                <span content="2026-07-21T08:30">Tuesday Jul 21, 2026</span>
                                <meta content="2026-07-21T17:00">
                            </a>
                        </li>
                    </ul>
                </div>
            </div>
            """);

        var events = await LocalEventsScraperService.ExtractChamberEventsAsync(page);

        var single = events.Should().ContainSingle().Subject;
        single.Title.Should().Be("8:30 am - Leadership Robins Region Class");
        single.Url.Should().Be("https://chamber.robinsregion.com/events/details/8-30-am-leadership-robins-region-class-9079");
        single.Source.Should().Be("Robins Region Chamber of Commerce");
        // A bare local time is Middle Georgia's (summer time in July), not UTC (fixed 28-11-26).
        single.StartAt.Should().Be(new DateTimeOffset(2026, 7, 21, 8, 30, 0, TimeSpan.FromHours(-4)));
        single.EndAt.Should().Be(new DateTimeOffset(2026, 7, 21, 17, 0, 0, TimeSpan.FromHours(-4)));
        single.ImageUrl.Should().Contain("LRR.png");
    }

    [Fact]
    public async Task ExtractChamberEventsAsync_ShouldReturnEmpty_WhenNoCardsPresent()
    {
        await using var page = await fixture.Browser.NewPageAsync();
        await page.SetContentAsync("""<div class="gz-events-empty">Sorry, there are no events that meet the specified search criteria.</div>""");

        var events = await LocalEventsScraperService.ExtractChamberEventsAsync(page);

        events.Should().BeEmpty();
    }

    [Fact]
    public void DeduplicateEvents_ShouldMergeSameTitleAndDateAcrossSources_PreferringRicherEntry()
    {
        var perry = new CivicEvent(
            "City Hall Closed", "https://www.perry-ga.gov/calendar-all-events",
            new DateTimeOffset(2026, 7, 21, 0, 0, 0, TimeSpan.Zero), null, string.Empty,
            "Perry, GA City Calendar", null);
        var chamber = new CivicEvent(
            "CITY HALL CLOSED!", "https://chamber.robinsregion.com/events/details/x",
            new DateTimeOffset(2026, 7, 21, 9, 0, 0, TimeSpan.Zero), null, string.Empty,
            "Robins Region Chamber of Commerce", "img.png");

        var result = LocalEventsScraperService.DeduplicateEvents([perry, chamber]);

        var single = result.Should().ContainSingle().Subject;
        single.Source.Should().Be("Robins Region Chamber of Commerce");
    }

    [Fact]
    public void DeduplicateEvents_ShouldKeepDistinctEvents_OnDifferentDatesOrTitles()
    {
        var first = new CivicEvent(
            "Farmers Market", "https://chamber.robinsregion.com/events/details/a",
            new DateTimeOffset(2026, 7, 21, 9, 0, 0, TimeSpan.Zero), null, string.Empty,
            "Robins Region Chamber of Commerce", null);
        var second = new CivicEvent(
            "Farmers Market", "https://chamber.robinsregion.com/events/details/b",
            new DateTimeOffset(2026, 7, 28, 9, 0, 0, TimeSpan.Zero), null, string.Empty,
            "Robins Region Chamber of Commerce", null);

        var result = LocalEventsScraperService.DeduplicateEvents([first, second]);

        result.Should().HaveCount(2);
    }
}

// Shared across the whole "Playwright" test collection so Chromium is launched once,
// not once per test - a fresh IPage per test still gives full isolation.
public sealed class PlaywrightBrowserFixture : IAsyncLifetime
{
    public IPlaywright Playwright { get; private set; } = null!;
    public IBrowser Browser { get; private set; } = null!;

    private static readonly Lazy<int> ChromiumInstalled = new(() => Microsoft.Playwright.Program.Main(["install", "chromium"]));
    private static readonly Lazy<int> WebKitInstalled = new(() => Microsoft.Playwright.Program.Main(["install", "webkit"]));

    public async Task InitializeAsync()
    {
        // Idempotent - lets a bare `dotnet test` self-install the browser binary on a
        // fresh machine (mirrors the Docker build's --install-playwright-browsers hook),
        // though it won't install missing OS-level shared libraries the way
        // `--with-deps` does, so a fresh Linux CI runner still needs that step too.
        // The browser collections initialize separately; the Overwatch collections are serialized
        // below because two software-rendered Cesium instances competing in CI caused rotating,
        // non-reproducible click and WaitForFunction timeouts (23-11-26).
        var browserName = Environment.GetEnvironmentVariable("GWS_PLAYWRIGHT_BROWSER")?.Trim().ToLowerInvariant();
        _ = browserName == "webkit" ? WebKitInstalled.Value : ChromiumInstalled.Value;
        Playwright = await Microsoft.Playwright.Playwright.CreateAsync();
        Browser = await (browserName == "webkit" ? Playwright.Webkit : Playwright.Chromium)
            .LaunchAsync(new BrowserTypeLaunchOptions { Headless = true });
    }

    public async Task DisposeAsync()
    {
        // Null-safe: if InitializeAsync failed (e.g. a browser launch error), xUnit still calls
        // this, and a NullReferenceException here would bury the real failure.
        if (Browser is not null) await Browser.CloseAsync();
        Playwright?.Dispose();
    }
}

[CollectionDefinition("Playwright")]
public sealed class PlaywrightCollection : ICollectionFixture<PlaywrightBrowserFixture>;

// Overwatch's browser tests start Cesium on software rendering. Keep the two fixture boundaries,
// but do not run them concurrently: multiple software-rendered globes starved Chromium's renderer
// on local and GitHub runners, while every timed-out test passed immediately in isolation.
[CollectionDefinition("PlaywrightOverwatchA", DisableParallelization = true)]
public sealed class PlaywrightOverwatchCollectionA : ICollectionFixture<PlaywrightBrowserFixture>;

[CollectionDefinition("PlaywrightOverwatchB", DisableParallelization = true)]
public sealed class PlaywrightOverwatchCollectionB : ICollectionFixture<PlaywrightBrowserFixture>;
