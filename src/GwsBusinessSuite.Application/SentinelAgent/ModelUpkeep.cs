using System.Globalization;
using System.Security.Cryptography;
using System.Text.Json;
using GwsBusinessSuite.Application.Abstractions;
using GwsBusinessSuite.Application.AdminPortal;

namespace GwsBusinessSuite.Application.SentinelAgent;

// SentinelGPT's two machines by name (12-12-26), for work that must run on one of them on purpose: model
// upkeep, the replay set, second opinions. Mac is null while it's down or there is no failover.
public interface IOllamaMachines
{
    IOllamaService? Mac { get; }
    IOllamaService Droplet { get; }
    bool MacUp { get; }
}

public static class AiMachines
{
    public const string Mac = "mac";
    public const string Droplet = "droplet";
    public const string Server = "server";

    public static string Label(string machine) => machine switch
    {
        Mac => "Mac",
        Droplet => "AI droplet",
        _ => "Server"
    };
}

public static class AiModelChangeKinds
{
    public const string Installed = "installed";
    public const string Updated = "updated";
    public const string Rebuilt = "rebuilt";
    public const string Removed = "removed";
    public const string Adopted = "adopted";
    public const string Skipped = "skipped";
}

// What /gate/status on the Mac's power gate says (scripts/ollama-power-gate.py).
public sealed record GateStatus(bool Running, bool OnCharge, long FreeBytes, bool Serving, string Reason)
{
    public static GateStatus? Parse(string json)
    {
        try
        {
            using var doc = JsonDocument.Parse(json);
            var root = doc.RootElement;
            if (root.ValueKind != JsonValueKind.Object) return null;
            return new GateStatus(
                root.TryGetProperty("running", out var running) && running.ValueKind == JsonValueKind.True,
                root.TryGetProperty("onCharge", out var charge) && charge.ValueKind == JsonValueKind.True,
                root.TryGetProperty("freeBytes", out var free) && free.TryGetInt64(out var bytes) ? bytes : 0,
                !root.TryGetProperty("serving", out var serving) || serving.ValueKind != JsonValueKind.False,
                root.TryGetProperty("reason", out var reason) ? reason.GetString() ?? string.Empty : string.Empty);
        }
        catch (JsonException)
        {
            return null;
        }
    }
}

// One installed model as /api/tags lists it.
public sealed record InstalledModel(string Name, string Digest, long Size);

// Model upkeep (12-12-26, operator plan 1.5): the Mac grows, the droplet stays fixed. Each night the
// server asks ollama.com's public registry (key-less) for each installed model's manifest; a model whose
// manifest digest differs from the local one has an update. The Mac re-pulls it only while on charge
// with its Ollama already running (the gate is never woken for this) and with room on disk. The
// droplet updates its own fixed set overnight (scripts/ai-droplet-model-update.sh). Embedding models are
// pinned on both: one vector space, so they move together from AI health's button only.
public static class ModelUpkeep
{
    public const string RegistryHost = "https://registry.ollama.ai/";
    public const string ManifestAccept = "application/vnd.docker.distribution.manifest.v2+json";
    // Room left after a pull: the model again (its layers download beside the old ones) plus this.
    public const long SpareBytes = 10L * 1024 * 1024 * 1024;
    // The quiet window, server local time: from 01:00 to before 06:00.
    public const int QuietFromHour = 1;
    public const int QuietToHour = 6;

    public static bool InQuietWindow(DateTimeOffset localNow) => localNow.Hour >= QuietFromHour && localNow.Hour < QuietToHour;

    // registry path for "llama3.2", "gemma4:12b" or "someone/model:tag"; null for a model made here
    // (sentinelgpt and other profiles have no registry entry) or a name the registry can't hold.
    public static string? ManifestPath(string model, IReadOnlyCollection<string>? localOnly = null)
    {
        if (string.IsNullOrWhiteSpace(model)) return null;
        var name = model.Trim().ToLowerInvariant();
        if (name.StartsWith("hf.co/", StringComparison.Ordinal) || name.Contains("://", StringComparison.Ordinal)) return null;
        var colon = name.LastIndexOf(':');
        var (repo, tag) = colon > 0 && !name[(colon + 1)..].Contains('/') ? (name[..colon], name[(colon + 1)..]) : (name, "latest");
        if (localOnly is not null && localOnly.Any(local => string.Equals(local, repo, StringComparison.OrdinalIgnoreCase))) return null;
        if (repo.Length == 0 || tag.Length == 0 || repo.Count(c => c == '/') > 1) return null;
        if (!repo.All(c => char.IsAsciiLetterOrDigit(c) || c is '.' or '-' or '_' or '/')
            || !tag.All(c => char.IsAsciiLetterOrDigit(c) || c is '.' or '-' or '_')) return null;
        return $"v2/{(repo.Contains('/') ? repo : "library/" + repo)}/manifests/{tag}";
    }

    // Ollama's local digest is the sha256 of the manifest exactly as it was downloaded.
    public static string Digest(byte[] manifest) => Convert.ToHexStringLower(SHA256.HashData(manifest));

    public static bool SameDigest(string local, string remote) =>
        string.Equals(Strip(local), Strip(remote), StringComparison.OrdinalIgnoreCase);

    private static string Strip(string digest) => digest.StartsWith("sha256:", StringComparison.OrdinalIgnoreCase) ? digest[7..] : digest;

    public static bool IsEmbedding(string model) => model.Contains("embed", StringComparison.OrdinalIgnoreCase);

