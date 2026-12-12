using System.Text;
using GwsBusinessSuite.Application.SentinelAgent;

namespace GwsBusinessSuite.Tests;

public sealed class ModelUpkeepTests
{
    [Theory]
    [InlineData("llama3.2", "v2/library/llama3.2/manifests/latest")]
    [InlineData("gemma4:12b", "v2/library/gemma4/manifests/12b")]
    [InlineData("Someone/Model:Q4", "v2/someone/model/manifests/q4")]
    [InlineData("sentinelgpt:latest", null)]
    [InlineData("hf.co/org/model:Q4", null)]
    [InlineData("a/b/c", null)]
    [InlineData("bad name", null)]
    public void ManifestPath_NamesTheRegistryEntry_OrNoneForLocalModels(string model, string? expected) =>
        Assert.Equal(expected, ModelUpkeep.ManifestPath(model, ["sentinelgpt"]));

    [Fact]
    public void Digest_IsTheManifestsSha256_AndComparesWithOrWithoutPrefix()
    {
        var digest = ModelUpkeep.Digest(Encoding.UTF8.GetBytes("{}"));
        Assert.Equal("44136fa355b3678a1146ad16f7e8649e94fb4fc21fe77e8310c060f61caaff8a", digest);
        Assert.True(ModelUpkeep.SameDigest("sha256:" + digest.ToUpperInvariant(), digest));
        Assert.False(ModelUpkeep.SameDigest("abc", digest));
    }

    [Fact]
    public void Mac_PullsOnlyOnChargeWithOllamaUpAndRoom()
    {
        const long gb = 1024L * 1024 * 1024;
        Assert.Null(ModelUpkeep.MacWait(new GateStatus(true, true, 40 * gb, true, "Serving"), 5 * gb));
        Assert.Contains("on charge", ModelUpkeep.MacWait(new GateStatus(true, false, 40 * gb, true, "Serving"), 5 * gb));
        Assert.Contains("isn't running", ModelUpkeep.MacWait(new GateStatus(false, true, 40 * gb, true, "Serving"), 5 * gb));
        Assert.Contains("disk", ModelUpkeep.MacWait(new GateStatus(true, true, 12 * gb, true, "Serving"), 5 * gb));
        Assert.Contains("Low Power Mode", ModelUpkeep.MacWait(new GateStatus(true, true, 40 * gb, false, "Low Power Mode"), 5 * gb));
        Assert.Contains("power gate", ModelUpkeep.MacWait(null, 5 * gb));
    }

    [Fact]
    public void GateStatus_ReadsTheGatesAnswer()
    {
        var status = GateStatus.Parse("""{"running": true, "onCharge": false, "freeBytes": 123, "serving": true, "reason": "Serving"}""");
        Assert.Equal(new GateStatus(true, false, 123, true, "Serving"), status);
        Assert.Null(GateStatus.Parse("not json"));
    }

    [Fact]
    public void Diff_SaysWhatWasInstalledUpdatedAndRemoved()
    {
        var before = new Dictionary<string, string> { ["a:latest"] = "1", ["b:latest"] = "2", ["c:latest"] = "3" };
        var after = new Dictionary<string, string> { ["a:latest"] = "1", ["b:latest"] = "9", ["d:latest"] = "4" };
        Assert.Equal(
            [("b:latest", AiModelChangeKinds.Updated), ("c:latest", AiModelChangeKinds.Removed), ("d:latest", AiModelChangeKinds.Installed)],
            ModelUpkeep.Diff(before, after));
    }

    [Fact]
    public void Tags_AndModelfiles_AreRead()
    {
        var models = ModelUpkeep.ParseTags("""{"models":[{"name":"llama3.2:latest","digest":"abc","size":2019393189}]}""");
        Assert.Equal(new InstalledModel("llama3.2:latest", "abc", 2019393189), Assert.Single(models));
        Assert.Equal("/blobs/sha256-1", ModelUpkeep.FromLine("# made by\nFROM /blobs/sha256-1\nSYSTEM hi"));
        Assert.True(ModelUpkeep.IsEmbedding("embeddinggemma:latest"));
        Assert.True(ModelUpkeep.InQuietWindow(new DateTimeOffset(2026, 12, 12, 3, 0, 0, TimeSpan.Zero)));
        Assert.False(ModelUpkeep.InQuietWindow(new DateTimeOffset(2026, 12, 12, 9, 0, 0, TimeSpan.Zero)));
    }
}
