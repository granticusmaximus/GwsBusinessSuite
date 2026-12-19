using System.Collections.Concurrent;
using System.Runtime.CompilerServices;
using System.Threading.Channels;
using GwsBusinessSuite.Application.Abstractions;
using GwsBusinessSuite.Application.ContentStudio;
using Microsoft.JSInterop;

namespace GwsBusinessSuite.Web.Services;

public sealed record LocalOllamaStatus(
    bool IsReachable,
    IReadOnlyList<string> Models,
    string? Error,
    IReadOnlyList<LocalOllamaModelInfo>? ModelDetails = null);

/// <summary>
/// An <see cref="IOllamaService"/> whose model calls run on the Ollama of the machine the
/// browser is on, relayed through this circuit's JS interop (wwwroot/js/local-ollama.js). Handing
/// it to Content Studio keeps prompt-building, compile-and-repair, and persistence on the server
/// while the expensive generation itself happens on the user's own hardware. Only text
/// generation and tool-calling chat (SentinelGPT's agent) are relayed; everything else is deliberately unsupported.
/// </summary>
public sealed class BrowserLocalOllamaService(IJSRuntime js) : IOllamaService, IAsyncDisposable
{
    public const string DefaultBaseUrl = "http://localhost:11434";

    private readonly ConcurrentDictionary<string, Channel<string>> _requests = new();
    private IJSObjectReference? _module;
    private DotNetObjectReference<BrowserLocalOllamaService>? _selfReference;

    public const string ServerModelOnlyMessage = "SentinelGPT runs on the server's model; models on this computer aren't used.";

    public string BaseUrl { get; init; } = DefaultBaseUrl;

    // True when the server's model is the only source (ServerAiOptions.ServerModelOnly). Nothing
    // runs on this computer then: with Server set (panels that have no server path of their own),
    // every call goes to the server's model; without it, the probe reports no local Ollama and the
    // caller uses its own server path.
    public bool Off { get; init; }

    public IOllamaService? Server { get; init; }

    // AI Studio (16-12-26): try this computer's own Ollama first (in the Mac app, its
    // LocalOllamaBridge at 127.0.0.1:11434), even when ServerAi:SingleSource is on, and fall back to
    // the server router when it isn't reachable. In the Mac app the Studio runs at full Apple
    // Silicon speed even with Tailscale down; in a browser, PWA or the Windows app (open to them
    // since 19-12-26) the probe fails and every call goes to the server (Mac first, droplet backup).
    public bool PreferLocalWithFallback { get; init; }

    public bool UsingFallbackServer { get; private set; }

    public IReadOnlyList<LocalOllamaModelInfo> LastModelDetails { get; private set; } = Array.Empty<LocalOllamaModelInfo>();

    public ContentStudioModelPlan ResolveModelPlan(
        string? preferredWriterModel = null,
        string? preferredImageModel = null,
        IReadOnlyList<ModelOutcomeSummary>? historicalOutcomes = null,
        string? topicHint = null) =>
        ContentStudioModelRouter.Resolve(LastModelDetails, preferredWriterModel, preferredImageModel, historicalOutcomes, topicHint);

    // Every browser-accessible panel makes its local client here, so one setting decides whether local models are used.
    public static BrowserLocalOllamaService For(IJSRuntime js, ServerAiOptions serverAi, IOllamaService? server = null) =>
        new(js) { Off = serverAi.ServerModelOnly, Server = serverAi.ServerModelOnly ? server : null };

    // AI Studio (/admin/content-studio): this computer's Ollama first, the server router as backup.
    public static BrowserLocalOllamaService ForContentStudio(IJSRuntime js, IOllamaService? fallbackServer = null) =>
        new(js) { Off = false, PreferLocalWithFallback = true, Server = fallbackServer };

    private IOllamaService ServerModel => Server ?? throw new InvalidOperationException(ServerModelOnlyMessage);

