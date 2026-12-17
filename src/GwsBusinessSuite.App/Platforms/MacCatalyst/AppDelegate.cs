using System.Runtime.InteropServices;
using CoreFoundation;
using Foundation;
using GwsBusinessSuite.Application.NativeApp;
using ObjCRuntime;
using System.Text.Json;
using UIKit;

namespace GwsBusinessSuite.App;

[Register("AppDelegate")]
public class AppDelegate : MauiUIApplicationDelegate
{
	protected override MauiApp CreateMauiApp() => MauiProgram.CreateMauiApp();

	// SIGTERM (what install-gws-mac.sh --relaunch sends before reinstalling) quits the app the normal
	// way instead of killing it mid-write. A signal, not an Apple event, so the updater helper needs
	// no permission to control this app.
	// (PosixSignalRegistration isn't supported on Mac Catalyst, so: ignore the default action and
	// watch for the signal with a GCD source on the main queue.)
	private const int SigTerm = 15;
	private static DispatchSource.SignalMonitor? _quitOnTerm;

	[DllImport("libc", EntryPoint = "signal")]
	private static extern IntPtr SetSignalHandler(int signal, IntPtr handler);

	public override bool FinishedLaunching(UIApplication application, NSDictionary? launchOptions)
	{
		if (_quitOnTerm is null)
		{
			SetSignalHandler(SigTerm, new IntPtr(1)); // SIG_IGN
			_quitOnTerm = new DispatchSource.SignalMonitor(SigTerm, DispatchQueue.MainQueue);
			_quitOnTerm.SetEventHandler(() => Microsoft.Maui.Controls.Application.Current?.Quit());
			_quitOnTerm.Resume();
		}
		if (App.StandaloneKind is null)
		{
			_ = CheckForUpdatesOnLaunchAsync();
		}
		return base.FinishedLaunching(application, launchOptions);
	}

