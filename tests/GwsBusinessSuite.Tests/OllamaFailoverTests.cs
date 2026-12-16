using System.Runtime.CompilerServices;
using FluentAssertions;
using GwsBusinessSuite.Application.Abstractions;
using GwsBusinessSuite.Infrastructure.Services;
using Microsoft.Extensions.Logging.Abstractions;

namespace GwsBusinessSuite.Tests;

// Mac first, AI droplet second (13-11-26).
public sealed class OllamaFailoverTests
{
    private static readonly DateTimeOffset At = new(2026, 11, 13, 12, 0, 0, TimeSpan.Zero);

    private static OllamaFailoverMonitor Monitor(Func<HttpRequestMessage, HttpResponseMessage>? respond = null) =>
        new(new Clients(respond ?? (_ => new HttpResponseMessage(System.Net.HttpStatusCode.OK) { Content = new StringContent("{\"models\":[]}") })),
            new OllamaWorkloadScheduler(), NullLogger<OllamaFailoverMonitor>.Instance);

    private static FailoverOllamaService Service(Fake mac, Fake droplet, OllamaFailoverMonitor monitor, TimeSpan? primaryTimeout = null) =>
        new(mac, droplet, monitor, NullLogger<FailoverOllamaService>.Instance, primaryResponseTimeout: primaryTimeout);

    [Fact]
    public void Circuit_ShouldGoDownAfterThreeMisses_AndComeBackAfterThreeAnswers()
    {
        var state = OllamaFailoverMonitor.CircuitState.Initial;
        state = state.After(false, At); state.Up.Should().BeTrue("one miss is a blip");
        state = state.After(false, At); state.Up.Should().BeTrue("two misses can be a busy Mac (06-12-26)");
        state = state.After(false, At); state.Up.Should().BeFalse();
        state = state.After(true, At).After(true, At); state.Up.Should().BeFalse("not yet steady");
        state = state.After(false, At).After(true, At).After(true, At); state.Up.Should().BeFalse("a miss restarts the count");
        state = state.After(true, At); state.Up.Should().BeTrue();
    }

    [Fact]
    public async Task AConnectionFailureOnTheMac_ShouldAnswerFromTheDroplet_AndMarkTheMacDown()
    {
        using var monitor = Monitor();
        var lost = monitor.PrimaryLostToken;
        var service = Service(new Fake("mac", new HttpRequestException("refused")), new Fake("droplet"), monitor);

        (await service.GenerateAsync("sentinelgpt", "s", "u")).Should().Be("droplet");
        monitor.PrimaryUp.Should().BeFalse();
        lost.IsCancellationRequested.Should().BeTrue("requests still waiting on the Mac move too");
        (await service.GenerateAsync("sentinelgpt", "s", "u")).Should().Be("droplet", "the Mac isn't asked while it's down");
    }

    [Fact]
    public async Task AnErrorAnswerFromAMacThatsThere_ShouldUseTheDroplet_WithoutMarkingTheMacDown()
    {
        using var monitor = Monitor();
        var service = Service(new Fake("mac", new InvalidOperationException("model not found")), new Fake("droplet"), monitor);

        (await service.GenerateAsync("qwen3:14b", "s", "u")).Should().Be("droplet");
        monitor.PrimaryUp.Should().BeTrue();
    }

    [Fact]
    public async Task TheCallersOwnCancellation_ShouldNotFallBack()
    {
        using var monitor = Monitor();
        using var cancelled = new CancellationTokenSource();
        await cancelled.CancelAsync();
        var droplet = new Fake("droplet");
        var service = Service(new Fake("mac", new OperationCanceledException()), droplet, monitor);

        await FluentActions.Awaiting(() => service.GenerateAsync("m", "s", "u", cancelled.Token)).Should().ThrowAsync<OperationCanceledException>();
        droplet.Calls.Should().Be(0);
    }

