using Foundation;
using Microsoft.Maui.Platform;
using UIKit;

namespace GwsBusinessSuite.App;

[Register("SceneDelegate")]
public class SceneDelegate : MauiUISceneDelegate
{
    public override void WillConnect(UIScene scene, UISceneSession session, UISceneConnectionOptions connectionOptions)
    {
        base.WillConnect(scene, session, connectionOptions);
        if (scene is UIWindowScene windowScene
            && Window?.GetWindow() is Microsoft.Maui.Controls.Window { Page: AppShell })
        {
            MacWindowToolbar.Attach(windowScene);
#if DEBUG
            DebugWindowFrame.Apply(windowScene);
#endif
        }
        // Finder and Dock launches may supply no URL contexts.
        if (connectionOptions?.UrlContexts is { } contexts)
            foreach (var context in contexts)
                _ = HandleLaunchLink(context.Url);
    }

    // Opening a workspace URL activates that bundle. Only the suite handles SentinelGPT links.
    internal static bool HandleLaunchLink(NSUrl? url)
    {
        if (!Uri.TryCreate(url?.AbsoluteString, UriKind.Absolute, out var link)) return false;
        if (App.StandaloneKind is { } standalone)
        {
            if (link.Scheme != MacWorkspaceNavigation.LaunchScheme(standalone) || link.Host != "open") return false;
            // ?path= from another workspace app: one of this workspace's own pages, or nothing.
            if (MacWorkspaceNavigation.LaunchPath(standalone, link) is { } path) MainPage.OpenLaunchPath(path);
            return true;
        }
        if (GwsBusinessSuite.SentinelAgentKit.SentinelLink.Read(link) is not { } question) return false;
        SentinelLaunch.Ask(question);
        return true;
    }

    public override void OnActivated(UIScene scene)
    {
        base.OnActivated(scene);
        MacToolbarActions.ActiveSentinelWindow = Window?.GetWindow() is Microsoft.Maui.Controls.Window
            { Page: MainPage { IsWorkspaceWindow: true } page } ? page : null;
    }

    public override void OnResignActivation(UIScene scene)
    {
        if (Window?.GetWindow() is Microsoft.Maui.Controls.Window { Page: MainPage page }
            && ReferenceEquals(MacToolbarActions.ActiveSentinelWindow, page))
            MacToolbarActions.ActiveSentinelWindow = null;
        base.OnResignActivation(scene);
    }

    public override void DidDisconnect(UIScene scene)
    {
        if (Window?.GetWindow() is Microsoft.Maui.Controls.Window { Page: MainPage page }
            && ReferenceEquals(MacToolbarActions.ActiveSentinelWindow, page))
            MacToolbarActions.ActiveSentinelWindow = null;
        base.DidDisconnect(scene);
    }
}
