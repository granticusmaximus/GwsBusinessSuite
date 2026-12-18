using SkiaSharp;

namespace GwsBusinessSuite.Application.CmsBuilder;

// Generates bespoke 1200x630 OpenGraph / Twitter social cover cards in pure SkiaSharp so every
// blog article and CMS page looks publication-grade when shared even without a custom hero image.
public static class PublicOgCardGenerator
{
    public const int CardWidth = 1200;
    public const int CardHeight = 630;

    public sealed record OgCardInput(
        string Title,
        string? Subtitle,
        string? Category,
        string? Author,
        string? ReadingTime,
        string SiteName,
        string AccentHex = "#4f7299");

    public static byte[] RenderPng(OgCardInput input)
    {
        using var surface = SKSurface.Create(new SKImageInfo(CardWidth, CardHeight, SKColorType.Rgba8888, SKAlphaType.Premul));
        var canvas = surface.Canvas;

        var accent = ParseColor(input.AccentHex, new SKColor(0x4F, 0x72, 0x99));
        var bgTop = new SKColor(0x0E, 0x14, 0x1D);
        var bgBottom = new SKColor(0x16, 0x20, 0x2D);

        // Background vertical gradient.
        using (var bgPaint = new SKPaint
        {
            Shader = SKShader.CreateLinearGradient(
                new SKPoint(0, 0),
                new SKPoint(CardWidth, CardHeight),
                [bgTop, bgBottom],
                SKShaderTileMode.Clamp),
            IsAntialias = true
        })
        {
            canvas.DrawRect(0, 0, CardWidth, CardHeight, bgPaint);
        }

        // Subtle radial accent glow top-right.
        using (var glowPaint = new SKPaint
        {
            Shader = SKShader.CreateRadialGradient(
                new SKPoint(CardWidth - 180, 120),
                460,
                [accent.WithAlpha(78), accent.WithAlpha(0)],
                SKShaderTileMode.Clamp),
            IsAntialias = true
        })
        {
            canvas.DrawRect(0, 0, CardWidth, CardHeight, glowPaint);
        }

        // Subtle architectural grid lines.
        using (var gridPaint = new SKPaint
        {
            Color = new SKColor(255, 255, 255, 14),
            StrokeWidth = 1,
            Style = SKPaintStyle.Stroke,
            IsAntialias = true
        })
        {
            for (var x = 80; x < CardWidth; x += 80)
                canvas.DrawLine(x, 0, x, CardHeight, gridPaint);
            for (var y = 80; y < CardHeight; y += 80)
                canvas.DrawLine(0, y, CardWidth, y, gridPaint);
        }

        // Outer subtle frame card.
        using (var framePaint = new SKPaint
        {
            Color = new SKColor(255, 255, 255, 28),
            StrokeWidth = 1.5f,
            Style = SKPaintStyle.Stroke,
            IsAntialias = true
        })
        {
            canvas.DrawRoundRect(new SKRoundRect(new SKRect(44, 40, CardWidth - 44, CardHeight - 40), 22, 22), framePaint);
        }

        // Left vertical accent rail.
        using (var railPaint = new SKPaint { Color = accent, IsAntialias = true })
        {
            canvas.DrawRoundRect(new SKRoundRect(new SKRect(80, 82, 88, CardHeight - 82), 4, 4), railPaint);
        }

        var typefaceBold = SKTypeface.FromFamilyName("Inter", SKFontStyleWeight.Bold, SKFontStyleWidth.Normal, SKFontStyleSlant.Upright)
                           ?? SKTypeface.FromFamilyName("Helvetica Neue", SKFontStyleWeight.Bold, SKFontStyleWidth.Normal, SKFontStyleSlant.Upright)
                           ?? SKTypeface.Default;
        var typefaceRegular = SKTypeface.FromFamilyName("Inter", SKFontStyleWeight.Normal, SKFontStyleWidth.Normal, SKFontStyleSlant.Upright)
                              ?? SKTypeface.FromFamilyName("Helvetica Neue", SKFontStyleWeight.Normal, SKFontStyleWidth.Normal, SKFontStyleSlant.Upright)
                              ?? SKTypeface.Default;

        float yCursor = 128;

        // Category eyebrow pill.
        var category = string.IsNullOrWhiteSpace(input.Category) ? "ENGINEERING GUIDE" : input.Category.Trim().ToUpperInvariant();
        using (var pillFont = new SKFont(typefaceBold, 20))
        using (var pillTextPaint = new SKPaint { Color = new SKColor(0xE2, 0xEE, 0xFC), IsAntialias = true })
        using (var pillBgPaint = new SKPaint { Color = accent.WithAlpha(88), IsAntialias = true })
        {
            var textW = pillFont.MeasureText(category);
            var pillRect = new SKRect(118, yCursor - 28, 118 + textW + 34, yCursor + 10);
            canvas.DrawRoundRect(new SKRoundRect(pillRect, 19, 19), pillBgPaint);
            canvas.DrawText(category, 135, yCursor - 2, SKTextAlign.Left, pillFont, pillTextPaint);
        }

        yCursor += 74;

        // Multi-line wrapped title.
        var title = string.IsNullOrWhiteSpace(input.Title) ? input.SiteName : input.Title.Trim();
        using (var titleFont = new SKFont(typefaceBold, 56))
        using (var titlePaint = new SKPaint { Color = new SKColor(0xF8, 0xFA, 0xFC), IsAntialias = true })
        {
            var lines = WrapText(title, titleFont, CardWidth - 220, maxLines: 3);
            foreach (var line in lines)
            {
                canvas.DrawText(line, 118, yCursor, SKTextAlign.Left, titleFont, titlePaint);
                yCursor += 68;
            }
        }

        // Subtitle / meta description excerpt.
        if (!string.IsNullOrWhiteSpace(input.Subtitle))
        {
            yCursor += 10;
            using var subFont = new SKFont(typefaceRegular, 25);
            using var subPaint = new SKPaint { Color = new SKColor(0xB8, 0xC6, 0xD8), IsAntialias = true };
            var subLines = WrapText(input.Subtitle.Trim(), subFont, CardWidth - 220, maxLines: 2);
            foreach (var line in subLines)
            {
                canvas.DrawText(line, 118, yCursor, SKTextAlign.Left, subFont, subPaint);
                yCursor += 36;
            }
        }

        // Bottom divider + footer metadata bar.
        using (var linePaint = new SKPaint { Color = new SKColor(255, 255, 255, 26), StrokeWidth = 1 })
        {
            canvas.DrawLine(118, CardHeight - 122, CardWidth - 84, CardHeight - 122, linePaint);
        }

        using (var metaFont = new SKFont(typefaceBold, 22))
        using (var metaSoftFont = new SKFont(typefaceRegular, 22))
        using (var whitePaint = new SKPaint { Color = new SKColor(0xF1, 0xF5, 0xF9), IsAntialias = true })
        using (var softPaint = new SKPaint { Color = new SKColor(0x94, 0xA3, 0xB8), IsAntialias = true })
        {
            var leftLabel = string.Join("  ·  ", new[]
            {
                string.IsNullOrWhiteSpace(input.Author) ? null : input.Author.Trim(),
                string.IsNullOrWhiteSpace(input.ReadingTime) ? null : input.ReadingTime.Trim()
            }.OfType<string>());
            if (!string.IsNullOrWhiteSpace(leftLabel))
            {
                canvas.DrawText(leftLabel, 118, CardHeight - 78, SKTextAlign.Left, metaSoftFont, softPaint);
            }

            var siteLabel = string.IsNullOrWhiteSpace(input.SiteName) ? "grantwatson.dev" : input.SiteName.Trim();
            var siteW = metaFont.MeasureText(siteLabel);
            canvas.DrawText(siteLabel, CardWidth - 88 - siteW, CardHeight - 78, SKTextAlign.Left, metaFont, whitePaint);
        }

        using var image = surface.Snapshot();
        using var data = image.Encode(SKEncodedImageFormat.Png, 92);
        return data.ToArray();
    }