    [Fact]
    public async Task AReachableButStalledMac_ShouldHandTheRequestToTheDropletBeforeTheCallersDeadline()
    {
        using var monitor = Monitor();
        var mac = new Fake("mac", waitUntilCancelled: true);
        var droplet = new Fake("droplet");
        var service = Service(mac, droplet, monitor, TimeSpan.FromMilliseconds(25));
        using var overall = new CancellationTokenSource(TimeSpan.FromSeconds(2));

        (await service.GenerateAsync("sentinelgpt", "s", "World News", overall.Token)).Should().Be("droplet");

        mac.Calls.Should().Be(1);
        droplet.Calls.Should().Be(1);
        overall.IsCancellationRequested.Should().BeFalse("the backup answered inside the caller's independent budget");
        monitor.PrimaryUp.Should().BeFalse("a runner that accepts the request but never answers is unavailable");
    }

    [Fact]
    public async Task AStalledMacStream_ShouldFallBackBeforeShowingAnyWords()
    {
        using var monitor = Monitor();
        var service = Service(new Fake("mac", waitUntilCancelled: true), new Fake("droplet"), monitor, TimeSpan.FromMilliseconds(25));

        (await Collect(service.GenerateStreamAsync("sentinelgpt", "s", "u"))).Should().Equal("droplet");
    }

    [Fact]
    public async Task AnActivelyStreamingMac_ShouldNotBeKilledByTheIdleResponseTimeout()
    {
        using var monitor = Monitor();
        var mac = new Fake("mac", streamChunks: ["part-1 ", "part-2 ", "part-3"], chunkDelay: TimeSpan.FromMilliseconds(30));
        var droplet = new Fake("droplet");
        // Total stream time (~90 ms) exceeds the 55 ms per-chunk idle timeout, so resetting on each
        // chunk keeps an active long article generation alive without marking the Mac down.
        var service = Service(mac, droplet, monitor, TimeSpan.FromMilliseconds(55));

        (await Collect(service.GenerateStreamAsync("sentinelgpt", "s", "u"))).Should().Equal("part-1 ", "part-2 ", "part-3");
        droplet.Calls.Should().Be(0);
        monitor.PrimaryUp.Should().BeTrue();
    }

    [Fact]
    public async Task Streams_ShouldFallBackBeforeTheFirstWord_ButNotAfter()
    {
        using var monitor = Monitor();
        var before = Service(new Fake("mac", new HttpRequestException("refused")), new Fake("droplet"), monitor);
        (await Collect(before.GenerateStreamAsync("m", "s", "u"))).Should().Equal("droplet");

        using var monitor2 = Monitor();
        var after = Service(new Fake("mac", new HttpRequestException("gone"), failAfterFirstWord: true), new Fake("droplet"), monitor2);
        await FluentActions.Awaiting(() => Collect(after.GenerateStreamAsync("m", "s", "u")))
            .Should().ThrowAsync<InvalidOperationException>().WithMessage(FailoverOllamaService.MidAnswerMessage);
    }

    [Fact]
    public async Task ChatStreams_ShouldStartOnTheMac_AndMoveToTheDropletBeforeAnyText()
    {
        using var monitor = Monitor();
        var up = Service(new Fake("mac"), new Fake("droplet"), monitor);
        OllamaChatStreaming.Join(await CollectChat(up.ChatStreamAsync("sentinelgpt", [new OllamaChatMessage("user", "hi")])))
            .Content.Should().Be("mac");

        using var monitor2 = Monitor();
        var refused = Service(new Fake("mac", new HttpRequestException("refused")), new Fake("droplet"), monitor2);
        OllamaChatStreaming.Join(await CollectChat(refused.ChatStreamAsync("sentinelgpt", [new OllamaChatMessage("user", "hi")])))
            .Content.Should().Be("droplet");
    }

    private static async Task<List<OllamaChatDelta>> CollectChat(IAsyncEnumerable<OllamaChatDelta> stream)
    {
        var pieces = new List<OllamaChatDelta>();
        await foreach (var piece in stream) pieces.Add(piece);
        return pieces;
    }

