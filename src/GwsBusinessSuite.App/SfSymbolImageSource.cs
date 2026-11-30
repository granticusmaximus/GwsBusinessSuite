using System.Collections.Concurrent;
#if MACCATALYST || IOS
using System.Runtime.InteropServices;
using Microsoft.Maui.Platform;
#endif

namespace GwsBusinessSuite.App;

// Bootstrap Icons (used throughout the Blazor web app) isn't available here - it's loaded via
// CDN in the web app's HTML head, with no font file vendored into this repo to bundle as a MAUI
// resource. SF Symbols are Apple's own equivalent, available on every platform this app actually
// ships to (Mac Catalyst, iOS) with no extra asset to bundle at all, and read as more "native"
// here than a web icon font would. No-ops (returns null) on Android/Windows builds of this same
// project, where UIKit doesn't exist.
//
// Each symbol is drawn once per colour and size, so a list that shows the same icon on every row (the
// chat list's pin and delete) doesn't redraw it per row; every caller still gets its own ImageSource.
//
// Drawn at the screen's scale (2 pixels per point on a Retina Mac) and saved as "name@2x.png" in the
// cache folder. A stream image is read at 1 pixel per point, which showed every icon twice its size
// (29-11-26, Grant's screenshot); UIKit reads an @2x file at 2, so the icon is its point size and sharp.
public static class SfSymbolImageSource
{
    private static readonly ConcurrentDictionary<(string Symbol, string Color, double Size), string?> Drawn = new();

    public static ImageSource? Get(string symbolName, string hexColor, double pointSize = 15)
    {
        var path = Drawn.GetOrAdd((symbolName, hexColor, pointSize), key => Draw(key.Symbol, key.Color, key.Size));
        return path is null ? null : ImageSource.FromFile(path);
    }

    private static string? Draw(string symbolName, string hexColor, double pointSize)
    {
#if MACCATALYST || IOS
        var configuration = UIKit.UIImageSymbolConfiguration.Create((NFloat)pointSize, UIKit.UIImageSymbolWeight.Regular);
        using var symbol = UIKit.UIImage.GetSystemImage(symbolName, configuration);
        if (symbol is null)
        {
            return null;
        }
        using var tinted = symbol.ApplyTintColor(Color.FromArgb(hexColor).ToPlatform());
        var png = tinted.AsPNG();
        if (png is null)
        {
            return null;
        }
        var folder = Path.Combine(FileSystem.Current.CacheDirectory, "sf-symbols");
        Directory.CreateDirectory(folder);
        var name = $"{symbolName.Replace('.', '-')}-{hexColor.TrimStart('#')}-{pointSize:0.##}";
        var bytes = png.ToArray();
        // UIKit prefers the @2x file for "name.png"; the plain copy is only there for a loader that
        // checks the exact path exists first.
        File.WriteAllBytes(Path.Combine(folder, $"{name}@{Math.Round((double)tinted.CurrentScale):0}x.png"), bytes);
        var plain = Path.Combine(folder, name + ".png");
        File.WriteAllBytes(plain, bytes);
        return plain;
#else
        return null;
#endif
    }
}
