using AwesomeAssertions;
using PolyTerm.App.Icons.Svg;
using SkiaSharp;

namespace PolyTerm.App.Tests;

/// <summary>
/// How the SVG tests compare a drawing with a reference picture (<see cref="SvgCaseTests"/>, <see cref="SvgGoldenTests"/>).
/// A drawing matches as in the spike (issue #571): at most 2% of its pixels differ from the reference by more than 48 of
/// 255 in some channel, both drawn over mid grey.
/// </summary>
internal static class SvgPictureCompare
{
    /// <summary>The most pixels (%) that may differ.</summary>
    public const double MostPixelsMayDiffer = 2;

    /// <summary>How far a channel may differ (of 255) before the pixel counts as different.</summary>
    public const int DifferenceThreshold = 48;

    /// <summary>
    /// Draws the file as the references were made: the file's own box stretched onto the reference's whole number of
    /// pixels, <paramref name="current"/> as the colour of <c>currentColor</c>.
    /// </summary>
    public static SKBitmap DrawLikeTheReference(SvgDocument doc, int width, int height, SKColor current)
    {
        using var surface = SKSurface.Create(new SKImageInfo(width, height, SKColorType.Rgba8888, SKAlphaType.Premul));
        surface.Canvas.Clear(SKColors.Transparent);
        surface.Canvas.Scale((float)(width / doc.Width), (float)(height / doc.Height));
        SvgPainter.Draw(surface.Canvas, doc, new SKRect(0, 0, (float)doc.Width, (float)doc.Height), current)
            .Should().Be(SvgDrawResult.Drawn);
        return SKBitmap.FromImage(surface.Snapshot());
    }

    /// <summary>The share (%) of pixels that differ by more than the threshold in some channel, both over mid grey.</summary>
    public static double DifferingShare(SKBitmap a, SKBitmap b)
    {
        a.Width.Should().Be(b.Width);
        a.Height.Should().Be(b.Height);
        var differing = 0;
        for (var y = 0; y < a.Height; y++)
        {
            for (var x = 0; x < a.Width; x++)
            {
                var (ar, ag, ab) = OverGrey(a.GetPixel(x, y));
                var (br, bg, bb) = OverGrey(b.GetPixel(x, y));
                if (Math.Max(Math.Abs(ar - br), Math.Max(Math.Abs(ag - bg), Math.Abs(ab - bb))) > DifferenceThreshold) differing++;
            }
        }

        return 100.0 * differing / (a.Width * a.Height);
    }

    private static (int R, int G, int B) OverGrey(SKColor c)
    {
        var alpha = c.Alpha / 255.0;
        return ((int)((c.Red * alpha) + (128 * (1 - alpha))), (int)((c.Green * alpha) + (128 * (1 - alpha))), (int)((c.Blue * alpha) + (128 * (1 - alpha))));
    }
}
