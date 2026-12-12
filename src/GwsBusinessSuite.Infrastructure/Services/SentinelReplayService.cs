using System.Net.Http.Json;
using GwsBusinessSuite.Application.Abstractions;
using GwsBusinessSuite.Application.SentinelAgent;
using GwsBusinessSuite.Application.Wiki;
using GwsBusinessSuite.Domain.Entities;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;

namespace GwsBusinessSuite.Infrastructure.Services;

// The replay set against every chat model SentinelGPT can use (12-12-26, operator plan 1.4): nightly in
// the quiet window at background priority, and on demand from SentinelGPT's operator page. The droplet's
// models always; the Mac's only while its Ollama is already running (never woken for this). Replayed as
// the owner admin, whose tools reach every area. Scores are kept per model and machine.
public sealed class SentinelReplayService(
    IServiceScopeFactory scopes,
    SentinelAgentRunner runner,
    IAppDbContextFactory contexts,
    IHttpClientFactory clients,
    ILogger<SentinelReplayService> logger,
    TimeProvider? time = null)
{
    private readonly TimeProvider _time = time ?? TimeProvider.System;
    private readonly SemaphoreSlim _one = new(1, 1);

    public static SentinelAgentUser Owner => new(SentinelAgentUser.OwnerAdminUsername, [AppRoles.Admin]);

    public string? LastRun { get; private set; }

    public bool Running => _one.CurrentCount == 0;

    public async Task<IReadOnlyList<SentinelReplayRun>> RunAsync(string trigger, CancellationToken ct, IReadOnlyCollection<string>? only = null)
    {
        if (!await _one.WaitAsync(0, ct)) return [];
        try
        {
            await using var scope = scopes.CreateAsyncScope();
            var services = scope.ServiceProvider;
            using var priority = services.GetService<OllamaWorkloadScheduler>()?.UseBackgroundPriority();
            var runs = new List<SentinelReplayRun>();
            foreach (var (machine, ollama, model) in await TargetsAsync(services, ct))
            {
                if (only is not null && !only.Contains(model, StringComparer.OrdinalIgnoreCase)) continue;
                try
                {
                    var run = await runner.ReplayAsync(Owner, ollama, model, machine, playbook: string.Empty, ct);
                    await using var db = await contexts.CreateDbContextAsync(ct);
                    await SentinelReplaySet.RecordAsync(db, run, trigger, _time.GetUtcNow(), ct);
                    runs.Add(run);
                }
                catch (Exception ex) when (ex is HttpRequestException or InvalidOperationException or NotSupportedException or TaskCanceledException && !ct.IsCancellationRequested)
                {
                    // A model without tool calling, or one that couldn't load: no score rather than a zero.
                    logger.LogInformation("Replay skipped {Model} on the {Machine}: {Reason}", model, AiMachines.Label(machine), ex.Message);
                }
            }
            LastRun = $"{_time.GetLocalNow():dd-MM-yy HH:mm} ({trigger}): " + (runs.Count == 0 ? "no model answered."
                : string.Join(", ", runs.Select(run => $"{run.Model} on the {AiMachines.Label(run.Machine)} {run.Passed}/{run.Total}")));
            return runs;
        }
        finally
        {
            _one.Release();
        }
    }

    // A playbook on trial against the current one, on the model that answers this person's everyday
    // requests. Null when no model answered.
    public async Task<(int Passed, int Total)?> TrialAsync(SentinelAgentUser user, string? playbook, CancellationToken ct)
    {
        await using var scope = scopes.CreateAsyncScope();
        var services = scope.ServiceProvider;
        using var priority = services.GetService<OllamaWorkloadScheduler>()?.UseBackgroundPriority();
        var ollama = services.GetRequiredService<IOllamaService>();
        try
        {
            var run = await runner.ReplayAsync(user, ollama, SentinelGptDefaults.Model, AiMachines.Server, playbook, ct);
            return (run.Passed, run.Total);
        }
        catch (Exception ex) when (ex is HttpRequestException or InvalidOperationException or NotSupportedException or TaskCanceledException && !ct.IsCancellationRequested)
        {
            logger.LogInformation("Playbook trial for {User} skipped: {Reason}", user.Username, ex.Message);
            return null;
        }
    }

    private async Task<List<(string Machine, IOllamaService Ollama, string Model)>> TargetsAsync(IServiceProvider services, CancellationToken ct)
    {
        var targets = new List<(string, IOllamaService, string)>();
        if (services.GetService<IOllamaMachines>() is not { } machines || services.GetService<OllamaFailoverMonitor>() is not { } monitor)
        {
            targets.Add((AiMachines.Server, services.GetRequiredService<IOllamaService>(), SentinelGptDefaults.Model));
            return targets;
        }
        foreach (var model in ChatModels(monitor.Digests(primary: false).Keys))
            targets.Add((AiMachines.Droplet, machines.Droplet, model));
        if (machines.Mac is { } mac && await MacRunningAsync(ct))
            foreach (var model in ChatModels(monitor.Digests(primary: true).Keys))
                targets.Add((AiMachines.Mac, mac, model));
        return targets;
    }

    private static IEnumerable<string> ChatModels(IEnumerable<string> models) =>
        models.Where(model => !ModelUpkeep.IsEmbedding(model)).OrderBy(model => model, StringComparer.OrdinalIgnoreCase);

    private async Task<bool> MacRunningAsync(CancellationToken ct)
    {
        try
        {
            using var timeout = CancellationTokenSource.CreateLinkedTokenSource(ct);
            timeout.CancelAfter(TimeSpan.FromSeconds(5));
            var status = await clients.CreateClient(OllamaFailoverMonitor.PrimaryClient).GetFromJsonAsync<GateStatusJson>("gate/status", timeout.Token);
            return status?.Running == true;
        }
        catch (Exception ex) when (ex is HttpRequestException or TaskCanceledException or System.Text.Json.JsonException && !ct.IsCancellationRequested)
        {
            return false;
        }
    }

    private sealed record GateStatusJson(bool Running);
}
