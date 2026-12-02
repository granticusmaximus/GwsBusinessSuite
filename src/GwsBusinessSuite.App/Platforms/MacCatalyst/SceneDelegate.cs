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
                _ = OpenSentinelLink(context.Url);
    }

    // A gwssuite:// link: here at launch, and from MauiProgram's SceneOpenUrl while running.
    internal static bool OpenSentinelLink(NSUrl? url)
    {
        if (url?.AbsoluteString is not { } text || !Uri.TryCreate(text, UriKind.Absolute, out var link)
            || GwsBusinessSuite.SentinelAgentKit.SentinelLink.Read(link) is not { } question) return false;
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
