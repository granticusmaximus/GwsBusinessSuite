using System.IO.Pipes;
using System.Text;

namespace GwsBusinessSuite.App;

// Single-instance activation channel for the Windows desktop app (15-12-26).
// Each workspace (main suite, Sentinel, Kanban) owns one mutex and one per-user named pipe so
// launching a second shortcut or clicking a gws-workspace-<key>:// protocol link focuses the
// running window and navigates it to the requested page instead of opening a duplicate window.
internal sealed class WorkspaceSingleInstance : IDisposable
{
    public const string FocusOnlyToken = "__focus__";

    private readonly Mutex? _mutex;
    private readonly CancellationTokenSource _cts = new();
    private Task? _listenTask;

    private WorkspaceSingleInstance(Mutex? mutex)
    {
        _mutex = mutex;
    }

    public static string MutexName(MacWorkspaceKind? kind) =>
        @"Local\" + MacWorkspaceNavigation.WindowsAppId(kind);

    public static string PipeName(MacWorkspaceKind? kind) =>
        kind is { } workspace
            ? "gws-win-" + MacWorkspaceNavigation.Key(workspace)
            : "gws-win-suite";

    // Validates an incoming path from the single-instance pipe before navigating the WebView.
    // Returns null for focus-only activations or any path outside this workspace.
    public static string? SafeForwardedPath(MacWorkspaceKind? kind, string? message)
    {
        if (kind is not { } workspace || string.IsNullOrWhiteSpace(message)) return null;
        var trimmed = message.Trim();
        if (trimmed.Equals(FocusOnlyToken, StringComparison.Ordinal)) return null;
        if (!trimmed.StartsWith('/') || trimmed.StartsWith("//", StringComparison.Ordinal)) return null;
        var pathOnly = trimmed.Split('?', '#')[0];
        return MacWorkspaceNavigation.IsWorkspacePath(workspace, pathOnly) ? trimmed : null;
    }

    public static string FormatPayload(string? launchPath) =>
        string.IsNullOrWhiteSpace(launchPath) ? FocusOnlyToken : launchPath.Trim();

    // Tries to claim the primary slot for this workspace. When another instance already owns the
    // mutex, forwards the activation payload over the named pipe and returns null so the caller
    // can exit cleanly.
    public static WorkspaceSingleInstance? TryAcquireOrForward(
        MacWorkspaceKind? kind,
        string? launchPath,
        Action<string?> onActivationReceived,
        string? pipeNameOverride = null,
        string? mutexNameOverride = null)
    {
        var mutexName = mutexNameOverride ?? MutexName(kind);
        var pipeName = pipeNameOverride ?? PipeName(kind);
        Mutex? mutex = null;
        var createdNew = false;
        try
        {
            mutex = new Mutex(initiallyOwned: true, name: mutexName, out createdNew);
        }
        catch (Exception)
        {
            // If named mutex creation fails (restricted environment), fall back to running normally.
            mutex?.Dispose();
            return new WorkspaceSingleInstance(null);
        }

        if (!createdNew)
        {
            mutex.Dispose();
            TrySendActivation(pipeName, FormatPayload(launchPath));
            return null;
        }

        var instance = new WorkspaceSingleInstance(mutex);
        instance.StartListening(pipeName, kind, onActivationReceived);
        return instance;
    }

    // Direct pipe server/client helpers (also used by unit tests to exercise forwarding end-to-end
    // without needing OS-global mutexes across platforms).
    internal static WorkspaceSingleInstance StartListenerForTest(
        string pipeName,
        MacWorkspaceKind? kind,
        Action<string?> onActivationReceived)
    {
        var instance = new WorkspaceSingleInstance(null);
        instance.StartListening(pipeName, kind, onActivationReceived);
        return instance;
    }

    internal static bool TrySendActivation(string pipeName, string payload, int timeoutMs = 1500)
    {
        var deadline = Environment.TickCount64 + timeoutMs;
        var bytes = Encoding.UTF8.GetBytes(payload + "\n");
        while (true)
        {
            var remaining = (int)Math.Max(50, deadline - Environment.TickCount64);
            try
            {
                using var client = new NamedPipeClientStream(".", pipeName, PipeDirection.Out, PipeOptions.CurrentUserOnly);
                client.Connect(remaining);
                client.Write(bytes, 0, bytes.Length);
                client.Flush();
                return true;
            }
            catch (Exception) when (Environment.TickCount64 < deadline)
            {
                Thread.Sleep(25);
            }
            catch (Exception)
            {
                return false;
            }
        }
    }

    private void StartListening(string pipeName, MacWorkspaceKind? kind, Action<string?> onActivationReceived)
    {
        _listenTask = Task.Run(async () =>
        {
            while (!_cts.IsCancellationRequested)
            {
                string? line = null;
                var received = false;
                try
                {
                    await using var server = new NamedPipeServerStream(
                        pipeName,
                        PipeDirection.In,
                        maxNumberOfServerInstances: NamedPipeServerStream.MaxAllowedServerInstances,
                        PipeTransmissionMode.Byte,
                        PipeOptions.Asynchronous | PipeOptions.CurrentUserOnly);
                    await server.WaitForConnectionAsync(_cts.Token).ConfigureAwait(false);
                    using var reader = new StreamReader(server, Encoding.UTF8, detectEncodingFromByteOrderMarks: false, bufferSize: 1024, leaveOpen: true);
                    line = await reader.ReadLineAsync(_cts.Token).ConfigureAwait(false);
                    received = true;
                }
                catch (OperationCanceledException)
                {
                    break;
                }
                catch (Exception)
                {
                    // Keep listening for subsequent protocol activations even if one client disconnects early.
                    try { await Task.Delay(50, _cts.Token).ConfigureAwait(false); }
                    catch (OperationCanceledException) { break; }
                }

                if (received)
                {
                    var safePath = SafeForwardedPath(kind, line);
                    _ = Task.Run(() => onActivationReceived(safePath));
                }
            }
        });
    }

    public void Dispose()
    {
        try { _cts.Cancel(); } catch (ObjectDisposedException) { }
        try { _listenTask?.Wait(TimeSpan.FromMilliseconds(250)); } catch (Exception) { }
        _cts.Dispose();
        try { _mutex?.ReleaseMutex(); } catch (ApplicationException) { }
        _mutex?.Dispose();
    }
}
