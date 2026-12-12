using System.Net;
using System.Net.Http.Json;
using System.Text.Json;
using GwsBusinessSuite.Application.Abstractions;
using GwsBusinessSuite.Application.AdminPortal;
using GwsBusinessSuite.Application.SentinelAgent;
using GwsBusinessSuite.Domain.Entities;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;
using Kit = GwsBusinessSuite.OllamaKit;

namespace GwsBusinessSuite.Infrastructure.Services;

// The two machines by name, from the same clients FailoverOllamaService uses (12-12-26).
public sealed class OllamaMachineServices(OllamaService mac, IOllamaService droplet, OllamaFailoverMonitor monitor) : IOllamaMachines
{
    public IOllamaService? Mac => monitor.PrimaryUp ? mac : null;
    public IOllamaService Droplet => droplet;
    public bool MacUp => monitor.PrimaryUp;
}

// Model upkeep (12-12-26, operator plan 1.5; rules in ModelUpkeep). Every quarter hour it compares
// each machine's model list with the last one and records what changed (the droplet's overnight timer,
// the Mac app's installs). In the quiet window, once a night, it asks the registry which of the Mac's
// models have updates and re-pulls them one at a time while the Mac is on charge with Ollama up;
// sentinelgpt is rebuilt when its base model changed. Embeddings are never updated here.
public sealed class AiModelUpkeepService(
    IHttpClientFactory clients,
    OllamaFailoverMonitor monitor,
    IAppDbContextFactory contexts,
    OperatorInboxNotifier notifier,
    ILogger<AiModelUpkeepService> logger,
    TimeProvider? time = null,
    SentinelReplayService? replay = null,
    MacModelScores? macScores = null) : BackgroundService
{
    public const string RegistryClient = "ollama-registry";
    public const string ProfileName = "sentinelgpt";
    public static readonly TimeSpan Every = TimeSpan.FromMinutes(15);
    private readonly TimeProvider _time = time ?? TimeProvider.System;
    private readonly Dictionary<string, IReadOnlyDictionary<string, string>> _seen = new(StringComparer.Ordinal);
    private readonly SemaphoreSlim _one = new(1, 1);
    private string? _ranFor;

    // The last nightly run, for AI health.
    public string? LastRun { get; private set; }
    public DateTimeOffset? LastRunAt { get; private set; }

    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        using var timer = new PeriodicTimer(Every, _time);
        do
        {
            try
            {
                await ObserveAsync(stoppingToken);
                var local = _time.GetLocalNow();
                var night = local.ToString("yyyy-MM-dd", System.Globalization.CultureInfo.InvariantCulture);
                if (ModelUpkeep.InQuietWindow(local) && _ranFor != night)
                {
                    _ranFor = night;
                    await UpdateMacAsync("nightly", stoppingToken);
                    // The replay set every night (operator plan 1.4), then one new model to try (1.5b).
                    if (replay is not null) await replay.RunAsync("nightly", stoppingToken);
                    await TryNewModelAsync(stoppingToken);
                }
            }
            catch (Exception ex) when (ex is not OperationCanceledException || !stoppingToken.IsCancellationRequested)
            {
                logger.LogDebug(ex, "Model upkeep round failed");
            }
        }
        while (await timer.WaitForNextTickAsync(stoppingToken));
    }

    // What changed on each machine since the last look. The first look after a start is the baseline.
    public async Task ObserveAsync(CancellationToken ct)
    {
        foreach (var (machine, primary) in new[] { (AiMachines.Mac, true), (AiMachines.Droplet, false) })
        {
            var now = monitor.Digests(primary);
            if (now.Count == 0) continue;
            if (_seen.TryGetValue(machine, out var before))
            {
                foreach (var (model, change) in ModelUpkeep.Diff(before, now))
                    await RecordAsync(machine, model, change, machine == AiMachines.Mac ? "seen in its model list" : "its overnight update",
                        removable: machine == AiMachines.Mac && change != AiModelChangeKinds.Removed, ct);
            }
            _seen[machine] = now;
        }
    }

    // One pass over the Mac's models. Returns what it did, for AI health's "Check now".
    public async Task<string> UpdateMacAsync(string trigger, CancellationToken ct)
    {
        if (!await _one.WaitAsync(0, ct)) return "An update check is already running.";
        try
        {
            var summary = await UpdateMacCoreAsync(ct);
            LastRun = $"{trigger}: {summary}";
            LastRunAt = _time.GetUtcNow();
            logger.LogInformation("Model upkeep ({Trigger}): {Summary}", trigger, summary);
            return summary;
        }
        finally
        {
            _one.Release();
        }
    }

    private async Task<string> UpdateMacCoreAsync(CancellationToken ct)
    {
        if (!monitor.PrimaryUp) return "the Mac isn't answering, so nothing was checked.";
        var mac = clients.CreateClient(OllamaFailoverMonitor.PrimaryClient);
        var status = await GateStatusAsync(mac, ct);
        if (status is { Running: false }) return "the Mac's Ollama isn't running, so it wasn't woken to check.";
        IReadOnlyList<InstalledModel> models;
        try { models = ModelUpkeep.ParseTags(await mac.GetStringAsync("api/tags", ct)); }
        catch (Exception ex) when (ex is HttpRequestException or JsonException or TaskCanceledException && !ct.IsCancellationRequested)
        {
            return "the Mac's model list couldn't be read.";
        }

        var updates = new List<InstalledModel>();
        foreach (var model in models)
        {
            if (ModelUpkeep.IsEmbedding(model.Name) || ModelUpkeep.ManifestPath(model.Name, [ProfileName]) is not { } path) continue;
            var remote = await RegistryDigestAsync(path, ct);
            if (remote == RegistryAnswer.Refused) return "the model registry refused the check; it's left until tomorrow.";
            if (remote.Digest is { } digest && !ModelUpkeep.SameDigest(model.Digest, digest)) updates.Add(model);
        }
        if (updates.Count == 0) return $"checked {models.Count} models; all up to date.";

        var done = new List<string>();
        foreach (var model in updates)
        {
            status = await GateStatusAsync(mac, ct);
            if (ModelUpkeep.MacWait(status, model.Size) is { } wait)
                return $"{updates.Count} update(s) waiting ({string.Join(", ", updates.Select(u => u.Name))}): {wait}." +
                    (done.Count > 0 ? $" Updated: {string.Join(", ", done)}." : string.Empty);
            var profileFrom = ModelUpkeep.FromLine(await ShowModelfileAsync(mac, ProfileName, ct));
            var baseFrom = ModelUpkeep.FromLine(await ShowModelfileAsync(mac, model.Name, ct));
            using var ollama = new Kit.OllamaClient(mac.BaseAddress!, mac);
            try
            {
                await foreach (var _ in ollama.PullModelAsync(model.Name, ct)) { }
            }
            catch (Exception ex) when (ex is HttpRequestException or InvalidOperationException or JsonException or IOException)
            {
                return $"pulling {model.Name} failed: {ex.Message}" + (done.Count > 0 ? $" Updated: {string.Join(", ", done)}." : string.Empty);
            }
            Expect(AiMachines.Mac, model.Name);
            await RecordAsync(AiMachines.Mac, model.Name, AiModelChangeKinds.Updated, "newer build from the registry, pulled on charge", removable: true, ct);
            done.Add(model.Name);
            if (profileFrom is not null && profileFrom == baseFrom && await RebuildProfileAsync(mac, model.Name, ct) is { } rebuilt)
                done.Add(rebuilt);
        }
        return $"updated {string.Join(", ", done)}.";
    }

    // sentinelgpt keeps its system prompt and parameters; only its base moves to the new build.
    private async Task<string?> RebuildProfileAsync(HttpClient mac, string baseModel, CancellationToken ct)
    {
        if (await ShowModelfileAsync(mac, ProfileName, ct) is not { } modelfile) return null;
        var profile = Kit.OllamaModelfileParser.Parse(modelfile) with { From = baseModel };
        using var ollama = new Kit.OllamaClient(mac.BaseAddress!, mac);
        try
        {
            await foreach (var _ in ollama.CreateModelAsync(ProfileName, profile, ct)) { }
        }
        catch (Exception ex) when (ex is HttpRequestException or InvalidOperationException or JsonException or IOException)
        {
            logger.LogWarning(ex, "Rebuilding {Profile} on the Mac after {Base} updated failed", ProfileName, baseModel);
            return null;
        }
        Expect(AiMachines.Mac, ProfileName);
        await RecordAsync(AiMachines.Mac, ProfileName, AiModelChangeKinds.Rebuilt, $"on the new {baseModel}", removable: false, ct);
        return ProfileName;
    }

    // AI health's one button: the embedding models on both machines together, then every search
    // vector is made again from the new build (vectors from two builds can't be compared).
    public async Task<string> UpdateEmbeddingsAsync(CancellationToken ct)
    {
        var models = monitor.Digests(primary: false).Keys.Where(ModelUpkeep.IsEmbedding).ToList();
        if (models.Count == 0) return "The AI droplet lists no embedding model.";
        var targets = new List<(string Machine, HttpClient Client)> { (AiMachines.Droplet, clients.CreateClient(OllamaFailoverMonitor.SecondaryClient)) };
        if (monitor.PrimaryUp) targets.Add((AiMachines.Mac, clients.CreateClient(OllamaFailoverMonitor.PrimaryClient)));
        foreach (var model in models)
        {
            foreach (var (machine, client) in targets)
            {
                using var ollama = new Kit.OllamaClient(client.BaseAddress!, client);
                await foreach (var _ in ollama.PullModelAsync(model, ct)) { }
                Expect(machine, model);
                await RecordAsync(machine, model, AiModelChangeKinds.Updated, "embeddings updated together from AI health", removable: false, ct);
            }
        }
        await using var db = await contexts.CreateDbContextAsync(ct);
        var reset = await db.SemanticSearchDocuments.ExecuteUpdateAsync(set => set.SetProperty(document => document.EmbeddingModel, "re-embed"), ct);
        return $"Updated {string.Join(", ", models)} on {string.Join(" and ", targets.Select(t => AiMachines.Label(t.Machine)))}; " +
            $"{reset} search entries are being made again." + (monitor.PrimaryUp ? string.Empty : " The Mac was off: until it updates too, embeddings stay on the droplet.");
    }

    // ---- Auto-installs (12-12-26, operator plan 1.5b) ----

    public const string AppActions = "app actions";
    // A model tried and removed isn't tried again for this long.
    public static readonly TimeSpan RetryAfter = TimeSpan.FromDays(30);
    private (string Model, string Reason)? _adopted;
    private bool _adoptionLoaded;

    // The model adopted for app actions on the Mac (SentinelModelChooser uses it while it's installed).
    public async Task<(string Model, string Reason)?> AdoptedAsync(CancellationToken ct)
    {
        if (!_adoptionLoaded)
        {
            await using var db = await contexts.CreateDbContextAsync(ct);
            var latest = (await db.AiModelChanges.AsNoTracking().Where(change => change.Machine == AiMachines.Mac
                    && (change.Change == AiModelChangeKinds.Adopted || change.Change == AiModelChangeKinds.Removed))
                .OrderBy(change => change.Id).ToListAsync(ct))
                .OrderByDescending(change => change.AtUnixMs).ToList();
            var adopted = latest.FirstOrDefault(change => change.Change == AiModelChangeKinds.Adopted);
            if (adopted is not null && !latest.Any(change => change.Change == AiModelChangeKinds.Removed && change.AtUnixMs > adopted.AtUnixMs
                    && string.Equals(change.Model, adopted.Model, StringComparison.OrdinalIgnoreCase)))
                _adopted = (adopted.Model, adopted.Detail ?? "beat the current model on the replay set");
            _adoptionLoaded = true;
        }
        return _adopted is { } chosen && Digest(monitor.Digests(primary: true), chosen.Model) ? chosen : null;
    }

    private static bool Digest(IReadOnlyDictionary<string, string> digests, string model) =>
        digests.ContainsKey(model) || (!model.Contains(':') && digests.ContainsKey(model + ":latest"));

    // One curated model a night that the Mac doesn't have, fits its memory budget and disk, and wasn't
    // tried in the last month: pulled, replayed beside the best current model, adopted for app actions
    // only when it scores higher, removed otherwise.
    public async Task<string> TryNewModelAsync(CancellationToken ct)
    {
        if (replay is null || !monitor.PrimaryUp) return "the Mac isn't answering.";
        if (macScores?.Current is not { } report) return "the Mac app hasn't sent its memory budget yet.";
        var mac = clients.CreateClient(OllamaFailoverMonitor.PrimaryClient);
        var installed = monitor.Digests(primary: true);
        await using var db = await contexts.CreateDbContextAsync(ct);
        var since = _time.GetUtcNow().Subtract(RetryAfter).ToUnixTimeMilliseconds();
        var tried = (await db.AiModelChanges.AsNoTracking().Where(change => change.Machine == AiMachines.Mac && change.AtUnixMs >= since
                && change.Change == AiModelChangeKinds.Removed).Select(change => change.Model).ToListAsync(ct))
            .ToHashSet(StringComparer.OrdinalIgnoreCase);
        var status = await GateStatusAsync(mac, ct);
        var candidate = AutoInstall.Next(Kit.FreeModelCatalogue.All.Select(model => new CatalogueModel(model.Name, model.Bytes, model.SupportsTools)).ToList(), installed.Keys.ToList(), tried, report.MemoryBudgetBytes, status?.FreeBytes ?? 0);
        if (candidate is null) return "no curated model left to try that fits the Mac.";
        if (ModelUpkeep.MacWait(status, candidate.Bytes) is { } wait) return $"{candidate.Name} would be tried, but {wait}.";

        using (var ollama = new Kit.OllamaClient(mac.BaseAddress!, mac))
        {
            try { await foreach (var _ in ollama.PullModelAsync(candidate.Name, ct)) { } }
            catch (Exception ex) when (ex is HttpRequestException or InvalidOperationException or JsonException or IOException)
            {
                return $"pulling {candidate.Name} failed: {ex.Message}";
            }
        }
        Expect(AiMachines.Mac, candidate.Name + ":latest");
        await RecordAsync(AiMachines.Mac, candidate.Name, AiModelChangeKinds.Installed, "trying it against the replay set", removable: true, ct);

        var scores = await SentinelReplaySet.LatestAsync(db, ct);
        var best = scores.Where(score => score.Machine == AiMachines.Mac && !string.Equals(score.Model, candidate.Name, StringComparison.OrdinalIgnoreCase)
                && !score.Model.StartsWith(candidate.Name + ":", StringComparison.OrdinalIgnoreCase))
            .MaxBy(score => SentinelReplaySet.Rate(score.Passed, score.Total));
        var runs = await replay.RunAsync("trying " + candidate.Name, ct, only: [candidate.Name, candidate.Name + ":latest"]);
        var run = runs.FirstOrDefault();
        var verdict = AutoInstall.Judge(run is null ? null : (run.Passed, run.Total), best is null ? null : (best.Model, best.Passed, best.Total));
        if (verdict.Adopt)
        {
            _adopted = (candidate.Name, verdict.Reason);
            _adoptionLoaded = true;
            await RecordAsync(AiMachines.Mac, candidate.Name, AiModelChangeKinds.Adopted, $"for {AppActions}: {verdict.Reason}", removable: true, ct);
            return $"adopted {candidate.Name} for {AppActions} ({verdict.Reason}).";
        }
        using var request = new HttpRequestMessage(HttpMethod.Delete, "api/delete") { Content = JsonContent.Create(new { model = candidate.Name }) };
        using (await mac.SendAsync(request, ct)) { }
        Expect(AiMachines.Mac, candidate.Name + ":latest");
        await RecordAsync(AiMachines.Mac, candidate.Name, AiModelChangeKinds.Removed, verdict.Reason, removable: false, ct);
        return $"tried {candidate.Name} and removed it ({verdict.Reason}).";
    }

    public async Task<IReadOnlyList<AiModelChange>> RecentAsync(int take, CancellationToken ct)
    {
        await using var db = await contexts.CreateDbContextAsync(ct);
        return (await db.AiModelChanges.AsNoTracking().OrderBy(change => change.Id).ToListAsync(ct))
            .OrderByDescending(change => change.AtUnixMs).Take(take).ToList();
    }

    // Remove on a Mac model the app installed or updated.
    public async Task<string> RemoveAsync(Guid changeId, string username, CancellationToken ct)
    {
        await using var db = await contexts.CreateDbContextAsync(ct);
        var change = await db.AiModelChanges.FirstOrDefaultAsync(row => row.Id == changeId, ct)
            ?? throw new InvalidOperationException("That change isn't there any more.");
        if (!change.Removable || change.Removed || change.Machine != AiMachines.Mac)
            throw new InvalidOperationException("Only a model the app installed or updated on the Mac can be removed here.");
        if (string.Equals(change.Model, ProfileName, StringComparison.OrdinalIgnoreCase))
            throw new InvalidOperationException("sentinelgpt is SentinelGPT itself; it isn't removed.");
        using var request = new HttpRequestMessage(HttpMethod.Delete, "api/delete") { Content = JsonContent.Create(new { model = change.Model }) };
        using var response = await clients.CreateClient(OllamaFailoverMonitor.PrimaryClient).SendAsync(request, ct);
        if (!response.IsSuccessStatusCode && response.StatusCode != HttpStatusCode.NotFound)
            throw new InvalidOperationException($"The Mac said {(int)response.StatusCode} to removing {change.Model}.");
        change.Removed = true;
        if (_adopted is { } adopted && string.Equals(adopted.Model, change.Model, StringComparison.OrdinalIgnoreCase)) _adopted = null;
        change.UpdatedAt = _time.GetUtcNow();
        change.UpdatedBy = username;
        await db.SaveChangesAsync(ct);
        Expect(AiMachines.Mac, change.Model);
        await RecordAsync(AiMachines.Mac, change.Model, AiModelChangeKinds.Removed, $"removed by {username}", removable: false, ct);
        return $"Removed {change.Model} from the Mac.";
    }

    public async Task RecordAsync(string machine, string model, string change, string? detail, bool removable, CancellationToken ct)
    {
        var at = _time.GetUtcNow();
        var row = new AiModelChange
        {
            Machine = machine, Model = model, Change = change, Detail = detail, Removable = removable,
            AtUnixMs = at.ToUnixTimeMilliseconds(), CreatedAt = at, CreatedBy = "model-upkeep"
        };
        await using (var db = await contexts.CreateDbContextAsync(ct))
        {
            db.AiModelChanges.Add(row);
            await db.SaveChangesAsync(ct);
        }
        notifier.Publish(null, Item(row));
    }

    public static InboxItem Item(AiModelChange change) => new("ai-models", change.Id,
        $"{change.Model} {change.Change} on the {AiMachines.Label(change.Machine)}", change.Detail ?? string.Empty, false,
        DateTimeOffset.FromUnixTimeMilliseconds(change.AtUnixMs), "/admin/ai-health#model-changes");

    // Changes this service made itself, so the next look at the model list doesn't record them twice.
    private readonly HashSet<string> _expected = new(StringComparer.OrdinalIgnoreCase);

    private void Expect(string machine, string model)
    {
        lock (_expected) _expected.Add(machine + "|" + model);
    }

    private bool TakeExpected(string machine, string model)
    {
        lock (_expected) return _expected.Remove(machine + "|" + model);
    }

    public static async Task<GateStatus?> GateStatusAsync(HttpClient mac, CancellationToken ct)
    {
        try
        {
            using var timeout = CancellationTokenSource.CreateLinkedTokenSource(ct);
            timeout.CancelAfter(TimeSpan.FromSeconds(5));
            using var response = await mac.GetAsync("gate/status", timeout.Token);
            return response.IsSuccessStatusCode ? GateStatus.Parse(await response.Content.ReadAsStringAsync(timeout.Token)) : null;
        }
        catch (Exception ex) when (ex is HttpRequestException or TaskCanceledException && !ct.IsCancellationRequested)
        {
            return null;
        }
    }

    private static async Task<string?> ShowModelfileAsync(HttpClient ollama, string model, CancellationToken ct)
    {
        try
        {
            using var response = await ollama.PostAsJsonAsync("api/show", new { model }, ct);
            if (!response.IsSuccessStatusCode) return null;
            using var doc = JsonDocument.Parse(await response.Content.ReadAsStringAsync(ct));
            return doc.RootElement.TryGetProperty("modelfile", out var modelfile) ? modelfile.GetString() : null;
        }
        catch (Exception ex) when (ex is HttpRequestException or JsonException or TaskCanceledException && !ct.IsCancellationRequested)
        {
            return null;
        }
    }

    private sealed record RegistryAnswer(string? Digest)
    {
        public static readonly RegistryAnswer Refused = new("refused");
        public static readonly RegistryAnswer Unknown = new((string?)null);
    }

    private async Task<RegistryAnswer> RegistryDigestAsync(string path, CancellationToken ct)
    {
        try
        {
            using var request = new HttpRequestMessage(HttpMethod.Get, path);
            request.Headers.Accept.ParseAdd(ModelUpkeep.ManifestAccept);
            using var response = await clients.CreateClient(RegistryClient).SendAsync(request, ct);
            // A refusal is respected: no retry, no other route, until tomorrow.
            if (response.StatusCode is HttpStatusCode.Forbidden or HttpStatusCode.MethodNotAllowed or HttpStatusCode.TooManyRequests)
                return RegistryAnswer.Refused;
            if (!response.IsSuccessStatusCode) return RegistryAnswer.Unknown;
            return new RegistryAnswer(ModelUpkeep.Digest(await response.Content.ReadAsByteArrayAsync(ct)));
        }
        catch (Exception ex) when (ex is HttpRequestException or TaskCanceledException && !ct.IsCancellationRequested)
        {
            return RegistryAnswer.Unknown;
        }
    }

    public override void Dispose()
    {
        _one.Dispose();
        base.Dispose();
    }
}