	// "GWS Business Suite > Check for Updates..." in the Mac menu bar.
	public override void BuildMenu(IUIMenuBuilder builder)
	{
		base.BuildMenu(builder);
		if (builder.System != UIMenuSystem.MainSystem) return;
		// Multiple scenes (for the Sentinel window) make UIKit add File > New Window (Cmd+N), which
		// opened a second main window. "Open Sentinel in New Window" is the one way in (19-11-26).
		builder.RemoveMenu((OperatingSystem.IsMacCatalystVersionAtLeast(26)
			? UIMenuIdentifier.NewItem
#pragma warning disable CA1422 // Before macOS 26 the item is NewScene; the branch above takes the new name.
			: UIMenuIdentifier.NewScene).GetConstant()!);
#pragma warning restore CA1422
		var checkForUpdates = UICommand.Create("Check for Updates…", null, new Selector("gwsCheckForUpdates:"), null);
		var deviceLogin = UICommand.Create("Configure Mac Access…", null, new Selector("gwsConfigureDeviceLogin:"), null);
		var openSentinelWindow = UICommand.Create("Open Sentinel in New Window", null, new Selector("gwsOpenSentinelWindow:"), null);
		var openKanbanWindow = UICommand.Create("Open Kanban in New Window", null, new Selector("gwsOpenKanbanWindow:"), null);
		var openOverwatchWindow = UICommand.Create("Open Overwatch in New Window", null, new Selector("gwsOpenOverwatchWindow:"), null);
		var openNewsWindow = UICommand.Create("Open World News in New Window", null, new Selector("gwsOpenNewsWindow:"), null);
		var openThreatIntelWindow = UICommand.Create("Open Threat Intelligence in New Window", null, new Selector("gwsOpenThreatIntelWindow:"), null);
		var openApps = UIMenu.Create("Open Apps", null, UIMenuIdentifier.None, default,
			[
				UICommand.Create("Sentinel", null, new Selector("gwsLaunchSentinel:"), null),
				UICommand.Create("Kanban", null, new Selector("gwsLaunchKanban:"), null),
				UICommand.Create("Overwatch", null, new Selector("gwsLaunchOverwatch:"), null),
				UICommand.Create("World News", null, new Selector("gwsLaunchNews:"), null),
				UICommand.Create("Threat Intelligence", null, new Selector("gwsLaunchThreatIntel:"), null)
			]);
		// PWA phase 4 (07-11-26): this Mac is SentinelGPT's model for your phone and tablet.
		var openAtLogin = UICommand.Create("Open at Login…", null, new Selector("gwsOpenAtLogin:"), null);
		var reload = UICommand.Create("Reload", null, new Selector("gwsReloadWorkspace:"), null);
		var signOut = UICommand.Create("Sign Out", null, new Selector("gwsSignOutWorkspace:"), null);
		builder.InsertSiblingMenuAfter(
			UIMenu.Create(string.Empty, null, UIMenuIdentifier.None, UIMenuOptions.DisplayInline,
				App.StandaloneKind is null
					? [checkForUpdates, deviceLogin, openApps, openSentinelWindow, openKanbanWindow, openOverwatchWindow, openNewsWindow, openThreatIntelWindow, openAtLogin]
					: [checkForUpdates, deviceLogin, reload, signOut]),
			UIMenuIdentifier.About.GetConstant()!);

		// The standard Mac commands for the web workspace (12-11-26): Settings..., Back, Forward and
		// Find, with their usual keys. Find replaces the system Find group so Cmd+F has one owner.
		// The standalone Reload menu item has no shortcut: World News uses Cmd+R itself.
		var settings = UIKeyCommand.Create(new NSString("Settings…"), null, new Selector("gwsSettings:"), ",", UIKeyModifierFlags.Command, null);
		builder.InsertSiblingMenuAfter(
			UIMenu.Create(string.Empty, null, UIMenuIdentifier.None, UIMenuOptions.DisplayInline, [settings]),
			UIMenuIdentifier.About.GetConstant()!);
		var back = UIKeyCommand.Create(new NSString("Back"), null, new Selector("gwsBack:"), "[", UIKeyModifierFlags.Command, null);
		var forward = UIKeyCommand.Create(new NSString("Forward"), null, new Selector("gwsForward:"), "]", UIKeyModifierFlags.Command, null);
		builder.InsertChildMenuAtStart(
			UIMenu.Create(string.Empty, null, UIMenuIdentifier.None, UIMenuOptions.DisplayInline, [back, forward]),
			UIMenuIdentifier.View.GetConstant()!);
		// View > Toggle Sidebar and Search (18-11-26), the toolbar's two buttons. Neither takes a key:
		// macOS 12+ ignores a second command on Ctrl+Cmd+S, and the page already owns Cmd+K, which
		// a menu key would take first.
		var toggleSidebar = UICommand.Create("Toggle Sidebar", null, new Selector("gwsToggleSidebar:"), null);
		var search = UICommand.Create("Search…", null, new Selector("gwsSearch:"), null);
		if (App.StandaloneKind is null)
			builder.InsertChildMenuAtStart(
				UIMenu.Create(string.Empty, null, UIMenuIdentifier.None, UIMenuOptions.DisplayInline, [toggleSidebar, search]),
				UIMenuIdentifier.View.GetConstant()!);
		if (App.StandaloneKind is null)
		{
			var notes = UICommand.Create("Notes", null, new Selector("gwsOpenNotes:"), null);
			var capture = UICommand.Create("Capture", null, new Selector("gwsOpenCapture:"), null);
			var offline = UICommand.Create("Offline", null, new Selector("gwsOpenOffline:"), null);
			builder.InsertChildMenuAtStart(
				UIMenu.Create(string.Empty, null, UIMenuIdentifier.None, UIMenuOptions.DisplayInline, [notes, capture, offline]),
				UIMenuIdentifier.View.GetConstant()!);
		}
		var find = UIKeyCommand.Create(new NSString("Find…"), null, new Selector("gwsFind:"), "f", UIKeyModifierFlags.Command, null);
		builder.ReplaceMenu(UIMenuIdentifier.Find.GetConstant()!,
			UIMenu.Create(string.Empty, null, UIMenuIdentifier.None, UIMenuOptions.DisplayInline, [find]));
	}

	[Export("gwsLaunchSentinel:")]
	public void LaunchSentinel(NSObject sender) => LaunchWorkspace(MacWorkspaceKind.Sentinel);

