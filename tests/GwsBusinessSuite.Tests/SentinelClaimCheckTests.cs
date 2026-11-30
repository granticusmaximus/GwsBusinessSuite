using FluentAssertions;
using GwsBusinessSuite.Application.SentinelAgent;

namespace GwsBusinessSuite.Tests;

// Checking an answer's figures against what was found (30-11-26, plan sentinelgpt-model-intelligence unit 8).
public sealed class SentinelClaimCheckTests
{
    [Fact]
    public void Figures_ShouldPickOutAmountsDatesTimesAndNumbers_ButNotListNumbersYearsOrLinks()
    {
        SentinelClaimCheck.Figures("1. The roof is $8,400, due 12-01-27 at 9:30 for 3 crews (42%) in 2027. See [the note](/admin/crm/notes/15).")
            .Should().Equal("12-01-27", "9:30", "$8,400", "42%");
    }

    [Fact]
    public void Check_ShouldMatchFiguresByValue_WhateverTheirFormat()
    {
        string[] sources = ["""{"total":8400.00,"due":"2027-01-12T09:30:00","crews":3}"""];

        SentinelClaimCheck.Check("The roof is $8,400, due 12-01-27 at 09:30.", sources).Passed.Should().BeTrue();
        var wrong = SentinelClaimCheck.Check("The roof is $8,600, due 13-01-27 at 09:30.", sources);
        wrong.Unconfirmed.Should().Equal("13-01-27", "$8,600");
        wrong.Sources.Should().Be(1);
        SentinelClaimCheck.Check("You said the budget was 12,000.", ["Keep it under 12,000 please"]).Passed.Should().BeTrue(
            "a figure the person gave counts as found");
    }
}
