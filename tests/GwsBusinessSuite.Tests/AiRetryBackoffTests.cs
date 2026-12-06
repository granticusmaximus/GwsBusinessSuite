using FluentAssertions;
using GwsBusinessSuite.Application.Abstractions;

namespace GwsBusinessSuite.Tests;

public sealed class AiRetryBackoffTests
{
    private sealed class Clock(DateTimeOffset now) : TimeProvider
    {
        public DateTimeOffset Now { get; set; } = now;
        public override DateTimeOffset GetUtcNow() => Now;
    }

    [Fact]
    public void AFailedItem_WaitsLongerEachTime_UpToADay_AndASuccessClearsIt()
    {
        var clock = new Clock(new DateTimeOffset(2026, 12, 6, 12, 0, 0, TimeSpan.Zero));
        var backoff = new AiRetryBackoff(clock);

        backoff.IsDue("bill").Should().BeTrue();
        backoff.Failed("bill").Should().Be(TimeSpan.FromMinutes(30));
        backoff.IsDue("bill").Should().BeFalse("it was just tried");
        backoff.IsDue("other").Should().BeTrue("only that item waits");

        clock.Now += TimeSpan.FromMinutes(30);
        backoff.IsDue("bill").Should().BeTrue();
        backoff.Failed("bill").Should().Be(TimeSpan.FromHours(1));
        for (var i = 0; i < 10; i++) backoff.Failed("bill");
        backoff.Failed("bill").Should().Be(AiRetryBackoff.Longest);

        backoff.Succeeded("bill");
        backoff.IsDue("bill").Should().BeTrue();
    }
}