	[Export("gwsLaunchKanban:")]
	public void LaunchKanban(NSObject sender) => LaunchWorkspace(MacWorkspaceKind.Kanban);

	[Export("gwsLaunchOverwatch:")]
	public void LaunchOverwatch(NSObject sender) => LaunchWorkspace(MacWorkspaceKind.Overwatch);

	[Export("gwsLaunchNews:")]
	public void LaunchNews(NSObject sender) => LaunchWorkspace(MacWorkspaceKind.WorldNews);

	[Export("gwsLaunchThreatIntel:")]
	public void LaunchThreatIntel(NSObject sender) => LaunchWorkspace(MacWorkspaceKind.ThreatIntel);

	private static void LaunchWorkspace(MacWorkspaceKind kind) => MainThread.BeginInvokeOnMainThread(async () =>
	{
		if (App.StandaloneKind is not null) return;
		using var url = new NSUrl(MacWorkspaceNavigation.LaunchScheme(kind) + "://open");
		if (await UIApplication.SharedApplication.OpenUrlAsync(url, new UIApplicationOpenUrlOptions())) return;
		var page = Microsoft.Maui.Controls.Application.Current?.Windows.FirstOrDefault()?.Page;
		if (page is not null)
			await page.DisplayAlertAsync("App not available",
				$"GWS {MacWorkspaceNavigation.Title(kind)} could not be opened. Run the Mac installer to install or update the independent apps.", "OK");
	});

	[Export("gwsReloadWorkspace:")]
	public void ReloadWorkspace(NSObject sender) => MainThread.BeginInvokeOnMainThread(() => WorkspacePage?.ReloadCurrentWorkspace());

	[Export("gwsSignOutWorkspace:")]
	public void SignOutWorkspace(NSObject sender) => MainThread.BeginInvokeOnMainThread(() => WorkspacePage?.SignOutWorkspace());

	private static MainPage? WorkspacePage =>
		MacToolbarActions.ActiveSentinelWindow
		?? (App.StandaloneKind is null ? null : Microsoft.Maui.Controls.Application.Current?.Windows
			.Select(window => window.Page).OfType<MainPage>().FirstOrDefault());

	[Export("gwsSettings:")]
	public void OpenSettings(NSObject sender) => MainThread.BeginInvokeOnMainThread(async () =>
	{
		var page = CurrentSettingsPage;
		if (page is null) return;
		const string github = "Check GitHub for Updates…";
		const string portal = "Portal Settings";
		const string source = "Update from Local Checkout…";
		var standalone = App.StandaloneKind is not null;
		var choice = await page.DisplayActionSheetAsync("Settings", "Cancel", null,
			standalone ? [github] : [github, portal, source]);
		if (choice == github) await CheckForUpdatesAsync();
		else if (choice == source) await OpenLocalUpdaterAsync(page);
		else if (choice == portal) OpenPortalSettings();
	});

	private static void OpenPortalSettings()
	{
		if (MacToolbarActions.ActiveSentinelWindow is { IsSentinelWindow: true })
		{
			_ = Launcher.Default.OpenAsync(new Uri($"{AppEndpoints.BaseUrl}/admin/settings"));
			return;
		}
		RunInWorkspace("(window.Blazor && Blazor.navigateTo) ? Blazor.navigateTo('/admin/settings') : location.assign('/admin/settings')");
	}

	[Export("gwsOpenSentinelWindow:")]
	public void OpenSentinelWindow(NSObject sender) => MainThread.BeginInvokeOnMainThread(() =>
	{
		if (Microsoft.Maui.Controls.Application.Current is App app) app.OpenSentinelWindow();
	});

	[Export("gwsOpenKanbanWindow:")]
	public void OpenKanbanWindow(NSObject sender) => OpenWorkspaceWindow(MacWorkspaceKind.Kanban);

	[Export("gwsOpenOverwatchWindow:")]
	public void OpenOverwatchWindow(NSObject sender) => OpenWorkspaceWindow(MacWorkspaceKind.Overwatch);

