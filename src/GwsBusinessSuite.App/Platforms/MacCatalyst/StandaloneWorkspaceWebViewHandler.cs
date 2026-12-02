using CoreGraphics;
using GwsBusinessSuite.Application.NativeApp;
using Microsoft.Maui.Handlers;
using Microsoft.Maui.Platform;
using WebKit;

namespace GwsBusinessSuite.App;

internal sealed class StandaloneWorkspaceWebViewHandler : WebViewHandler
{
    protected override WKWebView CreatePlatformView()
    {
        var configuration = MauiWKWebView.CreateConfiguration();
        if (App.StandaloneKind is { } kind)
            configuration.ApplicationNameForUserAgent = StandaloneWorkspaceRoutes.UserAgentPrefix + MacWorkspaceNavigation.Key(kind);
        return new MauiWKWebView(CGRect.Empty, this, configuration);
    }
}
