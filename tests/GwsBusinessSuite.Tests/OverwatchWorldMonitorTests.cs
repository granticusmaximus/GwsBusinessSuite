using FluentAssertions;
using GwsBusinessSuite.Application.Overwatch;

namespace GwsBusinessSuite.Tests;

// Phase B Overwatch WorldMonitor & Gods-Eye-View tests (18-12-26):
//   - Country Instability Index (CII, 0-100) scoring & tiers
//   - Multi-domain Focal Point Convergence detection
//   - Situation Lens Presets & Tactical Optics modes
//   - Natural-Language Spatial Command Parser
public sealed class OverwatchWorldMonitorTests
{
    [Fact]
    public void CountryInstabilityIndex_ScoresMultiDomainSignals_AndClassifiesTiers()
    {
        var critical = WorldMonitorEngine.ScoreCountry(new CountryInstabilityInput(
            "UA", "Ukraine", 48.37, 31.16,
            ConflictEvents: 12, NewsStories: 10, InternetOutages: 2, SanctionsEntities: 250,
            HumanitarianAlerts: 5, TravelAdvisoryLevel: 4, HasReportingBlackout: true));

        critical.Score.Should().BeGreaterThanOrEqualTo(85);
        critical.Tier.Should().Be("CRITICAL");
        critical.Drivers.Should().Contain(d => d.Contains("conflict")).And.Contain(d => d.Contains("blackout"));

        var guarded = WorldMonitorEngine.ScoreCountry(new CountryInstabilityInput(
            "CH", "Switzerland", 46.8, 8.2,
            ConflictEvents: 0, NewsStories: 1, InternetOutages: 0, SanctionsEntities: 0,
            HumanitarianAlerts: 0, TravelAdvisoryLevel: 1));

        guarded.Score.Should().BeLessThan(25);
        guarded.Tier.Should().Be("GUARDED");
    }

    [Fact]
    public void FocalPoints_SurfacesMultiDomainCountries_AndStressedChokepoints()
    {
        var c1 = WorldMonitorEngine.ScoreCountry(new CountryInstabilityInput(
            "IR", "Iran", 32.4, 53.6, ConflictEvents: 5, NewsStories: 6, InternetOutages: 2,
            SanctionsEntities: 180, HumanitarianAlerts: 0, TravelAdvisoryLevel: 4));
        var c2 = WorldMonitorEngine.ScoreCountry(new CountryInstabilityInput(
            "JP", "Japan", 36.2, 138.2, ConflictEvents: 0, NewsStories: 1, InternetOutages: 0,
            SanctionsEntities: 0, HumanitarianAlerts: 0, TravelAdvisoryLevel: 1));

        var focal = WorldMonitorEngine.DetectFocalPoints([c1, c2],
            [("Strait of Hormuz", "IR", 26.56, 56.25, "Vessel transits down 28% vs prior month")]);

        focal.Should().HaveCount(2);
        focal[0].CountryCode.Should().Be("IR");
        focal[0].DomainCount.Should().BeGreaterThanOrEqualTo(4);
        focal.Should().Contain(f => f.Title.Contains("Strait of Hormuz"));
    }

    [Fact]
    public void SpatialCommandParser_ParsesLandmarks_Layers_Optics_Presets_AndTargetLocks()
    {
        var plan = OverwatchCommandParser.Parse("Fly to Strait of Hormuz, enable chokepoints + ships + FLIR");
        plan.FlyToTarget.Should().NotBeNull();
        plan.FlyToTarget!.Name.Should().Be("Strait of Hormuz");
        plan.OpticsMode.Should().Be(OverwatchOpticsModes.Flir);
        plan.EnableLayers.Should().Contain(["chokepoints", "ships"]);

        var iss = OverwatchCommandParser.Parse("Track ISS with satellites and NVG");
        iss.LockTargetName.Should().Be("ISS");
        iss.EnableLayers.Should().Contain("satellites");
        iss.OpticsMode.Should().Be(OverwatchOpticsModes.Nvg);

        var cii = OverwatchCommandParser.Parse("Show geopolitical instability");
        cii.PresetKey.Should().Be("geopolitical");
        cii.EnableCii.Should().BeTrue();

        var release = OverwatchCommandParser.Parse("Release lock");
        release.ReleaseLock.Should().BeTrue();

        var fallback = OverwatchCommandParser.Parse("Fly to Springfield, Missouri");
        fallback.FlyToTarget.Should().BeNull();
        fallback.GeocodeQuery.Should().Be("Springfield, Missouri");
    }

    [Fact]
    public void OpticsAndPresets_ExposeExpectedTacticalOptions()
    {
        OverwatchOpticsModes.All.Select(o => o.Key).Should().Contain(["standard", "flir", "nvg", "crt", "noir"]);
        OverwatchPresets.All.Select(p => p.Key).Should().Contain(["geopolitical", "maritime", "cyber", "aerospace", "sanctions"]);
    }
}
