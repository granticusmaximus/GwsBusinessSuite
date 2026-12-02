#if IOS || MACCATALYST
using Foundation;
using Microsoft.Maui.ApplicationModel.DataTransfer;
using Microsoft.Maui.Handlers;
using Microsoft.Maui.Platform;
using Microsoft.Maui.Storage;
using WebKit;

namespace GwsBusinessSuite.App;

internal sealed class TrustedDownloadNavigationDelegate(IWebViewHandler handler)
    : MauiWebViewNavigationDelegate(handler)
{
    // Apple's download policy has the native value 2. The current .NET Apple bindings expose
    // WKDownload but omit the Download enum members, so keep the platform value in one place.
    private const WKNavigationActionPolicy ActionDownloadPolicy = (WKNavigationActionPolicy)2;
    private const WKNavigationResponsePolicy ResponseDownloadPolicy = (WKNavigationResponsePolicy)2;
    private readonly TrustedAppleDownloadDelegate _downloadDelegate = new();
#if MACCATALYST
    public WeakReference<MainPage>? WorkspacePage { get; set; }
#endif

    public override void DecidePolicy(
        WKWebView webView,
        WKNavigationAction navigationAction,
        Action<WKNavigationActionPolicy> decisionHandler)
    {
        if (navigationAction.ShouldPerformDownload)
        {
            decisionHandler(CanDownload(navigationAction.Request.Url)
                ? ActionDownloadPolicy
                : WKNavigationActionPolicy.Cancel);
            return;
        }

        // MauiWebViewNavigationDelegate.DecidePolicy (the base we fall through to below) raises
        // MAUI's cross-platform Navigating event for every navigation action, main frame or not -
        // it only special-cases TargetFrame == null (target="_blank"). But the matching Navigated
        // event is driven by webView:didFinishNavigation:, which WKWebView only ever calls for the
        // top-level frame; a subframe's own load never produces a WKNavigation/didFinishNavigation
        // of its own. The page editor's live-preview iframe (a real, same-origin /cms/{slug}/{path}
        // page, reloaded independently of its parent - see its cache-busting _t= query param) is
        // exactly this case: MainPage's OnWorkspaceNavigating/StartNavigationTimeout would arm a
        // watchdog for that reload that can never be cleared, guaranteeing a false "taking too
        // long to load" exactly 20s later even though the iframe loaded fine. Letting a subframe
        // navigation through without ever raising MAUI's Navigating event keeps that watchdog
        // scoped to genuine top-level navigations, which is the only kind it can ever resolve.
        if (navigationAction.TargetFrame is { MainFrame: false })
        {
#if MACCATALYST
            if (IsBlockedStandaloneFrame(navigationAction.Request.Url))
            {
                decisionHandler(WKNavigationActionPolicy.Cancel);
                return;
            }
#endif
            decisionHandler(WKNavigationActionPolicy.Allow);
            return;
        }

        base.DecidePolicy(webView, navigationAction, decisionHandler);
    }

    [Export("webView:decidePolicyForNavigationResponse:decisionHandler:")]
    public void DecidePolicy(
        WKWebView webView,
        WKNavigationResponse navigationResponse,
        Action<WKNavigationResponsePolicy> decisionHandler)
    {
#if MACCATALYST
        if (App.StandaloneKind is { } kind)
        {
            var response = navigationResponse.Response;
            if (!navigationResponse.IsForMainFrame)
            {
                decisionHandler(IsBlockedStandaloneFrame(response.Url) || !navigationResponse.CanShowMimeType
                    ? WKNavigationResponsePolicy.Cancel : WKNavigationResponsePolicy.Allow);
                return;
            }

            // Check the final URL before WebKit displays it, including server-side redirects.
            if (!Uri.TryCreate(response.Url?.AbsoluteString, UriKind.Absolute, out var uri))
            {
                decisionHandler(WKNavigationResponsePolicy.Cancel);
                return;
            }

            var destination = MacWorkspaceNavigation.ClassifyStandalone(AppEndpoints.BaseUrl, kind, uri);
            if (destination != StandaloneNavigationDestination.Allow)
            {
                decisionHandler(WKNavigationResponsePolicy.Cancel);
                if (WorkspacePage?.TryGetTarget(out var workspace) == true)
                    workspace.HandleStandaloneDestination(destination, uri);
                return;
            }

            // PDF is displayable, but a workspace report with attachment disposition should
            // still use the app's Downloads flow, even when the link has no download attribute.
            var attachment = response is NSHttpUrlResponse http
                && System.Net.Http.Headers.ContentDispositionHeaderValue.TryParse(
                    http.GetHttpHeaderValue("Content-Disposition"), out var disposition)
                && disposition.DispositionType.Equals("attachment", StringComparison.OrdinalIgnoreCase);
            if (attachment || !navigationResponse.CanShowMimeType)
            {
                decisionHandler(CanDownload(response.Url) ? ResponseDownloadPolicy : WKNavigationResponsePolicy.Cancel);
                if (WorkspacePage?.TryGetTarget(out var workspace) == true)
                    workspace.ClearStandaloneNavigationProgress();
                return;
            }
        }
#endif
        if (!navigationResponse.CanShowMimeType)
        {
            decisionHandler(CanDownload(navigationResponse.Response.Url)
                ? ResponseDownloadPolicy
                : WKNavigationResponsePolicy.Cancel);
            return;
        }

        decisionHandler(WKNavigationResponsePolicy.Allow);
    }

    [Export("webView:navigationAction:didBecomeDownload:")]
    public void NavigationActionDidBecomeDownload(
        WKWebView webView,
        WKNavigationAction navigationAction,
        WKDownload download) => download.WeakDelegate = _downloadDelegate;

    [Export("webView:navigationResponse:didBecomeDownload:")]
    public void NavigationResponseDidBecomeDownload(
        WKWebView webView,
        WKNavigationResponse navigationResponse,
        WKDownload download) => download.WeakDelegate = _downloadDelegate;

#if MACCATALYST
    // WebKit reports an interrupted load when the app rejects a navigation or turns a response
    // into a download. Neither should cover the current workspace with the network error screen.
    public override void DidFailProvisionalNavigation(WKWebView webView, WKNavigation navigation, NSError error)
    {
        if (App.StandaloneKind is not null && IsCancelled(error)) return;
        base.DidFailProvisionalNavigation(webView, navigation, error);
    }

    public override void DidFailNavigation(WKWebView webView, WKNavigation navigation, NSError error)
    {
        if (App.StandaloneKind is not null && IsCancelled(error)) return;
        base.DidFailNavigation(webView, navigation, error);
    }

    private static bool IsCancelled(NSError error) =>
        (error.Domain == "NSURLErrorDomain" && error.Code == -999)
        || (error.Domain == "WebKitErrorDomain" && error.Code == 102);

    private static bool IsBlockedStandaloneFrame(NSUrl? url) =>
        App.StandaloneKind is { } kind
        && Uri.TryCreate(url?.AbsoluteString, UriKind.Absolute, out var uri)
        && MacWorkspaceNavigation.IsSameOrigin(AppEndpoints.BaseUrl, uri)
        && MacWorkspaceNavigation.ClassifyStandalone(AppEndpoints.BaseUrl, kind, uri) != StandaloneNavigationDestination.Allow;
#endif

    private static bool CanDownload(NSUrl? url)
    {
        if (!Uri.TryCreate(url?.AbsoluteString, UriKind.Absolute, out var uri)) return false;
#if MACCATALYST
        if (App.StandaloneKind is { } kind)
            return MacWorkspaceNavigation.CanDownload(AppEndpoints.BaseUrl, kind, uri);
#endif
        return AppEndpoints.IsTrusted(uri);
    }
}

