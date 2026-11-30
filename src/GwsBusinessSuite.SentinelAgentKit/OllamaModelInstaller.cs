using GwsBusinessSuite.OllamaKit;

namespace GwsBusinessSuite.SentinelAgentKit;

// One model for the Models panel: a suggested one, or one installed here by name. Installed carries
// what Ollama itself reports about it (size, capabilities), which beats the catalogue's guesses.
public sealed record BrowsableModel(SuggestedModel Model, bool IsInstalled, OllamaModelInfo? Installed = null)
{
    // "gemma4  ·  9.6 GB  ·  tools, vision, thinking" for an installed model (29-11-26); the
    // catalogue's size and tools/no tools for one not installed yet.
    public string Headline
    {
        get
        {
            if (Installed is not { } info || info.Capabilities.Count == 0)
            {
                var size = Installed?.SizeBytes is { } bytes ? Gigabytes(bytes) : Model.ApproximateSize;
                return $"{Model.Name}  ·  {size}  ·  {(Model.SupportsTools ? "tools" : "no tools")}";
            }
            // Tools (or not) always, as before; then what else it can do.
            List<string> badges = [info.IsEmbeddingOnly ? "embedding" : info.SupportsTools ? "tools" : "no tools"];
            if (info.SupportsVision) badges.Add("vision");
            if (info.SupportsThinking) badges.Add("thinking");
            var shown = info.SizeBytes is { } installedBytes ? Gigabytes(installedBytes) : Model.ApproximateSize;
            return $"{Model.Name}  ·  {shown}  ·  {string.Join(", ", badges)}";
        }
    }

    private static string Gigabytes(long bytes) =>
        (bytes / 1e9).ToString("0.0", System.Globalization.CultureInfo.InvariantCulture) + " GB";
}

// Installs and repairs the canonical GWS model set over Ollama's HTTP API.
//
// SentinelCLI's OllamaModelManager does the same job by shelling out to `ollama pull` / `ollama
// create`, which is fine for a console tool but impossible in the sandboxed Mac app: App Sandbox
// denies process execution outright, so "run 'sentinelcli models sync' in Terminal" was the only
// advice the app could give. This does the identical work over the loopback API the app is
// already allowed to use, from the same embedded profile text, so the model set can be installed
// and repaired from inside the app.
public sealed class OllamaModelInstaller(OllamaClient client)
{
    public const string SentinelModelName = "sentinelgpt";

    // The suggested catalogue with an "already have it" flag. Returns the catalogue even when
    // Ollama can't be reached, so the browser can still show what's on offer rather than an
    // empty list - nothing is marked installed in that case, which is the safe direction to be
    // wrong in (an install of something already present is a fast no-op).
    public async Task<IReadOnlyList<BrowsableModel>> BrowseAsync(CancellationToken cancellationToken)
    {
        IReadOnlyList<OllamaModelInfo> installed;
        try
        {
            installed = await client.ListModelDetailsAsync(cancellationToken);
        }
        catch (Exception ex) when (ex is HttpRequestException or InvalidOperationException or TaskCanceledException)
        {
            installed = [];
        }
        return Arrange(installed);
    }

    // The suggested models, each joined to its installed copy, then every other model installed here
    // (a name typed into the box, or pulled in Terminal) by name, so nothing installed is hidden.
    public static IReadOnlyList<BrowsableModel> Arrange(IReadOnlyList<OllamaModelInfo> installed)
    {
        var suggested = ModelCatalog.SuggestedFreeModels
            .Select(model => (Model: model, Installed: installed.FirstOrDefault(info => HasModel([info.Name], model.Name))))
            .ToList();
        var matched = suggested.Where(entry => entry.Installed is not null).Select(entry => entry.Installed!.Name).ToHashSet(StringComparer.OrdinalIgnoreCase);
        var others = installed
            .Where(info => !matched.Contains(info.Name))
            .OrderBy(info => info.Name, StringComparer.OrdinalIgnoreCase)
            .Select(info => new BrowsableModel(new SuggestedModel(Normalize(info.Name), "Installed on this Mac.", "", info.SupportsTools), true, info));
        return suggested.Select(entry => new BrowsableModel(entry.Model, entry.Installed is not null, entry.Installed)).Concat(others).ToArray();
    }

    public IAsyncEnumerable<OllamaProgress> InstallAsync(string model, CancellationToken cancellationToken) =>
        client.PullModelAsync(model, cancellationToken);

    // Pulls every canonical base model that's missing, then rebuilds the SentinelGPT profile.
    // Yields a human-readable line per step so a caller can narrate progress without knowing
    // anything about Ollama's own status vocabulary.
    public async IAsyncEnumerable<string> SyncAsync(
        [System.Runtime.CompilerServices.EnumeratorCancellation] CancellationToken cancellationToken)
    {
        var installed = await client.ListModelsAsync(cancellationToken);
        foreach (var model in ModelCatalog.RequiredModels)
        {
            if (HasModel(installed, model))
            {
                yield return $"{model} is already installed.";
                continue;
            }

            yield return $"Downloading {model}...";
            await foreach (var progress in client.PullModelAsync(model, cancellationToken))
            {
                if (progress.Fraction is { } fraction)
                    yield return $"{model}: {fraction:P0}";
            }
            yield return $"{model} installed.";
        }

        // Always rebuilt, never skipped when present: the profile is version-controlled and its
        // base model has changed before, so an existing sentinelgpt says nothing about whether
        // it matches the profile this build ships.
        yield return "Building the SentinelGPT profile...";
        var profile = OllamaModelfileParser.Parse(ModelCatalog.SentinelProfile);
        await foreach (var _ in client.CreateModelAsync(SentinelModelName, profile, cancellationToken)) { }
        yield return $"SentinelGPT is ready (based on {profile.From}).";
    }

    // Ollama reports "gemma4:latest" for a model requested as "gemma4"; comparing raw would
    // re-download everything on every sync.
    public static bool HasModel(IEnumerable<string> installedModels, string requiredModel)
    {
        var required = Normalize(requiredModel);
        return installedModels.Any(installed =>
            string.Equals(Normalize(installed), required, StringComparison.OrdinalIgnoreCase));
    }

    private static string Normalize(string model) =>
        model.EndsWith(":latest", StringComparison.OrdinalIgnoreCase) ? model[..^7] : model;
}
