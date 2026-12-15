using FluentAssertions;
using GwsBusinessSuite.App;

namespace GwsBusinessSuite.Tests;

// The Windows app (14-12-26): one program; the GWS Sentinel and GWS Kanban shortcuts start it with
// --workspace <key>, and a gws-workspace-<key>:// link adds --launch <link>.
public sealed class WindowsWorkspaceTests
{
    private static readonly string Root = Path.GetFullPath(Path.Combine(AppContext.BaseDirectory, "../../../../.."));
    private static readonly MacWorkspaceKind[] WindowsWorkspaces = [MacWorkspaceKind.Sentinel, MacWorkspaceKind.Kanban];

    [Fact]
    public void NoWorkspaceArgument_StartsTheSuite() =>
        MacWorkspaceNavigation.FromCommandLine(["GwsBusinessSuite.App.exe"]).Should().Be(((MacWorkspaceKind?)null, (string?)null));

    [Theory]
    [InlineData("sentinel", (int)MacWorkspaceKind.Sentinel)]
    [InlineData("kanban", (int)MacWorkspaceKind.Kanban)]
    public void WorkspaceArgument_StartsThatWorkspace(string key, int expected) =>
        MacWorkspaceNavigation.FromCommandLine(["app.exe", "--workspace", key]).Kind.Should().Be((MacWorkspaceKind)expected);

    [Theory]
    [InlineData("app.exe --workspace")]
    [InlineData("app.exe --workspace accounting")]
    [InlineData("app.exe --launch gws-workspace-kanban://open?path=%2Fadmin%2Fboards")]
    public void MissingOrUnknownWorkspace_StartsTheSuite(string commandLine) =>
        MacWorkspaceNavigation.FromCommandLine(commandLine.Split(' ')).Should().Be(((MacWorkspaceKind?)null, (string?)null));

    [Fact]
    public void LaunchLink_OpensItsOwnWorkspacePage()
    {
        var link = MacWorkspaceNavigation.LaunchUrl(MacWorkspaceKind.Kanban, "/admin/boards");
        MacWorkspaceNavigation.FromCommandLine(["app.exe", "--workspace", "kanban", "--launch", link])
            .Should().Be(((MacWorkspaceKind?)MacWorkspaceKind.Kanban, (string?)"/admin/boards"));
    }

    [Theory]
    [InlineData("gws-workspace-sentinel://open?path=%2Fadmin%2Fboards")]
    [InlineData("gws-workspace-kanban://open?path=%2Fadmin%2Fusers")]
    [InlineData("gws-workspace-kanban://open?path=%2F%2Fevil.test%2Fadmin%2Fboards")]
    [InlineData("not a link")]
    public void LaunchLink_ForAnotherWorkspaceOrPage_OpensTheWorkspaceHome(string link) =>
        MacWorkspaceNavigation.FromCommandLine(["app.exe", "--workspace", "kanban", "--launch", link])
            .Should().Be(((MacWorkspaceKind?)MacWorkspaceKind.Kanban, (string?)null));

    [Fact]
    public void SentinelWindowButton_LinksIntoGwsSentinel()
    {
        var link = MacWorkspaceNavigation.LaunchUrl(MacWorkspaceKind.Sentinel, SentinelWindowNavigation.WindowPath + "?page=6f9619ff-8b86-d011-b42d-00cf4fc964ff");
        MacWorkspaceNavigation.FromCommandLine(["app.exe", "--workspace", "sentinel", "--launch", link]).LaunchPath
            .Should().Be(SentinelWindowNavigation.WindowPath + "?page=6f9619ff-8b86-d011-b42d-00cf4fc964ff");
    }

    [Fact]
    public void EachWorkspace_HasItsOwnTaskbarIdentity() =>
        WindowsWorkspaces.Select(kind => MacWorkspaceNavigation.WindowsAppId(kind))
            .Append(MacWorkspaceNavigation.WindowsAppId(null))
            .Should().OnlyHaveUniqueItems();

