using System.Diagnostics;
using System.Net.Http.Json;
using System.Runtime.CompilerServices;
using System.Text.Json;
using GwsBusinessSuite.Application.Abstractions;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;

namespace GwsBusinessSuite.Infrastructure.Services;

// SentinelGPT's two machines (13-11-26, Grant): the Mac first (Apple Silicon, the full gemma4
// SentinelGPT, reached over Tailscale) and the AI droplet second (always on, a model that fits it).
//
// OllamaFailoverMonitor asks the Mac every few seconds whether it's there. Two misses in a row
// mark it down; three answers in a row bring it back, so a flaky link doesn't flip back and forth.
// A request that fails to connect marks it down at once. Going down also cancels every request
// still waiting on the Mac (PrimaryLostToken), so a Mac that falls asleep mid-answer costs seconds,
// not a two-hour timeout: FailoverOllamaService runs that request again on the droplet.
//
// Embeddings live on the droplet: one machine, one vector space. They only move to the Mac when
// both machines hold the identical embedding model (same digest), because vectors from two builds
// of a model can't be compared.
public sealed class OllamaFailoverMonitor : BackgroundService
{
    public const string PrimaryClient = "ollama-primary";
    public const string SecondaryClient = "ollama-secondary";
    public const string ProbeClient = "ollama-probe";

    public static readonly TimeSpan ProbeInterval = TimeSpan.FromSeconds(5);
    // 06-12-26: was 2 misses of a 3 s probe, and a busy Mac (a build running) missed two and was marked
    // down 632 times in three days. A request that can't connect still marks it down at once.
    public const int DownAfterMisses = 3;
    public static readonly TimeSpan ProbeTimeout = TimeSpan.FromSeconds(8);
    public const int UpAfterAnswers = 3;
    // Model lists (with digests) are re-read this often, and on every change of state.
    private const int TagsEveryProbes = 12;

    private readonly IHttpClientFactory _clients;
    private readonly ILogger<OllamaFailoverMonitor> _logger;
    private readonly TimeProvider _time;
    private readonly Lock _gate = new();
    private CircuitState _primary = CircuitState.Initial;
    private bool _secondaryUp = true;
    private CancellationTokenSource _primaryLost = new();
    private IReadOnlyDictionary<string, string> _primaryDigests = new Dictionary<string, string>();
    private IReadOnlyDictionary<string, string> _secondaryDigests = new Dictionary<string, string>();
    private int _probes;

    public OllamaFailoverMonitor(IHttpClientFactory clients, OllamaWorkloadScheduler primaryLane, ILogger<OllamaFailoverMonitor> logger,
        ILogger<OllamaWorkloadScheduler>? laneLogger = null, TimeProvider? time = null)
    {
        _clients = clients;
        _logger = logger;
        _time = time ?? TimeProvider.System;
        PrimaryLane = primaryLane;
        SecondaryLane = new OllamaWorkloadScheduler(_time, laneLogger) { InteractiveArrivedPeer = primaryLane };
    }

    // Each machine's own queue: the existing app-wide one for the Mac, a second for the droplet.
    public OllamaWorkloadScheduler PrimaryLane { get; }
    public OllamaWorkloadScheduler SecondaryLane { get; }

    public bool PrimaryUp { get { lock (_gate) return _primary.Up; } }
    public bool SecondaryUp { get { lock (_gate) return _secondaryUp; } }
    public DateTimeOffset? PrimaryChangedAt { get { lock (_gate) return _primary.ChangedAt; } }

    // Raised (true) when the Mac comes back and (false) when it's marked down.
    public event Action<bool>? PrimaryChanged;

    // Cancelled the moment the Mac is marked down; replaced when it comes back.
    public CancellationToken PrimaryLostToken { get { lock (_gate) return _primaryLost.Token; } }

    // Busy and queued across both machines, for the status strip.
    public (bool Busy, int Waiting) Activity
    {
        get
        {
            var (primaryBusy, primaryWaiting) = PrimaryLane.Activity;
            var (secondaryBusy, secondaryWaiting) = SecondaryLane.Activity;
            return (primaryBusy || secondaryBusy, primaryWaiting + secondaryWaiting);
        }
    }

    // True when both machines hold the same build of an embedding model, so vectors match.
    // Whether the AI droplet holds this model, from its last model list; null until that list is in
    // (30-11-26: the droplet answers with its default rather than fail on a model Auto chose for the Mac).
    public bool? SecondaryHas(string model)
    {
        lock (_gate) return _secondaryDigests.Count == 0 ? null : Digest(_secondaryDigests, model) is not null;
    }

