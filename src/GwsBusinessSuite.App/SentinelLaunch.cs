namespace GwsBusinessSuite.App;

// A question handed to SentinelGPT from outside the app (30-11-26): a gwssuite://sentinelgpt?ask= link
// from the menu-bar app's Services. It switches to the SentinelGPT tab and fills the box; the tab takes
// it when it's on screen (Take), so a link that launches the app still lands once the tab is built.
public static class SentinelLaunch
{
    private static string? _pending;

    public static event Action? Requested;

    public static void Ask(string text)
    {
        _pending = text;
        MainThread.BeginInvokeOnMainThread(() =>
        {
#if MACCATALYST
            MacToolbarActions.SelectTab?.Invoke(nameof(SentinelGptPage));
#endif
            Requested?.Invoke();
        });
    }

    // The waiting question, once.
    public static string? Take() => Interlocked.Exchange(ref _pending, null);
}
