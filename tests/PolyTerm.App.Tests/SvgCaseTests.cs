using AwesomeAssertions;
using PolyTerm.App.Icons.Svg;
using SkiaSharp;
using Xunit;

namespace PolyTerm.App.Tests;

/// <summary>
/// The simple-icon cases of the SVG spike (issue #571, <c>SvgCases</c>) drawn by the painter (issue #600): one file for
/// each construct (path commands, transforms, styles, <c>use</c>, clip paths, dashes) and twelve gradient set-ups. Each has
/// the picture resvg draws of it, 64 pixels on the longer side. A drawing matches as in the spike: at most 2% of its
/// pixels differ from the reference by more than 48 of 255 in some channel, both drawn over mid grey.
/// The <c>fx</c> cases (issue #601) are our own: masks, filters and blend modes, one construct each. Their references are
/// resvg's, except <c>fx13_composite_ops</c>, which is Chromium's because resvg ends that filter's region a pixel later
/// than the spec and the browsers do. Both agree with the painter on every other <c>fx</c> case.
/// </summary>
public sealed class SvgCaseTests
{
    private const double MostPixelsMayDiffer = 2;
    private const int DifferenceThreshold = 48;

    /// <summary>What the reader refuses on purpose: <c>hsl()</c> colours, lengths in <c>%</c> and <c>em</c>, and text.</summary>
    private static readonly HashSet<string> Refused = ["m13_rgb_colours", "m14_percent_units", "m15_em_units", "m16_text"];

    private static string Folder => Path.Combine(AppContext.BaseDirectory, "SvgCases");

    public static TheoryData<string> Cases() =>
        [.. Directory.GetFiles(Folder, "*.svg").Select(f => Path.GetFileNameWithoutExtension(f)).Order(StringComparer.Ordinal)];

    [Theory]
    [MemberData(nameof(Cases))]
    public void Draws_as_the_reference_does(string name)
    {
        var svg = File.ReadAllBytes(Path.Combine(Folder, name + ".svg"));
        if (Refused.Contains(name))
        {
            var refuse = () => SvgReader.Read(name + ".svg", svg);
            refuse.Should().Throw<SvgRefusedException>();
            return;
        }

        var doc = SvgReader.Read(name + ".svg", svg);
        using var reference = SKBitmap.Decode(Path.Combine(Folder, name + ".png"));
        using var surface = SKSurface.Create(new SKImageInfo(reference.Width, reference.Height, SKColorType.Rgba8888, SKAlphaType.Premul));
        surface.Canvas.Clear(SKColors.Transparent);

        // The reference is a whole number of pixels, so the file's own box is stretched onto it, as the spike did.
        surface.Canvas.Scale((float)(reference.Width / doc.Width), (float)(reference.Height / doc.Height));
        SvgPainter.Draw(surface.Canvas, doc, new SKRect(0, 0, (float)doc.Width, (float)doc.Height), new SKColor(0, 0, 0))
            .Should().Be(SvgDrawResult.Drawn);

        using var drawn = SKBitmap.FromImage(surface.Snapshot());
        DifferingShare(reference, drawn).Should().BeLessThanOrEqualTo(MostPixelsMayDiffer, $"{name} against its reference picture");
    }

    [Fact]
    public void The_cases_are_all_there()
    {
        // A glob that finds nothing would pass every case above.
        Cases().Count.Should().BeGreaterThanOrEqualTo(41 + 22);
        Directory.GetFiles(Folder, "fx*.svg").Should().HaveCount(22);
        foreach (var name in Refused) File.Exists(Path.Combine(Folder, name + ".svg")).Should().BeTrue(name);
    }

    [Fact]
    public void The_comparison_notices_a_drawing_that_is_wrong()
    {
        // m09 with its clip path left out: the whole square instead of a circle, far more than 2% off.
        using var reference = SKBitmap.Decode(Path.Combine(Folder, "m09_clip.png"));
        var doc = SvgReader.Read("clip.svg", "<svg xmlns=\"http://www.w3.org/2000/svg\" viewBox=\"0 0 32 32\"><rect width=\"32\" height=\"32\" fill=\"#c00\"/></svg>");
        using var surface = SKSurface.Create(new SKImageInfo(reference.Width, reference.Height, SKColorType.Rgba8888, SKAlphaType.Premul));
        SvgPainter.Draw(surface.Canvas, doc, new SKRect(0, 0, reference.Width, reference.Height), new SKColor(0, 0, 0));
        using var drawn = SKBitmap.FromImage(surface.Snapshot());

        DifferingShare(reference, drawn).Should().BeGreaterThan(MostPixelsMayDiffer);
    }

    /// <summary>The share (%) of pixels that differ by more than the threshold in some channel, both over mid grey.</summary>
    private static double DifferingShare(SKBitmap a, SKBitmap b)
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
