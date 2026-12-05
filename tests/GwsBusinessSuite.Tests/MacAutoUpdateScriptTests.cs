using FluentAssertions;

namespace GwsBusinessSuite.Tests;

// Automatic Mac updates (04-12-26, Grant): the GWS apps follow origin/main without `open gws`,
// installing only once no GWS app is open, and never closing one.
public sealed class MacAutoUpdateScriptTests
{
    private static string Scripts => Path.GetFullPath(Path.Combine(AppContext.BaseDirectory, "../../../../../scripts"));
    private static readonly string AutoUpdate = File.ReadAllText(Path.Combine(Scripts, "gws-auto-update.sh"));
    private static readonly string Installer = File.ReadAllText(Path.Combine(Scripts, "install-gws-mac.sh"));

    [Fact]
    public void AutoUpdate_FollowsOriginMain_InItsOwnWorktree_NotTheCheckout()
    {
        AutoUpdate.Should().Contain("fetch --quiet origin main").And.Contain("worktree add --quiet --detach \"$SOURCE\"");
        AutoUpdate.Should().Contain("INSTALLER=\"$SOURCE/scripts/install-gws-mac.sh\"", "it installs the deployed code, never uncommitted work");
    }

    [Fact]
    public void AutoUpdate_InstallsOnlyWhenNoGwsAppIsOpen_AndNeverQuitsOne()
    {
        var guard = AutoUpdate.IndexOf("pgrep -f \"/GWS [^/]*\\.app/Contents/MacOS/\"", StringComparison.Ordinal);
        var install = AutoUpdate.IndexOf("/bin/bash \"$INSTALLER\" >> \"$LOG\"", StringComparison.Ordinal);
        guard.Should().BePositive();
        install.Should().BeGreaterThan(guard, "the open-app check comes before the install");
        AutoUpdate.Should().NotContain("--relaunch").And.NotContain("pkill", "an update waits for the apps to close rather than closing them");
    }

    [Fact]
    public void Installer_SetsUpTheAgent_ButNeverReloadsItFromInsideARun()
    {
        Installer.Should().Contain("install_auto_update").And.Contain("net.gwsapp.businesssuite.autoupdate");
        var skip = Installer.IndexOf("[ \"${GWS_AUTO_UPDATE:-}\" = \"1\" ] && return 0", StringComparison.Ordinal);
        var reload = Installer.IndexOf("launchctl bootout", StringComparison.Ordinal);
        skip.Should().BePositive();
        reload.Should().BeGreaterThan(skip, "reloading the agent from its own run would stop that run mid-install");
        AutoUpdate.Should().Contain("export GWS_AUTO_UPDATE=1");
    }
}
