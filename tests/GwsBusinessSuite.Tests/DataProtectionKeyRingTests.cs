using FluentAssertions;
using GwsBusinessSuite.Infrastructure.Services;
using Microsoft.AspNetCore.DataProtection;
using Microsoft.Extensions.Configuration;

namespace GwsBusinessSuite.Tests;

// 15-12-26: two key-ring folders meant the DigitalOcean token and SSH key saved in June couldn't be
// read. One path now, and keys from the old folder are copied in.
public sealed class DataProtectionKeyRingTests : IDisposable
{
    private readonly string _root = Path.Combine(Path.GetTempPath(), "gws-dp-" + Guid.NewGuid().ToString("N"));

    public void Dispose()
    {
        if (Directory.Exists(_root)) Directory.Delete(_root, recursive: true);
    }

    private static IDataProtector Protector(string folder) =>
        DataProtectionProvider.Create(new DirectoryInfo(folder), builder => builder.SetApplicationName("GwsBusinessSuite"))
            .CreateProtector("test");

    [Fact]
    public void AValueSavedUnderTheOldFolder_DecryptsAfterImport()
    {
        var legacy = Path.Combine(_root, "dp-keys");
        var active = Path.Combine(_root, "data-protection-keys");
        var secret = Protector(legacy).Protect("do-token");
        _ = Protector(active).Protect("a newer value"); // the active ring has its own key already

        var read = () => Protector(active).Unprotect(secret);
        read.Should().Throw<System.Security.Cryptography.CryptographicException>("the active ring lacks the old key");

        DataProtectionKeyRing.ImportLegacyKeys(active, legacy).Should().Be(1);
        Protector(active).Unprotect(secret).Should().Be("do-token");
    }

    [Fact]
    public void Import_NeverOverwrites_AndIgnoresMissingOrSameFolders()
    {
        var legacy = Path.Combine(_root, "old");
        var active = Path.Combine(_root, "new");
        Directory.CreateDirectory(legacy);
        Directory.CreateDirectory(active);
        File.WriteAllText(Path.Combine(legacy, "key-a.xml"), "old a");
        File.WriteAllText(Path.Combine(legacy, "key-b.xml"), "old b");
        File.WriteAllText(Path.Combine(legacy, "notes.txt"), "not a key");
        File.WriteAllText(Path.Combine(active, "key-a.xml"), "active a");

        DataProtectionKeyRing.ImportLegacyKeys(active, legacy, Path.Combine(_root, "missing"), active).Should().Be(1);

        File.ReadAllText(Path.Combine(active, "key-a.xml")).Should().Be("active a");
        File.ReadAllText(Path.Combine(active, "key-b.xml")).Should().Be("old b");
        File.Exists(Path.Combine(active, "notes.txt")).Should().BeFalse();
        DataProtectionKeyRing.ImportLegacyKeys(active, legacy).Should().Be(0, "a second start copies nothing");
    }

    [Fact]
    public void Resolve_PrefersTheDataProtectionSetting_ThenTheBackupOne_ThenTheDefault()
    {
        static IConfiguration Config(params (string Key, string Value)[] values) =>
            new ConfigurationBuilder().AddInMemoryCollection(values.ToDictionary(v => v.Key, v => (string?)v.Value)).Build();

        DataProtectionKeyRing.Resolve(Config()).Should().Be(DataProtectionKeyRing.DefaultPath);
        DataProtectionKeyRing.Resolve(Config(("Backups:DataProtectionKeysPath", "/b"))).Should().Be("/b");
        DataProtectionKeyRing.Resolve(Config(("Backups:DataProtectionKeysPath", "/b"), ("DataProtection:KeysPath", "/a"))).Should().Be("/a");
    }
}
