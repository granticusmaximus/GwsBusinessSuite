using FluentAssertions;
using GwsBusinessSuite.Application.Abstractions;
using GwsBusinessSuite.Application.Settings;
using GwsBusinessSuite.Application.Wiki;
using GwsBusinessSuite.Infrastructure.Services;
using GwsBusinessSuite.OllamaKit;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;
using IOllamaService = GwsBusinessSuite.Application.Abstractions.IOllamaService;

namespace GwsBusinessSuite.Tests;

// Auto on the server (30-11-26, plan sentinelgpt-model-intelligence unit 3b).
public sealed class ServerAutoTests
{
    private static readonly DateTimeOffset Now = new(2026, 11, 30, 9, 0, 0, TimeSpan.FromHours(-5));
    private const string Primary = "http://dagda.tailnet.ts.net:11434";

    private static readonly OllamaModelInfo[] MacModels =
    [
        new("sentinelgpt:latest", "8B", ["completion", "vision", "tools", "thinking"], 9_600_000_000),
        new("qwen2.5-coder:latest", "7.6B", ["completion", "tools"], 4_700_000_000)
    ];

    private static readonly ModelScore[] MacScores =
    [
        new("sentinelgpt:latest", Now, [new(ModelJob.AppAction, 6, 6), new(ModelJob.Answer, 6, 6), new(ModelJob.Code, 3, 6), new(ModelJob.Reasoning, 5, 6)], 35, 2, null),
        new("qwen2.5-coder:latest", Now, [new(ModelJob.AppAction, 5, 6), new(ModelJob.Answer, 5, 6), new(ModelJob.Code, 6, 6), new(ModelJob.Reasoning, 3, 6)], 50, 1, null)
    ];

    private static MacModelScores Scores(string primary = Primary) =>
        new(Options.Create(new ServerAiOptions { PrimaryOllamaUrl = primary }), TimeProvider.System);

    [Fact]
    public void Scores_ShouldOnlyBeKept_FromAnAdminsMac_AtTheServersOwnPrimaryAddress()
    {
        var scores = Scores();
        scores.Accept("writer", isAdmin: false, Primary + "/", MacModels, MacScores, 26_000_000_000).Should().Contain("Admin");
        scores.Accept("grant", isAdmin: true, "http://someone-else.ts.net:11434/", MacModels, MacScores, 26_000_000_000).Should().Contain("another address");
        scores.Current.Should().BeNull();
        scores.LastRefusal.Should().Contain("another address");

        scores.Accept("grant", isAdmin: true, Primary + "/", MacModels, MacScores, 26_000_000_000).Should().BeNull("a trailing slash is the same Mac");
        scores.Current!.Scores.Keys.Should().BeEquivalentTo("sentinelgpt:latest", "qwen2.5-coder:latest");
        scores.LastRefusal.Should().BeNull();

        Scores(primary: "").Accept("grant", true, Primary, MacModels, MacScores, 1).Should().Contain("no primary Mac");
    }

    [Fact]
    public async Task Chooser_ShouldUseTheSettingsModel_ThenAuto_ThenTheDefault()
    {
        using var monitor = Monitor(macUp: true, dropletModels: []);
        var scores = Scores();

        (await Chooser("llama3.3:70b", scores, monitor).ChooseAsync("Fix this C# method", needsTools: true, default)).Model
            .Should().Be("llama3.3:70b", "a model set by hand in Settings wins");
        (await Chooser(null, scores, monitor).ChooseAsync("Fix this C# method", needsTools: true, default)).Model
            .Should().Be(SentinelGptDefaults.Model, "no scores from the Mac yet");

        scores.Accept("grant", true, Primary, MacModels, MacScores, 26_000_000_000);
        var code = await Chooser(null, scores, monitor).ChooseAsync("Fix the null reference in this C# method", needsTools: true, default);
        code.Model.Should().Be("qwen2.5-coder:latest");
        code.Reason.Should().StartWith("Auto: chosen for code");
        (await Chooser(null, scores, monitor).ChooseAsync("Move the launch card to Done on my board", needsTools: true, default)).Model
            .Should().Be("sentinelgpt:latest");
        (await Chooser(null, scores, null).ChooseAsync("Fix this C# method", needsTools: true, default)).Model
            .Should().Be(SentinelGptDefaults.Model, "without the Mac-first setup there's no Mac to choose for");
    }

