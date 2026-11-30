namespace GwsBusinessSuite.App;

// The model scorecard's test picture (29-11-26): the number ModelScorecard.PictureNumber in black and a
// red circle on white, drawn here rather than shipped as a file. Base64 PNG for Ollama's "images";
// null where UIKit isn't available, and the scorecard then leaves picture tasks out.
public static class ScorecardPicture
{
    public static string? Draw()
    {
#if MACCATALYST || IOS
        var size = new CoreGraphics.CGSize(360, 200);
        using var renderer = new UIKit.UIGraphicsImageRenderer(size);
        using var image = renderer.CreateImage(context =>
        {
            UIKit.UIColor.White.SetFill();
            context.FillRect(new CoreGraphics.CGRect(0, 0, size.Width, size.Height));
            UIKit.UIColor.Red.SetFill();
            context.CGContext.FillEllipseInRect(new CoreGraphics.CGRect(230, 50, 100, 100));
            var attributes = new UIKit.UIStringAttributes
            {
                Font = UIKit.UIFont.BoldSystemFontOfSize(88),
                ForegroundColor = UIKit.UIColor.Black
            };
            using var number = new Foundation.NSAttributedString(GwsBusinessSuite.SentinelAgentKit.ModelScorecard.PictureNumber, attributes);
            number.DrawString(new CoreGraphics.CGPoint(24, 48));
        });
        return image.AsPNG()?.GetBase64EncodedString(Foundation.NSDataBase64EncodingOptions.None);
#else
        return null;
#endif
    }
}
