using System.Globalization;
using System.Text;

namespace GwsBusinessSuite.Application.Overwatch;

// Overwatch's map glyphs, one set for the Mac app, the web globe and the PWA (tactical, approved by Grant
// 12-12-26). Each glyph is drawn for the thing it marks, on a 24-unit grid: filled parts use the even-odd
// rule, stroked parts give their line width. The node around it says what kind of thing it is: a circle
// moves, a square is fixed, a diamond is a threat or hazard, a hexagon is the viewer's own work. Paths hold
// only absolute M, L, C and Z, so the Mac (UIBezierPath, MacNativeOverwatchBridge) and the web (Path2D,
// wwwroot/js/overwatch-glyphs.js, generated from this file by ToJavaScript) read the same numbers.
// OverwatchGlyphsTests keeps the two equal. Colour still means only worse: tones come from
// NativeShapes.ToneHex.
public static class OverwatchGlyphs
{
    public enum Frame { Moving, Fixed, Threat, Own }

    // Stroke 0 = a filled shape; otherwise the line width in grid units.
    public sealed record Part(string Path, double Stroke);
    public sealed record Glyph(string Id, Frame Frame, IReadOnlyList<Part> Parts);
    public sealed record Command(char Op, IReadOnlyList<double> Points);

    // A node is drawn on a 48-unit box with its centre at (24, 24). One with a heading is drawn on a
    // 56-unit box instead (the 48 box moved in by 4) so its leader line still fits when it is turned.
    public const double Box = 48;
    public const double MovingBox = 56;
    public const double Pixels = 36;
    public const double ProminentPixels = 42;
    public const double RingWidth = 1.25;
    public const double SelectedRingWidth = 2.5;
    public const double BracketWidth = 1.75;
    public const double LeaderWidth = 1.5;
    public const string Core = "#081019";

    // Close in (the camera under CloseMetres up), an aircraft or ship with a heading drops its frame:
    // the bare silhouette, SilhouettePixels across, turned to its heading, with a near-black edge, and
    // its tag (NativeShapes.Tag, "FL350 460KT") beside it in a monospaced face.
    public const double CloseMetres = 300_000;
    public const double SilhouettePixels = 30;
    public const string SilhouetteEdge = "#05080a";
    public const double SilhouetteEdgeWidth = 1.5;
    public const double TagFontPixels = 10;
    public const string Bright = "#dbe6f5";

    // Corner brackets round a prominent or selected node, and the leader that points along the heading
    // (up, before the node is turned). Both on the 48 box.
    public const string Brackets = "M 3 10 L 3 3 L 10 3 M 38 3 L 45 3 L 45 10 M 45 38 L 45 45 L 38 45 M 10 45 L 3 45 L 3 38";
    public const string Leader = "M 24 9 L 24 -3";

    // A crowd: a box of ClusterHeight pixels with "×N" in a bold monospaced face, wider for more digits.
    public const double ClusterHeight = 24;
    public const double ClusterFontPixels = 11;
    public static string ClusterText(int count) => "\u00d7" + count.ToString(CultureInfo.InvariantCulture);
    public static double ClusterWidth(int count) => 14 + 7 * ClusterText(count).Length;

    public static readonly IReadOnlyDictionary<Frame, string> Frames = new Dictionary<Frame, string>
    {
        [Frame.Moving] = "M 24 9 C 32.28 9 39 15.72 39 24 C 39 32.28 32.28 39 24 39 C 15.72 39 9 32.28 9 24 C 9 15.72 15.72 9 24 9 Z",
        [Frame.Fixed] = "M 10 10 L 38 10 L 38 38 L 10 38 Z",
        [Frame.Threat] = "M 24 5.5 L 42.5 24 L 24 42.5 L 5.5 24 Z",
        [Frame.Own] = "M 24 8 L 37.9 16 L 37.9 32 L 24 40 L 10.1 32 L 10.1 16 Z",
    };

    // Where the 24-unit glyph sits inside each frame: offset and scale on the 48 box.
    public static readonly IReadOnlyDictionary<Frame, (double X, double Y, double Scale)> Placement = new Dictionary<Frame, (double, double, double)>
    {
        [Frame.Moving] = (13, 13, 0.917),
        [Frame.Fixed] = (13, 13, 0.917),
        [Frame.Threat] = (15.5, 15.5, 0.708),
        [Frame.Own] = (14.5, 14.5, 0.79),
    };

    public const string Fallback = "pin";