    [Fact]
    public async Task TheBackup_ShouldAnswerWithItsDefault_WhenItLacksTheModelAutoChose()
    {
        using var monitor = Monitor(macUp: true, dropletModels: ["sentinelgpt:latest", "embeddinggemma:latest"]);
        await monitor.ProbeOnceAsync(CancellationToken.None);
        var droplet = new Recording();
        var backup = new BackupModelOllamaService(droplet, monitor, "sentinelgpt");

        await backup.GenerateAsync("qwen2.5-coder:latest", "s", "u");
        await backup.ChatAsync("sentinelgpt", []);
        await backup.EmbedAsync("embeddinggemma", ["a"]);
        await backup.PullModelAsync("qwen2.5-coder:latest");

        droplet.Models.Should().Equal("sentinelgpt", "sentinelgpt", "embeddinggemma", "qwen2.5-coder:latest");

        using var unknown = Monitor(macUp: true, dropletModels: null);
        new BackupModelOllamaService(droplet, unknown, "sentinelgpt").Use("qwen2.5-coder:latest")
            .Should().Be("qwen2.5-coder:latest", "until the droplet's list is known, the model goes as asked");
    }

    private static SentinelModelChooser Chooser(string? settingsModel, MacModelScores scores, OllamaFailoverMonitor? monitor) =>
        new(new Settings(settingsModel), scores, new Clients(_ => Json("""{"models":[]}""")), monitor);

    // dropletModels null: the droplet's model list hasn't arrived.
    private static OllamaFailoverMonitor Monitor(bool macUp, string[]? dropletModels) =>
        new(new Clients(request => request.RequestUri!.Host == "droplet" && request.RequestUri.AbsolutePath.EndsWith("/api/tags", StringComparison.Ordinal)
                ? dropletModels is null
                    ? new HttpResponseMessage(System.Net.HttpStatusCode.InternalServerError)
                    : Json("{\"models\":[" + string.Join(',', dropletModels.Select(name => $"{{\"name\":\"{name}\",\"digest\":\"d-{name}\"}}")) + "]}")
                : macUp || request.RequestUri.Host == "droplet" ? Json("""{"models":[]}""") : throw new HttpRequestException("down")),
            new OllamaWorkloadScheduler(), NullLogger<OllamaFailoverMonitor>.Instance);

    private static HttpResponseMessage Json(string body) => new(System.Net.HttpStatusCode.OK) { Content = new StringContent(body) };

    private sealed class Settings(string? model) : ISiteSettingsService
    {
        public Task<SiteSettingsView> GetSettingsAsync(CancellationToken cancellationToken = default) =>
            Task.FromResult(new SiteSettingsView(10, null, null, model, null, null, 10));

        public Task SaveSettingsAsync(SiteSettingsView settings, CancellationToken cancellationToken = default) => Task.CompletedTask;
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

    // Records which model each call asked the droplet for.
    private sealed class Recording : IOllamaService
    {
        public List<string> Models { get; } = [];

        public Task<string> GenerateAsync(string model, string systemPrompt, string userPrompt, CancellationToken ct = default)
        {
            Models.Add(model);
            return Task.FromResult("ok");
        }

        public async IAsyncEnumerable<string> GenerateStreamAsync(string model, string systemPrompt, string userPrompt,
            [System.Runtime.CompilerServices.EnumeratorCancellation] CancellationToken ct = default)
        {
            Models.Add(model);
            await Task.CompletedTask;
            yield return "ok";
        }

        public Task<IReadOnlyCollection<string>> ListModelsAsync(CancellationToken ct = default) => Task.FromResult<IReadOnlyCollection<string>>([]);

        public Task PullModelAsync(string model, CancellationToken ct = default)
        {
            Models.Add(model);
            return Task.CompletedTask;
        }

        public Task DeleteModelAsync(string model, CancellationToken ct = default) => Task.CompletedTask;

        public Task<IReadOnlyList<float[]>> EmbedAsync(string model, IReadOnlyList<string> inputs, CancellationToken ct = default)
        {
            Models.Add(model);
            return Task.FromResult<IReadOnlyList<float[]>>([[1f]]);
        }

        public Task<string> GenerateImageAsync(string model, string prompt, CancellationToken ct = default) => Task.FromResult(string.Empty);

        public Task<OllamaChatResponse> ChatAsync(string model, IReadOnlyList<GwsBusinessSuite.Application.Abstractions.OllamaChatMessage> messages,
            IReadOnlyList<GwsBusinessSuite.Application.Abstractions.OllamaToolDefinition>? tools = null, CancellationToken ct = default)
        {
            Models.Add(model);
            return Task.FromResult(new OllamaChatResponse("ok", []));
        }
    }
}
