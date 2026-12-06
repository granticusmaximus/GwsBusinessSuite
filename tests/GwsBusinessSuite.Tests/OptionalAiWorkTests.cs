using FluentAssertions;
using GwsBusinessSuite.Application.Abstractions;
using GwsBusinessSuite.Infrastructure.Services;

namespace GwsBusinessSuite.Tests;

// One AI budget (06-12-26): optional extras run only when the AI is free and never queue.
public sealed class OptionalAiWorkTests
{
    [Fact]
    public async Task OptionalWork_RunsWhenTheAiIsFree_AndIsSkippedWhileItIsBusy()
    {
        var scheduler = new OllamaWorkloadScheduler();

        await using (await scheduler.AcquireAsync(OllamaWorkloadPriority.Optional))
        {
            // Free when asked: it ran. Now the AI is held, so other optional work is skipped, not queued.
            var skipped = async () => await scheduler.AcquireAsync(OllamaWorkloadPriority.Optional);
            await skipped.Should().ThrowAsync<AiBusyException>();
            scheduler.OptionalSkipped.Should().Be(1);
            scheduler.Activity.Waiting.Should().Be(0, "skipped work doesn't wait in the queue");
        }

        await using (await scheduler.AcquireAsync(OllamaWorkloadPriority.Optional)) { }
        scheduler.OptionalSkipped.Should().Be(1, "free again, so it ran");
    }

    [Fact]
    public void OptionalWork_IsBackgroundForRouting()
    {
        var scheduler = new OllamaWorkloadScheduler();
        using (scheduler.UseOptionalPriority())
            OllamaWorkloadScheduler.AmbientIsBackground.Should().BeTrue("it goes to the AI droplet first, like other background work");
        OllamaWorkloadScheduler.AmbientIsBackground.Should().BeFalse();
    }
}