    // Each machine's models and digests from its last list (empty until one is in).
    public IReadOnlyDictionary<string, string> Digests(bool primary)
    {
        lock (_gate) return primary ? _primaryDigests : _secondaryDigests;
    }

    public bool SameModelOnBoth(string model)
    {
        lock (_gate)
        {
            return Digest(_primaryDigests, model) is { } a && Digest(_secondaryDigests, model) is { } b && a == b;
        }
    }

    // A request couldn't reach the Mac: it's down now, without waiting for the next probe.
    public void ReportPrimaryFailure(Exception error)
    {
        CancellationTokenSource? lost = null;
        lock (_gate)
        {
            if (!_primary.Up) return;
            _primary = CircuitState.ForcedDown(_time.GetUtcNow());
            lost = _primaryLost;
        }
        // Information, not a warning: the Mac's power gate stops Ollama after 3 idle minutes and the
        // Mac sleeps, so this is routine (83 warnings in 36 h on 09/10-12-26 buried real issues).
        // A Mac that stays down gets the hourly warning in RemindWhileMacDown.
        _logger.LogInformation(error, "SentinelGPT's Mac stopped answering; the AI droplet takes over until it's back");
        lost.Cancel();
        Raise(false);
    }

    private void Raise(bool up)
    {
        try { PrimaryChanged?.Invoke(up); }
        catch (Exception ex) { _logger.LogDebug(ex, "A PrimaryChanged handler failed"); }
    }

    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        using var timer = new PeriodicTimer(ProbeInterval, _time);
        do
        {
            try { await ProbeOnceAsync(stoppingToken); }
            catch (Exception ex) when (ex is not OperationCanceledException || !stoppingToken.IsCancellationRequested)
            {
                _logger.LogDebug(ex, "Ollama failover probe failed");
            }
        }
        while (await timer.WaitForNextTickAsync(stoppingToken));
    }

    // A Mac that's off at start-up, or stays off, was one log line and then silence: on 19-11-26 its
    // Tailscale had stopped and the droplet carried everything for hours. While it stays down this
    // says so again every hour (Logs groups the sightings into one issue).
    public static readonly TimeSpan DownReminderEvery = TimeSpan.FromHours(1);
    private DateTimeOffset? _lastDownReminder;

    private void RemindWhileMacDown()
    {
        DateTimeOffset? since;
        lock (_gate) since = _primary.Up ? null : _primary.ChangedAt;
        if (since is null) { _lastDownReminder = null; return; }
        var now = _time.GetUtcNow();
        if (now - since < DownReminderEvery || (_lastDownReminder is { } last && now - last < DownReminderEvery)) return;
        _lastDownReminder = now;
        _logger.LogWarning("SentinelGPT's Mac has been unreachable for {Hours:0.#} h, so the AI droplet is doing all the AI work and answers slowly. Check the Mac is awake, Ollama is running and Tailscale is connected",
            (now - since.Value).TotalHours);
    }

    // One round: is each machine answering? Public for tests.
    public async Task ProbeOnceAsync(CancellationToken ct)
    {
        var primaryAnswered = await AnswersAsync(PrimaryClient, ct);
        var secondaryAnswered = await AnswersAsync(SecondaryClient, ct);
        CancellationTokenSource? lost = null;
        bool? cameBack = null;
        bool changed;
        lock (_gate)
        {
            var before = _primary.Up;
            _primary = _primary.After(primaryAnswered, _time.GetUtcNow());
            changed = before != _primary.Up || _secondaryUp != secondaryAnswered;
            _secondaryUp = secondaryAnswered;
            if (before && !_primary.Up)
            {
                lost = _primaryLost;
                cameBack = false;
            }
            else if (!before && _primary.Up)
            {
                _primaryLost = new CancellationTokenSource();
                cameBack = true;
            }
        }
        if (cameBack == false)
        {
            _logger.LogInformation("SentinelGPT's Mac stopped answering; the AI droplet takes over until it's back");
            lost!.Cancel();
            Raise(false);
        }
        else if (cameBack == true)
        {
            _logger.LogInformation("SentinelGPT's Mac is back; it answers first again");
            Raise(true);
        }
        if (!secondaryAnswered && changed) _logger.LogWarning("The AI droplet isn't answering");
        RemindWhileMacDown();

        if (changed || _probes++ % TagsEveryProbes == 0)
        {
            var primaryDigests = primaryAnswered ? await DigestsAsync(PrimaryClient, ct) : null;
            var secondaryDigests = secondaryAnswered ? await DigestsAsync(SecondaryClient, ct) : null;
            lock (_gate)
            {
                if (primaryDigests is not null) _primaryDigests = primaryDigests;
                if (secondaryDigests is not null) _secondaryDigests = secondaryDigests;
            }
        }
    }

    private async Task<bool> AnswersAsync(string client, CancellationToken ct)
    {
        using var timeout = CancellationTokenSource.CreateLinkedTokenSource(ct);
        timeout.CancelAfter(ProbeTimeout);
        try
        {
            using var response = await _clients.CreateClient(client).GetAsync("api/version", timeout.Token);
            return response.IsSuccessStatusCode;
        }
        catch (Exception ex) when (ex is HttpRequestException or TaskCanceledException or IOException && !ct.IsCancellationRequested)
        {
            return false;
        }
    }

    private async Task<IReadOnlyDictionary<string, string>?> DigestsAsync(string client, CancellationToken ct)
    {
        using var timeout = CancellationTokenSource.CreateLinkedTokenSource(ct);
        timeout.CancelAfter(TimeSpan.FromSeconds(5));
        try
        {
            return ParseDigests(await _clients.CreateClient(client).GetStringAsync("api/tags", timeout.Token));
        }
        catch (Exception ex) when (ex is HttpRequestException or TaskCanceledException or JsonException or IOException && !ct.IsCancellationRequested)
        {
            return null;
        }
    }

    // /api/tags: {"models":[{"name":"embeddinggemma:latest","digest":"85462619..."}]}
    public static IReadOnlyDictionary<string, string> ParseDigests(string json)
    {
        var digests = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
        using var doc = JsonDocument.Parse(json);
        if (!doc.RootElement.TryGetProperty("models", out var models) || models.ValueKind != JsonValueKind.Array) return digests;
        foreach (var model in models.EnumerateArray())
        {
            if (model.TryGetProperty("name", out var name) && name.GetString() is { Length: > 0 } n
                && model.TryGetProperty("digest", out var digest) && digest.GetString() is { Length: > 0 } d)
                digests[n] = d;
        }
        return digests;
    }

    private static string? Digest(IReadOnlyDictionary<string, string> digests, string model) =>
        digests.TryGetValue(model, out var exact) ? exact
        : !model.Contains(':') && digests.TryGetValue(model + ":latest", out var latest) ? latest
        : null;

    public override void Dispose()
    {
        _primaryLost.Dispose();
        base.Dispose();
    }

    // The Mac's state, with hysteresis: down after DownAfterMisses misses in a row, back after
    // UpAfterAnswers answers in a row. Starts up, so the first request after a restart goes to the
    // Mac (and finds out in seconds if it isn't there).
    public readonly record struct CircuitState(bool Up, int Misses, int Answers, DateTimeOffset? ChangedAt)
    {
        public static CircuitState Initial => new(true, 0, 0, null);

        public static CircuitState ForcedDown(DateTimeOffset at) => new(false, DownAfterMisses, 0, at);

        public CircuitState After(bool answered, DateTimeOffset at) => (Up, answered) switch
        {
            (true, true) => this with { Misses = 0 },
            (true, false) when Misses + 1 >= DownAfterMisses => new(false, Misses + 1, 0, at),
            (true, false) => this with { Misses = Misses + 1 },
            (false, true) when Answers + 1 >= UpAfterAnswers => new(true, 0, Answers + 1, at),
            (false, true) => this with { Answers = Answers + 1 },
            (false, false) => this with { Answers = 0 },
        };
    }
}

