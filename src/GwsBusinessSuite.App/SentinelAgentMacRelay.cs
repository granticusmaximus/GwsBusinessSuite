using System.Text;
using System.Text.Json;
using GwsBusinessSuite.OllamaKit;

namespace GwsBusinessSuite.App;

// SentinelGPT's agent from a browser on another computer (30-10-26). While this app is open it
// keeps asking the server (with the Workspace tab's session) for model calls from turns started
// where there's no local model, runs each on this Mac's Ollama and sends the reply back. The turn
// itself (the tools, the changes) runs on the server as the same person; this only thinks.
public sealed class SentinelAgentMacRelay(NativeSessionClient session, OllamaClient ollama)
{
    private static readonly HttpClient Local = new(new SocketsHttpHandler { UseProxy = false })
    {
        BaseAddress = new Uri("http://127.0.0.1:11434/"),
        Timeout = TimeSpan.FromMinutes(6)
    };
    private static readonly TimeSpan Backoff = TimeSpan.FromSeconds(30);
    private static readonly TimeSpan SignInRetry = TimeSpan.FromSeconds(5);
    private bool _started;

    public string Status { get; private set; } = "Not started.";

    public void Start()
    {
        if (_started) return;
        _started = true;
        _ = LoopAsync();
    }

    // The scorecard goes to the server when the relay starts and every half hour after (30-11-26), so a
    // restarted server has it again soon; a scoring run sends it at once too (SentinelGptPage).
    private static readonly TimeSpan ScoresEvery = TimeSpan.FromMinutes(30);
    private DateTimeOffset _scoresSentAt = DateTimeOffset.MinValue;

    private async Task SendScoresNowAndThenAsync()
    {
        if (DateTimeOffset.UtcNow - _scoresSentAt < ScoresEvery) return;
        _scoresSentAt = DateTimeOffset.UtcNow;
        try
        {
            await ModelScoreReport.SendAsync(session, ollama, CancellationToken.None);
        }
        catch (Exception ex) when (ex is HttpRequestException or InvalidOperationException or TaskCanceledException)
        {
            // Next time round: the scores are a nicety, the relay's own work comes first.
        }
    }

    private async Task LoopAsync()
    {
        // Give the Workspace tab a moment to restore its session cookies without delaying relays.
        await Task.Delay(TimeSpan.FromSeconds(3));
        while (true)
        {
            try
            {
                var details = await ollama.ListModelDetailsAsync(CancellationToken.None);
                var models = details.Select(model => model.Name).ToList();
                // Which can use tools, when this Ollama reports capabilities at all (older ones don't).
                var toolModels = details.Any(model => model.Capabilities.Count > 0)
                    ? details.Where(model => model.SupportsTools).Select(model => model.Name).ToList()
                    : null;
                if (models.Count == 0)
                {
                    Status = "No local models, so other computers can't use this Mac for SentinelGPT.";
                    await Task.Delay(Backoff);
                    continue;
                }

                // A long poll: back within about 25 seconds, with a call or without.
                var (job, error) = await session.TakeAgentChatJobAsync(models, toolModels);
                if (error is not null)
                {
                    Status = $"SentinelGPT relay paused: {error}";
                    await Task.Delay(NativeSessionClient.IsRetryable(error) ? SignInRetry : Backoff);
                    continue;
                }
                await SendScoresNowAndThenAsync();
                if (job is null) continue;

                var (body, failure) = await RunLocallyAsync(await SizedForThisMacAsync(job.PayloadJson, details));
                await session.ReplyAgentChatJobAsync(job, body, failure);
                Status = $"SentinelGPT: answered a step for another computer at {DateTime.Now:HH:mm}.";
            }
            catch (Exception ex) when (ex is HttpRequestException or InvalidOperationException or TaskCanceledException)
            {
                Status = $"SentinelGPT relay paused: {ex.Message}";
                await Task.Delay(Backoff);
            }
        }
    }

    // The server sends every request with a 16k window; on this Mac a small model with room to spare
    // reads 32k, never past its own limit (ContextWindow, 30-11-26).
    private async Task<string> SizedForThisMacAsync(string payloadJson, IReadOnlyList<OllamaModelInfo> details)
    {
        if (ContextWindow.ModelOf(payloadJson) is not { } model) return payloadJson;
        var info = details.FirstOrDefault(entry => string.Equals(entry.Name, model, StringComparison.OrdinalIgnoreCase));
        var limit = await ollama.GetContextLimitAsync(model, CancellationToken.None);
        return ContextWindow.Apply(payloadJson, ContextWindow.For(info?.SizeBytes, limit, ModelScoreReport.MemoryBudget()));
    }

    // The server's /api/chat request as it is; Ollama's reply, or its error (a model without tools
    // says "does not support tools", and the server then tries the next model).
    private static async Task<(string? Body, string? Error)> RunLocallyAsync(string payloadJson)
    {
        try
        {
            using var content = new StringContent(payloadJson, Encoding.UTF8, "application/json");
            using var response = await Local.PostAsync("api/chat", content);
            var body = await response.Content.ReadAsStringAsync();
            return response.IsSuccessStatusCode ? (body, null) : (null, $"Local Ollama answered HTTP {(int)response.StatusCode}. {ErrorOf(body)}".Trim());
        }
        catch (Exception ex) when (ex is HttpRequestException or TaskCanceledException)
        {
            return (null, $"This Mac's Ollama didn't answer: {ex.Message}");
        }
    }

    private static string ErrorOf(string body)
    {
        try
        {
            using var document = JsonDocument.Parse(body);
            return document.RootElement.TryGetProperty("error", out var error) ? error.GetString() ?? string.Empty : string.Empty;
        }
        catch (JsonException)
        {
            return body.Length <= 200 ? body : body[..200];
        }
    }
}
