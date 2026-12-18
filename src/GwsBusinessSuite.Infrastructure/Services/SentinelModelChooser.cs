using GwsBusinessSuite.Application.Abstractions;
using GwsBusinessSuite.Application.Settings;
using GwsBusinessSuite.Application.Wiki;
using Microsoft.Extensions.Options;
using Kit = GwsBusinessSuite.OllamaKit;

namespace GwsBusinessSuite.Infrastructure.Services;

// The Mac's model scorecard, as its Mac app last sent it (30-11-26, plan sentinelgpt-model-intelligence
// unit 3b). Kept only from an Admin's Mac at the address the server itself uses as its primary
// (ServerAi:PrimaryOllamaUrl), because these scores steer the server's model choice for everyone.
// In memory: the Mac app sends it again when it starts, every half hour and after a scoring run.
public sealed class MacModelScores(IOptions<ServerAiOptions> options, TimeProvider time)
{
    public sealed record Report(string Username, string Address, IReadOnlyList<Kit.OllamaModelInfo> Models,
        IReadOnlyDictionary<string, Kit.ModelScore> Scores, long MemoryBudgetBytes, DateTimeOffset ReceivedAt);

    private Report? _current;
    private string? _lastRefusal;

    public Report? Current => Volatile.Read(ref _current);

    // Why the last report wasn't used, for the AI health page; null once one is.
    public string? LastRefusal => Volatile.Read(ref _lastRefusal);

    // Null when accepted; otherwise why not.
    public string? Accept(string username, bool isAdmin, string address, IReadOnlyList<Kit.OllamaModelInfo> models,
        IReadOnlyList<Kit.ModelScore> scores, long memoryBudgetBytes)
    {
        string? refusal = !isAdmin ? "Only an Admin's Mac can steer the server's model choice."
            : string.IsNullOrWhiteSpace(options.Value.PrimaryOllamaUrl) ? "This server has no primary Mac (ServerAi:PrimaryOllamaUrl), so Auto doesn't apply here."
            : !SameOllama(address, options.Value.PrimaryOllamaUrl) ? $"Scores came from {address}, but the server's primary Mac is another address."
            : null;
        Volatile.Write(ref _lastRefusal, refusal);
        if (refusal is not null) return refusal;
        Volatile.Write(ref _current, new Report(username, address, models,
            scores.GroupBy(score => score.Model, StringComparer.OrdinalIgnoreCase).ToDictionary(group => group.Key, group => group.Last(), StringComparer.OrdinalIgnoreCase),
            memoryBudgetBytes, time.GetUtcNow()));
        return null;
    }

    public static bool SameOllama(string address, string primary) =>
        Uri.TryCreate(address, UriKind.Absolute, out var a) && Uri.TryCreate(primary, UriKind.Absolute, out var b)
        && string.Equals(a.Host, b.Host, StringComparison.OrdinalIgnoreCase) && a.Port == b.Port;
}

// Auto on the server (30-11-26). A model set in Settings (OllamaModelOverride) wins; otherwise, while the
// Mac is up and its scores are in, the best scored model for the prompt; otherwise SentinelGPT's default.
public sealed class SentinelModelChooser(ISiteSettingsService siteSettings, MacModelScores macScores, IHttpClientFactory clients,
    OllamaFailoverMonitor? monitor = null, AiModelUpkeepService? upkeep = null) : ISentinelModelChooser
{
    public async Task<SentinelModelChoice> ChooseAsync(string prompt, bool needsTools, CancellationToken cancellationToken)
    {
        var settings = await siteSettings.GetSettingsAsync(cancellationToken);
        if (!string.IsNullOrWhiteSpace(settings.OllamaModelOverride)) return new SentinelModelChoice(settings.OllamaModelOverride);
        var fallback = new SentinelModelChoice(SentinelGptDefaults.Model);
        if (monitor is not { PrimaryUp: true }) return fallback;
        // A curated model that beat the rest on the replay set answers app actions (operator plan 1.5b).
        if (needsTools && upkeep is not null && await upkeep.AdoptedAsync(cancellationToken) is { } adopted)
            return new SentinelModelChoice(adopted.Model, $"Adopted for {AiModelUpkeepService.AppActions}: {adopted.Reason}");
        if (macScores.Current is not { } mac) return fallback;

        var kind = Kit.ModelAuto.Classify(new Kit.PromptSignals(prompt, IsCommand: prompt.TrimStart().StartsWith('/')));
        var choice = Kit.ModelAuto.Choose(kind, mac.Models, mac.Scores, await LoadedOnMacAsync(cancellationToken), mac.MemoryBudgetBytes,
            requireTools: needsTools);
        return choice is null ? fallback : new SentinelModelChoice(choice.Model, "Auto: " + choice.Reason, choice.Think);
    }

    // What the Mac has in memory now, so Auto stays on it unless another is clearly better.
    private async Task<IReadOnlyCollection<string>> LoadedOnMacAsync(CancellationToken cancellationToken)
    {
        using var timeout = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        timeout.CancelAfter(TimeSpan.FromSeconds(2));
        try
        {
            using var response = await clients.CreateClient(OllamaFailoverMonitor.PrimaryClient).GetAsync("api/ps", timeout.Token);
            if (!response.IsSuccessStatusCode) return [];
            using var document = System.Text.Json.JsonDocument.Parse(await response.Content.ReadAsStringAsync(timeout.Token));
            return document.RootElement.TryGetProperty("models", out var models) && models.ValueKind == System.Text.Json.JsonValueKind.Array
                ? models.EnumerateArray().Select(model => model.TryGetProperty("name", out var name) ? name.GetString() : null)
                    .OfType<string>().ToList()
                : [];
        }
        catch (Exception ex) when (ex is HttpRequestException or OperationCanceledException or System.Text.Json.JsonException)
        {
            return [];
        }
    }
}