    public async Task<LocalOllamaStatus> ProbeAsync(CancellationToken ct = default)
    {
        if (Off)
        {
            if (Server is null) return new LocalOllamaStatus(false, [], ServerModelOnlyMessage);
            try
            {
                var models = await Server.ListModelsAsync(ct);
                var list = models.ToList();
                LastModelDetails = list.Select(name => new LocalOllamaModelInfo(name, 0, Array.Empty<string>())).ToList();
                UsingFallbackServer = true;
                return new LocalOllamaStatus(true, list, null, LastModelDetails);
            }
            catch (Exception ex) when (ex is HttpRequestException or InvalidOperationException or TaskCanceledException && !ct.IsCancellationRequested)
            {
                return new LocalOllamaStatus(false, [], $"The server's model couldn't be reached: {ex.Message}");
            }
        }

        LocalOllamaStatus localStatus;
        try
        {
            var module = await GetModuleAsync();
            var result = await module.InvokeAsync<DetailedProbeResult>("probeDetailed", ct, BaseUrl);
            var details = (result.ModelDetails ?? [])
                .Where(m => !string.IsNullOrWhiteSpace(m.Name))
                .Select(m => new LocalOllamaModelInfo(m.Name!, m.Size, m.Capabilities ?? Array.Empty<string>()))
                .ToList();
            if (details.Count == 0 && result.Models is { Length: > 0 })
            {
                details = result.Models
                    .Where(name => !string.IsNullOrWhiteSpace(name))
                    .Select(name => new LocalOllamaModelInfo(name, 0, Array.Empty<string>()))
                    .ToList();
            }
            LastModelDetails = details;
            localStatus = new LocalOllamaStatus(result.Ok, result.Models ?? [], result.Error, details);
        }
        catch (Exception ex) when (PreferLocalWithFallback && ex is JSException or InvalidOperationException or TaskCanceledException && !ct.IsCancellationRequested)
        {
            localStatus = new LocalOllamaStatus(false, [], ex.Message);
        }

        if (localStatus.IsReachable)
        {
            UsingFallbackServer = false;
            return localStatus;
        }

        if (PreferLocalWithFallback && Server is not null)
        {
            try
            {
                var models = await Server.ListModelsAsync(ct);
                var list = models.ToList();
                LastModelDetails = list.Select(name => new LocalOllamaModelInfo(name, 0, Array.Empty<string>())).ToList();
                UsingFallbackServer = true;
                return new LocalOllamaStatus(true, list, null, LastModelDetails);
            }
            catch (Exception ex) when (ex is HttpRequestException or InvalidOperationException or TaskCanceledException && !ct.IsCancellationRequested)
            {
                UsingFallbackServer = false;
                return new LocalOllamaStatus(false, [],
                    $"{localStatus.Error ?? $"Local Ollama at {BaseUrl} is not reachable."} Backup server also failed: {ex.Message}");
            }
        }

        UsingFallbackServer = false;
        return localStatus;
    }

    // Called before starting a generation so an unreachable Ollama fails in seconds with a fix,
    // rather than after the server has already scored offers and built the prompt.
    public async Task EnsureReachableAsync(CancellationToken ct = default)
    {
        var status = await ProbeAsync(ct);
        if (!status.IsReachable)
        {
            throw new InvalidOperationException(status.Error ?? $"Local Ollama at {BaseUrl} is not reachable.");
        }
    }

    public async Task<string> GenerateAsync(string model, string systemPrompt, string userPrompt, CancellationToken ct = default)
    {
        if (Off || (PreferLocalWithFallback && UsingFallbackServer && Server is not null))
            return await ServerModel.GenerateAsync(model, systemPrompt, userPrompt, ct);

        try
        {
            var builder = new System.Text.StringBuilder();
            await foreach (var fragment in StreamCoreAsync(model, systemPrompt, userPrompt, null, ct))
            {
                builder.Append(fragment);
            }

            UsingFallbackServer = false;
            return builder.ToString();
        }
        catch (Exception ex) when (PreferLocalWithFallback && Server is not null && !ct.IsCancellationRequested && ex is InvalidOperationException or JSException)
        {
            UsingFallbackServer = true;
            return await Server.GenerateAsync(model, systemPrompt, userPrompt, ct);
        }
    }

