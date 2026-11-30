namespace GwsBusinessSuite.App;

// A picture for SentinelGPT to look at (30-11-26, plan sentinelgpt-model-intelligence unit 10): the
// screenshot on the clipboard (Control-Shift-Command-4 copies an area; the sandboxed app can't capture
// the screen itself), or a chosen image. Shrunk to MaxSide on its longest side and sent as base64 JPEG
// to a model on this Mac that can read pictures. It never leaves the Mac.
public static class PictureAttachment
{
    public const int MaxSide = 1600;

    public static string? FromClipboard()
    {
#if MACCATALYST || IOS
        using var image = UIKit.UIPasteboard.General.Image;
        return image is null ? null : Encode(image);
#else
        return null;
#endif
    }

    public static string? FromFile(string path)
    {
#if MACCATALYST || IOS
        using var image = UIKit.UIImage.FromFile(path);
        return image is null ? null : Encode(image);
#else
        return null;
#endif
    }

#if MACCATALYST || IOS
    private static string? Encode(UIKit.UIImage image)
    {
        var width = (double)image.Size.Width;
        var height = (double)image.Size.Height;
        if (width <= 0 || height <= 0) return null;
        var scale = Math.Min(1, MaxSide / Math.Max(width, height));
        var target = new CoreGraphics.CGSize(width * scale, height * scale);
        var format = UIKit.UIGraphicsImageRendererFormat.DefaultFormat;
        format.Scale = 1;
        using var renderer = new UIKit.UIGraphicsImageRenderer(target, format);
        using var resized = renderer.CreateImage(_ => image.Draw(new CoreGraphics.CGRect(0, 0, target.Width, target.Height)));
        return resized.AsJPEG(0.85f)?.GetBase64EncodedString(Foundation.NSDataBase64EncodingOptions.None);
    }
#endif
}