    [Fact]
    public void Installer_GivesEachWorkspaceItsShortcutIconAndLink()
    {
        var installer = File.ReadAllText(Path.Combine(Root, "scripts/windows/gws-business-suite.iss"));
        installer.Should().Contain($"AppUserModelID: \"{MacWorkspaceNavigation.WindowsAppId(null)}\"")
            .And.Contain("PrivilegesRequired=lowest");
        var icons = new List<string>();
        foreach (var kind in WindowsWorkspaces)
        {
            var key = MacWorkspaceNavigation.Key(kind);
            installer.Should().Contain($"Parameters: \"--workspace {key}\"; IconFilename: \"{{app}}\\WorkspaceIcons\\{key}.ico\"; AppUserModelID: \"{MacWorkspaceNavigation.WindowsAppId(kind)}\"")
                .And.Contain($"Software\\Classes\\{MacWorkspaceNavigation.LaunchScheme(kind)}\\shell\\open\\command")
                .And.Contain($"--workspace {key} --launch \"\"%1\"\"");
            var icon = File.ReadAllBytes(Path.Combine(Root, "src/GwsBusinessSuite.App/Platforms/Windows/WorkspaceIcons", key + ".ico"));
            icon.Take(4).Should().Equal(0, 0, 1, 0);
            icons.Add(Convert.ToBase64String(icon));
        }
        icons.Should().OnlyHaveUniqueItems();
        File.ReadAllText(Path.Combine(Root, "src/GwsBusinessSuite.App/GwsBusinessSuite.App.csproj"))
            .Should().Contain(@"Link=""WorkspaceIcons\%(Filename)%(Extension)""");
    }

    [Fact]
    public void SingleInstance_EachWorkspaceHasUniqueMutexAndPipeName()
    {
        WindowsWorkspaces.Select(k => WorkspaceSingleInstance.MutexName(k))
            .Append(WorkspaceSingleInstance.MutexName(null))
            .Should().OnlyHaveUniqueItems();

        WindowsWorkspaces.Select(k => WorkspaceSingleInstance.PipeName(k))
            .Append(WorkspaceSingleInstance.PipeName(null))
            .Should().OnlyHaveUniqueItems();
    }

    [Theory]
    [InlineData((int)MacWorkspaceKind.Sentinel, "/admin/sentinel/window?page=6f9619ff-8b86-d011-b42d-00cf4fc964ff", "/admin/sentinel/window?page=6f9619ff-8b86-d011-b42d-00cf4fc964ff")]
    [InlineData((int)MacWorkspaceKind.Kanban, "/admin/boards", "/admin/boards")]
    [InlineData((int)MacWorkspaceKind.Sentinel, WorkspaceSingleInstance.FocusOnlyToken, null)]
    [InlineData((int)MacWorkspaceKind.Sentinel, "/admin/boards", null)]
    [InlineData((int)MacWorkspaceKind.Kanban, "//evil.test/admin/boards", null)]
    [InlineData((int)MacWorkspaceKind.Kanban, "https://evil.test/admin/boards", null)]
    public void SingleInstance_SafeForwardedPath_ShouldAllowOnlyWorkspaceOwnPaths(int kind, string payload, string? expected)
    {
        WorkspaceSingleInstance.SafeForwardedPath((MacWorkspaceKind)kind, payload).Should().Be(expected);
        WorkspaceSingleInstance.SafeForwardedPath(null, payload).Should().BeNull();
    }

    [Fact]
    public async Task SingleInstance_NamedPipe_ShouldForwardValidLinkAndFocusOnlyActivation()
    {
        var pipeName = "gws-test-" + Guid.NewGuid().ToString("N")[..12];
        var received = new TaskCompletionSource<string?>(TaskCreationOptions.RunContinuationsAsynchronously);
        var focusOnly = new TaskCompletionSource<string?>(TaskCreationOptions.RunContinuationsAsynchronously);
        var callCount = 0;

        using var listener = WorkspaceSingleInstance.StartListenerForTest(pipeName, MacWorkspaceKind.Sentinel, path =>
        {
            if (Interlocked.Increment(ref callCount) == 1) received.TrySetResult(path);
            else focusOnly.TrySetResult(path);
        });

        await Task.Delay(50);
        var sentinelPath = SentinelWindowNavigation.WindowPath + "?page=6f9619ff-8b86-d011-b42d-00cf4fc964ff";
        WorkspaceSingleInstance.TrySendActivation(pipeName, WorkspaceSingleInstance.FormatPayload(sentinelPath)).Should().BeTrue();
        (await received.Task.WaitAsync(TimeSpan.FromSeconds(5))).Should().Be(sentinelPath);

        WorkspaceSingleInstance.TrySendActivation(pipeName, WorkspaceSingleInstance.FormatPayload(null)).Should().BeTrue();
        (await focusOnly.Task.WaitAsync(TimeSpan.FromSeconds(5))).Should().BeNull();
    }
}