    // 19-11-26 (Grant): "the macOS ollama models are used first, and the ai droplet is only as a
    // backup". Every kind of request starts on the Mac, SentinelGPT's chat (its first round used to
    // start on the droplet) and short ones included; the droplet answers only when the Mac can't.
    [Fact]
    public async Task EveryRequest_ShouldGoToTheMacFirst_AndTheDropletOnlyBacksItUp()
    {
        using var monitor = Monitor();
        var mac = new Fake("mac");
        var droplet = new Fake("droplet");
        var service = Service(mac, droplet, monitor);

        (await service.GenerateAsync("sentinelgpt", "short", "question")).Should().Be("mac");
        (await service.GenerateAsync("sentinelgpt", "s", "u", 8192)).Should().Be("mac");
        (await Collect(service.GenerateStreamAsync("sentinelgpt", "s", "u"))).Should().Equal("mac");
        (await Collect(service.GenerateStreamAsync("sentinelgpt", "s", "u", 200))).Should().Equal("mac");
        (await service.ChatAsync("sentinelgpt", [new OllamaChatMessage("user", "hi")])).Content.Should().Be("mac");
        (await service.ChatAsync("sentinelgpt", [new OllamaChatMessage("user", "hi")],
            [new OllamaToolDefinition("search", "Search", "{}")])).Content.Should().Be("mac");
        await service.WarmModelAsync("sentinelgpt");
        (await service.GenerateImageAsync("x/z-image-turbo", "a map")).Should().Be("mac");
        (await service.ListModelsAsync()).Should().Equal("mac");

        droplet.Calls.Should().Be(0, "the droplet is only the backup");
        mac.Calls.Should().Be(7, "generate, stream, chat and warm-up were all asked of the Mac");

        using var monitor2 = Monitor();
        var down = new Fake("droplet");
        var fallback = Service(new Fake("mac", new HttpRequestException("refused")), down, monitor2);
        (await fallback.ChatAsync("sentinelgpt", [new OllamaChatMessage("user", "hi")])).Content.Should().Be("droplet");
        down.Calls.Should().Be(1);
    }

    // 19-11-26: the AI health page's job log says which machine answered and how each job ended.
    // 04-12-26 (Grant): background work (inside UseBackgroundPriority) goes to the droplet first, so
    // the Mac's on-demand Ollama only starts for what a person asks; the Mac covers a droplet that
    // can't answer. A person's own requests still start on the Mac.
    [Fact]
    public async Task BackgroundWork_ShouldGoToTheDropletFirst_WithTheMacAsItsBackup()
    {
        using var monitor = Monitor();
        var mac = new Fake("mac");
        var droplet = new Fake("droplet");
        var service = Service(mac, droplet, monitor);
        var scheduler = new OllamaWorkloadScheduler();

        using (scheduler.UseBackgroundPriority())
        {
            (await service.GenerateAsync("sentinelgpt", "s", "summarise the news")).Should().Be("droplet");
            (await service.ChatAsync("sentinelgpt", [new OllamaChatMessage("user", "hot take")])).Content.Should().Be("droplet");
            (await Collect(service.GenerateStreamAsync("sentinelgpt", "s", "u"))).Should().Equal("droplet");
        }
        mac.Calls.Should().Be(0, "background work doesn't wake the Mac");

        (await service.ChatAsync("sentinelgpt", [new OllamaChatMessage("user", "a person asking")])).Content.Should().Be("mac");
        mac.Calls.Should().Be(1);

        using var monitor2 = Monitor();
        var backupMac = new Fake("mac");
        var failing = Service(backupMac, new Fake("droplet", new HttpRequestException("model not found")), monitor2);
        using (scheduler.UseBackgroundPriority())
            (await failing.GenerateAsync("moondream", "s", "u")).Should().Be("mac", "the Mac covers what the droplet can't do");
    }