    public static readonly IReadOnlyDictionary<string, Glyph> All = new Dictionary<string, Glyph>(StringComparer.Ordinal)
    {
        ["aircraft"] = new("aircraft", Frame.Moving, [new("M 12 1.5 C 12.9 1.5 13.5 2.5 13.5 3.8 L 13.5 9 L 21.5 13.6 L 21.5 15.8 L 13.5 13.4 L 13.5 18.3 L 15.9 20.1 L 15.9 21.8 L 12 21 L 8.1 21.8 L 8.1 20.1 L 10.5 18.3 L 10.5 13.4 L 2.5 15.8 L 2.5 13.6 L 10.5 9 L 10.5 3.8 C 10.5 2.5 11.1 1.5 12 1.5 Z", 0)]),
        ["airport"] = new("airport", Frame.Fixed, [new("M 2 20 L 22 20 L 22 21.8 L 2 21.8 Z", 0), new("M 21.04 4.42 C 21.5 4.97 21.2 5.85 20.4 6.52 L 17.21 9.19 L 18.51 16.46 L 17.16 17.59 L 14.52 11.45 L 11.52 13.97 L 11.65 16.37 L 10.6 17.24 L 9.09 14.44 L 6.59 12.46 L 7.64 11.59 L 9.97 12.13 L 12.98 9.62 L 7.39 5.95 L 8.74 4.82 L 15.67 7.35 L 18.86 4.68 C 19.66 4.01 20.58 3.86 21.04 4.42 Z", 0)]),
        ["ship"] = new("ship", Frame.Moving, [new("M 12 1.5 C 14.6 3.7 16 6.5 16 10 L 16 20.5 C 16 21.4 15.3 22 14.5 22 L 9.5 22 C 8.7 22 8 21.4 8 20.5 L 8 10 C 8 6.5 9.4 3.7 12 1.5 Z M 10 11 L 14 11 L 14 14.5 L 10 14.5 Z", 0)]),
        ["cargo"] = new("cargo", Frame.Moving, [new("M 12 1.5 C 14.6 3.7 16 6.5 16 10 L 16 20.5 C 16 21.4 15.3 22 14.5 22 L 9.5 22 C 8.7 22 8 21.4 8 20.5 L 8 10 C 8 6.5 9.4 3.7 12 1.5 Z M 9.6 8.6 L 14.4 8.6 L 14.4 11 L 9.6 11 Z M 9.6 12.2 L 14.4 12.2 L 14.4 14.6 L 9.6 14.6 Z M 9.6 15.8 L 14.4 15.8 L 14.4 18.2 L 9.6 18.2 Z", 0)]),
        ["tanker"] = new("tanker", Frame.Moving, [new("M 12 1.5 C 14.6 3.7 16 6.5 16 10 L 16 20.5 C 16 21.4 15.3 22 14.5 22 L 9.5 22 C 8.7 22 8 21.4 8 20.5 L 8 10 C 8 6.5 9.4 3.7 12 1.5 Z M 10.7 9 C 10.7 9.46 10.95 9.89 11.35 10.13 C 11.75 10.36 12.25 10.36 12.65 10.13 C 13.05 9.89 13.3 9.46 13.3 9 C 13.3 8.54 13.05 8.11 12.65 7.87 C 12.25 7.64 11.75 7.64 11.35 7.87 C 10.95 8.11 10.7 8.54 10.7 9 Z M 10.7 13 C 10.7 13.46 10.95 13.89 11.35 14.13 C 11.75 14.36 12.25 14.36 12.65 14.13 C 13.05 13.89 13.3 13.46 13.3 13 C 13.3 12.54 13.05 12.11 12.65 11.87 C 12.25 11.64 11.75 11.64 11.35 11.87 C 10.95 12.11 10.7 12.54 10.7 13 Z M 10.7 17 C 10.7 17.46 10.95 17.89 11.35 18.13 C 11.75 18.36 12.25 18.36 12.65 18.13 C 13.05 17.89 13.3 17.46 13.3 17 C 13.3 16.54 13.05 16.11 12.65 15.87 C 12.25 15.64 11.75 15.64 11.35 15.87 C 10.95 16.11 10.7 16.54 10.7 17 Z", 0)]),
        ["sailboat"] = new("sailboat", Frame.Moving, [new("M 10.8 2 L 10.8 15.5 L 3.5 15.5 Z M 12.6 4 C 15.8 7 17.9 11 18.5 15.5 L 12.6 15.5 Z M 2 17.2 L 22 17.2 L 19.4 21.5 L 4.6 21.5 Z", 0)]),
        ["rescue"] = new("rescue", Frame.Moving, [new("M 12 2 C 17.52 2 22 6.48 22 12 C 22 17.52 17.52 22 12 22 C 6.48 22 2 17.52 2 12 C 2 6.48 6.48 2 12 2 Z M 12 6.6 C 10.07 6.6 8.29 7.63 7.32 9.3 C 6.36 10.97 6.36 13.03 7.32 14.7 C 8.29 16.37 10.07 17.4 12 17.4 C 14.98 17.4 17.4 14.98 17.4 12 C 17.4 9.02 14.98 6.6 12 6.6 Z", 0), new("M 5 5 L 8 8 M 19 5 L 16 8 M 5 19 L 8 16 M 19 19 L 16 16", 1.4)]),
        ["medical"] = new("medical", Frame.Moving, [new("M 12 1.5 C 14.6 3.7 16 6.5 16 10 L 16 20.5 C 16 21.4 15.3 22 14.5 22 L 9.5 22 C 8.7 22 8 21.4 8 20.5 L 8 10 C 8 6.5 9.4 3.7 12 1.5 Z M 11 8 L 13 8 L 13 10.6 L 15.6 10.6 L 15.6 12.6 L 13 12.6 L 13 15.2 L 11 15.2 L 11 12.6 L 8.4 12.6 L 8.4 10.6 L 11 10.6 Z", 0)]),
        ["patrol"] = new("patrol", Frame.Moving, [new("M 12 2 L 20 5 L 20 11 C 20 16 16.6 20.3 12 22 C 7.4 20.3 4 16 4 11 L 4 5 Z M 12 4.4 L 12 19.8 C 15.3 18.2 17.8 14.8 17.8 11 L 17.8 6.6 Z", 0)]),
        ["dark"] = new("dark", Frame.Moving, [new("M 12 1.5 C 14.6 3.7 16 6.5 16 10 L 16 20.5 C 16 21.4 15.3 22 14.5 22 L 9.5 22 C 8.7 22 8 21.4 8 20.5 L 8 10 C 8 6.5 9.4 3.7 12 1.5 Z", 0), new("M 3.5 3.5 L 20.5 20.5", 2.2)]),
        ["sanctioned"] = new("sanctioned", Frame.Threat, [new("M 8 2 L 16 2 L 22 8 L 22 16 L 16 22 L 8 22 L 2 16 L 2 8 Z M 10.9 6 L 13.1 6 L 13.1 14.4 L 10.9 14.4 Z M 10.9 16 L 13.1 16 L 13.1 18.3 L 10.9 18.3 Z", 0)]),
        ["strait"] = new("strait", Frame.Fixed, [new("M 2 2.5 L 8.5 2.5 C 7.3 5.5 7.3 8 9.7 12 C 12.1 16 12.1 19 10.9 21.5 L 2 21.5 Z M 22 2.5 L 15.5 2.5 C 16.7 5.5 16.7 8 14.3 12 C 11.9 16 11.9 19 13.1 21.5 L 22 21.5 Z", 0), new("M 12 6 L 12 18 M 10 8 L 12 6 L 14 8 M 10 16 L 12 18 L 14 16", 1.6)]),
        ["satellite"] = new("satellite", Frame.Moving, [new("M 7.4 10.23 L 10.23 7.4 L 16.6 13.77 L 13.77 16.6 Z M 2.67 17.52 L 7.33 12.85 L 11.15 16.67 L 6.48 21.33 Z M 12.85 7.33 L 17.52 2.67 L 21.33 6.48 L 16.67 11.15 Z M 8.75 14.26 L 10.09 12.92 L 11.08 13.91 L 9.74 15.25 Z M 12.92 10.09 L 14.26 8.75 L 15.25 9.74 L 13.91 11.08 Z", 0), new("M 8.82 8.82 L 6.7 6.7 M 4.65 7.19 C 4.67 5.8 5.8 4.67 7.19 4.65", 1.5)]),
        ["camera"] = new("camera", Frame.Fixed, [new("M 2.5 6.6 L 15.3 3.2 L 17 9.4 L 4.2 12.8 Z M 17.2 5.1 L 21 4.1 L 22 7.9 L 18.2 8.9 Z M 7.6 12.1 L 9.6 11.6 L 10.6 15.5 L 5.6 15.5 L 5.6 19.1 L 3.4 19.1 L 3.4 10.4 L 5.6 10.4 L 5.6 13.9 L 8.3 13.9 Z", 0)]),
        ["live"] = new("live", Frame.Fixed, [new("M 2 7.5 C 2 6.67 2.67 6 3.5 6 L 13.5 6 C 14.33 6 15 6.67 15 7.5 L 15 16.5 C 15 17.33 14.33 18 13.5 18 L 3.5 18 C 2.67 18 2 17.33 2 16.5 Z M 16 10.5 L 22 7 L 22 17 L 16 13.5 Z M 5.5 9.5 C 5.5 10.07 5.8 10.6 6.3 10.89 C 6.8 11.17 7.4 11.17 7.9 10.89 C 8.4 10.6 8.7 10.07 8.7 9.5 C 8.7 8.62 7.98 7.9 7.1 7.9 C 6.22 7.9 5.5 8.62 5.5 9.5 Z", 0)]),
        ["cam-alert"] = new("cam-alert", Frame.Threat, [new("M 2.5 6.6 L 15.3 3.2 L 17 9.4 L 4.2 12.8 Z M 17.2 5.1 L 21 4.1 L 22 7.9 L 18.2 8.9 Z M 7.6 12.1 L 9.6 11.6 L 10.6 15.5 L 5.6 15.5 L 5.6 19.1 L 3.4 19.1 L 3.4 10.4 L 5.6 10.4 L 5.6 13.9 L 8.3 13.9 Z", 0), new("M 15 18 C 15 20.21 16.79 22 19 22 C 21.21 22 23 20.21 23 18 C 23 15.79 21.21 14 19 14 C 16.79 14 15 15.79 15 18 Z M 18.3 15.5 L 19.7 15.5 L 19.7 18.5 L 18.3 18.5 Z M 18.3 19.3 L 19.7 19.3 L 19.7 20.6 L 18.3 20.6 Z", 0)]),
        ["cam-off"] = new("cam-off", Frame.Fixed, [new("M 2.5 6.6 L 15.3 3.2 L 17 9.4 L 4.2 12.8 Z M 17.2 5.1 L 21 4.1 L 22 7.9 L 18.2 8.9 Z M 7.6 12.1 L 9.6 11.6 L 10.6 15.5 L 5.6 15.5 L 5.6 19.1 L 3.4 19.1 L 3.4 10.4 L 5.6 10.4 L 5.6 13.9 L 8.3 13.9 Z", 0), new("M 3 3 L 21 21", 2)]),
        ["photo"] = new("photo", Frame.Own, [new("M 3 7.5 C 3 6.67 3.67 6 4.5 6 L 8 6 L 9.5 3.5 L 14.5 3.5 L 16 6 L 19.5 6 C 20.33 6 21 6.67 21 7.5 L 21 18.5 C 21 19.33 20.33 20 19.5 20 L 4.5 20 C 3.67 20 3 19.33 3 18.5 Z M 12 8.6 C 10.43 8.6 8.98 9.44 8.19 10.8 C 7.4 12.16 7.4 13.84 8.19 15.2 C 8.98 16.56 10.43 17.4 12 17.4 C 14.43 17.4 16.4 15.43 16.4 13 C 16.4 10.57 14.43 8.6 12 8.6 Z M 12 10.6 C 12.86 10.6 13.65 11.06 14.08 11.8 C 14.51 12.54 14.51 13.46 14.08 14.2 C 13.65 14.94 12.86 15.4 12 15.4 C 10.67 15.4 9.6 14.33 9.6 13 C 9.6 11.67 10.67 10.6 12 10.6 Z", 0)]),
        ["news"] = new("news", Frame.Fixed, [new("M 3 4 L 18 4 L 18 19.5 C 18 20.3 18.7 21 19.5 21 L 5 21 C 3.9 21 3 20.1 3 19 Z M 19 8 L 21 8 L 21 19.5 C 21 20.05 20.55 20.5 20 20.5 C 19.45 20.5 19 20.05 19 19.5 Z M 5.5 6.8 L 15.5 6.8 L 15.5 9.8 L 5.5 9.8 Z M 5.5 12 L 10 12 L 10 13.6 L 5.5 13.6 Z M 5.5 15.4 L 10 15.4 L 10 17 L 5.5 17 Z M 11.5 12 L 15.5 12 L 15.5 17 L 11.5 17 Z", 0)]),
        ["coverage"] = new("coverage", Frame.Fixed, [new("M 4 9.4 L 6.2 4 L 9.6 4 L 9.6 9.4 Z M 14.4 4 L 17.8 4 L 20 9.4 L 14.4 9.4 Z M 1.8 15 C 1.8 17.54 3.86 19.6 6.4 19.6 C 8.94 19.6 11 17.54 11 15 C 11 12.46 8.94 10.4 6.4 10.4 C 3.86 10.4 1.8 12.46 1.8 15 Z M 13 15 C 13 17.54 15.06 19.6 17.6 19.6 C 20.14 19.6 22.2 17.54 22.2 15 C 22.2 12.46 20.14 10.4 17.6 10.4 C 15.06 10.4 13 12.46 13 15 Z M 9.6 10.4 L 14.4 10.4 L 14.4 13.6 L 9.6 13.6 Z", 0)]),
        ["eye"] = new("eye", Frame.Threat, [new("M 12 5 C 6.5 5 2.7 9 1.5 12 C 2.7 15 6.5 19 12 19 C 17.5 19 21.3 15 22.5 12 C 21.3 9 17.5 5 12 5 Z M 12 8 C 14.21 8 16 9.79 16 12 C 16 14.21 14.21 16 12 16 C 9.79 16 8 14.21 8 12 C 8 9.79 9.79 8 12 8 Z M 12 10.2 C 11.36 10.2 10.76 10.54 10.44 11.1 C 10.12 11.66 10.12 12.34 10.44 12.9 C 10.76 13.46 11.36 13.8 12 13.8 C 12.99 13.8 13.8 12.99 13.8 12 C 13.8 11.01 12.99 10.2 12 10.2 Z", 0)]),
        ["server"] = new("server", Frame.Threat, [new("M 4 3 L 20 3 L 20 8 L 4 8 Z M 4 9.5 L 20 9.5 L 20 14.5 L 4 14.5 Z M 4 16 L 20 16 L 20 21 L 4 21 Z M 6 4.9 L 8 4.9 L 8 6.1 L 6 6.1 Z M 6 11.4 L 8 11.4 L 8 12.6 L 6 12.6 Z M 6 17.9 L 8 17.9 L 8 19.1 L 6 19.1 Z M 14 4.9 L 18 4.9 L 18 6.1 L 14 6.1 Z M 14 11.4 L 18 11.4 L 18 12.6 L 14 12.6 Z M 14 17.9 L 18 17.9 L 18 19.1 L 14 19.1 Z", 0)]),
        ["crash"] = new("crash", Frame.Threat, [new("M 5 10 L 7 5 L 17 5 L 19 10 L 20.5 10 L 20.5 17 L 19 17 L 19 19.5 L 16 19.5 L 16 17 L 8 17 L 8 19.5 L 5 19.5 L 5 17 L 3.5 17 L 3.5 10 Z M 8.2 6.6 L 15.8 6.6 L 17.1 10 L 6.9 10 Z M 5.5 12 L 8.3 12 L 8.3 14 L 5.5 14 Z M 15.7 12 L 18.5 12 L 18.5 14 L 15.7 14 Z", 0)]),
        ["closure"] = new("closure", Frame.Threat, [new("M 2 6.5 L 22 6.5 L 22 13 L 2 13 Z M 5 6.5 L 8 6.5 L 5 13 L 2 13 Z M 11 6.5 L 14 6.5 L 11 13 L 8 13 Z M 17 6.5 L 20 6.5 L 17 13 L 14 13 Z M 4 13 L 6 13 L 6 21.5 L 4 21.5 Z M 18 13 L 20 13 L 20 21.5 L 18 21.5 Z", 0)]),
        ["roadwork"] = new("roadwork", Frame.Fixed, [new("M 10 2 L 14 2 L 19 19 L 5 19 Z M 8.9 8 L 15.1 8 L 15.7 10.3 L 8.3 10.3 Z M 7.7 12.6 L 16.3 12.6 L 16.9 14.9 L 7.1 14.9 Z M 3 19 L 21 19 L 21 21.5 L 3 21.5 Z", 0)]),
        ["crowd"] = new("crowd", Frame.Fixed, [new("M 12 3 C 13.66 3 15 4.34 15 6 C 15 7.66 13.66 9 12 9 C 10.34 9 9 7.66 9 6 C 9 4.34 10.34 3 12 3 Z M 6.5 13.2 C 6.5 11.4 7.9 10 9.7 10 L 14.3 10 C 16.1 10 17.5 11.4 17.5 13.2 L 17.5 18 L 6.5 18 Z M 5 5.6 C 6.22 5.6 7.2 6.58 7.2 7.8 C 7.2 9.02 6.22 10 5 10 C 3.78 10 2.8 9.02 2.8 7.8 C 2.8 6.58 3.78 5.6 5 5.6 Z M 19 5.6 C 20.22 5.6 21.2 6.58 21.2 7.8 C 21.2 9.02 20.22 10 19 10 C 17.78 10 16.8 9.02 16.8 7.8 C 16.8 6.58 17.78 5.6 19 5.6 Z M 1.5 13.6 C 1.5 12.2 2.5 11.1 4 11.1 L 5.4 11.1 C 4.92 11.71 4.61 12.43 4.5 13.2 L 4.5 17 L 1.5 17 Z M 22.5 13.6 C 22.5 12.2 21.5 11.1 20 11.1 L 18.6 11.1 C 19.1 11.7 19.4 12.4 19.5 13.2 L 19.5 17 L 22.5 17 Z", 0)]),
        ["caution"] = new("caution", Frame.Threat, [new("M 12 2.5 L 22.5 21 L 1.5 21 Z M 10.9 9 L 13.1 9 L 13.1 15 L 10.9 15 Z M 10.9 16.4 L 13.1 16.4 L 13.1 18.6 L 10.9 18.6 Z", 0)]),
        ["road-wx"] = new("road-wx", Frame.Fixed, [new("M 9.8 3.2 C 9.8 1.98 10.78 1 12 1 C 13.22 1 14.2 1.98 14.2 3.2 L 14.2 12.8 C 15.92 13.8 16.77 15.83 16.25 17.75 C 15.73 19.67 13.99 21.01 12 21.01 C 10.01 21.01 8.27 19.67 7.75 17.75 C 7.23 15.83 8.08 13.8 9.8 12.8 Z M 11.2 6.5 L 12.8 6.5 L 12.8 14.1 L 11.2 14.1 Z", 0), new("M 1.5 22 L 4.7 16 L 6.3 16 L 5 22 Z M 22.5 22 L 19.3 16 L 17.7 16 L 19 22 Z", 0)]),
        ["sign"] = new("sign", Frame.Fixed, [new("M 2 3 L 22 3 L 22 13 L 2 13 Z M 4.5 5.6 L 19.5 5.6 L 19.5 7.2 L 4.5 7.2 Z M 4.5 8.8 L 14.5 8.8 L 14.5 10.4 L 4.5 10.4 Z M 11 13 L 13 13 L 13 22 L 11 22 Z", 0)]),
        ["power"] = new("power", Frame.Fixed, [new("M 8.5 22 L 11 4 L 13 4 L 15.5 22 M 5 8 L 19 8 M 6.5 12.5 L 17.5 12.5 M 9.6 12.5 L 14.4 17.5 M 14.4 12.5 L 9.6 17.5", 1.7), new("M 10.8 1.5 L 13.2 1.5 L 13.2 4 L 10.8 4 Z", 0)]),
        ["internet"] = new("internet", Frame.Threat, [new("M 2.5 9.2 C 7.86 4.24 16.14 4.24 21.5 9.2 M 5.5 12.6 C 9.17 9.22 14.83 9.22 18.5 12.6 M 8.6 15.9 C 10.55 14.21 13.45 14.21 15.4 15.9", 2.1), new("M 10.4 19.2 C 10.4 20.08 11.12 20.8 12 20.8 C 12.88 20.8 13.6 20.08 13.6 19.2 C 13.6 18.63 13.3 18.1 12.8 17.81 C 12.3 17.53 11.7 17.53 11.2 17.81 C 10.7 18.1 10.4 18.63 10.4 19.2 Z", 0), new("M 3 3 L 21 21", 2.1)]),
        ["aqi"] = new("aqi", Frame.Fixed, [new("M 2 6.5 L 15 6.5 L 15 8.5 L 2 8.5 Z M 2 11 L 19 11 L 19 13 L 2 13 Z M 2 15.5 L 13 15.5 L 13 17.5 L 2 17.5 Z M 17.6 7.5 C 17.6 8.07 17.9 8.6 18.4 8.89 C 18.9 9.17 19.5 9.17 20 8.89 C 20.5 8.6 20.8 8.07 20.8 7.5 C 20.8 6.93 20.5 6.4 20 6.11 C 19.5 5.83 18.9 5.83 18.4 6.11 C 17.9 6.4 17.6 6.93 17.6 7.5 Z M 15 16.5 C 15 17.07 15.3 17.6 15.8 17.89 C 16.3 18.17 16.9 18.17 17.4 17.89 C 17.9 17.6 18.2 17.07 18.2 16.5 C 18.2 15.93 17.9 15.4 17.4 15.11 C 16.9 14.83 16.3 14.83 15.8 15.11 C 15.3 15.4 15 15.93 15 16.5 Z M 19.4 19.6 C 19.4 20.32 19.98 20.9 20.7 20.9 C 21.42 20.9 22 20.32 22 19.6 C 22 18.88 21.42 18.3 20.7 18.3 C 19.98 18.3 19.4 18.88 19.4 19.6 Z", 0)]),
        ["storm"] = new("storm", Frame.Threat, [new("M 6.8 14.6 C 4.37 14.71 2.31 12.83 2.2 10.4 C 2.09 7.97 3.97 5.91 6.4 5.8 C 7.47 3.38 9.99 1.95 12.62 2.27 C 15.24 2.59 17.35 4.59 17.8 7.2 C 19.51 7.67 20.67 9.25 20.59 11.02 C 20.52 12.79 19.24 14.27 17.5 14.6 Z M 12.6 12.4 L 9.4 17.7 L 12.1 17.7 L 10.5 22.2 L 15.3 16 L 12.6 16 L 14.3 12.4 Z", 0)]),
        ["travel"] = new("travel", Frame.Fixed, [new("M 12 2.6 C 6.81 2.6 2.6 6.81 2.6 12 C 2.6 17.19 6.81 21.4 12 21.4 C 17.19 21.4 21.4 17.19 21.4 12 C 21.4 6.81 17.19 2.6 12 2.6 Z M 2.6 12 L 21.4 12 M 12 2.6 C 15.2 5.6 15.2 18.4 12 21.4 M 12 2.6 C 8.8 5.6 8.8 18.4 12 21.4", 1.7)]),
        ["history"] = new("history", Frame.Fixed, [new("M 4.6 12 C 4.62 15.52 7.11 18.55 10.57 19.23 C 14.03 19.91 17.48 18.06 18.83 14.8 C 20.19 11.55 19.05 7.79 16.13 5.83 C 13.21 3.86 9.31 4.22 6.8 6.7 M 12 7.6 L 12 12 L 15 14", 2), new("M 2.4 4.2 L 2.4 9.8 L 8 9.8 Z", 0)]),
        ["pin"] = new("pin", Frame.Fixed, [new("M 12 1.5 C 16.14 1.5 19.5 4.86 19.5 9 C 19.5 14.5 12 22.5 12 22.5 C 12 22.5 4.5 14.5 4.5 9 C 4.5 4.86 7.86 1.5 12 1.5 Z M 12 6 C 10.34 6 9 7.34 9 9 C 9 10.66 10.34 12 12 12 C 13.66 12 15 10.66 15 9 C 15 7.34 13.66 6 12 6 Z", 0)]),
        ["quake"] = new("quake", Frame.Threat, [new("M 1.5 12.5 L 5.3 12.5 L 7.3 7 L 10.3 18 L 13.3 4 L 15.9 15 L 17.5 12 L 22 12", 2)]),
        ["wildfire"] = new("wildfire", Frame.Threat, [new("M 2.5 20 L 21.5 20 L 21.5 22 L 2.5 22 Z", 0), new("M 12 1 C 12.8 3.8 16.4 5.8 16.4 10.2 C 17.39 11.66 17.41 13.57 16.45 15.06 C 15.49 16.54 13.74 17.3 12 17 C 10.26 17.3 8.51 16.54 7.55 15.06 C 6.59 13.57 6.61 11.66 7.6 10.2 C 8.16 11.24 8.88 11.8 9.6 11.96 C 9.2 8.2 10.8 5 12 1 Z M 12 10.2 C 12.96 11.32 13.76 12.28 13.76 13.4 C 13.76 14.37 12.97 15.16 12 15.16 C 11.03 15.16 10.24 14.37 10.24 13.4 C 10.24 12.28 11.04 11.32 12 10.2 Z", 0), new("M 3.5 20 L 6.1 14.5 L 8.7 20 Z M 15.3 20 L 17.9 14.5 L 20.5 20 Z", 0)]),
        ["flood"] = new("flood", Frame.Threat, [new("M 12 2.5 L 19.5 8.7 L 19.5 12 L 4.5 12 L 4.5 8.7 Z", 0), new("M 2 15.6 C 4.5 13.6 6.5 13.6 9 15.6 C 11.5 17.6 13.5 17.6 16 15.6 C 18.5 13.6 20.5 13.6 22 15.6 M 2 20.2 C 4.5 18.2 6.5 18.2 9 20.2 C 11.5 22.2 13.5 22.2 16 20.2 C 18.5 18.2 20.5 18.2 22 20.2", 2)]),
        ["cyclone"] = new("cyclone", Frame.Threat, [new("M 12 8.4 C 10.01 8.4 8.4 10.01 8.4 12 C 8.4 13.99 10.01 15.6 12 15.6 C 13.99 15.6 15.6 13.99 15.6 12 C 15.6 10.01 13.99 8.4 12 8.4 Z M 12 10.3 C 12.94 10.3 13.7 11.06 13.7 12 C 13.7 12.94 12.94 13.7 12 13.7 C 11.06 13.7 10.3 12.94 10.3 12 C 10.3 11.06 11.06 10.3 12 10.3 Z M 13.2 8.6 C 13.2 5 15.7 2.5 20.5 2 C 17.9 3.6 16.8 5.6 16.7 9.4 Z M 10.8 15.4 C 10.8 19 8.3 21.5 3.5 22 C 6.1 20.4 7.2 18.4 7.3 14.6 Z", 0)]),
        ["volcano"] = new("volcano", Frame.Threat, [new("M 1.5 21.5 L 8.4 10.2 L 10.7 10.2 L 12 11.9 L 13.3 10.2 L 15.6 10.2 L 22.5 21.5 Z M 8.6 6.4 C 8.21 5.54 8.44 4.53 9.16 3.92 C 9.88 3.32 10.92 3.27 11.7 3.8 C 12.29 2.91 13.41 2.51 14.43 2.84 C 15.45 3.16 16.13 4.13 16.1 5.2 C 16.82 5.57 17.21 6.37 17.05 7.17 C 16.88 7.96 16.21 8.55 15.4 8.6 L 9.8 8.6 C 9.3 8.56 8.85 8.27 8.61 7.82 C 8.37 7.38 8.36 6.85 8.6 6.4 Z", 0)]),
        ["drought"] = new("drought", Frame.Threat, [new("M 12 4.6 C 14.76 4.6 17 6.84 17 9.6 L 7 9.6 C 7 6.84 9.24 4.6 12 4.6 Z M 2 12 L 22 12 L 22 21.5 L 2 21.5 Z M 7.4 12 L 9.1 15.6 L 7.2 18.2 L 8.3 21.5 L 7.3 21.5 L 6.2 18.2 L 8 15.6 L 6.4 12 Z M 15.6 12 L 14.3 15.2 L 16.4 18.2 L 15.7 21.5 L 14.7 21.5 L 15.4 18.2 L 13.3 15.2 L 14.6 12 Z", 0), new("M 12 1 L 12 2.6 M 4.8 3.6 L 6 4.8 M 19.2 3.6 L 18 4.8 M 1.8 9.6 L 3.6 9.6 M 20.4 9.6 L 22.2 9.6", 1.6)]),
        ["landslide"] = new("landslide", Frame.Threat, [new("M 2 21.5 L 22 21.5 L 2 7.5 Z M 13.4 9.6 C 13.4 10.31 13.78 10.97 14.4 11.33 C 15.02 11.69 15.78 11.69 16.4 11.33 C 17.02 10.97 17.4 10.31 17.4 9.6 C 17.4 8.5 16.5 7.6 15.4 7.6 C 14.3 7.6 13.4 8.5 13.4 9.6 Z M 17.4 14.2 C 17.4 14.81 17.72 15.37 18.25 15.67 C 18.78 15.98 19.42 15.98 19.95 15.67 C 20.48 15.37 20.8 14.81 20.8 14.2 C 20.8 13.59 20.48 13.03 19.95 12.73 C 19.42 12.42 18.78 12.42 18.25 12.73 C 17.72 13.03 17.4 13.59 17.4 14.2 Z M 18.6 5.6 C 18.6 6.43 19.27 7.1 20.1 7.1 C 20.93 7.1 21.6 6.43 21.6 5.6 C 21.6 4.77 20.93 4.1 20.1 4.1 C 19.27 4.1 18.6 4.77 18.6 5.6 Z", 0)]),
        ["dust"] = new("dust", Frame.Threat, [new("M 2 8 L 13.5 8 C 15.16 8 16.5 6.66 16.5 5 C 16.5 3.34 15.16 2 13.5 2 C 11.84 2 10.5 3.34 10.5 5 M 2 13 L 18.5 13 C 20.16 13 21.5 14.34 21.5 16 C 21.5 17.66 20.16 19 18.5 19 C 16.84 19 15.5 17.66 15.5 16 M 2 18 L 9 18", 2), new("M 18.6 7.6 C 18.6 8.32 19.18 8.9 19.9 8.9 C 20.62 8.9 21.2 8.32 21.2 7.6 C 21.2 6.88 20.62 6.3 19.9 6.3 C 19.18 6.3 18.6 6.88 18.6 7.6 Z M 11 19 C 11 19.66 11.54 20.2 12.2 20.2 C 12.86 20.2 13.4 19.66 13.4 19 C 13.4 18.34 12.86 17.8 12.2 17.8 C 11.54 17.8 11 18.34 11 19 Z", 0)]),
        ["ice"] = new("ice", Frame.Threat, [new("M 12 2 L 12 22 M 3.3 7 L 20.7 17 M 3.3 17 L 20.7 7 M 9.5 3.6 L 12 6 L 14.5 3.6 M 9.5 20.4 L 12 18 L 14.5 20.4 M 3.6 10.4 L 6.6 9 L 6 5.6 M 20.4 13.6 L 17.4 15 L 18 18.4 M 3.6 13.6 L 6.6 15 L 6 18.4 M 20.4 10.4 L 17.4 9 L 18 5.6", 1.7)]),
        ["fire"] = new("fire", Frame.Threat, [new("M 12 2 C 13 5.5 17.5 8 17.5 13.5 C 18.74 15.33 18.76 17.72 17.56 19.57 C 16.36 21.42 14.17 22.38 12 22 C 9.83 22.38 7.64 21.42 6.44 19.57 C 5.24 17.72 5.26 15.33 6.5 13.5 C 7.2 14.8 8.1 15.5 9 15.7 C 8.5 11 10.5 7 12 2 Z M 12 13.5 C 13.2 14.9 14.2 16.1 14.2 17.5 C 14.2 18.72 13.22 19.7 12 19.7 C 10.78 19.7 9.8 18.72 9.8 17.5 C 9.8 16.1 10.8 14.9 12 13.5 Z", 0)]),
        ["target"] = new("target", Frame.Threat, [new("M 12 3.5 C 7.31 3.5 3.5 7.31 3.5 12 C 3.5 16.69 7.31 20.5 12 20.5 C 16.69 20.5 20.5 16.69 20.5 12 C 20.5 7.31 16.69 3.5 12 3.5 Z M 12 8 C 9.79 8 8 9.79 8 12 C 8 14.21 9.79 16 12 16 C 14.21 16 16 14.21 16 12 C 16 9.79 14.21 8 12 8 Z", 2), new("M 10.4 12 C 10.4 12.88 11.12 13.6 12 13.6 C 12.88 13.6 13.6 12.88 13.6 12 C 13.6 11.43 13.3 10.9 12.8 10.61 C 12.3 10.33 11.7 10.33 11.2 10.61 C 10.7 10.9 10.4 11.43 10.4 12 Z", 0)]),
        ["scope"] = new("scope", Frame.Threat, [new("M 12 5 C 8.13 5 5 8.13 5 12 C 5 15.87 8.13 19 12 19 C 15.87 19 19 15.87 19 12 C 19 8.13 15.87 5 12 5 Z M 12 1.5 L 12 6.5 M 12 17.5 L 12 22.5 M 1.5 12 L 6.5 12 M 17.5 12 L 22.5 12", 1.8)]),
        ["aid"] = new("aid", Frame.Threat, [new("M 12 21 C 12 21 3.5 15.8 3.5 10 C 3.52 7.99 4.8 6.2 6.7 5.53 C 8.6 4.86 10.72 5.45 12 7 C 13.28 5.45 15.4 4.86 17.3 5.53 C 19.2 6.2 20.48 7.99 20.5 10 C 20.5 15.8 12 21 12 21 Z M 11 9.6 L 13 9.6 L 13 11.8 L 15.2 11.8 L 15.2 13.8 L 13 13.8 L 13 16 L 11 16 L 11 13.8 L 8.8 13.8 L 8.8 11.8 L 11 11.8 Z", 0)]),
        ["converge"] = new("converge", Frame.Threat, [new("M 3.5 3.5 L 9 9 M 20.5 3.5 L 15 9 M 12 22 L 12 16", 2), new("M 8.6 12 C 8.6 13.21 9.25 14.34 10.3 14.94 C 11.35 15.55 12.65 15.55 13.7 14.94 C 14.75 14.34 15.4 13.21 15.4 12 C 15.4 10.12 13.88 8.6 12 8.6 C 10.12 8.6 8.6 10.12 8.6 12 Z M 3 3 L 7.2 3 L 3 7.2 Z M 21 3 L 16.8 3 L 21 7.2 Z M 9.6 21.5 L 14.4 21.5 L 12 24 Z", 0)]),
        ["people"] = new("people", Frame.Own, [new("M 8.5 3 C 10.38 3 11.9 4.52 11.9 6.4 C 11.9 8.28 10.38 9.8 8.5 9.8 C 6.62 9.8 5.1 8.28 5.1 6.4 C 5.1 4.52 6.62 3 8.5 3 Z M 1.5 19.5 C 1.5 16.2 4.2 13.5 7.5 13.5 L 9.7 13.5 C 10.8 13.5 11.8 13.8 12.7 14.3 C 11.75 15.87 11.56 17.78 12.2 19.5 L 1.5 19.5 Z", 0), new("M 17.5 11 C 15.79 11.02 14.27 12.12 13.74 13.75 C 13.2 15.38 13.77 17.17 15.14 18.2 C 16.51 19.23 18.39 19.27 19.8 18.3 L 21.8 20.3 L 23 19.1 L 21 17.1 C 21.77 15.85 21.8 14.28 21.07 13.01 C 20.34 11.74 18.97 10.96 17.5 11 Z M 17.5 12.8 C 18.72 12.8 19.7 13.78 19.7 15 C 19.7 16.22 18.72 17.2 17.5 17.2 C 16.28 17.2 15.3 16.22 15.3 15 C 15.3 13.78 16.28 12.8 17.5 12.8 Z", 0)]),
        ["cases"] = new("cases", Frame.Own, [new("M 2 5.5 C 2 4.67 2.67 4 3.5 4 L 8.5 4 L 10.5 6.5 L 20.5 6.5 C 21.33 6.5 22 7.17 22 8 L 22 18.5 C 22 19.33 21.33 20 20.5 20 L 3.5 20 C 2.67 20 2 19.33 2 18.5 Z M 6 11.5 L 13 11.5 L 13 13.3 L 6 13.3 Z M 6 14.8 L 10.5 14.8 L 10.5 16.6 L 6 16.6 Z", 0)]),
        ["note"] = new("note", Frame.Own, [new("M 12 1.5 C 16.14 1.5 19.5 4.86 19.5 9 C 19.5 14.5 12 22.5 12 22.5 C 12 22.5 4.5 14.5 4.5 9 C 4.5 4.86 7.86 1.5 12 1.5 Z M 8.5 6.6 L 15.5 6.6 L 15.5 8.3 L 8.5 8.3 Z M 8.5 9.8 L 13.5 9.8 L 13.5 11.5 L 8.5 11.5 Z", 0)]),
        ["streetview"] = new("streetview", Frame.Own, [new("M 12 1.5 C 13.44 1.5 14.6 2.66 14.6 4.1 C 14.6 5.54 13.44 6.7 12 6.7 C 10.56 6.7 9.4 5.54 9.4 4.1 C 9.4 2.66 10.56 1.5 12 1.5 Z M 9.3 8 L 14.7 8 L 15.8 15.4 L 13.8 15.4 L 13.2 21 L 10.8 21 L 10.2 15.4 L 8.2 15.4 Z", 0), new("M 6.5 19.2 C 4 19.7 2.5 20.4 2.5 21.2 C 2.5 22.4 6.7 23 12 23 C 17.3 23 21.5 22.4 21.5 21.2 C 21.5 20.4 20 19.7 17.5 19.2", 1.5)]),
    };