	[Export("gwsOpenNewsWindow:")]
	public void OpenNewsWindow(NSObject sender) => OpenWorkspaceWindow(MacWorkspaceKind.WorldNews);

	[Export("gwsOpenThreatIntelWindow:")]
	public void OpenThreatIntelWindow(NSObject sender) => OpenWorkspaceWindow(MacWorkspaceKind.ThreatIntel);

	private static void OpenWorkspaceWindow(MacWorkspaceKind kind) => MainThread.BeginInvokeOnMainThread(() =>
	{
		if (Microsoft.Maui.Controls.Application.Current is App app) app.OpenWorkspaceWindow(kind);
	});

	[Export("gwsBack:")]
	public void GoBack(NSObject sender) => RunInWorkspace("history.back()");

	[Export("gwsForward:")]
	public void GoForward(NSObject sender) => RunInWorkspace("history.forward()");

	// app.js listens for both (18-11-26).
	internal const string ToggleSidebarScript = "window.dispatchEvent(new CustomEvent('gws-toggle-sidebar'))";
	internal const string OpenSearchScript = "window.dispatchEvent(new CustomEvent('gws-open-search'))";

	[Export("gwsToggleSidebar:")]
	public void ToggleWorkspaceSidebar(NSObject sender) => RunInWorkspace(ToggleSidebarScript);

	[Export("gwsSearch:")]
	public void SearchWorkspace(NSObject sender) => RunInWorkspace(OpenSearchScript);

	[Export("gwsOpenNotes:")]
	public void OpenNotes(NSObject sender) => MacToolbarActions.SelectTab?.Invoke("VoiceNotesPage");

	[Export("gwsOpenCapture:")]
	public void OpenCapture(NSObject sender) => MacToolbarActions.SelectTab?.Invoke("CapturePage");

	[Export("gwsOpenOffline:")]
	public void OpenOffline(NSObject sender) => MacToolbarActions.SelectTab?.Invoke("OfflinePage");

	// The page's own search where it has one (World News, lists), else the app's command palette
	// (app.js listens for gws-find).
	[Export("gwsFind:")]
	public void FindInWorkspace(NSObject sender)
	{
		if (WorkspacePage is { IsSentinelWindow: true } sentinel)
		{
			sentinel.EvaluateWorkspaceScript("document.querySelector('.sentinel-global-search')?.click()");
			return;
		}
		RunInWorkspace("window.dispatchEvent(new CustomEvent('gws-find'))");
	}

	// Switches to the Workspace tab if another is showing; its page sets EvaluateScript as it appears.
	// Also the toolbar's Sidebar and Search buttons (MacWindowToolbar).
	internal static void RunInWorkspace(string script) => MainThread.BeginInvokeOnMainThread(async () =>
	{
		if (WorkspacePage is { } workspace)
		{
			workspace.EvaluateWorkspaceScript(script);
			return;
		}
		if (MacToolbarActions.EvaluateScript is null)
		{
			MacToolbarActions.SelectTab?.Invoke("MainPage");
			for (var attempt = 0; attempt < 10 && MacToolbarActions.EvaluateScript is null; attempt++) await Task.Delay(50);
		}
		MacToolbarActions.EvaluateScript?.Invoke(script);
	});

	// Says why (your phone's SentinelGPT runs here), then opens Login Items to add the app.
	[Export("gwsOpenAtLogin:")]
	public void OpenAtLogin(NSObject sender) => MainThread.BeginInvokeOnMainThread(async () =>
	{
		var page = Microsoft.Maui.Controls.Application.Current?.Windows.FirstOrDefault()?.Page;
		if (page is not null && !await page.DisplayAlertAsync("Open at Login", MacAiServer.LoginItemsHelp, "Open Login Items", "Not Now")) return;
		if (!await MacAiServer.OpenLoginItemsSettingsAsync() && page is not null)
			await page.DisplayAlertAsync("Open at Login", "Open System Settings → General → Login Items yourself, then add GWS Business Suite under \"Open at Login\".", "OK");
	});