    [Fact]
    public async Task JobLog_ShouldRecordTheMachine_AndAHandOver()
    {
        using var monitor = Monitor();
        var log = new OllamaJobLog();
        var service = new FailoverOllamaService(new Fake("mac"), new Fake("droplet"), monitor, NullLogger<FailoverOllamaService>.Instance, log);
        await service.GenerateAsync("sentinelgpt", "s", "u");
        await Collect(service.GenerateStreamAsync("sentinelgpt", "s", "u"));

        using var monitor2 = Monitor();
        var down = new FailoverOllamaService(new Fake("mac", new HttpRequestException("refused")), new Fake("droplet"), monitor2,
            NullLogger<FailoverOllamaService>.Instance, log);
        await down.ChatAsync("sentinelgpt", [new OllamaChatMessage("user", "hi")]);

        log.Recent().Select(j => (j.Operation, j.Machine, j.Outcome)).Should().Equal(
            ("chat", OllamaMachines.Droplet, OllamaJobOutcomes.Answered),
            ("chat", OllamaMachines.Mac, OllamaJobOutcomes.HandedOver),
            ("stream", OllamaMachines.Mac, OllamaJobOutcomes.Answered),
            ("generate", OllamaMachines.Mac, OllamaJobOutcomes.Answered));
        log.Recent().Single(j => j.Outcome == OllamaJobOutcomes.HandedOver).Error.Should().Contain("refused");
        var summary = log.Summary(TimeSpan.FromDays(1));
        summary.Single(m => m.Machine == OllamaMachines.Mac).Should().Match<OllamaMachineSummary>(m => m.Jobs == 3 && m.HandedOver == 1);
        summary.Single(m => m.Machine == OllamaMachines.Droplet).Jobs.Should().Be(1);
    }

    [Fact]
    public void AiHealthWarnings_ShouldFlagALongMacOutage_OrABurstOfFailures()
    {
        var now = At;
        AiHealthWarnings.For(true, null, [], now).Should().BeNull();
        AiHealthWarnings.For(false, now.AddMinutes(-5), [], now).Should().BeNull("a short blip isn't worth a warning");
        AiHealthWarnings.For(false, now.AddMinutes(-20), [], now).Should().Contain("hasn't answered for 20 minutes");
        var failures = Enumerable.Range(0, 5).Select(i => new OllamaJob(now.AddMinutes(-i), "chat", "m", OllamaMachines.Mac, 10, OllamaJobOutcomes.Failed, null)).ToList();
        AiHealthWarnings.For(true, null, failures, now).Should().Contain("5 jobs failed");
    }

    [Fact]
    public void NothingCanAskForTheDropletFirst()
    {
        var root = Path.GetFullPath(Path.Combine(AppContext.BaseDirectory, "../../../../.."));
        var failover = File.ReadAllText(Path.Combine(root, "src/GwsBusinessSuite.Infrastructure/Services/OllamaFailover.cs"));
        failover.Should().NotContain("DropletFirst").And.NotContain("PreferDroplet");
        File.Exists(Path.Combine(root, "src/GwsBusinessSuite.Application/Abstractions/OllamaComputeRouting.cs"))
            .Should().BeFalse("the per-request route hint (PreferDroplet) was removed so no feature can start on the droplet");
    }

    [Fact]
    public async Task Embeddings_ShouldStayOnTheDroplet_AndOnlyMoveToAMacWithTheSameModel()
    {
        using var monitor = Monitor();
        var mac = new Fake("mac");
        var service = Service(mac, new Fake("droplet", new HttpRequestException("down")), monitor);

        await FluentActions.Awaiting(() => service.EmbedAsync("embeddinggemma", ["a"])).Should().ThrowAsync<HttpRequestException>("the Mac's build differs");
        mac.Calls.Should().Be(0);

        using var same = Monitor(_ => new HttpResponseMessage(System.Net.HttpStatusCode.OK)
            { Content = new StringContent("""{"models":[{"name":"embeddinggemma:latest","digest":"abc"}]}""") });
        await same.ProbeOnceAsync(CancellationToken.None);
        same.SameModelOnBoth("embeddinggemma").Should().BeTrue();
        (await Service(new Fake("mac"), new Fake("droplet", new HttpRequestException("down")), same).EmbedAsync("embeddinggemma", ["a"]))
            .Should().ContainSingle();
    }

