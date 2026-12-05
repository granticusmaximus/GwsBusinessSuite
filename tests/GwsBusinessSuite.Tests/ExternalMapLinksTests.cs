using FluentAssertions;
using GwsBusinessSuite.Application.Overwatch;

namespace GwsBusinessSuite.Tests;

public sealed class ExternalMapLinksTests
{
    [Fact]
    public void For_BuildsEachServicesLink_WithInvariantCoordinates()
    {
        var links = ExternalMapLinks.For(51.507351, -0.127758);

        links.Select(l => l.Name).Should().Equal("Google Maps", "Street View", "Google Earth", "Bing", "Apple Maps", "OpenStreetMap");
        links.Should().OnlyContain(l => l.Url.StartsWith("https://", StringComparison.Ordinal) && l.Url.Contains("51.507351"));
        links.Single(l => l.Name == "Bing").Url.Should().Contain("cp=51.507351~-0.127758");
        ExternalMapLinks.For(91, 0).Should().BeEmpty();
    }
}
