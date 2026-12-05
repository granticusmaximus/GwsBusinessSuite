using System.Globalization;
using System.Text.Json;
using System.Text.RegularExpressions;
using GwsBusinessSuite.Application.ThreatIntel;
using Microsoft.Extensions.Caching.Memory;
using Microsoft.Extensions.Logging;

namespace GwsBusinessSuite.Infrastructure.Services;

// MISP galaxy clusters/mitre-attack-pattern.json (confirmed live 04-12-26, 1,414 entries, ~3 MB):
// "values": [{value: "Name - T1234", description, meta: {external_id, kill_chain: ["attack-Windows:execution",
// "attack-Linux:execution", ...], refs}}]. Enterprise kill chains are "attack-<platform>:<tactic>";
// mobile ones start "mobile-attack-" and the retired PRE-ATT&CK ones "pre-attack". Checked against the
// live file 05-12-26 (a first version assumed "mitre-attack:<tactic>" and matched nothing).
public sealed partial class AttackTechniqueService(HttpClient httpClient, IMemoryCache cache, ILogger<AttackTechniqueService> logger) : IAttackTechniqueService
{
    private const string Source = "https://raw.githubusercontent.com/MISP/misp-galaxy/main/clusters/mitre-attack-pattern.json";
    private const int MaxResults = 10;
    private static readonly SemaphoreSlim LoadGate = new(1, 1);

    public async Task<IReadOnlyList<AttackTechnique>> SearchAsync(string query, CancellationToken cancellationToken = default)
    {
        var q = query.Trim();
        if (q.Length < 2) return [];
        return Search(await LoadAsync(cancellationToken), q);
    }

    // An exact ID (and its sub-techniques) first, then names containing the query.
    internal static IReadOnlyList<AttackTechnique> Search(IReadOnlyList<AttackTechnique> techniques, string query)
    {
        if (TechniqueId().IsMatch(query))
        {
            var id = query.ToUpperInvariant();
            return techniques.Where(t => t.Id == id || t.Id.StartsWith(id + ".", StringComparison.Ordinal))
                .OrderBy(t => t.Id.Length).ThenBy(t => t.Id, StringComparer.Ordinal).Take(MaxResults).ToList();
        }
        return techniques.Where(t => t.Name.Contains(query, StringComparison.OrdinalIgnoreCase))
            .OrderByDescending(t => t.Name.Equals(query, StringComparison.OrdinalIgnoreCase))
            .ThenBy(t => t.Id.Contains('.')).ThenBy(t => t.Name, StringComparer.OrdinalIgnoreCase)
            .Take(MaxResults).ToList();
    }

    private async Task<IReadOnlyList<AttackTechnique>> LoadAsync(CancellationToken cancellationToken)
    {
        const string key = "misp-attack-techniques";
        if (cache.TryGetValue(key, out IReadOnlyList<AttackTechnique>? cached) && cached is not null) return cached;
        await LoadGate.WaitAsync(cancellationToken);
        try
        {
            if (cache.TryGetValue(key, out cached) && cached is not null) return cached;
            var techniques = Parse(await httpClient.GetStringAsync(Source, cancellationToken));
            cache.Set(key, techniques, new MemoryCacheEntryOptions { AbsoluteExpirationRelativeToNow = TimeSpan.FromHours(24), SlidingExpiration = TimeSpan.FromHours(4) });
            return techniques;
        }
        catch (Exception ex) when (ex is HttpRequestException or TaskCanceledException or JsonException)
        {
            logger.LogWarning(ex, "The MITRE ATT&CK technique list didn't load");
            throw new HttpRequestException("The ATT&CK technique list didn't load just now.", ex);
        }
        finally
        {
            LoadGate.Release();
        }
    }

    internal static IReadOnlyList<AttackTechnique> Parse(string json)
    {
        using var doc = JsonDocument.Parse(json);
        if (!doc.RootElement.TryGetProperty("values", out var values) || values.ValueKind != JsonValueKind.Array) return [];
        var list = new List<AttackTechnique>();
        foreach (var v in values.EnumerateArray())
        {
            var description = v.TryGetProperty("description", out var d) ? d.GetString() ?? string.Empty : string.Empty;
            if (description.StartsWith("This object is deprecated", StringComparison.Ordinal) || description.Contains("has been revoked", StringComparison.Ordinal)) continue;
            if (!v.TryGetProperty("meta", out var meta) || !meta.TryGetProperty("external_id", out var idElement) || idElement.GetString() is not { } id) continue;
            if (!TechniqueId().IsMatch(id)) continue;
            var enterprise = meta.TryGetProperty("kill_chain", out var chain) && chain.ValueKind == JsonValueKind.Array
                ? chain.EnumerateArray().Select(c => c.GetString()).OfType<string>()
                    .Where(c => c.StartsWith("attack-", StringComparison.Ordinal) && c.Contains(':'))
                    .Select(c => (Platform: c["attack-".Length..c.IndexOf(':')].Replace('-', ' '), Tactic: c[(c.IndexOf(':') + 1)..]))
                    .ToList()
                : [];
            var tactics = enterprise.Select(e => CultureInfo.InvariantCulture.TextInfo.ToTitleCase(e.Tactic.Replace('-', ' '))).Distinct().ToList();
            var platforms = enterprise.Select(e => e.Platform).Distinct().ToList();
            if (tactics.Count == 0) continue; // Not an enterprise technique.
            var name = v.TryGetProperty("value", out var value) ? Regex.Replace(value.GetString() ?? id, @"\s+-\s+T\d{4}(\.\d{3})?$", string.Empty) : id;
            // MITRE's descriptions cite sources as "(Citation: ...)" and link with Markdown; plain text reads better.
            var plain = Regex.Replace(Regex.Replace(description, @"\(Citation:[^)]*\)", string.Empty), @"\[([^\]]+)\]\([^)]+\)", "$1").Trim();
            list.Add(new AttackTechnique(id, name, plain.Length > 900 ? plain[..900].TrimEnd() + "…" : plain, tactics,
                $"https://attack.mitre.org/techniques/{id.Replace('.', '/')}/", platforms));
        }
        return list.DistinctBy(t => t.Id).ToList();
    }

    [GeneratedRegex(@"^[Tt]\d{4}(\.\d{3})?$")]
    private static partial Regex TechniqueId();
}
