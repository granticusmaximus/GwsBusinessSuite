using FluentAssertions;

namespace GwsBusinessSuite.Tests;

// 10-12-26: the droplet's disk reached 88% with ~99 GB of Docker build cache, because the deploy
// pruned with --reserved-space (a floor to keep), never a cap. The deploy caps the cache and runs
// scripts/cleanup-server.sh after each release; the script never removes the app's data.
public sealed class DeployDiskCleanupTests
{
    private static readonly string RepoRoot = Path.GetFullPath(Path.Combine(AppContext.BaseDirectory, "../../../../.."));
    private static string Read(string path) => File.ReadAllText(Path.Combine(RepoRoot, path));

    [Fact]
    public void Deploy_ShouldCapTheBuildCacheAndRunTheCleanupScript()
    {
        var deploy = Read(".github/workflows/deploy.yml");
        deploy.Should().Contain("prune -f --max-used-space").And.NotContain("prune -f --reserved-space");
        deploy.Should().Contain("bash scripts/cleanup-server.sh --apply || true");
    }

    [Fact]
    public void CleanupScript_ShouldBeDryRunByDefaultAndProtectTheAppsData()
    {
        var script = Read("scripts/cleanup-server.sh");
        script.Should().Contain("APPLY=false");
        script.Should().Contain("*gwssuite-data|*gwssuite-backups");
        script.Should().Contain("gwssuite-web:*|mcr.microsoft.com/dotnet/*");
        script.Should().NotContain("volume prune").And.NotContain("system prune").And.NotContain("image prune -a");
    }

    // 10-12-26, later: --max-used-space skips cache records other records share (114 of 128 GB),
    // so the disk reached 100% during a deploy whose build started with more than 5 GB free.
    [Fact]
    public void BuildCache_ShouldBeClearedByAgeAndDiskUse_NotOnlyByTheCap()
    {
        var script = Read("scripts/cleanup-server.sh");
        script.Should().Contain("docker builder prune -af --filter \"until=$CACHE_MAX_AGE\"");
        script.Should().Contain("\"$used_percent\" -ge \"$CACHE_CLEAR_AT_PERCENT\"");

        var deploy = Read(".github/workflows/deploy.yml");
        deploy.Should().NotContain("-lt 5242880");
        System.Text.RegularExpressions.Regex.Matches(deploy, @"-lt 31457280 \]").Count.Should().Be(2);
    }

    // 15-12-26: dev pushes open a dev -> main PR, run verify-release.sh ONCE, auto-merge with a
    // merge commit (keeping dev), fast-forward dev, and dispatch deploy.yml once without duplicating
    // CI runs or deploys.
    [Fact]
    public void CiWorkflow_ShouldPromoteDevToMainOnceWithoutDuplicatingChecksOrDeploys()
    {
        var ci = Read(".github/workflows/ci.yml");
        ci.Should().Contain("name: .NET Build & Test")
            .And.Contain("if: github.event_name == 'push' && github.ref == 'refs/heads/dev'")
            .And.Contain("gh pr merge \"$pr_number\" --repo \"$REPO\" --merge --match-head-commit \"$HEAD_SHA\"")
            .And.Contain("gh api --method PATCH \"repos/${REPO}/git/refs/heads/dev\" -f sha=\"$merge_sha\" -F force=false")
            .And.Contain("gh workflow run deploy.yml")
            .And.Contain("-f rehearse_rollback=false")
            .And.Contain("-f rehearse_migration_copy=false")
            .And.Contain("-f measure_sentinel_latency=false");

        ci.Should().NotContain("--squash")
            .And.NotContain("--rebase")
            .And.NotContain("--delete-branch");
        ci.Should().Contain("gh workflow run desktop-release.yml");
    }

    [Fact]
    public void DesktopReleaseWorkflow_ShouldPublishMacAndWindowsOnly_AndExcludeMobile()
    {
        var workflow = Read(".github/workflows/desktop-release.yml");
        workflow.Should().Contain("GWS-Business-Suite-macOS-arm64.pkg")
            .And.Contain("GWS-Business-Suite-macOS-arm64.dmg")
            .And.Contain("GWS-Business-Suite-Setup-x64.exe")
            .And.Contain("GWS-Business-Suite-windows-x64.zip")
            .And.Contain("SHA256SUMS.txt")
            .And.Contain("ApplicationDisplayVersion")
            .And.Contain("gh release create")
            .And.NotContain("net10.0-android")
            .And.NotContain("net10.0-ios")
            .And.NotContain("toJSON(secrets)");
    }

    // 15-12-26: pre-building on the live droplet alongside gwssuite, libretranslate, and cloudflared
    // starved RAM/CPU under unbounded parallel compilation (502/530 during Pre-build). Keep the
    // build stage at Workstation GC, single MSBuild node without persistent build servers, low CPU
    // priority, and without an artificial GC heap hard limit (which OOMed Roslyn on Infrastructure).
    [Fact]
    public void Dockerfile_ShouldBoundBuildStageResources_WithoutCappingRuntimeStage()
    {
        var dockerfile = Read("Dockerfile");
        var split = dockerfile.IndexOf("FROM mcr.microsoft.com/dotnet/aspnet:10.0 AS final", StringComparison.Ordinal);
        split.Should().BeGreaterThan(0);
        var buildStage = dockerfile[..split];
        var finalStage = dockerfile[split..];

        buildStage.Should().Contain("DOTNET_GCServer=0")
            .And.Contain("nice -n 15 dotnet publish")
            .And.Contain("--disable-build-servers -m:1")
            .And.Contain("-p:UseSharedCompilation=false")
            .And.Contain("-p:RunAnalyzers=false")
            .And.NotContain("ENV DOTNET_GCHeapHardLimit");
        finalStage.Should().NotContain("ENV DOTNET_GCServer")
            .And.NotContain("ENV DOTNET_GCHeapHardLimit");
    }
}
