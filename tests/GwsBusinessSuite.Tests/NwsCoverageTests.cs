using FluentAssertions;
using GwsBusinessSuite.Application.Weather;

namespace GwsBusinessSuite.Tests;

public sealed class NwsCoverageTests
{
    [Theory]
    [InlineData(33.75, -84.39, true)]   // Atlanta
    [InlineData(61.2, -149.9, true)]    // Anchorage
    [InlineData(21.3, -157.86, true)]   // Honolulu
    [InlineData(18.47, -66.1, true)]    // San Juan
    [InlineData(13.44, 144.79, true)]   // Guam
    [InlineData(20, 0, false)]          // the Sahara (06-12-26: 746 warnings)
    [InlineData(51.5, -0.12, false)]    // London
    [InlineData(45.4, -75.7, true)]     // Ottawa sits inside the box; NWS answers 404, logged quietly
    public void OnlyUsPlaces_AreAskedOfNws(double latitude, double longitude, bool asked) =>
        NwsForecastService.InNwsCoverage(latitude, longitude).Should().Be(asked);
}
