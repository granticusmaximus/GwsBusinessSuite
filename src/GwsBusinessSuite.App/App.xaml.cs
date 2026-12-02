using Microsoft.Extensions.DependencyInjection;

namespace GwsBusinessSuite.App;

public partial class App : Microsoft.Maui.Controls.Application
{
	private readonly OfflineSyncService _offlineSync;
	private readonly NativeSessionClient _session;
	private readonly WorldNewsSummaryRelay _worldNewsSummaries;
	private readonly WorldNewsEmbedRelay _worldNewsEmbeddings;
	private readonly SentinelAgentMacRelay _agentRelay;
	private readonly SignInApprovalRelay _signInApprovals;
#if MACCATALYST
	private readonly List<Window> _workspaceWindows = [];
	internal static MacWorkspaceKind? StandaloneKind =>
		MacWorkspaceNavigation.FromBundleId(Foundation.NSBundle.MainBundle.BundleIdentifier);
#endif
	private SignInApprovalPage? _approvalShown;

	public App(OfflineSyncService offlineSync, NativeSessionClient session, WorldNewsSummaryRelay worldNewsSummaries,
		WorldNewsEmbedRelay worldNewsEmbeddings, SentinelAgentMacRelay agentRelay, SignInApprovalRelay signInApprovals)
	{
		InitializeComponent();
		_offlineSync = offlineSync;
		_session = session;
		_worldNewsSummaries = worldNewsSummaries;
		_worldNewsEmbeddings = worldNewsEmbeddings;
		_agentRelay = agentRelay;
		_signInApprovals = signInApprovals;
		_signInApprovals.RequestArrived += request => MainThread.BeginInvokeOnMainThread(() => _ = ShowSignInRequestAsync(request));
	}

	// "Approve on my Mac": the request over whatever tab is open (a newer one replaces it), and a
	// notification in case the app is in the background.
	private async Task ShowSignInRequestAsync(SignInApprovalRequest request)
	{
		if (Windows.FirstOrDefault()?.Page is not { } page) return;
		if (_approvalShown is { } shown) await shown.CloseAsync();
		_approvalShown = new SignInApprovalPage(_signInApprovals, request);
		await page.Navigation.PushModalAsync(_approvalShown);
		await NotifyAsync(request);
	}

	private static async Task NotifyAsync(SignInApprovalRequest request)
	{
#if MACCATALYST
		try
		{
			var center = UserNotifications.UNUserNotificationCenter.Current;
			var (granted, _) = await center.RequestAuthorizationAsync(UserNotifications.UNAuthorizationOptions.Alert | UserNotifications.UNAuthorizationOptions.Sound);
			if (!granted) return;
			var content = new UserNotifications.UNMutableNotificationContent
			{
				Title = "Sign-in request",
				Body = $"{request.Browser} wants to sign in to GWS Business Suite. Open the app to approve with Touch ID.",
				Sound = UserNotifications.UNNotificationSound.Default
			};
			await center.AddNotificationRequestAsync(UserNotifications.UNNotificationRequest.FromIdentifier(request.Id.ToString(), content, null));
		}
		catch (Exception)
		{
			// Notifications are a nicety: the request is already on screen in the app.
		}
#else
		await Task.CompletedTask;
#endif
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
#if MACCATALYST
		if (StandaloneKind is not null) return;
#endif
		_ = _offlineSync.SyncAsync();
	}

	protected override void OnStart()
	{
		base.OnStart();
#if MACCATALYST
		if (StandaloneKind is not null) return;
#endif
		// Sends waiting Quick Notes and refreshes offline page copies (Sentinel item 12).
		_offlineSync.Start();
		_worldNewsSummaries.Start();
		_worldNewsEmbeddings.Start();
		_agentRelay.Start();
		_signInApprovals.Start();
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
#endif
		var window = new Window(new AppShell());
#if MACCATALYST
		// Small enough for the web app's tablet layout (the rail and a full-width page), never
		// smaller, so a page can't land between its breakpoints (12-11-26).
		window.MinimumWidth = 820;
		window.MinimumHeight = 600;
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
		page.RestoredWorkspaceLocation = location;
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