    // Ollama's JSON-only mode (its "format" option), for answers that get parsed rather than read.
    public async Task<string> GenerateJsonAsync(string model, string systemPrompt, string userPrompt, CancellationToken ct = default)
    {
        // The server client has no JSON mode, so the instruction goes in the prompt; callers parse leniently.
        if (Off || (PreferLocalWithFallback && UsingFallbackServer && Server is not null))
            return await ServerModel.GenerateAsync(model, systemPrompt + "\n\nAnswer with JSON only: no prose, no code fences.", userPrompt, ct);

        try
        {
            var builder = new System.Text.StringBuilder();
            await foreach (var fragment in StreamCoreAsync(model, systemPrompt, userPrompt, null, ct, null, "json"))
            {
                builder.Append(fragment);
            }

            UsingFallbackServer = false;
            return builder.ToString();
        }
        catch (Exception ex) when (PreferLocalWithFallback && Server is not null && !ct.IsCancellationRequested && ex is InvalidOperationException or JSException)
        {
            UsingFallbackServer = true;
            return await Server.GenerateAsync(model, systemPrompt + "\n\nAnswer with JSON only: no prose, no code fences.", userPrompt, ct);
        }
    }

    // A vision call: the images (base64, no data: prefix) go with the prompt, and json=true asks
    // Ollama for a JSON-only answer (its "format" option).
    public async Task<string> GenerateWithImagesAsync(string model, string systemPrompt, string userPrompt,
        IReadOnlyList<string> base64Images, bool json, CancellationToken ct = default)
    {
        if (Off) throw new InvalidOperationException("Reading images needs a vision model, and SentinelGPT runs only on the server's model, which can't read images.");
        var builder = new System.Text.StringBuilder();
        await foreach (var fragment in StreamCoreAsync(model, systemPrompt, userPrompt, null, ct, base64Images, json ? "json" : null))
        {
            builder.Append(fragment);
        }

        return builder.ToString();
    }

    public IAsyncEnumerable<string> GenerateStreamAsync(string model, string systemPrompt, string userPrompt, CancellationToken ct = default) =>
        Off ? ServerModel.GenerateStreamAsync(model, systemPrompt, userPrompt, ct)
        : PreferLocalWithFallback ? StreamWithFallbackAsync(model, systemPrompt, userPrompt, null, ct)
        : StreamCoreAsync(model, systemPrompt, userPrompt, null, ct);

    public IAsyncEnumerable<string> GenerateStreamAsync(
        string model,
        string systemPrompt,
        string userPrompt,
        int maxOutputTokens,
        CancellationToken ct = default) =>
        Off ? ServerModel.GenerateStreamAsync(model, systemPrompt, userPrompt, maxOutputTokens, ct)
        : PreferLocalWithFallback ? StreamWithFallbackAsync(model, systemPrompt, userPrompt, maxOutputTokens, ct)
        : StreamCoreAsync(model, systemPrompt, userPrompt, maxOutputTokens, ct);

    private async IAsyncEnumerable<string> StreamWithFallbackAsync(
        string model,
        string systemPrompt,
        string userPrompt,
        int? maxOutputTokens,
        [EnumeratorCancellation] CancellationToken ct)
    {
        if (UsingFallbackServer && Server is not null)
        {
            var backup = maxOutputTokens is { } limit
                ? Server.GenerateStreamAsync(model, systemPrompt, userPrompt, limit, ct)
                : Server.GenerateStreamAsync(model, systemPrompt, userPrompt, ct);
            await foreach (var chunk in backup.WithCancellation(ct)) yield return chunk;
            yield break;
        }

        var yielded = false;
        var fellBack = false;
        await using var enumerator = StreamCoreAsync(model, systemPrompt, userPrompt, maxOutputTokens, ct).GetAsyncEnumerator(ct);
        while (true)
        {
            bool hasNext;
            try
            {
                hasNext = await enumerator.MoveNextAsync();
            }
            catch (Exception ex) when (!yielded && Server is not null && !ct.IsCancellationRequested && ex is InvalidOperationException or JSException)
            {
                UsingFallbackServer = true;
                fellBack = true;
                break;
            }
            if (!hasNext) break;
            yielded = true;
            UsingFallbackServer = false;
            yield return enumerator.Current;
        }

        if (fellBack && Server is not null)
        {
            var backup = maxOutputTokens is { } limit
                ? Server.GenerateStreamAsync(model, systemPrompt, userPrompt, limit, ct)
                : Server.GenerateStreamAsync(model, systemPrompt, userPrompt, ct);
            await foreach (var chunk in backup.WithCancellation(ct)) yield return chunk;
        }
    }