    [Fact]
    public async Task TheTrail_ShouldNameWhichMachineAnsweredEachCall_ButNotEmbeddingsOrOtherWork()
    {
        using var monitor = Monitor();
        var onMac = Service(new Fake("mac"), new Fake("droplet"), monitor);
        using var monitor2 = Monitor();
        var handedOver = Service(new Fake("mac", new InvalidOperationException("model not found")), new Fake("droplet"), monitor2);

        // Another piece of work's calls stay on its own trail.
        var other = await Task.Run(async () =>
        {
            var mine = OllamaMachineTrail.Begin();
            await handedOver.GenerateAsync("m", "s", "u");
            return mine;
        });

        var trail = OllamaMachineTrail.Begin();
        await onMac.GenerateAsync("m", "s", "u");
        await Collect(onMac.GenerateStreamAsync("m", "s", "u"));
        await onMac.EmbedAsync("embeddinggemma", ["a"]);
        await onMac.WarmModelAsync("m");
        await handedOver.GenerateAsync("m", "s", "u");

        trail.Uses.Should().Equal(new OllamaMachineUse(OllamaMachineTrail.ServerMac, 2), new OllamaMachineUse(OllamaMachineTrail.Backup, 1));
        other.Uses.Should().Equal(new OllamaMachineUse(OllamaMachineTrail.Backup, 1));
    }

    [Fact]
    public async Task Probes_ShouldMarkAQuietMacDownAndBack()
    {
        var macAnswers = false;
        using var monitor = Monitor(request => request.RequestUri!.Host == "mac" && !macAnswers
            ? throw new HttpRequestException("timeout")
            : new HttpResponseMessage(System.Net.HttpStatusCode.OK) { Content = new StringContent("{\"models\":[]}") });

        for (var i = 0; i < OllamaFailoverMonitor.DownAfterMisses; i++) await monitor.ProbeOnceAsync(CancellationToken.None);
        monitor.PrimaryUp.Should().BeFalse();
        macAnswers = true;
        for (var i = 0; i < OllamaFailoverMonitor.UpAfterAnswers; i++) await monitor.ProbeOnceAsync(CancellationToken.None);
        monitor.PrimaryUp.Should().BeTrue();
        monitor.PrimaryLostToken.IsCancellationRequested.Should().BeFalse("a fresh token once it's back");
    }

    private static async Task<List<string>> Collect(IAsyncEnumerable<string> stream)
    {
        var pieces = new List<string>();
        await foreach (var piece in stream) pieces.Add(piece);
        return pieces;
    }

    // 19-11-26: the Mac's Tailscale had stopped and the droplet carried everything for hours with one
    // log line at the start. While the Mac stays unreachable the monitor says so again every hour.
    [Fact]
    public async Task AMacThatStaysDown_ShouldBeReportedAgainEveryHour()
    {
        var time = new MovableTime(At);
        var log = new WarningLog();
        using var monitor = new OllamaFailoverMonitor(new SplitClients(), new OllamaWorkloadScheduler(), log, time: time);

        for (var i = 0; i < OllamaFailoverMonitor.DownAfterMisses; i++) await monitor.ProbeOnceAsync(CancellationToken.None);
        monitor.PrimaryUp.Should().BeFalse();
        log.Reminders.Should().Be(0, "the first hour down is routine (power gate, sleep)");
        log.Warnings.Should().Be(0, "the Mac going quiet is logged as information, not a warning");

        time.Advance(TimeSpan.FromMinutes(61));
        await monitor.ProbeOnceAsync(CancellationToken.None);
        time.Advance(TimeSpan.FromMinutes(30));
        await monitor.ProbeOnceAsync(CancellationToken.None);
        log.Reminders.Should().Be(1, "once an hour, not every probe");

        time.Advance(TimeSpan.FromMinutes(31));
        await monitor.ProbeOnceAsync(CancellationToken.None);
        log.Reminders.Should().Be(2);
    }

    private sealed class MovableTime(DateTimeOffset start) : TimeProvider
    {
        private DateTimeOffset _now = start;
        public override DateTimeOffset GetUtcNow() => _now;
        public void Advance(TimeSpan by) => _now += by;
    }

    // The Mac's client fails to connect; the droplet's answers.
    private sealed class SplitClients : IHttpClientFactory
    {
        public HttpClient CreateClient(string name) => new(new Answer(name == OllamaFailoverMonitor.PrimaryClient))
            { BaseAddress = new Uri("http://ollama.test/") };

