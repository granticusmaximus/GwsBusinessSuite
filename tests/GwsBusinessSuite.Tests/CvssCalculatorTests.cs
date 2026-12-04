using FluentAssertions;
using GwsBusinessSuite.Application.ThreatIntel;

namespace GwsBusinessSuite.Tests;

public sealed class CvssCalculatorTests
{
    // Scores from FIRST's CVSS 3.1 calculator and NVD records.
    [Theory]
    [InlineData("CVSS:3.1/AV:N/AC:L/PR:N/UI:N/S:U/C:H/I:H/A:H", 9.8, "Critical")]
    [InlineData("CVSS:3.1/AV:N/AC:L/PR:N/UI:N/S:C/C:H/I:H/A:H", 10.0, "Critical")]
    [InlineData("CVSS:3.1/AV:L/AC:L/PR:L/UI:N/S:U/C:H/I:H/A:H", 7.8, "High")]
    [InlineData("CVSS:3.1/AV:N/AC:L/PR:N/UI:R/S:C/C:L/I:L/A:N", 6.1, "Medium")]
    [InlineData("CVSS:3.0/AV:N/AC:H/PR:N/UI:N/S:U/C:H/I:N/A:N", 5.9, "Medium")]
    [InlineData("AV:P/AC:H/PR:H/UI:R/S:U/C:L/I:N/A:N", 1.6, "Low")]
    [InlineData("CVSS:3.1/AV:N/AC:L/PR:N/UI:N/S:U/C:N/I:N/A:N", 0.0, "None")]
    [InlineData("CVSS:3.1/AV:N/AC:L/PR:L/UI:N/S:C/C:L/I:L/A:N/E:P", 6.4, "Medium")]
    public void Score_MatchesTheReferenceCalculator(string vector, double expected, string severity)
    {
        var parsed = CvssCalculator.Parse(vector);
        parsed.Should().NotBeNull();
        var score = CvssCalculator.Score(parsed!);
        score.Base.Should().Be(expected);
        score.Severity.Should().Be(severity);
    }

    [Theory]
    [InlineData("")]
    [InlineData("CVSS:2.0/AV:N/AC:L/PR:N/UI:N/S:U/C:H/I:H/A:H")]
    [InlineData("CVSS:3.1/AV:N/AC:L/PR:N/UI:N/S:U/C:H/I:H")]
    [InlineData("CVSS:3.1/AV:X/AC:L/PR:N/UI:N/S:U/C:H/I:H/A:H")]
    [InlineData("CVSS:3.1/AV:N/AV:L/AC:L/PR:N/UI:N/S:U/C:H/I:H/A:H")]
    public void Parse_RefusesIncompleteOrInvalidVectors(string vector) => CvssCalculator.Parse(vector).Should().BeNull();

    [Fact]
    public void Vector_RoundTripsAndRoundupAvoidsFloatDrift()
    {
        CvssCalculator.Parse(CvssVector.Default.ToString()).Should().Be(CvssVector.Default);
        CvssCalculator.Roundup(4.000000001).Should().Be(4.0);
        CvssCalculator.Roundup(4.02).Should().Be(4.1);
    }
}