// IOllamaService over the two machines (see OllamaFailoverMonitor). Generation, chat, images and
// model lists go to the Mac while it's up and run again on the droplet when the Mac can't answer.
// Embeddings go to the droplet (the Mac only when it holds the identical model). Pulling and
// deleting models manage the droplet, the server's own Ollama.
public sealed class FailoverOllamaService(
    IOllamaService primary,
    IOllamaService secondary,
    OllamaFailoverMonitor monitor,
    ILogger<FailoverOllamaService> logger,
    OllamaJobLog? jobs = null,
    TimeSpan? primaryResponseTimeout = null) : IOllamaService
{
    // A healthy /api/version does not prove a generation is making progress. Bound the Mac's
    // attempt separately so a wedged Ollama runner hands the still-live caller to the droplet,
    // while leaving enough headroom (5 min) for queued requests and 30k-char EventAnalyzer prompts
    // so a healthy Mac isn't falsely marked down.
    public static readonly TimeSpan DefaultPrimaryResponseTimeout = TimeSpan.FromMinutes(5);
    private readonly TimeSpan _primaryResponseTimeout = primaryResponseTimeout ?? DefaultPrimaryResponseTimeout;

    public const string MidAnswerMessage =
        "SentinelGPT's Mac stopped answering part-way through that answer. Ask again: the backup answers now.";

    public Task<string> GenerateAsync(string model, string systemPrompt, string userPrompt, CancellationToken ct = default) =>
        MacFirstAsync("generate", model, (ollama, token) => ollama.GenerateAsync(model, systemPrompt, userPrompt, token), ct);

    public Task<string> GenerateAsync(string model, string systemPrompt, string userPrompt, int numCtx, CancellationToken ct = default) =>
        MacFirstAsync("generate", model, (ollama, token) => ollama.GenerateAsync(model, systemPrompt, userPrompt, numCtx, token), ct);

    public Task WarmModelAsync(string model, CancellationToken ct = default) =>
        MacFirstAsync("warm-up", model, async (ollama, token) => { await ollama.WarmModelAsync(model, token); return true; }, ct);

    public IAsyncEnumerable<string> GenerateStreamAsync(string model, string systemPrompt, string userPrompt, CancellationToken ct = default) =>
        MacFirstStreamAsync("stream", model, (ollama, token) => ollama.GenerateStreamAsync(model, systemPrompt, userPrompt, token), ct);

    public IAsyncEnumerable<string> GenerateStreamAsync(string model, string systemPrompt, string userPrompt, int maxOutputTokens, CancellationToken ct = default) =>
        MacFirstStreamAsync("stream", model, (ollama, token) => ollama.GenerateStreamAsync(model, systemPrompt, userPrompt, maxOutputTokens, token), ct);

    public Task<IReadOnlyCollection<string>> ListModelsAsync(CancellationToken ct = default) =>
        MacFirstAsync("model list", "", (ollama, token) => ollama.ListModelsAsync(token), ct);

    public Task PullModelAsync(string model, CancellationToken ct = default) => secondary.PullModelAsync(model, ct);

    public Task DeleteModelAsync(string model, CancellationToken ct = default) => secondary.DeleteModelAsync(model, ct);

    public async Task<IReadOnlyList<float[]>> EmbedAsync(string model, IReadOnlyList<string> inputs, CancellationToken ct = default)
    {
        var started = Stopwatch.GetTimestamp();
        try
        {
            var vectors = await secondary.EmbedAsync(model, inputs, ct);
            jobs?.Record("embed", model, OllamaMachines.Droplet, Stopwatch.GetElapsedTime(started), OllamaJobOutcomes.Answered);
            return vectors;
        }
        catch (Exception ex) when (!ct.IsCancellationRequested && monitor.PrimaryUp && monitor.SameModelOnBoth(model))
        {
            jobs?.Record("embed", model, OllamaMachines.Droplet, Stopwatch.GetElapsedTime(started), OllamaJobOutcomes.Failed, ex);
            logger.LogDebug(ex, "Embedding on the Mac: the droplet didn't answer and both hold the same {Model}", model);
            return await TimedAsync("embed", model, OllamaMachines.Mac, () => primary.EmbedAsync(model, inputs, ct), ct);
        }
        catch (Exception ex)
        {
            jobs?.Record("embed", model, OllamaMachines.Droplet, Stopwatch.GetElapsedTime(started),
                ct.IsCancellationRequested ? OllamaJobOutcomes.Cancelled : OllamaJobOutcomes.Failed, ex);
            throw;
        }
    }

    public Task<string> GenerateImageAsync(string model, string prompt, CancellationToken ct = default) =>
        MacFirstAsync("image", model, (ollama, token) => ollama.GenerateImageAsync(model, prompt, token), ct);

    public Task<string> GenerateImageAsync(
        string model,
        string prompt,
        OllamaImageOptions? options,
        CancellationToken ct = default) =>
        MacFirstAsync("image", model, (ollama, token) => ollama.GenerateImageAsync(model, prompt, options, token), ct);

    public Task<OllamaChatResponse> ChatAsync(string model, IReadOnlyList<OllamaChatMessage> messages,
        IReadOnlyList<OllamaToolDefinition>? tools = null, CancellationToken ct = default) =>
        MacFirstAsync("chat", model, (ollama, token) => ollama.ChatAsync(model, messages, tools, token), ct);

    // Like a generate stream: before any text it can still move to the droplet; after, a lost Mac
    // ends the answer with MidAnswerMessage rather than silently switching machines mid-answer.
    public IAsyncEnumerable<OllamaChatDelta> ChatStreamAsync(string model, IReadOnlyList<OllamaChatMessage> messages,
        IReadOnlyList<OllamaToolDefinition>? tools = null, CancellationToken ct = default) =>
        MacFirstStreamAsync("chat", model, (ollama, token) => ollama.ChatStreamAsync(model, messages, tools, token), ct);

    // The Mac does the work and the droplet is only the backup (Grant, 19-11-26) for what a person
    // asks for. Background work (inside OllamaWorkloadScheduler.UseBackgroundPriority(): news and
    // World News summaries, Civic Watch, automations, indexing) goes to the droplet first since
    // 04-12-26 (Grant), so the Mac's Ollama only starts when someone uses it (it's on demand and
    // stops when idle, scripts/ollama-power-gate.py). If the droplet can't answer (a model it lacks,
    // say), the Mac does it. Embeddings always run on the droplet.
    private async Task<T> MacFirstAsync<T>(string operation, string model, Func<IOllamaService, CancellationToken, Task<T>> call, CancellationToken ct)
    {
        if (OllamaWorkloadScheduler.AmbientIsBackground)
        {
            try
            {
                return await TimedAsync(operation, model, OllamaMachines.Droplet, () => call(secondary, ct), ct);
            }
            catch (Exception ex) when (!ct.IsCancellationRequested && monitor.PrimaryUp && ex is not NotSupportedException and not GwsBusinessSuite.Application.Abstractions.AiBusyException)
            {
                logger.LogInformation(ex, "The droplet couldn't do background {Operation} with {Model}; the Mac does it", operation, model);
                return await TimedAsync(operation, model, OllamaMachines.Mac, () => call(primary, ct), ct);
            }
        }
        if (monitor.PrimaryUp)
        {
            using var linked = CancellationTokenSource.CreateLinkedTokenSource(ct, monitor.PrimaryLostToken);
            linked.CancelAfter(_primaryResponseTimeout);
            var started = Stopwatch.GetTimestamp();
            try
            {
                var answer = await call(primary, linked.Token);
                jobs?.Record(operation, model, OllamaMachines.Mac, Stopwatch.GetElapsedTime(started), OllamaJobOutcomes.Answered);
                NoteAnswer(operation, OllamaMachines.Mac);
                return answer;
            }
            catch (Exception ex) when (!ct.IsCancellationRequested && ex is not NotSupportedException and not GwsBusinessSuite.Application.Abstractions.AiBusyException)
            {
                jobs?.Record(operation, model, OllamaMachines.Mac, Stopwatch.GetElapsedTime(started), OllamaJobOutcomes.HandedOver, ex);
                Fallback(ex);
            }
            catch (Exception ex)
            {
                jobs?.Record(operation, model, OllamaMachines.Mac, Stopwatch.GetElapsedTime(started),
                    ct.IsCancellationRequested ? OllamaJobOutcomes.Cancelled : OllamaJobOutcomes.Failed, ex);
                throw;
            }
        }
        return await TimedAsync(operation, model, OllamaMachines.Droplet, () => call(secondary, ct), ct);
    }

    // Runs one attempt on one machine and logs how it ended.
    private async Task<T> TimedAsync<T>(string operation, string model, string machine, Func<Task<T>> attempt, CancellationToken ct)
    {
        var started = Stopwatch.GetTimestamp();
        try
        {
            var answer = await attempt();
            jobs?.Record(operation, model, machine, Stopwatch.GetElapsedTime(started), OllamaJobOutcomes.Answered);
            NoteAnswer(operation, machine);
            return answer;
        }
        catch (Exception ex)
        {
            jobs?.Record(operation, model, machine, Stopwatch.GetElapsedTime(started),
                ct.IsCancellationRequested ? OllamaJobOutcomes.Cancelled : OllamaJobOutcomes.Failed, ex);
            throw;
        }
    }

    private async IAsyncEnumerable<T> MacFirstStreamAsync<T>(string operation, string model,
        Func<IOllamaService, CancellationToken, IAsyncEnumerable<T>> call,
        [EnumeratorCancellation] CancellationToken ct = default)
    {
        // Background streams go to the droplet as MacFirstAsync does (04-12-26).
        if (monitor.PrimaryUp && !OllamaWorkloadScheduler.AmbientIsBackground)
        {
            using var linked = CancellationTokenSource.CreateLinkedTokenSource(ct, monitor.PrimaryLostToken);
            linked.CancelAfter(_primaryResponseTimeout);
            var stream = call(primary, linked.Token).GetAsyncEnumerator(linked.Token);
            var yielded = false;
            var fellBack = false;
            var finished = false;
            var started = Stopwatch.GetTimestamp();
            try
            {
                while (true)
                {
                    bool more;
                    try
                    {
                        more = await stream.MoveNextAsync();
                    }
                    catch (Exception ex) when (!ct.IsCancellationRequested && ex is not NotSupportedException and not GwsBusinessSuite.Application.Abstractions.AiBusyException)
                    {
                        Fallback(ex);
                        jobs?.Record(operation, model, OllamaMachines.Mac, Stopwatch.GetElapsedTime(started),
                            yielded ? OllamaJobOutcomes.Failed : OllamaJobOutcomes.HandedOver, ex);
                        // Words already shown can't be taken back, so a half-finished answer says so.
                        if (yielded) throw new InvalidOperationException(MidAnswerMessage, ex);
                        fellBack = true;
                        break;
                    }
                    if (!more) { finished = true; break; }
                    yielded = true;
                    // Keep the timeout as an idle/stall guard rather than a hard wall on an actively
                    // streaming long article so a healthy Mac isn't killed mid-draft after 5 minutes.
                    linked.CancelAfter(_primaryResponseTimeout);
                    yield return stream.Current;
                }
            }
            finally
            {
                try { await stream.DisposeAsync(); }
                catch (Exception ex) when (ex is HttpRequestException or IOException or OperationCanceledException) { }
                if (finished)
                {
                    jobs?.Record(operation, model, OllamaMachines.Mac, Stopwatch.GetElapsedTime(started), OllamaJobOutcomes.Answered);
                    NoteAnswer(operation, OllamaMachines.Mac);
                }
                else if (!fellBack && !yielded) jobs?.Record(operation, model, OllamaMachines.Mac, Stopwatch.GetElapsedTime(started),
                    ct.IsCancellationRequested ? OllamaJobOutcomes.Cancelled : OllamaJobOutcomes.Failed);
            }
            if (!fellBack) yield break;
        }
        var dropletStarted = Stopwatch.GetTimestamp();
        var dropletFinished = false;
        try
        {
            await foreach (var piece in call(secondary, ct).WithCancellation(ct)) yield return piece;
            dropletFinished = true;
        }
        finally
        {
            jobs?.Record(operation, model, OllamaMachines.Droplet, Stopwatch.GetElapsedTime(dropletStarted),
                dropletFinished ? OllamaJobOutcomes.Answered : ct.IsCancellationRequested ? OllamaJobOutcomes.Cancelled : OllamaJobOutcomes.Failed);
            if (dropletFinished) NoteAnswer(operation, OllamaMachines.Droplet);
        }
    }

    // Tells the work in progress which machine answered (OllamaMachineTrail). Only answers count:
    // embeddings always run on the droplet by design, and a warm-up or model list answers nothing,
    // so neither may make an answer look as if the backup wrote it.
    private static void NoteAnswer(string operation, string machine)
    {
        if (operation is "embed" or "warm-up" or "model list") return;
        OllamaMachineTrail.Note(machine == OllamaMachines.Droplet ? OllamaMachineTrail.Backup : OllamaMachineTrail.ServerMac);
    }

    // Runs again on the droplet. A connection failure (or the monitor losing the Mac) marks the Mac
    // down; an error answer from a Mac that's there (a model it lacks, say) doesn't.
    private void Fallback(Exception ex)
    {
        if (IsConnectionFailure(ex)) monitor.ReportPrimaryFailure(ex);
        else logger.LogInformation(ex, "SentinelGPT's Mac couldn't answer that request; the AI droplet answers it");
    }

    public static bool IsConnectionFailure(Exception ex) =>
        ex is HttpRequestException { StatusCode: null } or IOException or OperationCanceledException
        || ex.InnerException is { } inner && IsConnectionFailure(inner);
}
