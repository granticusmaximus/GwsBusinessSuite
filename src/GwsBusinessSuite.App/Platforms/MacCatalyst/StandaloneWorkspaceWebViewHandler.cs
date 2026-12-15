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
        configuration.ApplicationNameForUserAgent = App.StandaloneKind is { } kind
            ? StandaloneWorkspaceRoutes.UserAgentPrefix + MacWorkspaceNavigation.Key(kind)
            : "GWSBusinessSuite-Mac";
        return new MauiWKWebView(CGRect.Empty, this, configuration);
    }
}