    private static List<string> WrapText(string text, SKFont font, float maxWidth, int maxLines)
    {
        var words = text.Split((char[]?)null, StringSplitOptions.RemoveEmptyEntries);
        var lines = new List<string>();
        var current = string.Empty;

        foreach (var word in words)
        {
            var candidate = current.Length == 0 ? word : $"{current} {word}";
            if (font.MeasureText(candidate) <= maxWidth || current.Length == 0)
            {
                current = candidate;
                continue;
            }

            lines.Add(current);
            if (lines.Count >= maxLines)
            {
                lines[^1] = TrimWithEllipsis(lines[^1], font, maxWidth);
                return lines;
            }
            current = word;
        }

        if (current.Length > 0)
        {
            lines.Add(lines.Count >= maxLines ? TrimWithEllipsis(current, font, maxWidth) : current);
        }
        return lines;
    }

    private static string TrimWithEllipsis(string line, SKFont font, float maxWidth)
    {
        var trimmed = line.TrimEnd('.', ',', ' ', '—', '-');
        while (trimmed.Length > 4 && font.MeasureText(trimmed + "…") > maxWidth)
        {
            trimmed = trimmed[..^1].TrimEnd();
        }
        return trimmed + "…";
    }

    private static SKColor ParseColor(string? hex, SKColor fallback)
    {
        if (string.IsNullOrWhiteSpace(hex)) return fallback;
        return SKColor.TryParse(hex.Trim(), out var parsed) ? parsed : fallback;
    }
}
