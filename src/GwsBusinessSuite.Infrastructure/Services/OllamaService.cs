using GwsBusinessSuite.Application.Abstractions;
using System.Diagnostics;
using System.Linq;
using System.Net.Http.Json;
using System.Runtime.CompilerServices;
using System.Text.Json;
using System.Text.Json.Nodes;
using System.Text.Json.Serialization;
using Microsoft.Extensions.Logging;

namespace GwsBusinessSuite.Infrastructure.Services;

public sealed class OllamaService(
    HttpClient http,
    OllamaWorkloadScheduler workloadScheduler,
    OllamaPerformanceTracker performanceTracker,
    ILogger<OllamaService> logger,
    Microsoft.Extensions.Options.IOptions<GwsBusinessSuite.Application.ContentStudio.ContentStudioOptions>? options = null,
    string modelKeepAlive = "5m",
    bool respectPinnedContext = true) : IOllamaService
{
    // Asked once per instance (a request's worth of calls); a tags request is milliseconds against
    // a generation's seconds.
    private Task<IReadOnlyCollection<string>>? _installed;

    // ContentStudio:ContextLength: every request asks for the same context, so Ollama never reloads
    // the model to change it (19-11-26). Null keeps each caller's own size.
    private int? PinnedContext => respectPinnedContext && options?.Value.ContextLength is > 0 and var length ? length : null;
    private static readonly System.Collections.Concurrent.ConcurrentDictionary<string, byte> WarnedModels = new(StringComparer.OrdinalIgnoreCase);

    // The model setting (Settings > AI) is shared with the Mac app, whose own Ollama has models the
    // server doesn't: on 30-10-26 it named 'muse-glimmer:latest', so every chat on the website asked
    // the droplet for a model it hadn't got. A name this server hasn't installed falls back to its
    // default model (ContentStudio:Model), with one warning per name. Anything uncertain (Ollama not
    // answering, the default missing too) keeps the name as asked.
    private async Task<string> ResolveModelAsync(string model, CancellationToken ct)
    {
        var fallback = options?.Value.Model;
        if (string.IsNullOrWhiteSpace(model) || string.IsNullOrWhiteSpace(fallback) || SameModel(model, fallback)) return model;
        IReadOnlyCollection<string> installed;
        try
        {
            installed = await InstalledModelsAsync(ct);
        }
        catch (Exception ex) when (ex is HttpRequestException or TaskCanceledException or JsonException && !ct.IsCancellationRequested)
        {
            return model;
        }
        if (installed.Count == 0 || installed.Any(name => SameModel(name, model)) || !installed.Any(name => SameModel(name, fallback))) return model;
        if (WarnedModels.TryAdd(model, 0))
            logger.LogWarning("Model '{Model}' isn't installed on this server's Ollama; using '{Fallback}' instead.", model, fallback);
        return fallback;
    }

    private Task<IReadOnlyCollection<string>> InstalledModelsAsync(CancellationToken ct)
    {
        var installed = _installed ??= ListModelsAsync(ct);
        // A failed or cancelled lookup isn't kept, so the next call asks again.
        if (installed.IsFaulted || installed.IsCanceled) _installed = null;
        return installed;
    }

    private static bool SameModel(string a, string b) => OllamaModelWarmupBackgroundService.ModelNamesMatch(a, b);

    public Task<string> GenerateAsync(string model, string systemPrompt, string userPrompt, CancellationToken ct = default) =>
        GenerateCoreAsync(model, systemPrompt, userPrompt, numCtx: null, ct);

    public Task<string> GenerateAsync(string model, string systemPrompt, string userPrompt, int numCtx, CancellationToken ct = default) =>
        GenerateCoreAsync(model, systemPrompt, userPrompt, numCtx, ct);

    private async Task<string> GenerateCoreAsync(string model, string systemPrompt, string userPrompt, int? numCtx, CancellationToken ct)
    {
        model = await ResolveModelAsync(model, ct);
        numCtx = PinnedContext ?? numCtx;
        object payload = numCtx is { } contextSize
            ? new
            {
                model,
                stream = false,
                system = systemPrompt,
                prompt = userPrompt,
                keep_alive = modelKeepAlive,
                think = OllamaThinking.IsOn,
                options = new { num_ctx = contextSize }
            }
            : new
            {
                model,
                stream = false,
                system = systemPrompt,
                prompt = userPrompt,
                keep_alive = modelKeepAlive,
                think = OllamaThinking.IsOn
            };

        try
        {
            var workloadPriority = workloadScheduler.CurrentPriority;
            var queueTimer = Stopwatch.StartNew();
            await using var workloadLease = await workloadScheduler.AcquireAsync(ct);
            queueTimer.Stop();
            LogQueueWait(model, queueTimer.Elapsed);
            var stopwatch = Stopwatch.StartNew();
            using var response = await http.PostAsJsonAsync("/api/generate", payload, ct);
            await EnsureOllamaSuccessAsync(response, model, ct);

            var result = await response.Content.ReadFromJsonAsync<OllamaGenerateResponse>(cancellationToken: ct);
            stopwatch.Stop();
            LogGenerationMetrics(
                model, result, queueTimer.Elapsed, stopwatch.Elapsed, stopwatch.Elapsed,
                workloadPriority, recordInteractiveChatPerformance: false);
            return result?.Response ?? string.Empty;
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested)
        {
            // The caller gave up (its own time limit, or it stood aside for someone's request) and says so
            // itself; logging it here too was 18,000 warnings in three days (06-12-26).
            logger.LogDebug("Ollama generate request for model '{Model}' was cancelled by its caller.", model);
            throw;
        }
        catch (Exception ex) when (ex is HttpRequestException or TaskCanceledException or JsonException)
        {
            logger.LogWarning(ex, "Ollama generate request failed for model '{Model}'.", model);
            throw;
        }
    }

    public async Task WarmModelAsync(string model, CancellationToken ct = default)
    {
        // Loaded at the pinned context, so the first real request doesn't reload it.
        object payload = PinnedContext is { } warmContext
            ? new { model, stream = false, keep_alive = modelKeepAlive, options = new { num_ctx = warmContext } }
            : new { model, stream = false, keep_alive = modelKeepAlive };

        var queueTimer = Stopwatch.StartNew();
        await using var workloadLease = await workloadScheduler.AcquireAsync(ct);
        queueTimer.Stop();
        LogQueueWait(model, queueTimer.Elapsed);

        var stopwatch = Stopwatch.StartNew();
        using var response = await http.PostAsJsonAsync("/api/generate", payload, ct);
        response.EnsureSuccessStatusCode();
        stopwatch.Stop();
        logger.LogInformation(
            "Warmed Ollama model '{Model}' in {WarmupMs:F0} ms and will retain it for {KeepAlive}.",
            model,
            stopwatch.Elapsed.TotalMilliseconds,
            modelKeepAlive);
    }

    // NDJSON: Ollama writes one JSON object per line as generation progresses, with a final
    // {"done":true} line. HttpCompletionOption.ResponseHeadersRead is required so the body is
    // read incrementally rather than buffered whole before this method can start yielding.
    public IAsyncEnumerable<string> GenerateStreamAsync(
        string model, string systemPrompt, string userPrompt, CancellationToken ct = default) =>
        GenerateStreamCoreAsync(model, systemPrompt, userPrompt, null, ct);

    public IAsyncEnumerable<string> GenerateStreamAsync(
        string model,
        string systemPrompt,
        string userPrompt,
        int maxOutputTokens,
        CancellationToken ct = default)
    {
        if (maxOutputTokens <= 0)
        {
            throw new ArgumentOutOfRangeException(nameof(maxOutputTokens));
        }

        return GenerateStreamCoreAsync(model, systemPrompt, userPrompt, maxOutputTokens, ct);
    }

    private async IAsyncEnumerable<string> GenerateStreamCoreAsync(
        string model,
        string systemPrompt,
        string userPrompt,
        int? maxOutputTokens,
        [EnumeratorCancellation] CancellationToken ct)
    {
        model = await ResolveModelAsync(model, ct);
        var streamOptions = new Dictionary<string, object>();
        if (maxOutputTokens is { } outputLimit) streamOptions["num_predict"] = outputLimit;
        if (PinnedContext is { } streamContext) streamOptions["num_ctx"] = streamContext;
        object payload = streamOptions.Count > 0
            ? new
            {
                model,
                stream = true,
                system = systemPrompt,
                prompt = userPrompt,
                keep_alive = modelKeepAlive,
                think = OllamaThinking.IsOn,
                options = streamOptions
            }
            : new
            {
                model,
                stream = true,
                system = systemPrompt,
                prompt = userPrompt,
                keep_alive = modelKeepAlive,
                think = OllamaThinking.IsOn
            };

        var workloadPriority = workloadScheduler.CurrentPriority;
        var queueTimer = Stopwatch.StartNew();
        await using var workloadLease = await workloadScheduler.AcquireAsync(ct);
        queueTimer.Stop();
        LogQueueWait(model, queueTimer.Elapsed);
        var stopwatch = Stopwatch.StartNew();
        TimeSpan? timeToFirstToken = null;
        using var request = new HttpRequestMessage(HttpMethod.Post, "/api/generate") { Content = JsonContent.Create(payload) };
        using var response = await http.SendAsync(request, HttpCompletionOption.ResponseHeadersRead, ct);
        response.EnsureSuccessStatusCode();

        await using var stream = await response.Content.ReadAsStreamAsync(ct);
        using var reader = new StreamReader(stream);
        while (true)
        {
            var line = await reader.ReadLineAsync(ct);
            if (line is null)
            {
                logger.LogWarning(
                    "Ollama stream for model '{Model}' ended without a completion record after {ElapsedMs:F0} ms.",
                    model,
                    stopwatch.Elapsed.TotalMilliseconds);
                yield break;
            }
            if (line.Length == 0) continue;

            OllamaGenerateResponse? chunk;
            try
            {
                chunk = JsonSerializer.Deserialize<OllamaGenerateResponse>(line);
            }
            catch (JsonException ex)
            {
                logger.LogWarning(ex, "Skipped an unparseable Ollama stream line for model '{Model}'.", model);
                continue;
            }

            if (chunk is null) continue;
            if (!string.IsNullOrEmpty(chunk.Response))
            {
                timeToFirstToken ??= stopwatch.Elapsed;
                yield return chunk.Response;
            }
            if (chunk.Done)
            {
                stopwatch.Stop();
                LogGenerationMetrics(
                    model, chunk, queueTimer.Elapsed, stopwatch.Elapsed, timeToFirstToken,
                    workloadPriority, recordInteractiveChatPerformance: true);
                yield break;
            }
        }
    }

    public async Task<IReadOnlyCollection<string>> ListModelsAsync(CancellationToken ct = default)
    {
        try
        {
            using var response = await http.GetAsync("/api/tags", ct);
            response.EnsureSuccessStatusCode();

            var result = await response.Content.ReadFromJsonAsync<OllamaTagsResponse>(cancellationToken: ct);
            return result?.Models?
                .Select(x => x.Name)
                .Where(x => !string.IsNullOrWhiteSpace(x))
                .Distinct(StringComparer.OrdinalIgnoreCase)
                .ToArray()
                ?? Array.Empty<string>();
        }
        catch (Exception ex) when (ex is HttpRequestException or TaskCanceledException or JsonException)
        {
            logger.LogWarning(ex, "Ollama list-models request failed.");
            throw;
        }
    }

    // Ollama's /api/generate auto-detects an image-generation-capable model and returns
    // a base64 PNG in the response's "image" field instead of (or alongside) the usual
    // text "response" field - see Ollama's "Image Generation (Experimental)" docs. Kept
    // as its own response DTO rather than reusing OllamaGenerateResponse so text and
    // image responses aren't conflated.
    public Task<string> GenerateImageAsync(string model, string prompt, CancellationToken ct = default) =>
        GenerateImageAsync(model, prompt, options: null, ct);

    public async Task<string> GenerateImageAsync(
        string model,
        string prompt,
        OllamaImageOptions? options,
        CancellationToken ct = default)
    {
        var payload = new Dictionary<string, object?>
        {
            ["model"] = model,
            ["stream"] = false,
            ["prompt"] = prompt
        };
        if (options?.Width is > 0) payload["width"] = options.Width.Value;
        if (options?.Height is > 0) payload["height"] = options.Height.Value;
        if (options?.Steps is > 0) payload["steps"] = options.Steps.Value;
        if (options?.Seed is not null)
        {
            payload["seed"] = options.Seed.Value;
            payload["options"] = new Dictionary<string, object> { ["seed"] = options.Seed.Value };
        }

        try
        {
            var queueTimer = Stopwatch.StartNew();
            await using var workloadLease = await workloadScheduler.AcquireAsync(ct);
            queueTimer.Stop();
            LogQueueWait(model, queueTimer.Elapsed);
            using var response = await http.PostAsJsonAsync("/api/generate", payload, ct);
            response.EnsureSuccessStatusCode();

            var result = await response.Content.ReadFromJsonAsync<OllamaImageGenerateResponse>(cancellationToken: ct);
            if (string.IsNullOrWhiteSpace(result?.Image))
            {
                throw new InvalidOperationException(
                    $"Ollama returned no image data for model '{model}'. Confirm it's an installed model with image-generation capability.");
            }

            return result.Image;
        }
        catch (Exception ex) when (ex is HttpRequestException or TaskCanceledException or JsonException)
        {
            logger.LogWarning(ex, "Ollama image generation request failed for model '{Model}'.", model);
            throw;
        }
    }

    // Ollama's /api/chat, the OpenAI-compatible message-array endpoint with tool-calling
    // support - see IOllamaService.ChatAsync's own comment for why this is additive rather than
    // a change to the /api/generate methods above. Non-streaming only: a tool-calling loop needs
    // the complete message (including tool_calls) before it can decide whether to execute a tool
    // and continue, so there is no partial-output use case here the way there is for GenerateStreamAsync.
    public async Task<OllamaChatResponse> ChatAsync(
        string model,
        IReadOnlyList<OllamaChatMessage> messages,
        IReadOnlyList<OllamaToolDefinition>? tools = null,
        CancellationToken ct = default)
    {
        model = await ResolveModelAsync(model, ct);
        var payload = OllamaChatPayload.Build(model, messages, tools, modelKeepAlive, PinnedContext ?? 16_384);

        try
        {
            var queueTimer = Stopwatch.StartNew();
            await using var workloadLease = await workloadScheduler.AcquireAsync(ct);
            queueTimer.Stop();
            LogQueueWait(model, queueTimer.Elapsed);
            var stopwatch = Stopwatch.StartNew();
            using var response = await http.PostAsJsonAsync("/api/chat", payload, ct);
            response.EnsureSuccessStatusCode();
            var result = await response.Content.ReadFromJsonAsync<OllamaChatApiResponse>(cancellationToken: ct);
            stopwatch.Stop();
            var toolCallResults = (result?.Message?.ToolCalls ?? [])
                .Where(call => call.Function is not null)
                .Select(call => new OllamaToolCall(
                    call.Function!.Name,
                    call.Function.Arguments.ValueKind == JsonValueKind.Undefined ? "{}" : call.Function.Arguments.GetRawText()))
                .ToList();
            logger.LogInformation(
                "Ollama chat request for '{Model}' completed in {RequestMs:F0} ms with {ToolCallCount} tool call(s).",
                model, stopwatch.Elapsed.TotalMilliseconds, toolCallResults.Count);
            return new OllamaChatResponse(result?.Message?.Content ?? string.Empty, toolCallResults);
        }
        catch (Exception ex) when (ex is HttpRequestException or TaskCanceledException or JsonException)
        {
            logger.LogWarning(ex, "Ollama chat request failed for model '{Model}'.", model);
            throw;
        }
    }

    // /api/chat with stream:true (10-12-26): text as it's written, tool calls when the model asks for them.
    public async IAsyncEnumerable<OllamaChatDelta> ChatStreamAsync(
        string model,
        IReadOnlyList<OllamaChatMessage> messages,
        IReadOnlyList<OllamaToolDefinition>? tools = null,
        [EnumeratorCancellation] CancellationToken ct = default)
    {
        model = await ResolveModelAsync(model, ct);
        var payload = OllamaChatPayload.Build(model, messages, tools, modelKeepAlive, PinnedContext ?? 16_384);
        payload["stream"] = true;

        var queueTimer = Stopwatch.StartNew();
        await using var workloadLease = await workloadScheduler.AcquireAsync(ct);
        queueTimer.Stop();
        LogQueueWait(model, queueTimer.Elapsed);
        var stopwatch = Stopwatch.StartNew();
        TimeSpan? firstText = null;
        var toolCallCount = 0;
        using var request = new HttpRequestMessage(HttpMethod.Post, "/api/chat") { Content = JsonContent.Create(payload) };
        HttpResponseMessage response;
        try
        {
            response = await http.SendAsync(request, HttpCompletionOption.ResponseHeadersRead, ct);
            response.EnsureSuccessStatusCode();
        }
        catch (Exception ex) when (ex is HttpRequestException or TaskCanceledException)
        {
            logger.LogWarning(ex, "Ollama chat request failed for model '{Model}'.", model);
            throw;
        }
        using (response)
        {
            await using var stream = await response.Content.ReadAsStreamAsync(ct);
            using var reader = new StreamReader(stream);
            while (await reader.ReadLineAsync(ct) is { } line)
            {
                if (line.Length == 0) continue;
                OllamaChatStreamLine? chunk;
                try
                {
                    chunk = JsonSerializer.Deserialize<OllamaChatStreamLine>(line);
                }
                catch (JsonException ex)
                {
                    logger.LogWarning(ex, "Skipped an unparseable Ollama chat stream line for model '{Model}'.", model);
                    continue;
                }
                if (chunk is null) continue;
                var calls = ToToolCalls(chunk.Message?.ToolCalls);
                var text = chunk.Message?.Content ?? string.Empty;
                if (text.Length > 0) firstText ??= stopwatch.Elapsed;
                toolCallCount += calls.Count;
                if (text.Length > 0 || calls.Count > 0) yield return new OllamaChatDelta(text, calls.Count > 0 ? calls : null);
                if (chunk.Done) break;
            }
        }
        logger.LogInformation(
            "Ollama chat stream for '{Model}' completed in {RequestMs:F0} ms (first text {FirstTextMs:F0} ms, queued {QueueMs:F0} ms) with {ToolCallCount} tool call(s).",
            model, stopwatch.Elapsed.TotalMilliseconds, (firstText ?? stopwatch.Elapsed).TotalMilliseconds,
            queueTimer.Elapsed.TotalMilliseconds, toolCallCount);
    }

    private static List<OllamaToolCall> ToToolCalls(OllamaChatApiToolCall[]? calls) =>
        (calls ?? [])
            .Where(call => call.Function is not null)
            .Select(call => new OllamaToolCall(
                call.Function!.Name,
                call.Function.Arguments.ValueKind == JsonValueKind.Undefined ? "{}" : call.Function.Arguments.GetRawText()))
            .ToList();

    // EnsureSuccessStatusCode discards the response body, and Ollama's body is the only part of a
    // failure that says what went wrong ("model 'x' not found", "model requires more system
    // memory ..."). Keep it in the exception so callers' logs and UI messages can show it.
    private static async Task EnsureOllamaSuccessAsync(HttpResponseMessage response, string model, CancellationToken ct)
    {
        if (response.IsSuccessStatusCode) return;

        string? detail = null;
        try
        {
            var body = await response.Content.ReadAsStringAsync(ct);
            using var document = JsonDocument.Parse(body);
            if (document.RootElement.ValueKind == JsonValueKind.Object
                && document.RootElement.TryGetProperty("error", out var error)
                && error.ValueKind == JsonValueKind.String)
            {
                detail = error.GetString();
            }
        }
        catch (Exception ex) when (ex is JsonException or IOException or HttpRequestException)
        {
            // No readable error body - the status code alone still goes into the exception.
        }

        var message = $"Ollama answered {(int)response.StatusCode} ({response.ReasonPhrase}) for model '{model}'";
        throw new HttpRequestException(
            string.IsNullOrWhiteSpace(detail) ? message : $"{message}: {detail}",
            inner: null,
            response.StatusCode);
    }

    public async Task PullModelAsync(string model, CancellationToken ct = default)
    {
        var payload = new { model, stream = false };

        try
        {
            using var response = await http.PostAsJsonAsync("/api/pull", payload, ct);
            response.EnsureSuccessStatusCode();

            var result = await response.Content.ReadFromJsonAsync<OllamaStatusResponse>(cancellationToken: ct);
            if (!string.Equals(result?.Status, "success", StringComparison.OrdinalIgnoreCase))
            {
                throw new InvalidOperationException(
                    $"Ollama did not report success pulling '{model}' (status: {result?.Status ?? "unknown"}).");
            }
        }
        catch (Exception ex) when (ex is HttpRequestException or TaskCanceledException or JsonException)
        {
            logger.LogWarning(ex, "Ollama pull request failed for model '{Model}'.", model);
            throw;
        }
    }

    public async Task DeleteModelAsync(string model, CancellationToken ct = default)
    {
        try
        {
            using var request = new HttpRequestMessage(HttpMethod.Delete, "/api/delete")
            {
                Content = JsonContent.Create(new { model })
            };
            using var response = await http.SendAsync(request, ct);
            response.EnsureSuccessStatusCode();
        }
        catch (Exception ex) when (ex is HttpRequestException or TaskCanceledException)
        {
            logger.LogWarning(ex, "Ollama delete request failed for model '{Model}'.", model);
            throw;
        }
    }

    public async Task<IReadOnlyList<float[]>> EmbedAsync(
        string model,
        IReadOnlyList<string> inputs,
        CancellationToken ct = default)
    {
        if (string.IsNullOrWhiteSpace(model)) throw new ArgumentException("An embedding model is required.", nameof(model));
        if (inputs.Count == 0) return [];
        if (inputs.Any(string.IsNullOrWhiteSpace)) throw new ArgumentException("Embedding inputs cannot be empty.", nameof(inputs));

        var payload = new
        {
            model,
            input = inputs,
            truncate = true,
            keep_alive = modelKeepAlive
        };

        try
        {
            var queueTimer = Stopwatch.StartNew();
            await using var workloadLease = await workloadScheduler.AcquireAsync(ct);
            queueTimer.Stop();
            LogQueueWait(model, queueTimer.Elapsed);
            var stopwatch = Stopwatch.StartNew();
            using var response = await http.PostAsJsonAsync("/api/embed", payload, ct);
            response.EnsureSuccessStatusCode();
            var result = await response.Content.ReadFromJsonAsync<OllamaEmbedResponse>(cancellationToken: ct);
            stopwatch.Stop();
            if (result?.Embeddings is not { Length: > 0 } embeddings || embeddings.Length != inputs.Count)
            {
                throw new InvalidOperationException(
                    $"Ollama returned {result?.Embeddings?.Length ?? 0} embeddings for {inputs.Count} inputs.");
            }
            if (embeddings.Any(item => item.Length == 0 || item.Any(value => !float.IsFinite(value))))
            {
                throw new InvalidOperationException("Ollama returned an empty or non-finite embedding.");
            }

            logger.LogInformation(
                "Ollama embedded {InputCount} document(s) with '{Model}' in {RequestMs:F0} ms ({Dimensions} dimensions).",
                inputs.Count, model, stopwatch.Elapsed.TotalMilliseconds, embeddings[0].Length);
            return embeddings;
        }
        catch (Exception ex) when (ex is HttpRequestException or TaskCanceledException or JsonException)
        {
            logger.LogWarning(ex, "Ollama embedding request failed for model '{Model}'.", model);
            throw;
        }
    }

    private sealed record OllamaStatusResponse(string? Status);

    private sealed record OllamaEmbedResponse(
        [property: JsonPropertyName("embeddings")] float[][]? Embeddings);

    private sealed record OllamaImageGenerateResponse([property: JsonPropertyName("image")] string? Image);

    private sealed record OllamaGenerateResponse(
        [property: JsonPropertyName("response")] string Response,
        [property: JsonPropertyName("done")] bool Done = false,
        [property: JsonPropertyName("total_duration")] long? TotalDuration = null,
        [property: JsonPropertyName("load_duration")] long? LoadDuration = null,
        [property: JsonPropertyName("prompt_eval_count")] long? PromptEvalCount = null,
        [property: JsonPropertyName("prompt_eval_duration")] long? PromptEvalDuration = null,
        [property: JsonPropertyName("eval_count")] long? EvalCount = null,
        [property: JsonPropertyName("eval_duration")] long? EvalDuration = null);

    private sealed record OllamaTagsResponse([property: JsonPropertyName("models")] OllamaTagModel[]? Models);

    private sealed record OllamaTagModel([property: JsonPropertyName("name")] string Name);

    private sealed record OllamaChatApiResponse([property: JsonPropertyName("message")] OllamaChatApiMessage? Message);

    private sealed record OllamaChatStreamLine(
        [property: JsonPropertyName("message")] OllamaChatApiMessage? Message,
        [property: JsonPropertyName("done")] bool Done);

    private sealed record OllamaChatApiMessage(
        [property: JsonPropertyName("content")] string? Content,
        [property: JsonPropertyName("tool_calls")] OllamaChatApiToolCall[]? ToolCalls);

    private sealed record OllamaChatApiToolCall([property: JsonPropertyName("function")] OllamaChatApiFunction? Function);

    private sealed record OllamaChatApiFunction(
        [property: JsonPropertyName("name")] string Name,
        [property: JsonPropertyName("arguments")] JsonElement Arguments);

    private void LogGenerationMetrics(
        string model,
        OllamaGenerateResponse? result,
        TimeSpan queueWait,
        TimeSpan requestDuration,
        TimeSpan? timeToFirstToken,
        OllamaWorkloadPriority workloadPriority,
        bool recordInteractiveChatPerformance)
    {
        var tokensPerSecond = result?.EvalCount is > 0 && result.EvalDuration is > 0
            ? result.EvalCount.Value / (result.EvalDuration.Value / 1_000_000_000d)
            : 0d;
        logger.LogInformation(
            "Ollama generation metrics for '{Model}': request {RequestMs:F0} ms, first token {FirstTokenMs:F0} ms, " +
            "model load {LoadMs:F0} ms, prompt {PromptTokens} tokens in {PromptMs:F0} ms, " +
            "output {OutputTokens} tokens at {TokensPerSecond:F1} tokens/sec.",
            model,
            requestDuration.TotalMilliseconds,
            timeToFirstToken?.TotalMilliseconds ?? requestDuration.TotalMilliseconds,
            NanosecondsToMilliseconds(result?.LoadDuration),
            result?.PromptEvalCount ?? 0,
            NanosecondsToMilliseconds(result?.PromptEvalDuration),
            result?.EvalCount ?? 0,
            tokensPerSecond);
        if (recordInteractiveChatPerformance
            && workloadPriority == OllamaWorkloadPriority.Interactive)
        {
            performanceTracker.Record(new OllamaPerformanceSnapshot(
                model,
                DateTimeOffset.UtcNow,
                queueWait.TotalMilliseconds,
                requestDuration.TotalMilliseconds,
                timeToFirstToken?.TotalMilliseconds ?? requestDuration.TotalMilliseconds,
                NanosecondsToMilliseconds(result?.LoadDuration),
                result?.PromptEvalCount ?? 0,
                NanosecondsToMilliseconds(result?.PromptEvalDuration),
                result?.EvalCount ?? 0,
                tokensPerSecond));
        }
    }

    private static double NanosecondsToMilliseconds(long? nanoseconds) =>
        (nanoseconds ?? 0) / 1_000_000d;

    private void LogQueueWait(string model, TimeSpan queueWait)
    {
        if (queueWait >= TimeSpan.FromMilliseconds(25))
        {
            logger.LogInformation(
                "Ollama model '{Model}' waited {QueueWaitMs:F0} ms for the local generation slot.",
                model,
                queueWait.TotalMilliseconds);
        }
    }
}
