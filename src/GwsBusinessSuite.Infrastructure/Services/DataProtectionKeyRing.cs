using Microsoft.Extensions.Configuration;

namespace GwsBusinessSuite.Infrastructure.Services;

// One Data Protection key ring for the whole app (15-12-26). Until then AddInfrastructure kept its
// keys in /app/data/dp-keys and Program.cs in /app/data/data-protection-keys; Program.cs was
// registered last and won, so values saved under a dp-keys key (the DigitalOcean API token and
// SSH key, June 2026) couldn't be read ("The key {…} was not found"). Every caller now resolves
// the path here, and keys left in the old folder are copied in at start, so those values decrypt
// again. A copied key that has expired only decrypts; new values use the newest key.
public static class DataProtectionKeyRing
{
    public const string DefaultPath = "/app/data/data-protection-keys";
    public const string LegacyPath = "/app/data/dp-keys";

    public static string Resolve(IConfiguration configuration) =>
        Clean(configuration["DataProtection:KeysPath"])
        ?? Clean(configuration["Backups:DataProtectionKeysPath"])
        ?? DefaultPath;

    // Copies key-*.xml files from the legacy folders that the active one doesn't hold yet. Never
    // overwrites or deletes; returns how many were copied.
    public static int ImportLegacyKeys(string activePath, params string[] legacyPaths)
    {
        var copied = 0;
        var active = Path.GetFullPath(activePath);
        foreach (var legacy in legacyPaths)
        {
            if (string.IsNullOrWhiteSpace(legacy) || !Directory.Exists(legacy)) continue;
            if (string.Equals(Path.GetFullPath(legacy), active, StringComparison.Ordinal)) continue;
            foreach (var file in Directory.EnumerateFiles(legacy, "key-*.xml"))
            {
                var target = Path.Combine(active, Path.GetFileName(file));
                if (File.Exists(target)) continue;
                Directory.CreateDirectory(active);
                File.Copy(file, target);
                copied++;
            }
        }
        return copied;
    }

    private static string? Clean(string? value) => string.IsNullOrWhiteSpace(value) ? null : value.Trim();
}
