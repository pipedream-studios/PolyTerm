using AwesomeAssertions;
using PolyTerm.App.Icons.Svg;
using SkiaSharp;
using Xunit;

namespace PolyTerm.App.Tests;

/// <summary>
/// Real icons as golden files (issue #603): a few dozen from nine open icon packs (<c>SvgGoldens/README.md</c> says which,
/// at what commit and under which licence), each with the picture resvg draws of it, compared by number as
/// <see cref="SvgPictureCompare"/> describes. Outline sets that follow <c>currentColor</c>, filled sets with
/// <c>evenodd</c> and arcs, clip paths, and logos with gradients, masks, filters and blend modes. A change to the reader
/// or the painter that alters how one of them looks fails here.
/// </summary>
public sealed class SvgGoldenTests
{
    private static string Folder => Path.Combine(AppContext.BaseDirectory, "SvgGoldens");

    /// <summary>The icons that draw in the colour the theme gives them, by name: the pack's files say <c>currentColor</c>.</summary>
    private static readonly string[] FollowTheTheme =
    [
        "lucide-terminal", "lucide-server", "lucide-folder-open", "lucide-network", "tabler-plug-connected", "tabler-terminal-2",
        "tabler-device-desktop-filled", "phosphor-terminal-window", "phosphor-hard-drives", "bootstrap-hdd-network",
        "bootstrap-shield-lock-fill", "bootstrap-terminal-fill", "radix-gear", "radix-lock-closed", "iconoir-priority-high",
    ];

    private static List<string> IconNames() =>
        [.. Directory.GetFiles(Folder, "*.svg").Select(f => Path.GetFileNameWithoutExtension(f)).Order(StringComparer.Ordinal)];

    public static TheoryData<string> Icons() => [.. IconNames()];

    public static TheoryData<string> ThemeIcons() => [.. FollowTheTheme];

    public static TheoryData<string> LogoIcons() =>
        [.. Directory.GetFiles(Folder, "devicon-*.svg").Select(f => Path.GetFileNameWithoutExtension(f)).Order(StringComparer.Ordinal)];

    private static SvgDocument Read(string name) => SvgReader.Read(name + ".svg", File.ReadAllBytes(Path.Combine(Folder, name + ".svg")));

    [Theory]
    [MemberData(nameof(Icons))]
    public void Draws_as_the_reference_does(string name)
    {
        var doc = Read(name);
        using var reference = SKBitmap.Decode(Path.Combine(Folder, name + ".png"));
        using var drawn = SvgPictureCompare.DrawLikeTheReference(doc, reference.Width, reference.Height, new SKColor(0, 0, 0));

        SvgPictureCompare.DifferingShare(reference, drawn).Should().BeLessThanOrEqualTo(SvgPictureCompare.MostPixelsMayDiffer, $"{name} against its reference picture");
    }

    [Theory]
    [MemberData(nameof(ThemeIcons))]
    public void An_icon_that_says_currentColor_follows_the_colour_it_is_given(string name)
    {
        var doc = Read(name);
        doc.HasFixedColour.Should().BeFalse($"{name} says currentColor everywhere and has no colour of its own");
        using var red = SvgPictureCompare.DrawLikeTheReference(doc, 64, 64, new SKColor(200, 0, 0));
        using var blue = SvgPictureCompare.DrawLikeTheReference(doc, 64, 64, new SKColor(0, 0, 200));

        var inked = 0;
        for (var y = 0; y < 64; y++)
        {
            for (var x = 0; x < 64; x++)
            {
                var r = red.GetPixel(x, y);
                var b = blue.GetPixel(x, y);
                b.Alpha.Should().Be(r.Alpha, $"{name} at ({x}, {y}): the colour changes nothing but the colour");
                if (r.Alpha == 0) continue;
                inked++;

                // Premultiplied pixels of a pure red or blue: the other channels stay zero, whatever the coverage.
                (r.Green, r.Blue).Should().Be(((byte)0, (byte)0), $"{name} at ({x}, {y}) in red");
                (b.Red, b.Green).Should().Be(((byte)0, (byte)0), $"{name} at ({x}, {y}) in blue");
            }
        }

        inked.Should().BeGreaterThan(50, $"{name} draws something");
    }

    [Theory]
    [MemberData(nameof(LogoIcons))]
    public void An_icon_with_colours_of_its_own_ignores_the_colour_it_is_given(string name)
    {
        var doc = Read(name);
        using var black = SvgPictureCompare.DrawLikeTheReference(doc, 64, 64, new SKColor(0, 0, 0));
        using var red = SvgPictureCompare.DrawLikeTheReference(doc, 64, 64, new SKColor(200, 0, 0));

        SvgPictureCompare.DifferingShare(black, red).Should().Be(0, $"{name} doesn't use currentColor");
    }

    [Fact]
    public void The_comparison_notices_a_drawing_that_is_wrong()
    {
        // One icon against another's picture, and against its own picture with the wrong colour.
        using var terminal = SKBitmap.Decode(Path.Combine(Folder, "lucide-terminal.png"));
        using var server = SvgPictureCompare.DrawLikeTheReference(Read("lucide-server"), terminal.Width, terminal.Height, new SKColor(0, 0, 0));
        SvgPictureCompare.DifferingShare(terminal, server).Should().BeGreaterThan(SvgPictureCompare.MostPixelsMayDiffer);

        using var white = SvgPictureCompare.DrawLikeTheReference(Read("lucide-terminal"), terminal.Width, terminal.Height, new SKColor(255, 255, 255));
        SvgPictureCompare.DifferingShare(terminal, white).Should().BeGreaterThan(SvgPictureCompare.MostPixelsMayDiffer);
    }

    [Fact]
    public void The_golden_files_are_all_there()
    {
        // A glob that finds nothing would pass every case above.
        var names = IconNames();
        names.Should().HaveCountGreaterThanOrEqualTo(38);
        foreach (var name in names) File.Exists(Path.Combine(Folder, name + ".png")).Should().BeTrue($"{name} has its reference picture");
        foreach (var name in FollowTheTheme) names.Should().Contain(name);

        // Every pack copied from has its licence beside the files, and the README says where each came from.
        var readme = File.ReadAllText(Path.Combine(Folder, "README.md"));
        foreach (var pack in names.Select(n => n[..n.IndexOf('-', StringComparison.Ordinal)]).Distinct())
        {
            File.Exists(Path.Combine(Folder, "licences", pack + ".txt")).Should().BeTrue($"{pack} has its licence file");
            readme.Should().Contain(pack);
        }
    }
}
