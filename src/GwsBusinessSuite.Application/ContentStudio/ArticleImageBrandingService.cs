using SkiaSharp;

namespace GwsBusinessSuite.Application.ContentStudio;

/// <summary>
/// Deterministically stamps the official grantwatson.dev favicon badge (matching
/// src/GwsBusinessSuite.Web/wwwroot/favicon.svg) onto every AI-generated article hero and inline
/// image in the bottom-right corner with clean edge padding. See docs/ARTICLE_IMAGE_BRANDING.md.
/// </summary>
public static class ArticleImageBrandingService
{
    private static readonly SKColor NavyBackground = SKColor.Parse("#17243A");
    private static readonly SKColor LightBlueStart = SKColor.Parse("#9DB9E6");
    private static readonly SKColor SteelBlueEnd = SKColor.Parse("#4F72A8");
    private static readonly SKColor SlateWhite = SKColor.Parse("#DBE6F5");
    private static readonly SKColor AmberAccent = SKColor.Parse("#F59E0B");

    /// <summary>
    /// Stamps the official grantwatson.dev corner badge onto PNG/JPEG/WebP image bytes and
    /// returns lossless PNG bytes. If the input cannot be decoded as a bitmap (for instance,
    /// synthetic stub payloads in unit tests), returns the original bytes unchanged with
    /// <c>Stamped = false</c>.
    /// </summary>
    public static (byte[] Bytes, bool Stamped) StampBrandBadge(byte[] imageBytes)
    {
        if (imageBytes is null || imageBytes.Length == 0)
        {
            return (imageBytes ?? Array.Empty<byte>(), false);
        }

        try
        {
            using var bitmap = SKBitmap.Decode(imageBytes);
            if (bitmap is null || bitmap.Width < 32 || bitmap.Height < 32)
            {
                return (imageBytes, false);
            }

            var info = new SKImageInfo(bitmap.Width, bitmap.Height, SKColorType.Rgba8888, SKAlphaType.Premul);
            using var surface = SKSurface.Create(info);
            if (surface is null)
            {
                return (imageBytes, false);
            }

            var canvas = surface.Canvas;
            using (var sourceImage = SKImage.FromBitmap(bitmap))
            {
                canvas.DrawImage(sourceImage, 0, 0, SKSamplingOptions.Default);
            }

            DrawCornerBadge(canvas, bitmap.Width, bitmap.Height);

            using var snapshot = surface.Snapshot();
            using var encoded = snapshot.Encode(SKEncodedImageFormat.Png, 95);
            return encoded is null ? (imageBytes, false) : (encoded.ToArray(), true);
        }
        catch
        {
            return (imageBytes, false);
        }
    }

    public static (string Base64Png, bool Stamped) StampBrandBadgeBase64(string rawBase64)
    {
        if (string.IsNullOrWhiteSpace(rawBase64))
        {
            return (string.Empty, false);
        }

        try
        {
            var bytes = Convert.FromBase64String(rawBase64.Trim());
            var (stampedBytes, stamped) = StampBrandBadge(bytes);
            return (Convert.ToBase64String(stampedBytes), stamped);
        }
        catch (FormatException)
        {
            return (rawBase64, false);
        }
    }

