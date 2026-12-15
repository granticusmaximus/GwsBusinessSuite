using Microsoft.Extensions.DependencyInjection;

namespace GwsBusinessSuite.App;

public partial class App : Microsoft.Maui.Controls.Application
{
	private readonly OfflineSyncService _offlineSync;
	private readonly NativeSessionClient _session;
	private readonly WorldNewsSummaryRelay _worldNewsSummaries;
	private readonly WorldNewsEmbedRelay _worldNewsEmbeddings;
	private readonly SentinelAgentMacRelay _agentRelay;
#if MACCATALYST
	private readonly List<Window> _workspaceWindows = [];
	internal static MacWorkspaceKind? StandaloneKind =>
		MacWorkspaceNavigation.FromBundleId(Foundation.NSBundle.MainBundle.BundleIdentifier);
#elif WINDOWS
	// The Sentinel or Kanban shortcut's --workspace (14-12-26).
	internal static MacWorkspaceKind? StandaloneKind => WindowsWorkspace.Kind;
#endif
    public App(OfflineSyncService offlineSync, NativeSessionClient session, WorldNewsSummaryRelay worldNewsSummaries,
        WorldNewsEmbedRelay worldNewsEmbeddings, SentinelAgentMacRelay agentRelay)
	{
		InitializeComponent();
		_offlineSync = offlineSync;
		_session = session;
		_worldNewsSummaries = worldNewsSummaries;
		_worldNewsEmbeddings = worldNewsEmbeddings;
		_agentRelay = agentRelay;
	}

	// Page lock: hiding the app (or the Mac going to sleep, which hides it) locks this session's
	// locked Sentinel pages again.
	protected override void OnSleep()
	{
		base.OnSleep();
		_ = _session.LockSessionAsync();
	}

	// Back in the foreground: catch up straight away instead of waiting for the next 5-minute tick.
	protected override void OnResume()
	{
		base.OnResume();
#if MACCATALYST || WINDOWS
		if (StandaloneKind is not null) return;
#endif
		_ = _offlineSync.SyncAsync();
	}

	protected override void OnStart()
	{
		base.OnStart();
#if MACCATALYST || WINDOWS
		if (StandaloneKind is not null) return;
#endif
		// Sends waiting Quick Notes and refreshes offline page copies (Sentinel item 12).
		_offlineSync.Start();
		_worldNewsSummaries.Start();
		_worldNewsEmbeddings.Start();
		_agentRelay.Start();
#if MACCATALYST
		// This Mac is the AI server for your phone and tablet: keep the relays answering in the background (PWA phase 4).
		MacAiServer.KeepRelayAnswering();
#endif
	}

	protected override Window CreateWindow(IActivationState? activationState)
	{
#if MACCATALYST
		// Scenes macOS makes itself (restoring last session's windows) never become a second main
		// window: a restored Sentinel window comes back as Sentinel, on its page.
		var state = activationState?.State is { } persisted
			? persisted.ToDictionary(pair => pair.Key, pair => pair.Value)
			: null;
		var kind = MacWorkspaceNavigation.EffectiveSceneKind(StandaloneKind, state, Windows.Any(w => w.Page is AppShell));
		if (kind is { } workspace)
		{
			string? query = null;
			string? location = null;
			// A standalone bundle must not inherit another workspace's address or document.
			if (StandaloneKind is null || state?.GetValueOrDefault(SentinelWindowNavigation.KindKey) == MacWorkspaceNavigation.Key(workspace))
			{
				state?.TryGetValue(SentinelWindowNavigation.QueryKey, out query);
				state?.TryGetValue(MacWorkspaceNavigation.LocationKey, out location);
			}
			return BuildWorkspaceWindow(workspace, query, location);
		}
#elif WINDOWS
		if (StandaloneKind is { } standalone)
		{
			var services = IPlatformApplication.Current?.Services
				?? throw new InvalidOperationException("The application services are unavailable.");
			var page = services.GetRequiredService<MainPage>();
			page.WorkspaceKind = standalone;
			if (WindowsWorkspace.LaunchPath is { } launch) page.RestoredWorkspaceLocation = AppEndpoints.BaseUrl + launch;
			var workspaceWindow = new Window(page) { Title = "GWS " + MacWorkspaceNavigation.Title(standalone), MinimumWidth = 480, MinimumHeight = 480 };
			workspaceWindow.HandlerChanged += (_, _) =>
			{
				if (workspaceWindow.Handler?.PlatformView is Microsoft.UI.Xaml.Window platformWindow)
					WindowsWorkspace.ConfigureWindow(platformWindow);
			};
			return workspaceWindow;
		}
#endif
		var window = new Window(new AppShell());
#if MACCATALYST
		// Small enough for the web app's tablet layout (the rail and a full-width page), never
		// smaller, so a page can't land between its breakpoints (12-11-26).
		window.MinimumWidth = 820;
		window.MinimumHeight = 600;
#elif WINDOWS
		window.HandlerChanged += (_, _) =>
		{
			if (window.Handler?.PlatformView is Microsoft.UI.Xaml.Window platformWindow)
				WindowsWorkspace.TrackWindow(platformWindow);
		};
#endif
		return window;
	}

#if MACCATALYST
	internal void OpenSentinelWindow(string? query = null)
	{
		if (StandaloneKind is null) OpenWindow(BuildWorkspaceWindow(MacWorkspaceKind.Sentinel, query));
	}

	internal void OpenWorkspaceWindow(MacWorkspaceKind kind)
	{
		if (StandaloneKind is null) OpenWindow(BuildWorkspaceWindow(kind));
	}

	private Window BuildWorkspaceWindow(MacWorkspaceKind kind, string? query = null, string? location = null)
	{
		var services = IPlatformApplication.Current?.Services
			?? throw new InvalidOperationException("The application services are unavailable.");
		var page = services.GetRequiredService<MainPage>();
		page.WorkspaceKind = kind;
		page.SentinelWindowQuery = query;
		// A launch link's page (from another workspace app) wins over the last place this one was.
		page.RestoredWorkspaceLocation = GwsBusinessSuite.App.MainPage.TakeLaunchPath() is { } launch ? AppEndpoints.BaseUrl + launch : location;
		var window = new Window(page) { Title = MacWorkspaceNavigation.Title(kind), MinimumWidth = 480, MinimumHeight = 480 };
		_workspaceWindows.Add(window);
		window.Destroying += (_, _) =>
		{
			_workspaceWindows.Remove(window);
			page.StopWorkspaceWindow();
		};
		window.Created += (_, _) => page.StartWorkspaceWindow();
		window.Activated += (_, _) => page.StartWorkspaceWindow();
		// Saved with the scene, so quitting with this window open restores it as Sentinel.
		window.Backgrounding += (_, args) =>
		{
			args.State[SentinelWindowNavigation.KindKey] = MacWorkspaceNavigation.Key(kind);
			if (!string.IsNullOrEmpty(query)) args.State[SentinelWindowNavigation.QueryKey] = query;
			if (MacWorkspaceNavigation.SafeLocation(AppEndpoints.BaseUrl, kind, page.CurrentWorkspaceLocation) is { } current)
				args.State[MacWorkspaceNavigation.LocationKey] = current;
		};
		return window;
	}
#endif
}
