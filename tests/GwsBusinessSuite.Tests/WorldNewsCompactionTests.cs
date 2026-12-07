using FluentAssertions;

namespace GwsBusinessSuite.Tests;

public sealed class WorldNewsCompactionTests
{
    private static readonly DateTimeOffset Now = new(2026, 12, 6, 12, 0, 0, TimeSpan.Zero);

    [Fact]
    public void TheDatabase_IsCompactedWeekly_EvenWhenLittleWasReleased()
    {
        GwsBusinessSuite.Infrastructure.Services.WorldNewsService.CompactDue(600, null, Now).Should().BeTrue("never compacted yet");
        GwsBusinessSuite.Infrastructure.Services.WorldNewsService.CompactDue(600, Now.AddDays(-2), Now).Should().BeFalse();
        GwsBusinessSuite.Infrastructure.Services.WorldNewsService.CompactDue(600, Now.AddDays(-8), Now).Should().BeTrue("a week has passed");
        GwsBusinessSuite.Infrastructure.Services.WorldNewsService.CompactDue(20_000, Now.AddDays(-1), Now).Should().BeTrue("a big release compacts at once");
    }
}