        private sealed class Answer(bool fail) : HttpMessageHandler
        {
            protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken) =>
                fail ? throw new HttpRequestException("unreachable")
                    : Task.FromResult(new HttpResponseMessage(System.Net.HttpStatusCode.OK) { Content = new StringContent("{\"models\":[]}") });
        }
    }

    private sealed class WarningLog : Microsoft.Extensions.Logging.ILogger<OllamaFailoverMonitor>
    {
        public int Reminders { get; private set; }
        public int Warnings { get; private set; }
        public IDisposable? BeginScope<TState>(TState state) where TState : notnull => null;
        public bool IsEnabled(Microsoft.Extensions.Logging.LogLevel logLevel) => true;
        public void Log<TState>(Microsoft.Extensions.Logging.LogLevel logLevel, Microsoft.Extensions.Logging.EventId eventId, TState state,
            Exception? exception, Func<TState, Exception?, string> formatter)
        {
            if (logLevel != Microsoft.Extensions.Logging.LogLevel.Warning) return;
            Warnings++;
            if (formatter(state, exception).Contains("has been unreachable", StringComparison.Ordinal)) Reminders++;
        }
    }

    private sealed class Clients(Func<HttpRequestMessage, HttpResponseMessage> respond) : IHttpClientFactory
    {
        public HttpClient CreateClient(string name) => new(new Handler(respond))
            { BaseAddress = new Uri(name == OllamaFailoverMonitor.PrimaryClient ? "http://mac/" : "http://droplet/") };
    }

    private sealed class Handler(Func<HttpRequestMessage, HttpResponseMessage> respond) : HttpMessageHandler
    {
        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken) =>
            Task.FromResult(respond(request));
    }

    private sealed class Fake(
        string name,
        Exception? fail = null,
        bool failAfterFirstWord = false,
        bool waitUntilCancelled = false,
        IReadOnlyList<string>? streamChunks = null,
        TimeSpan? chunkDelay = null) : IOllamaService
    {
        public int Calls { get; private set; }

        public async Task<string> GenerateAsync(string model, string systemPrompt, string userPrompt, CancellationToken ct = default)
        {
            Calls++;
            if (waitUntilCancelled) await Task.Delay(Timeout.InfiniteTimeSpan, ct);
            if (fail is not null) throw fail;
            return name;
        }

        public async IAsyncEnumerable<string> GenerateStreamAsync(string model, string systemPrompt, string userPrompt, [EnumeratorCancellation] CancellationToken ct = default)
        {
            Calls++;
            await Task.Yield();
            if (waitUntilCancelled) await Task.Delay(Timeout.InfiniteTimeSpan, ct);
            if (fail is not null && !failAfterFirstWord) throw fail;
            if (streamChunks is not null)
            {
                foreach (var chunk in streamChunks)
                {
                    if (chunkDelay is { } delay) await Task.Delay(delay, ct);
                    yield return chunk;
                }
                yield break;
            }
            yield return name;
            if (fail is not null) throw fail;
        }

        public Task<IReadOnlyList<float[]>> EmbedAsync(string model, IReadOnlyList<string> inputs, CancellationToken ct = default)
        {
            Calls++;
            return fail is null ? Task.FromResult<IReadOnlyList<float[]>>([[1f]]) : Task.FromException<IReadOnlyList<float[]>>(fail);
        }

        public async Task<OllamaChatResponse> ChatAsync(string model, IReadOnlyList<OllamaChatMessage> messages,
            IReadOnlyList<OllamaToolDefinition>? tools = null, CancellationToken ct = default) =>
            new(await GenerateAsync(model, "", "", ct), []);

        public async Task WarmModelAsync(string model, CancellationToken ct = default) => await GenerateAsync(model, "", "", ct);

        public Task<IReadOnlyCollection<string>> ListModelsAsync(CancellationToken ct = default) => Task.FromResult<IReadOnlyCollection<string>>([name]);
        public Task PullModelAsync(string model, CancellationToken ct = default) => Task.CompletedTask;
        public Task DeleteModelAsync(string model, CancellationToken ct = default) => Task.CompletedTask;
        public Task<string> GenerateImageAsync(string model, string prompt, CancellationToken ct = default) => Task.FromResult(name);
    }
}