    // Why the Mac shouldn't pull now, or null when it may.
    public static string? MacWait(GateStatus? status, long modelBytes)
    {
        if (status is null) return "the Mac's power gate didn't say how it is (update the Mac app)";
        if (!status.Serving) return $"the Mac is paused ({status.Reason})";
        if (!status.OnCharge) return "the Mac isn't on charge";
        if (!status.Running) return "the Mac's Ollama isn't running (it isn't woken for updates)";
        if (status.FreeBytes < modelBytes + SpareBytes)
            return $"not enough free disk on the Mac ({Gigabytes(status.FreeBytes)} free, {Gigabytes(modelBytes + SpareBytes)} needed)";
        return null;
    }

    public static string Gigabytes(long bytes) => (bytes / 1024d / 1024 / 1024).ToString("0.0", CultureInfo.InvariantCulture) + " GB";

    // /api/tags with digests and sizes.
    public static IReadOnlyList<InstalledModel> ParseTags(string json)
    {
        var models = new List<InstalledModel>();
        using var doc = JsonDocument.Parse(json);
        if (!doc.RootElement.TryGetProperty("models", out var list) || list.ValueKind != JsonValueKind.Array) return models;
        foreach (var model in list.EnumerateArray())
        {
            if (model.TryGetProperty("name", out var name) && name.GetString() is { Length: > 0 } n)
                models.Add(new InstalledModel(n,
                    model.TryGetProperty("digest", out var digest) ? digest.GetString() ?? string.Empty : string.Empty,
                    model.TryGetProperty("size", out var size) && size.TryGetInt64(out var bytes) ? bytes : 0));
        }
        return models;
    }

    // What changed between two looks at one machine's models (installed, updated, removed), for the
    // record when something other than this service changed them (the droplet's own timer, the Mac app).
    public static IReadOnlyList<(string Model, string Change)> Diff(IReadOnlyDictionary<string, string> before, IReadOnlyDictionary<string, string> after)
    {
        var changes = new List<(string, string)>();
        foreach (var (model, digest) in after)
        {
            if (!before.TryGetValue(model, out var old)) changes.Add((model, AiModelChangeKinds.Installed));
            else if (!SameDigest(old, digest)) changes.Add((model, AiModelChangeKinds.Updated));
        }
        changes.AddRange(before.Keys.Where(model => !after.ContainsKey(model)).Select(model => (model, AiModelChangeKinds.Removed)));
        return changes.OrderBy(change => change.Item1, StringComparer.OrdinalIgnoreCase).ToList();
    }

    // The model layer a Modelfile (from /api/show) starts from: a blob path, or a model name.
    public static string? FromLine(string? modelfile) =>
        modelfile?.Replace("\r\n", "\n").Split('\n').Select(line => line.Trim())
            .FirstOrDefault(line => line.StartsWith("FROM ", StringComparison.OrdinalIgnoreCase))?[5..].Trim();

    public static string Describe(string machine, string model, string change, string? detail) =>
        $"{AiMachines.Label(machine)}: {model} {change}" + (string.IsNullOrWhiteSpace(detail) ? string.Empty : $" ({detail})");
}

// The operator's bell items as they happen (12-12-26): model changes and incidents for admins
// (Username null), decision decks and mission reports for their owner.
public sealed class OperatorInboxNotifier
{
    public event Action<string?, InboxItem>? Published;

    public void Publish(string? username, InboxItem item) => Published?.Invoke(username, item);
}

// A curated model as auto-installs see it (OllamaKit.FreeModelCatalogue on the server).
public sealed record CatalogueModel(string Name, long Bytes, bool SupportsTools)
{
    public bool IsEmbedding => ModelUpkeep.IsEmbedding(Name);
}

// Which curated model the Mac tries next, and whether it stays (12-12-26, operator plan 1.5b).
public static class AutoInstall
{
    // Its size must fit the Mac's memory budget, and twice over on disk with room to spare.
    public static CatalogueModel? Next(IReadOnlyList<CatalogueModel> catalogue,
        IReadOnlyCollection<string> installed, IReadOnlySet<string> triedRecently, long memoryBudgetBytes, long freeDiskBytes) =>
        catalogue.Where(model => model.SupportsTools && !model.IsEmbedding)
            .Where(model => !installed.Any(name => string.Equals(name, model.Name, StringComparison.OrdinalIgnoreCase)
                || name.StartsWith(model.Name + ":", StringComparison.OrdinalIgnoreCase)))
            .Where(model => !triedRecently.Contains(model.Name))
            .Where(model => model.Bytes <= memoryBudgetBytes && model.Bytes + ModelUpkeep.SpareBytes <= freeDiskBytes)
            .FirstOrDefault();

    // Adopted only when it scores strictly better than the best model the Mac already has.
    public static (bool Adopt, string Reason) Judge((int Passed, int Total)? candidate, (string Model, int Passed, int Total)? best)
    {
        if (candidate is not { Total: > 0 } tried) return (false, "it couldn't be scored (no tool calling, or it didn't load)");
        if (best is not { Total: > 0 } current) return (true, $"{tried.Passed}/{tried.Total} on the replay set, and nothing else on the Mac had a score");
        var better = SentinelReplaySet.Rate(tried.Passed, tried.Total) > SentinelReplaySet.Rate(current.Passed, current.Total);
        return (better, $"{tried.Passed}/{tried.Total} on the replay set against {current.Model}'s {current.Passed}/{current.Total}");
    }
}