    public static Glyph Get(string? id) => id is not null && All.TryGetValue(id, out var glyph) ? glyph : All[Fallback];

    // The commands of a path, for a renderer that builds shapes one segment at a time (the Mac).
    public static IReadOnlyList<Command> Commands(string path)
    {
        var commands = new List<Command>();
        var tokens = path.Split(' ', StringSplitOptions.RemoveEmptyEntries);
        for (var i = 0; i < tokens.Length;)
        {
            var op = tokens[i][0];
            var count = op switch
            {
                'M' or 'L' => 2,
                'C' => 6,
                'Z' => 0,
                _ => throw new FormatException($"Unexpected path command '{tokens[i]}'."),
            };
            if (tokens[i].Length != 1 || i + count >= tokens.Length + (count == 0 ? 1 : 0))
                throw new FormatException($"Path command '{tokens[i]}' is incomplete.");
            var points = new double[count];
            for (var k = 0; k < count; k++) points[k] = double.Parse(tokens[i + 1 + k], NumberStyles.Float, CultureInfo.InvariantCulture);
            commands.Add(new Command(op, points));
            i += 1 + count;
        }
        return commands;
    }

    // overwatch-glyphs.js: this catalogue for the web globe.
    public static string ToJavaScript()
    {
        static string N(double value) => value.ToString("0.###", CultureInfo.InvariantCulture);
        static string Key(Frame frame) => frame.ToString().ToLowerInvariant();
        var js = new StringBuilder();
        js.Append("// Generated from OverwatchGlyphs.cs (Application/Overwatch): edit that file, not this one.\n");
        js.Append("// OverwatchGlyphsTests fails while the two differ and prints the new text.\n");
        js.Append("window.gwsOverwatchGlyphs = Object.freeze({\n");
        js.Append("    box: ").Append(N(Box)).Append(", movingBox: ").Append(N(MovingBox))
          .Append(", pixels: ").Append(N(Pixels)).Append(", prominentPixels: ").Append(N(ProminentPixels)).Append(",\n");
        js.Append("    ringWidth: ").Append(N(RingWidth)).Append(", selectedRingWidth: ").Append(N(SelectedRingWidth))
          .Append(", bracketWidth: ").Append(N(BracketWidth)).Append(", leaderWidth: ").Append(N(LeaderWidth)).Append(",\n");
        js.Append("    core: '").Append(Core).Append("', bright: '").Append(Bright).Append("',\n");
        js.Append("    brackets: '").Append(Brackets).Append("', leader: '").Append(Leader).Append("',\n");
        js.Append("    clusterHeight: ").Append(N(ClusterHeight)).Append(", clusterFontPixels: ").Append(N(ClusterFontPixels)).Append(",\n");
        js.Append("    closeMetres: ").Append(N(CloseMetres)).Append(", silhouettePixels: ").Append(N(SilhouettePixels))
          .Append(", silhouetteEdge: '").Append(SilhouetteEdge).Append("', silhouetteEdgeWidth: ").Append(N(SilhouetteEdgeWidth))
          .Append(", tagFontPixels: ").Append(N(TagFontPixels)).Append(",\n");
        js.Append("    fallback: '").Append(Fallback).Append("',\n");
        js.Append("    frames: {\n");
        foreach (var (frame, path) in Frames) js.Append("        ").Append(Key(frame)).Append(": '").Append(path).Append("',\n");
        js.Append("    },\n    placement: {\n");
        foreach (var (frame, (x, y, scale)) in Placement)
            js.Append("        ").Append(Key(frame)).Append(": [").Append(N(x)).Append(", ").Append(N(y)).Append(", ").Append(N(scale)).Append("],\n");
        js.Append("    },\n    glyphs: {\n");
        foreach (var glyph in All.Values)
        {
            js.Append("        '").Append(glyph.Id).Append("': { frame: '").Append(Key(glyph.Frame)).Append("', parts: [");
            js.Append(string.Join(", ", glyph.Parts.Select(p => "['" + p.Path + "', " + N(p.Stroke) + "]")));
            js.Append("] },\n");
        }
        js.Append("    }\n});\n");
        return js.ToString();
    }
}
