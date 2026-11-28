#if MACCATALYST && DEBUG
using CoreGraphics;
using UIKit;

namespace GwsBusinessSuite.App;

// Debug builds only: GWS_WINDOW_FRAME="width,height" opens the main window at that size, so the
// native chrome can be checked at narrow and wide sizes without driving the window by hand
// (28-11-26 responsive pass; System Events needs accessibility access the terminal doesn't have).
internal static class DebugWindowFrame
{
    public static void Apply(UIWindowScene scene)
    {
        var value = Environment.GetEnvironmentVariable("GWS_WINDOW_FRAME");
        if (string.IsNullOrWhiteSpace(value)) return;
        var parts = value.Split(',', StringSplitOptions.TrimEntries);
        if (parts.Length != 2 || !double.TryParse(parts[0], System.Globalization.CultureInfo.InvariantCulture, out var width)
            || !double.TryParse(parts[1], System.Globalization.CultureInfo.InvariantCulture, out var height)) return;
        Console.WriteLine($"GWS_WINDOW_FRAME: asking for {width}x{height}");
        // After the window is up: a request made while the scene connects is replaced by the
        // restored window frame.
        Foundation.NSTimer.CreateScheduledTimer(2, _ => Resize(scene, width, height));
    }

    private static void Resize(UIWindowScene scene, double width, double height)
    {
        if (scene.SizeRestrictions is { } restrictions)
        {
            restrictions.MinimumSize = new CGSize(Math.Min(restrictions.MinimumSize.Width, width), Math.Min(restrictions.MinimumSize.Height, height));
            restrictions.MaximumSize = new CGSize(Math.Max(restrictions.MaximumSize.Width, width), Math.Max(restrictions.MaximumSize.Height, height));
        }
        scene.RequestGeometryUpdate(new UIWindowSceneGeometryPreferencesMac(new CGRect(40, 40, width, height)), error =>
            Console.WriteLine($"GWS_WINDOW_FRAME: {error.LocalizedDescription}"));
    }
}
#endif