// Where a download goes. On the Mac it's saved to Downloads and opened in its app (a PDF in
// Preview), as Safari does; before 06-11-26 every download went to the share sheet, which reads as
// "send this to someone". On iOS, or if Downloads can't be written (an app build without the
// entitlement), it's still handed to the share sheet, whose "Save to Files" is the iOS way.
internal sealed class TrustedAppleDownloadDelegate : WKDownloadDelegate
{
    private readonly Dictionary<WKDownload, string> _destinationPaths = [];

    public override void DecideDestination(
        WKDownload download,
        NSUrlResponse response,
        string suggestedFilename,
        Action<NSUrl> completionHandler)
    {
        var fileName = SanitizeFileName(suggestedFilename);
        var destinationPath = CreateUniquePath(DownloadsFolder() ?? FileSystem.Current.CacheDirectory, fileName);
        _destinationPaths[download] = destinationPath;
        completionHandler(NSUrl.FromFilename(destinationPath));
    }

    public override void DidFinish(WKDownload download)
    {
        if (!_destinationPaths.Remove(download, out var completedPath) || !File.Exists(completedPath))
        {
            return;
        }

        _ = MainThread.InvokeOnMainThreadAsync(() => ShowAsync(completedPath));
    }

    private static async Task ShowAsync(string path)
    {
#if MACCATALYST
        if (DownloadsPath() is { } downloads && path.StartsWith(downloads, StringComparison.Ordinal)
            && await UIKit.UIApplication.SharedApplication.OpenUrlAsync(NSUrl.FromFilename(path), new UIKit.UIApplicationOpenUrlOptions()))
        {
            return;
        }
#endif
        await Share.Default.RequestAsync(new ShareFileRequest("Save or share GWS download", new ShareFile(path)));
    }

    private static string? DownloadsPath() =>
#if MACCATALYST
        NSFileManager.DefaultManager.GetUrls(NSSearchPathDirectory.DownloadsDirectory, NSSearchPathDomain.User).FirstOrDefault()?.Path is { Length: > 0 } path
            ? path
            : null;
#else
        null;
#endif

    // The user's Downloads folder when this app may write there (the sandbox's Downloads
    // entitlement), else null.
    private static string? DownloadsFolder()
    {
#if MACCATALYST
        try
        {
            if (DownloadsPath() is not { } folder) return null;
            Directory.CreateDirectory(folder);
            var probe = Path.Combine(folder, $".gws-write-check-{Guid.NewGuid():N}");
            File.WriteAllBytes(probe, []);
            File.Delete(probe);
            return folder;
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            return null;
        }
#else
        return null;
#endif
    }

    public override void DidFail(WKDownload download, NSError error, NSData? resumeData)
    {
        if (_destinationPaths.Remove(download, out var destinationPath) && File.Exists(destinationPath))
        {
            File.Delete(destinationPath);
        }
    }

    private static string SanitizeFileName(string suggestedFilename)
    {
        var fileName = Path.GetFileName(suggestedFilename);
        return string.IsNullOrWhiteSpace(fileName)
            ? $"gws-download-{DateTimeOffset.UtcNow:yyyyMMddHHmmss}"
            : fileName;
    }

    private static string CreateUniquePath(string directory, string fileName)
    {
        var path = Path.Combine(directory, fileName);
        if (!File.Exists(path))
        {
            return path;
        }

        var stem = Path.GetFileNameWithoutExtension(fileName);
        var extension = Path.GetExtension(fileName);
        return Path.Combine(directory, $"{stem}-{Guid.NewGuid():N}{extension}");
    }
}
#endif
