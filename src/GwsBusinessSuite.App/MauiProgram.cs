using CommunityToolkit.Maui;
using GwsBusinessSuite.OllamaKit;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using Microsoft.Maui.LifecycleEvents;

namespace GwsBusinessSuite.App;

public static class MauiProgram
{
	public static MauiApp CreateMauiApp()
	{
#if MACCATALYST
		// Before any store below reads its file.
		LegacyContainerData.CopyMissingIntoAppData();
#endif
		var builder = MauiApp.CreateBuilder();
		builder
			.UseMauiApp<App>()
			.UseMauiCommunityToolkit()
			// ChatEditor needs its own platform view on UIKit to declare a Shift+Return key
			// command - see ChatEditorHandler. Scoped to this control so every other Editor in
			// the app keeps stock behaviour.
			.ConfigureMauiHandlers(handlers =>
			{
				handlers.AddHandler<ChatEditor, ChatEditorHandler>();
#if MACCATALYST
				// MAUI's own Mac picker crashes this Mac-idiom app; see MacMenuPickerHandler.
				handlers.AddHandler<Picker, MacMenuPickerHandler>();
				// Buttons filled edge to edge, without the Mac bezel; see FilledButton.
				handlers.AddHandler<FilledButton, FilledButtonHandler>();
				// 04-12-26 (Grant): every button, not only FilledButton, so a button's colour always
				// fills the whole button instead of showing as a box around the Mac bezel.
				handlers.AddHandler<Button, FilledButtonHandler>();
				if (App.StandaloneKind is not null)
					handlers.AddHandler<WebView, StandaloneWorkspaceWebViewHandler>();
#endif
			})
#if MACCATALYST
			// A gwssuite://sentinelgpt?ask= link while the app is running (30-11-26, the menu-bar app's
			// Ask SentinelGPT service); one that launches the app arrives in SceneDelegate.WillConnect.
			.ConfigureLifecycleEvents(events => events.AddiOS(ios => ios.SceneOpenUrl((_, urlContexts) =>
			{
				var handled = false;
				foreach (var context in urlContexts) handled |= SceneDelegate.HandleLaunchLink(context.Url);
				return handled;
			})))
#endif
			.ConfigureFonts(fonts =>
			{
				fonts.AddFont("OpenSans-Regular.ttf", "OpenSansRegular");
				fonts.AddFont("OpenSans-Semibold.ttf", "OpenSansSemibold");
			});

		// SentinelGPT (local): inference always stays on this Mac's own Ollama over loopback.
		// ConversationSessionStore/ApprovedMemoryStore/SecureApiKeyStore all write inside the
		// sandboxed app container (FileSystem.Current.AppDataDirectory), not an arbitrary path
		// the way the unsandboxed SentinelCLI console tool can. SecureApiKeyStore specifically
		// used Keychain-backed SecureStorage until 2026-08-25 - moved off it after confirming the
		// required keychain-access-groups entitlement needs real Apple provisioning this
		// ad-hoc-signed build doesn't have (it broke the app's ability to launch at all).
		builder.Services.AddSingleton(_ => new OllamaClient(
            new Uri("http://127.0.0.1:11434/")));
		builder.Services.AddSingleton(_ =>
			new ConversationSessionStore(Path.Combine(FileSystem.Current.AppDataDirectory, "sentinelgpt-sessions")));
		builder.Services.AddSingleton(_ =>
			new ApprovedMemoryStore(Path.Combine(FileSystem.Current.AppDataDirectory, "sentinelgpt-approved-memory.json")));
		builder.Services.AddSingleton(_ =>
			new SecureApiKeyStore(Path.Combine(FileSystem.Current.AppDataDirectory, "sentinelgpt-grounding-key.txt")));
		builder.Services.AddSingleton(_ =>
			new WorkspaceBookmarkStore(Path.Combine(FileSystem.Current.AppDataDirectory, "sentinelgpt-workspace-bookmark.dat")));
		builder.Services.AddSingleton<SentinelGroundingClient>();
		// Installs models over Ollama's HTTP API. The sandbox denies process execution, so this
		// is the only route by which the app can install a model itself instead of telling the
		// user to run sentinelcli in a Terminal.
		builder.Services.AddSingleton<GwsBusinessSuite.SentinelAgentKit.OllamaModelInstaller>();
		builder.Services.AddSingleton<NativeToolExecutor>();
		builder.Services.AddSingleton<SentinelVoiceService>();
		builder.Services.AddSingleton<DeepAnalysisAdvisor>();
		builder.Services.AddTransient<SentinelGptPage>();

		// MacCatalyst-only password sign-in for provisioned Macs (NativeAppAuthService). UseCookies: false
		// keeps this client sessionless: the web view signs itself in with a one-time address.
		builder.Services.AddSingleton(_ =>
			new DeviceSecretStore(Path.Combine(FileSystem.Current.AppDataDirectory, "sentinelgpt-device-secret.txt")));
		builder.Services.AddSingleton(_ => new HttpClient(new HttpClientHandler { UseCookies = false }));
		builder.Services.AddSingleton<NativeAppAuthService>();
		builder.Services.AddTransient<MainPage>();
		builder.Services.AddSingleton<NativeSessionClient>();
		builder.Services.AddSingleton<NativeOverwatchContractClient>();
		builder.Services.AddSingleton<CameraWatcher>();
		builder.Services.AddTransient<VoiceNotesPage>();
		builder.Services.AddTransient<CapturePage>();
		// Offline reading + Quick Note outbox (Sentinel item 12).
		builder.Services.AddSingleton(_ => new OfflineStore(Path.Combine(FileSystem.Current.AppDataDirectory, "offline")));
		builder.Services.AddSingleton(services => new QuickNoteOutbox(
			Path.Combine(FileSystem.Current.AppDataDirectory, "quick-note-outbox.json"), services.GetRequiredService<NativeSessionClient>()));
		builder.Services.AddSingleton<OfflineSyncService>();
		// World News summaries with this Mac's local model (gemma4), sent to the server.
		builder.Services.AddSingleton<WorldNewsSummaryRelay>();
		// World News headlines embedded with this Mac's embeddinggemma, so the droplet needn't.
		builder.Services.AddSingleton<WorldNewsEmbedRelay>();
		// SentinelGPT's agent: lets a browser on another computer think with this Mac's model.
		builder.Services.AddSingleton<SentinelAgentMacRelay>();
		builder.Services.AddSingleton(_ => new TouchIdKeyStore(Path.Combine(FileSystem.Current.AppDataDirectory, "touchid")));
		builder.Services.AddSingleton<TouchIdLockService>();
		builder.Services.AddTransient<OfflinePage>();

#if ANDROID
		Microsoft.Maui.Handlers.WebViewHandler.Mapper.AppendToMapping(
			"TrustedAndroidCapabilities",
			(handler, _) =>
			{
				handler.PlatformView.SetWebChromeClient(new TrustedMediaWebChromeClient(handler));
				handler.PlatformView.SetDownloadListener(new TrustedDownloadListener());
			});
#elif IOS || MACCATALYST
		Microsoft.Maui.Handlers.WebViewHandler.Mapper.AppendToMapping(
			"TrustedAppleDownloads",
			(handler, _) => handler.PlatformView.NavigationDelegate = new TrustedDownloadNavigationDelegate(handler));
		// This ad-hoc-signed local build has no entitlement to reach Apple's SafeBrowsing XPC
		// service - every navigation's beginSafeBrowsingCheck fails with "Connection invalid"
		// (confirmed via log stream against com.apple.Safari.SafeBrowsing). Rather than failing
		// open, this WebKit version leaves the navigation stuck with no Navigated/failure
		// callback at all, which is what produced the Sentinel page editor's indefinite "taking
		// too long to load" - the parent shell page loads fine, but the editor's embedded
		// same-origin iframe never gets past this check. FraudulentWebsiteWarningEnabled is the
		// public WKPreferences toggle for exactly this feature.
		Microsoft.Maui.Handlers.WebViewHandler.Mapper.AppendToMapping(
			"DisableFraudulentWebsiteWarning",
			(handler, _) => handler.PlatformView.Configuration.Preferences.FraudulentWebsiteWarningEnabled = false);
#if MACCATALYST
		Microsoft.Maui.Handlers.WebViewHandler.Mapper.AppendToMapping(
			"MacCatalystWebGlCompatibility",
			(handler, _) => MacWebViewCompatibility.Configure(handler.PlatformView));
		// Content Studio's local Ollama calls go through the app (see LocalOllamaBridge).
		Microsoft.Maui.Handlers.WebViewHandler.Mapper.AppendToMapping(
			"LocalOllamaBridge",
			(handler, _) => LocalOllamaBridge.Attach(handler.PlatformView));
#endif
#elif WINDOWS
		Microsoft.Maui.Handlers.WebViewHandler.Mapper.AppendToMapping(
			"TrustedWindowsDownloads",
			(handler, _) => TrustedWindowsDownloads.Configure(handler.PlatformView));
		// A Sentinel or Kanban shortcut's window tells the server which workspace it shows (14-12-26).
		Microsoft.Maui.Handlers.WebViewHandler.Mapper.AppendToMapping(
			"WindowsStandaloneWorkspace",
			(handler, _) => WindowsWorkspace.ConfigureWebView(handler.PlatformView));
#endif

		// Enter sends / Shift+Enter newlines in the SentinelGPT composer. Registered once here
		// because handler mappings are static and global, not per-page.
		SendOnEnterBehavior.Configure();

#if DEBUG
		builder.Logging.AddDebug();
#endif

		return builder.Build();
	}
}