	[Export("gwsConfigureDeviceLogin:")]
	public void ConfigureDeviceLogin(NSObject sender) => MainThread.BeginInvokeOnMainThread(async () =>
	{
		if (WorkspacePage is { } workspace)
		{
			workspace.ConfigureDeviceLogin();
			return;
		}
		if (MacToolbarActions.ConfigureDeviceLogin is null)
		{
			MacToolbarActions.SelectTab?.Invoke("MainPage");
			for (var attempt = 0; attempt < 10 && MacToolbarActions.ConfigureDeviceLogin is null; attempt++) await Task.Delay(50);
		}
		MacToolbarActions.ConfigureDeviceLogin?.Invoke();
	});

	[Export("gwsCheckForUpdates:")]
	public void CheckForUpdates(NSObject sender) => MainThread.BeginInvokeOnMainThread(async () => await CheckForUpdatesAsync(interactive: true));

	private static Page? CurrentSettingsPage => (Page?)WorkspacePage
		?? Microsoft.Maui.Controls.Application.Current?.Windows.FirstOrDefault()?.Page;
	private static readonly HttpClient ReleaseClient = new() { Timeout = TimeSpan.FromSeconds(15) };
	private static bool _checkingRelease;
	private static int _launchUpdateCheckStarted;
	private static Version? _promptedReleaseVersion;

	private static async Task CheckForUpdatesOnLaunchAsync()
	{
		if (Interlocked.Exchange(ref _launchUpdateCheckStarted, 1) != 0) return;
		await Task.Delay(TimeSpan.FromSeconds(5));
		await MainThread.InvokeOnMainThreadAsync(() => CheckForUpdatesAsync(interactive: false));
	}

	private static async Task CheckForUpdatesAsync(bool interactive = true)
	{
		var page = CurrentSettingsPage;
		if (page is null || _checkingRelease) return;
		_checkingRelease = true;
		try
		{
			using var request = new HttpRequestMessage(HttpMethod.Get, MacReleaseCatalog.Feed);
			request.Headers.UserAgent.ParseAdd("GWSBusinessSuite-Mac");
			request.Headers.Accept.ParseAdd("application/vnd.github+json");
			using var response = await ReleaseClient.SendAsync(request);
			response.EnsureSuccessStatusCode();
			using var releases = await JsonDocument.ParseAsync(await response.Content.ReadAsStreamAsync());
			var release = MacReleaseCatalog.Latest(releases.RootElement);
			if (release is null)
			{
				if (interactive)
					await page.DisplayAlertAsync("Check for Updates", "There is no published Mac installer on GitHub yet.", "OK");
				return;
			}
			var installed = AppInfo.Current.Version;
			if (!MacReleaseCatalog.IsNewer(release.Version, installed))
			{
				if (interactive)
					await page.DisplayAlertAsync("Check for Updates", $"Version {installed} is up to date.", "OK");
				return;
			}
			if (!interactive && _promptedReleaseVersion == release.Version) return;
			_promptedReleaseVersion = release.Version;

			var targetUrl = release.DownloadUrl ?? release.Page;
			var assetLabel = release.AssetName ?? "the installer";
			if (await page.DisplayAlertAsync("Mac update available",
					$"Version {release.Version} is available (currently {installed}). Download {assetLabel}, then quit the GWS apps before running it.",
					"Download Installer", "Later"))
				await Launcher.Default.OpenAsync(targetUrl);
		}
		catch (Exception ex) when (ex is HttpRequestException or TaskCanceledException or JsonException
			or InvalidOperationException or KeyNotFoundException)
		{
			if (interactive)
				await page.DisplayAlertAsync("Check for Updates", "GitHub’s Mac release information couldn’t be loaded. Try again in a moment.", "OK");
		}
		finally
		{
			_checkingRelease = false;
		}
	}

	private static async Task OpenLocalUpdaterAsync(Page page)
	{
		using var url = new NSUrl("gws-update://check");
		var opened = await UIApplication.SharedApplication.OpenUrlAsync(url, new UIApplicationOpenUrlOptions());
		if (opened) return;
		await page.DisplayAlertAsync("Check for Updates",
			"The updater isn't installed on this Mac yet. Run ./scripts/install-gws-mac.sh once from the source folder (or `open gws`) and it's set up from then on.",
			"OK");
	}
}