    public async Task<IReadOnlyCollection<string>> ListModelsAsync(CancellationToken ct = default)
    {
        var status = await ProbeAsync(ct);
        return status.IsReachable
            ? status.Models.ToArray()
            : throw new InvalidOperationException(status.Error ?? "Local Ollama is not reachable.");
    }

    public Task PullModelAsync(string model, CancellationToken ct = default) =>
        throw new NotSupportedException("Install local models from the Mac app or with `ollama pull`.");

    public Task DeleteModelAsync(string model, CancellationToken ct = default) =>
        throw new NotSupportedException("Remove local models from the Mac app or with `ollama rm`.");

    // Streams when the server answers (server-only mode); this computer's Ollama gives the whole reply at once.
    public IAsyncEnumerable<OllamaChatDelta> ChatStreamAsync(
        string model,
        IReadOnlyList<OllamaChatMessage> messages,
        IReadOnlyList<OllamaToolDefinition>? tools = null,
        CancellationToken ct = default) =>
        Off ? ServerModel.ChatStreamAsync(model, messages, tools, ct) : OllamaChatStreaming.WholeReply(this, model, messages, tools, ct);

    // A tool-calling round on this computer's Ollama, for SentinelGPT's agent: the request is the
    // server's own (OllamaChatPayload), and the reply comes back through OnChunk like a generation.
    public async Task<OllamaChatResponse> ChatAsync(
        string model,
        IReadOnlyList<OllamaChatMessage> messages,
        IReadOnlyList<OllamaToolDefinition>? tools = null,
        CancellationToken ct = default)
    {
        if (Off) return await ServerModel.ChatAsync(model, messages, tools, ct);
        var module = await GetModuleAsync();
        _selfReference ??= DotNetObjectReference.Create(this);
        var requestId = Guid.NewGuid().ToString("N");
        var channel = Channel.CreateUnbounded<string>(new UnboundedChannelOptions { SingleReader = true });
        _requests[requestId] = channel;
        var completed = false;
        try
        {
            var payload = OllamaChatPayload.Build(model, messages, tools, "30m").ToJsonString();
            await module.InvokeVoidAsync("startChat", ct, requestId, BaseUrl, payload, _selfReference);
            var body = new System.Text.StringBuilder();
            await foreach (var piece in channel.Reader.ReadAllAsync(ct))
            {
                body.Append(piece);
            }

            completed = true;
            return OllamaChatPayload.Parse(body.ToString());
        }
        finally
        {
            _requests.TryRemove(requestId, out _);
            if (!completed)
            {
                await TryAbortAsync(module, requestId);
            }
        }
    }

    public Task<string> GenerateImageAsync(string model, string prompt, CancellationToken ct = default) =>
        GenerateImageAsync(model, prompt, options: null, ct);

