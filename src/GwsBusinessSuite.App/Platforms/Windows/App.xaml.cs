using Microsoft.UI.Xaml;

// To learn more about WinUI, the WinUI project structure,
// and more about our project templates, see: http://aka.ms/winui-project-info.

namespace GwsBusinessSuite.App.WinUI;

/// <summary>
/// Provides application-specific behavior to supplement the default Application class.
/// </summary>
public partial class App : MauiWinUIApplication
{
	/// <summary>
	/// Initializes the singleton application object.  This is the first line of authored code
	/// executed, and as such is the logical equivalent of main() or WinMain().
	/// </summary>
	public App()
	{
		// Single-instance per workspace (15-12-26): if this workspace (or suite) is already open,
		// forward any gws-workspace-*:// launch path to it and exit before creating a 2nd window.
		if (global::GwsBusinessSuite.App.WindowsWorkspace.TryForwardToExistingInstance())
		{
			Environment.Exit(0);
			return;
		}
		// Sentinel and Kanban shortcuts start this program with --workspace; each groups on the
		// taskbar as its own app (WindowsWorkspace).
		global::GwsBusinessSuite.App.WindowsWorkspace.SetTaskbarIdentity();
		this.InitializeComponent();
	}

	protected override MauiApp CreateMauiApp() => MauiProgram.CreateMauiApp();
}