// The AI droplet answering for the Mac (30-11-26): when Auto chose a model the droplet doesn't hold, the
// droplet answers with its default instead of failing. Only while the droplet's model list is known;
// embeddings, pulls and deletes pass straight through.
public sealed class BackupModelOllamaService(IOllamaService droplet, OllamaFailoverMonitor monitor, string defaultModel) : IOllamaService
{
    public string Use(string model) => monitor.SecondaryHas(model) == false ? defaultModel : model;

    public Task<string> GenerateAsync(string model, string systemPrompt, string userPrompt, CancellationToken ct = default) =>
        droplet.GenerateAsync(Use(model), systemPrompt, userPrompt, ct);

    public Task<string> GenerateAsync(string model, string systemPrompt, string userPrompt, int numCtx, CancellationToken ct = default) =>
        droplet.GenerateAsync(Use(model), systemPrompt, userPrompt, numCtx, ct);

    public Task WarmModelAsync(string model, CancellationToken ct = default) => droplet.WarmModelAsync(Use(model), ct);

    public IAsyncEnumerable<string> GenerateStreamAsync(string model, string systemPrompt, string userPrompt, CancellationToken ct = default) =>
        droplet.GenerateStreamAsync(Use(model), systemPrompt, userPrompt, ct);

    public IAsyncEnumerable<string> GenerateStreamAsync(string model, string systemPrompt, string userPrompt, int maxOutputTokens, CancellationToken ct = default) =>
        droplet.GenerateStreamAsync(Use(model), systemPrompt, userPrompt, maxOutputTokens, ct);

    public Task<IReadOnlyCollection<string>> ListModelsAsync(CancellationToken ct = default) => droplet.ListModelsAsync(ct);

    public Task PullModelAsync(string model, CancellationToken ct = default) => droplet.PullModelAsync(model, ct);

    public Task DeleteModelAsync(string model, CancellationToken ct = default) => droplet.DeleteModelAsync(model, ct);

    public Task<IReadOnlyList<float[]>> EmbedAsync(string model, IReadOnlyList<string> inputs, CancellationToken ct = default) =>
        droplet.EmbedAsync(model, inputs, ct);

    public Task<string> GenerateImageAsync(string model, string prompt, CancellationToken ct = default) => droplet.GenerateImageAsync(model, prompt, ct);

    public Task<string> GenerateImageAsync(string model, string prompt, OllamaImageOptions? options, CancellationToken ct = default) =>
        droplet.GenerateImageAsync(model, prompt, options, ct);

    public Task<OllamaChatResponse> ChatAsync(string model, IReadOnlyList<OllamaChatMessage> messages,
        IReadOnlyList<OllamaToolDefinition>? tools = null, CancellationToken ct = default) =>
        droplet.ChatAsync(Use(model), messages, tools, ct);

    public IAsyncEnumerable<OllamaChatDelta> ChatStreamAsync(string model, IReadOnlyList<OllamaChatMessage> messages,
        IReadOnlyList<OllamaToolDefinition>? tools = null, CancellationToken ct = default) =>
        droplet.ChatStreamAsync(Use(model), messages, tools, ct);
}