    public async Task<string> GenerateImageAsync(
        string model,
        string prompt,
        OllamaImageOptions? options,
        CancellationToken ct = default)
    {
        if (Off || (PreferLocalWithFallback && UsingFallbackServer && Server is not null))
        {
            return await ServerModel.GenerateImageAsync(model, prompt, options, ct);
        }

        try
        {
            var module = await GetModuleAsync();
            _selfReference ??= DotNetObjectReference.Create(this);
            var requestId = Guid.NewGuid().ToString("N");
            var channel = Channel.CreateUnbounded<string>(new UnboundedChannelOptions { SingleReader = true });
            _requests[requestId] = channel;
            var completed = false;
            try
            {
                await module.InvokeVoidAsync(
                    "startGenerateImage",
                    ct,
                    requestId,
                    BaseUrl,
                    new
                    {
                        model,
                        prompt,
                        width = options?.Width,
                        height = options?.Height,
                        steps = options?.Steps,
                        seed = options?.Seed
                    },
                    _selfReference);

                var imageBase64 = new System.Text.StringBuilder();
                await foreach (var piece in channel.Reader.ReadAllAsync(ct))
                {
                    imageBase64.Append(piece);
                }

                completed = true;
                UsingFallbackServer = false;
                return imageBase64.ToString();
            }
            finally
            {
                _requests.TryRemove(requestId, out _);
                if (!completed)
                {
                    await TryAbortAsync(module, requestId);
                }
            }
        }
        catch (Exception ex) when (PreferLocalWithFallback && Server is not null && !ct.IsCancellationRequested && ex is InvalidOperationException or JSException)
        {
            UsingFallbackServer = true;
            return await Server.GenerateImageAsync(model, prompt, options, ct);
        }
    }

    [JSInvokable]
    public void OnChunk(string requestId, string text)
    {
        if (_requests.TryGetValue(requestId, out var channel))
        {
            channel.Writer.TryWrite(text);
        }
    }

    [JSInvokable]
    public void OnCompleted(string requestId)
    {
        if (_requests.TryGetValue(requestId, out var channel))
        {
            channel.Writer.TryComplete();
        }
    }

    [JSInvokable]
    public void OnFailed(string requestId, string message)
    {
        if (_requests.TryGetValue(requestId, out var channel))
        {
            channel.Writer.TryComplete(new InvalidOperationException(message));
        }
    }

    public async ValueTask DisposeAsync()
    {
        foreach (var (requestId, channel) in _requests)
        {
            channel.Writer.TryComplete(new OperationCanceledException("The page that started this local generation was closed."));
            if (_module is not null)
            {
                await TryAbortAsync(_module, requestId);
            }
        }

        if (_module is not null)
        {
            try
            {
                await _module.DisposeAsync();
            }
            catch (JSDisconnectedException)
            {
                // Circuit already gone - nothing to release on the browser side.
            }
        }

        _selfReference?.Dispose();
    }

    private async IAsyncEnumerable<string> StreamCoreAsync(
        string model,
        string systemPrompt,
        string userPrompt,
        int? maxOutputTokens,
        [EnumeratorCancellation] CancellationToken ct,
        IReadOnlyList<string>? images = null,
        string? format = null)
    {
        var module = await GetModuleAsync();
        _selfReference ??= DotNetObjectReference.Create(this);

        var requestId = Guid.NewGuid().ToString("N");
        var channel = Channel.CreateUnbounded<string>(new UnboundedChannelOptions { SingleReader = true });
        _requests[requestId] = channel;
        var completed = false;
        try
        {
            await module.InvokeVoidAsync(
                "startGenerate",
                ct,
                requestId,
                BaseUrl,
                new { model, system = systemPrompt, prompt = userPrompt, numPredict = maxOutputTokens, images, format },
                _selfReference);

            await foreach (var fragment in channel.Reader.ReadAllAsync(ct))
            {
                yield return fragment;
            }

            completed = true;
        }
        finally
        {
            _requests.TryRemove(requestId, out _);
            if (!completed)
            {
                await TryAbortAsync(module, requestId);
            }
        }
    }

    private async Task<IJSObjectReference> GetModuleAsync() =>
        _module ??= await js.InvokeAsync<IJSObjectReference>("import", "./js/local-ollama.js");

    private static async Task TryAbortAsync(IJSObjectReference module, string requestId)
    {
        try
        {
            await module.InvokeVoidAsync("abort", requestId);
        }
        catch (Exception ex) when (ex is JSDisconnectedException or JSException or TaskCanceledException or ObjectDisposedException)
        {
            // Best effort: if the browser side is gone, so is the request it would cancel.
        }
    }

    private sealed record ProbeModelDetail(string? Name, long Size, string[]? Capabilities);
    private sealed record DetailedProbeResult(bool Ok, string[]? Models, ProbeModelDetail[]? ModelDetails, string? Error);
}
