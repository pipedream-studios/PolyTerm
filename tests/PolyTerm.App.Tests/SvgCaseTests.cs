using AwesomeAssertions;
using PolyTerm.App.Icons.Svg;
using SkiaSharp;
using Xunit;

namespace PolyTerm.App.Tests;

/// <summary>
/// The simple-icon cases of the SVG spike (issue #571, <c>SvgCases</c>) drawn by the painter (issue #600): one file for
/// each construct (path commands, transforms, styles, <c>use</c>, clip paths, dashes) and twelve gradient set-ups. Each has
/// the picture resvg draws of it, 64 pixels on the longer side, compared as <see cref="SvgPictureCompare"/> describes.
/// The <c>fx</c> cases (issue #601) are our own: masks, filters and blend modes, one construct each. Their references are
/// resvg's, except <c>fx13_composite_ops</c>, which is Chromium's because resvg ends that filter's region a pixel later
/// than the spec and the browsers do. Both agree with the painter on every other <c>fx</c> case.
/// Real icons are in <see cref="SvgGoldenTests"/>.
/// </summary>
public sealed class SvgCaseTests
{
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

        // The reference is a whole number of pixels, so the file's own box is stretched onto it, as the spike did.
        using var drawn = SvgPictureCompare.DrawLikeTheReference(doc, reference.Width, reference.Height, new SKColor(0, 0, 0));
        SvgPictureCompare.DifferingShare(reference, drawn).Should().BeLessThanOrEqualTo(SvgPictureCompare.MostPixelsMayDiffer, $"{name} against its reference picture");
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
        using var drawn = SvgPictureCompare.DrawLikeTheReference(doc, reference.Width, reference.Height, new SKColor(0, 0, 0));

        SvgPictureCompare.DifferingShare(reference, drawn).Should().BeGreaterThan(SvgPictureCompare.MostPixelsMayDiffer);
    }
}