    private static void DrawCornerBadge(SKCanvas canvas, int imageWidth, int imageHeight)
    {
        var minDim = Math.Min(imageWidth, imageHeight);
        var badgeSize = Math.Clamp(minDim * 0.095f, 36f, 68f);
        var margin = Math.Clamp(minDim * 0.035f, 12f, 32f);

        var left = imageWidth - badgeSize - margin;
        var top = imageHeight - badgeSize - margin;
        var scale = badgeSize / 64f;

        canvas.Save();
        canvas.Translate(left, top);
        canvas.Scale(scale, scale);

        // Subtle dark halo behind the square badge so it stays crisp over light or dark imagery.
        using (var shadowPaint = new SKPaint
        {
            IsAntialias = true,
            Color = new SKColor(10, 16, 28, 115),
            Style = SKPaintStyle.Fill
        })
        {
            canvas.DrawRoundRect(new SKRect(-1f, 1.5f, 65f, 66.5f), 17f, 17f, shadowPaint);
        }

        // Base dark-navy rounded square from favicon.svg (<rect width="64" height="64" rx="16" fill="#17243A" />).
        using (var bgPaint = new SKPaint
        {
            IsAntialias = true,
            Color = NavyBackground.WithAlpha(242),
            Style = SKPaintStyle.Fill
        })
        {
            canvas.DrawRoundRect(new SKRect(0, 0, 64, 64), 16f, 16f, bgPaint);
        }

        // Hairline slate border so the badge reads cleanly against dark backgrounds too.
        using (var borderPaint = new SKPaint
        {
            IsAntialias = true,
            Color = SlateWhite.WithAlpha(72),
            Style = SKPaintStyle.Stroke,
            StrokeWidth = 1.4f
        })
        {
            canvas.DrawRoundRect(new SKRect(0.7f, 0.7f, 63.3f, 63.3f), 15.3f, 15.3f, borderPaint);
        }

        // Monogram group translated by (3, 3) matching favicon.svg.
        canvas.Save();
        canvas.Translate(3f, 3f);

        using (var blueShader = SKShader.CreateLinearGradient(
            new SKPoint(14f, 14f),
            new SKPoint(50f, 50f),
            [LightBlueStart, SteelBlueEnd],
            SKShaderTileMode.Clamp))
        using (var gPaint = new SKPaint
        {
            IsAntialias = true,
            Shader = blueShader,
            Style = SKPaintStyle.Stroke,
            StrokeWidth = 5f,
            StrokeCap = SKStrokeCap.Round,
            StrokeJoin = SKStrokeJoin.Round
        })
        {
            // M45 18v-6H24C14 12 8 19 8 29.5S15 47 25.5 47H42
            using var gBuilder = new SKPathBuilder();
            gBuilder.MoveTo(45f, 18f);
            gBuilder.LineTo(45f, 12f);
            gBuilder.LineTo(24f, 12f);
            gBuilder.CubicTo(14f, 12f, 8f, 19f, 8f, 29.5f);
            gBuilder.CubicTo(8f, 40f, 15f, 47f, 25.5f, 47f);
            gBuilder.LineTo(42f, 47f);
            using var gPath = gBuilder.Detach();
            canvas.DrawPath(gPath, gPaint);

            // M31 29.5h14
            canvas.DrawLine(31f, 29.5f, 45f, 29.5f, gPaint);
        }

        // W stroke: M17 20l5 18 8-11 8 11 5-18
        using (var wPaint = new SKPaint
        {
            IsAntialias = true,
            Color = SlateWhite,
            Style = SKPaintStyle.Stroke,
            StrokeWidth = 4f,
            StrokeCap = SKStrokeCap.Round,
            StrokeJoin = SKStrokeJoin.Round
        })
        {
            using var wBuilder = new SKPathBuilder();
            wBuilder.MoveTo(17f, 20f);
            wBuilder.LineTo(22f, 38f);
            wBuilder.LineTo(30f, 27f);
            wBuilder.LineTo(38f, 38f);
            wBuilder.LineTo(43f, 20f);
            using var wPath = wBuilder.Detach();
            canvas.DrawPath(wPath, wPaint);
        }

        canvas.Restore();

        // Amber accent node: <circle cx="48" cy="32.5" r="4.5" fill="#F59E0B" />
        using (var dotPaint = new SKPaint
        {
            IsAntialias = true,
            Color = AmberAccent,
            Style = SKPaintStyle.Fill
        })
        {
            canvas.DrawCircle(48f, 32.5f, 4.5f, dotPaint);
        }

        canvas.Restore();
    }
}
