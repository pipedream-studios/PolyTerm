using System.Diagnostics;
using System.Globalization;
using System.Text;
using AwesomeAssertions;
using PolyTerm.App.Icons.Svg;
using Xunit;

namespace PolyTerm.App.Tests;

/// <summary>
/// The SVG reader (issue #599): what it draws, what it refuses by name, and its limits. Nothing here needs a window.
/// The hostile files are in <see cref="SvgHostileFileTests"/>, every reason a file is refused for in
/// <see cref="SvgRefusalMessageTests"/> and the real icons in <see cref="SvgGoldenTests"/> (issue #603).
/// </summary>
public sealed class SvgReaderTests
{
    private const string Open = "<svg xmlns=\"http://www.w3.org/2000/svg\" xmlns:xlink=\"http://www.w3.org/1999/xlink\" viewBox=\"0 0 24 24\">";
    private const string Close = "</svg>";

    private static SvgDocument Read(string body, string open = Open) => SvgReader.Read("icons/test.svg", open + body + Close);

    private static SvgNode Only(string body, string open = Open) => Read(body, open).Root.Children.Single();

    private static (double X, double Y) Apply(SvgMatrix m, double x, double y) =>
        ((x * m.M11) + (y * m.M21) + m.M31, (x * m.M12) + (y * m.M22) + m.M32);

    private static void Refused(string svg, string reason)
    {
        var act = () => SvgReader.Read("icons/test.svg", svg);
        act.Should().Throw<SvgRefusedException>().Which.Message.Should().StartWith("\"icons/test.svg\": ").And.Contain(reason);
    }

    private static void RefusedBody(string body, string reason) => Refused(Open + body + Close, reason);

    // ---- what is drawn --------------------------------------------------------------------------------

    [Fact]
    public void Reads_the_size_from_viewBox_width_and_height()
    {
        var a = Read("", "<svg xmlns=\"http://www.w3.org/2000/svg\" viewBox=\"0 0 24 12\">");
        (a.Width, a.Height, a.ViewBox).Should().Be((24, 12, new SvgRect(0, 0, 24, 12)));

        var b = Read("", "<svg xmlns=\"http://www.w3.org/2000/svg\" width=\"1in\" height=\"0.5in\">");
        (b.Width, b.Height, b.ViewBox).Should().Be((96, 48, new SvgRect(0, 0, 96, 48)));

        // One side only: the other follows the viewBox's shape. A percentage is no size.
        var c = Read("", "<svg xmlns=\"http://www.w3.org/2000/svg\" width=\"48\" height=\"100%\" viewBox=\"0 0 24 12\">");
        (c.Width, c.Height).Should().Be((48, 24));
    }

    [Theory]
    [InlineData("10mm", 10 * 96 / 25.4)]
    [InlineData("1cm", 96 / 2.54)]
    [InlineData("2pt", 2 * 96 / 72.0)]
    [InlineData("1pc", 16)]
    [InlineData("12px", 12)]
    [InlineData("12", 12)]
    public void Reads_absolute_length_units(string width, double px)
    {
        var doc = Read("", $"<svg xmlns=\"http://www.w3.org/2000/svg\" width=\"{width}\" height=\"{width}\">");
        doc.Width.Should().BeApproximately(px, 1e-9);
    }

    [Fact]
    public void Preserve_aspect_ratio_none_stretches()
    {
        Read("", Open.Replace("viewBox", "preserveAspectRatio=\"none\" viewBox", StringComparison.Ordinal)).StretchToFit.Should().BeTrue();
        Read("").StretchToFit.Should().BeFalse();
    }

    [Fact]
    public void Draws_each_basic_shape_as_a_path()
    {
        var rect = Only("<rect x=\"1\" y=\"2\" width=\"10\" height=\"20\"/>").Shape!;
        rect.Ops.Should().Equal(SvgPathOp.Move, SvgPathOp.Line, SvgPathOp.Line, SvgPathOp.Line, SvgPathOp.Close);
        rect.Values.Should().Equal(1, 2, 11, 2, 11, 22, 1, 22);

        var rounded = Only("<rect width=\"10\" height=\"10\" rx=\"2\"/>").Shape!;
        rounded.Ops.Count(o => o == SvgPathOp.Arc).Should().Be(4);
        // A radius bigger than half the side is cut down to it, and a missing ry takes rx.
        Only("<rect width=\"10\" height=\"10\" rx=\"50\"/>").Shape!.Values.Should().Contain(5);

        var circle = Only("<circle cx=\"12\" cy=\"12\" r=\"5\"/>").Shape!;
        circle.Ops.Should().Equal(SvgPathOp.Move, SvgPathOp.Arc, SvgPathOp.Arc, SvgPathOp.Close);
        circle.Values.Take(2).Should().Equal(17, 12); // starts at the right-most point, as a browser does

        Only("<ellipse cx=\"5\" cy=\"5\" rx=\"4\" ry=\"2\"/>").Shape!.Ops.Should().HaveCount(4);
        Only("<line x1=\"1\" y1=\"2\" x2=\"3\" y2=\"4\"/>").Shape!.Values.Should().Equal(1, 2, 3, 4);
        Only("<polyline points=\"1,2 3,4 5,6\"/>").Shape!.Ops.Should().Equal(SvgPathOp.Move, SvgPathOp.Line, SvgPathOp.Line);
        Only("<polygon points=\"1 2 3 4 5 6\"/>").Shape!.Ops.Last().Should().Be(SvgPathOp.Close);
        // An odd number of coordinates drops the last. Too few draws nothing.
        Only("<polyline points=\"1 2 3 4 5\"/>").Shape!.Values.Should().Equal(1, 2, 3, 4);
        Only("<polyline points=\"1 2\"/>").Shape.Should().BeNull();
        Only("<rect width=\"0\" height=\"5\"/>").Shape.Should().BeNull();
        Only("<circle r=\"0\"/>").Shape.Should().BeNull();
    }

    [Fact]
    public void Path_data_is_made_absolute()
    {
        // A relative m after z starts from the subpath's start, not from the last point.
        var p = Only("<path d=\"M10 10 l5 0 z m3 3 l1 1\"/>").Shape!;
        p.Ops.Should().Equal(SvgPathOp.Move, SvgPathOp.Line, SvgPathOp.Close, SvgPathOp.Move, SvgPathOp.Line);
        p.Values.Should().Equal(10, 10, 15, 10, 13, 13, 14, 14);

        // H and V, and pairs after a moveto being linetos.
        Only("<path d=\"M1 1 H5 V7 m1 1 2 2\"/>").Shape!.Values.Should().Equal(1, 1, 5, 1, 5, 7, 6, 8, 8, 10);

        // S and T reflect the last control point; with no curve before them the control point is the current point.
        Only("<path d=\"M0 0 C1 1 2 2 3 3 S5 5 6 6\"/>").Shape!.Values.Skip(8).Should().Equal(4, 4, 5, 5, 6, 6);
        Only("<path d=\"M0 0 Q1 1 2 0 T4 0\"/>").Shape!.Values.Skip(6).Should().Equal(3, -1, 4, 0);
        Only("<path d=\"M0 0 S5 5 6 6\"/>").Shape!.Values.Skip(2).Should().Equal(0, 0, 5, 5, 6, 6);
    }

    [Fact]
    public void Path_data_in_the_compact_forms_minifiers_write()
    {
        // The flags need no separator, and a second dot starts a new number.
        var arc = Only("<path d=\"M0 0a1 1 0 00.5.5\"/>").Shape!;
        arc.Ops.Should().Equal(SvgPathOp.Move, SvgPathOp.Arc);
        arc.Values.Skip(2).Should().Equal(1, 1, 0, 0, 0, .5, .5);
        Only("<path d=\"M0,0L1-1-2-2\"/>").Shape!.Values.Should().Equal(0, 0, 1, -1, -2, -2);
        Only("<path d=\"M1e1 2E-1L.5.25\"/>").Shape!.Values.Should().Equal(10, .2, .5, .25);
        // An arc with a zero radius is a straight line.
        Only("<path d=\"M0 0A0 5 0 0 1 4 4\"/>").Shape!.Ops.Should().Equal(SvgPathOp.Move, SvgPathOp.Line);
        Only("<path d=\"\"/>").Shape.Should().BeNull();
        Only("<path d=\"M5 5\"/>").Shape.Should().BeNull();
    }

    [Theory]
    [InlineData("L1 1")]            // no moveto
    [InlineData("M0 0 Z 5 5")]      // numbers after z
    [InlineData("M0 0 L1")]         // a number short
    [InlineData("M0 0 X1 1")]       // not a command
    [InlineData("M0 0 A1 1 0 2 0 1 1")] // flag 2
    [InlineData("M0 0 L1e999 1")]   // not finite
    [InlineData("M0 0 L2000000000 1")] // beyond the largest number
    public void Bad_path_data_refuses_the_file(string d) => RefusedBody($"<path d=\"{d}\"/>", "path data");

    [Fact]
    public void Transforms_apply_right_to_left_and_may_be_written_without_spaces()
    {
        var m = Only("<g transform=\"translate(10,20)rotate(90)scale(2)\"/>").Transform;
        var (x, y) = Apply(m, 1, 0);
        x.Should().BeApproximately(10, 1e-9);
        y.Should().BeApproximately(22, 1e-9);

        Apply(Only("<g transform=\"matrix(1 0 0 1 5 6)\"/>").Transform, 0, 0).Should().Be((5, 6));
        Apply(Only("<g transform=\"translate(3)\"/>").Transform, 0, 0).Should().Be((3, 0));
        Apply(Only("<g transform=\"scale(2 3)\"/>").Transform, 1, 1).Should().Be((2, 3));
        var around = Apply(Only("<g transform=\"rotate(180 5 5)\"/>").Transform, 0, 0);
        around.X.Should().BeApproximately(10, 1e-9);
        around.Y.Should().BeApproximately(10, 1e-9);
        Apply(Only("<g transform=\"skewX(45)\"/>").Transform, 0, 1).X.Should().BeApproximately(1, 1e-9);
        Apply(Only("<g transform=\"skewY(45)\"/>").Transform, 1, 0).Y.Should().BeApproximately(1, 1e-9);
        Only("<g/>").Transform.IsIdentity.Should().BeTrue();
    }

    [Theory]
    [InlineData("scale()")]
    [InlineData("translate(1,2,3)")]
    [InlineData("rotate(1 2)")]
    [InlineData("scale(2")]
    [InlineData("shear(2)")]
    [InlineData("matrix(1 2 3)")]
    public void Bad_transforms_refuse_the_file(string transform) => RefusedBody($"<g transform=\"{transform}\"/>", "transform");

    [Fact]
    public void Reads_each_kind_of_colour()
    {
        SvgColor Fill(string value) => ((SvgSolidPaint)Only($"<rect width=\"1\" height=\"1\" fill=\"{value}\"/>").Fill).Color;
        Fill("#f80").Should().Be(new SvgColor(255, 0xFF, 0x88, 0x00));
        Fill("#f808").Should().Be(new SvgColor(0x88, 0xFF, 0x88, 0x00));
        Fill("#112233").Should().Be(new SvgColor(255, 0x11, 0x22, 0x33));
        Fill("#11223344").Should().Be(new SvgColor(0x44, 0x11, 0x22, 0x33));
        Fill("rgb(1, 2, 3)").Should().Be(new SvgColor(255, 1, 2, 3));
        Fill("rgb(100% 0% 50%)").Should().Be(new SvgColor(255, 255, 0, 128));
        Fill("rgba(1,2,3,0.5)").Should().Be(new SvgColor(128, 1, 2, 3));
        Fill("rgb(1 2 3 / 50%)").Should().Be(new SvgColor(128, 1, 2, 3));
        Fill("transparent").A.Should().Be(0);
        Fill("RebeccaPurple").Should().Be(new SvgColor(255, 0x66, 0x33, 0x99));
        Fill("var(--fill-0, #B88CD9)").Should().Be(new SvgColor(255, 0xB8, 0x8C, 0xD9));
        Only("<rect width=\"1\" height=\"1\" fill=\"none\"/>").Fill.Should().Be(SvgNonePaint.Instance);
        // Black unless the file says otherwise, and no stroke.
        var plain = Only("<rect width=\"1\" height=\"1\"/>");
        plain.Fill.Should().Be(new SvgSolidPaint(SvgColor.Black));
        plain.Stroke.Should().Be(SvgNonePaint.Instance);
    }

    [Theory]
    [InlineData("hsl(0 0% 0%)")]
    [InlineData("#12")]
    [InlineData("#gggggg")]
    [InlineData("rgb(1,2)")]
    [InlineData("rgb(a,b,c)")]
    [InlineData("var(--x)")]
    [InlineData("notacolour")]
    [InlineData("context-fill")]
    public void A_colour_that_is_not_supported_refuses_the_file(string value) => RefusedBody($"<rect width=\"1\" height=\"1\" fill=\"{value}\"/>", "fill");

    [Fact]
    public void Style_comes_from_attributes_then_rules_then_the_style_attribute()
    {
        const string rules = "<style>.a{fill:#00f} #x{fill:#0f0} rect{fill:#f00} .a.b{stroke:#111}</style>";
        SvgColor Fill(SvgNode n) => ((SvgSolidPaint)n.Fill).Color;
        var doc = Read(rules + """
            <rect id="p" width="1" height="1" fill="#fff"/>
            <rect id="q" class="a" width="1" height="1"/>
            <rect id="x" class="a" width="1" height="1"/>
            <rect id="s" class="a" width="1" height="1" style="fill:#abc"/>
            <rect class="a b" width="1" height="1"/>
            """);
        var c = doc.Root.Children;
        Fill(c[0]).Should().Be(new SvgColor(255, 255, 0, 0));   // the rule beats the attribute
        Fill(c[1]).Should().Be(new SvgColor(255, 0, 0, 255));   // a class beats a tag
        Fill(c[2]).Should().Be(new SvgColor(255, 0, 255, 0));   // an id beats a class
        Fill(c[3]).Should().Be(new SvgColor(255, 0xAA, 0xBB, 0xCC)); // the style attribute beats all
        c[4].Stroke.Should().Be(new SvgSolidPaint(new SvgColor(255, 0x11, 0x11, 0x11)));
    }

    [Fact]
    public void Properties_are_inherited_and_the_stroke_is_read()
    {
        var g = Only("""
            <g fill="none" stroke="#123" stroke-width="2px" stroke-linecap="round" stroke-linejoin="bevel" stroke-miterlimit="8"
               stroke-dasharray="3 1 2" stroke-dashoffset="1" stroke-opacity="50%" fill-rule="evenodd" shape-rendering="crispEdges"
               paint-order="stroke"><rect width="4" height="4"/></g>
            """);
        var n = g.Children.Single();
        n.Fill.Should().Be(SvgNonePaint.Instance);
        n.Stroke.Should().Be(new SvgSolidPaint(new SvgColor(255, 0x11, 0x22, 0x33)));
        (n.StrokeWidth, n.Cap, n.Join, n.MiterLimit, n.DashOffset).Should().Be((2, SvgLineCap.Round, SvgLineJoin.Bevel, 8, 1));
        n.Dashes.Should().Equal(3, 1, 2, 3, 1, 2); // an odd list is repeated, so it pairs up
        n.StrokeOpacity.Should().Be(.5);
        (n.EvenOdd, n.CrispEdges, n.StrokeFirst).Should().Be((true, true, true));
    }

    [Theory]
    [InlineData("none")]
    [InlineData("0")]
    [InlineData("0 0")]
    [InlineData("-1 2")]
    public void Dash_lists_that_mean_a_solid_line_are_null(string dashes) =>
        Only($"<rect width=\"1\" height=\"1\" stroke=\"#000\" stroke-dasharray=\"{dashes}\"/>").Dashes.Should().BeNull();

    [Fact]
    public void Opacity_and_display()
    {
        Only("<g opacity=\"0.25\"/>").Opacity.Should().Be(.25);
        Only("<g opacity=\"50%\"/>").Opacity.Should().Be(.5);
        Only("<g opacity=\"7\"/>").Opacity.Should().Be(1);
        Read("<g display=\"none\"><rect width=\"1\" height=\"1\"/></g>").Root.Children.Should().BeEmpty();
        Read("<rect width=\"1\" height=\"1\" style=\"display:none\"/>").Root.Children.Should().BeEmpty();
        Read("<rect width=\"1\" height=\"1\" visibility=\"hidden\"/>").Root.Children.Should().BeEmpty();
        // visibility is inherited, and a child can turn it back on.
        Read("<g visibility=\"hidden\"><rect width=\"1\" height=\"1\"/><rect width=\"1\" height=\"1\" visibility=\"visible\"/></g>")
            .Root.Children.Single().Children.Should().ContainSingle();
    }

    [Fact]
    public void Ignored_elements_draw_nothing_and_are_not_counted()
    {
        var doc = Read("""
            <title>t</title><desc>d</desc><metadata><rdf>x</rdf></metadata><script>alert(1)</script>
            <sodipodi:namedview xmlns:sodipodi="http://sodipodi.sourceforge.net/DTD/sodipodi-0.dtd"/>
            <defs><pattern id="p"/><symbol id="s"/><linearGradient id="g"/></defs>
            <rect width="1" height="1" onclick="alert(1)"/>
            """);
        doc.Root.Children.Should().ContainSingle();
        doc.Elements.Should().Be(2); // the svg and the rect
    }

    // ---- use, clip paths, gradients, switch -------------------------------------------------------------

    [Fact]
    public void Use_draws_the_target_moved_by_x_and_y_after_the_uses_own_transform()
    {
        var doc = Read("""
            <defs><rect id="r" width="2" height="2" fill="#f00"/></defs>
            <use href="#r" x="3" y="4" transform="scale(2)"/>
            <use xlink:href="#r"/>
            """);
        var use = doc.Root.Children[0];
        Apply(use.Transform, 0, 0).Should().Be((6, 8)); // x and y first, then the scale
        use.Children.Single().Shape.Should().NotBeNull();
        doc.Root.Children[1].Children.Should().ContainSingle();
    }

    [Fact]
    public void Use_inherits_from_the_use_not_from_where_the_target_is()
    {
        var node = Only("<defs><rect id=\"r\" width=\"1\" height=\"1\"/></defs><use href=\"#r\" fill=\"#f00\"/>");
        node.Children.Single().Fill.Should().Be(new SvgSolidPaint(new SvgColor(255, 255, 0, 0)));
    }

    [Fact]
    public void A_clip_path_of_shapes_and_a_use_of_a_shape()
    {
        var node = Only("""
            <defs>
              <rect id="r" width="3" height="3" clip-rule="evenodd"/>
              <clipPath id="c"><circle r="2"/><use href="#r" x="1"/></clipPath>
            </defs>
            <g clip-path="url(#c)"/>
            """);
        node.Clip.Should().HaveCount(2);
        node.Clip![0].EvenOdd.Should().BeFalse();
        node.Clip[1].EvenOdd.Should().BeTrue();
        Apply(node.Clip[1].Transform, 0, 0).Should().Be((1, 0));
    }

    [Fact]
    public void Gradients_resolve_through_href_and_become_solid_or_nothing_when_they_have_fewer_than_two_stops()
    {
        var doc = Read("""
            <defs>
              <linearGradient id="base" x1="0" x2="0" y2="1" gradientTransform="translate(1 2)" spreadMethod="reflect">
                <stop offset="0" stop-color="#f00"/><stop offset="50%" style="stop-color:#00f;stop-opacity:0.5"/><stop offset="1" stop-color="#fff"/>
              </linearGradient>
              <linearGradient id="g" href="#base" x2="0.25"/>
              <radialGradient id="rad" cx="1" cy="2" r="3" fx="4" gradientUnits="userSpaceOnUse"><stop/><stop offset="1"/></radialGradient>
              <linearGradient id="one"><stop stop-color="#0f0"/></linearGradient>
              <linearGradient id="none"/>
            </defs>
            <rect id="a" width="1" height="1" fill="url(#g)"/>
            <rect id="b" width="1" height="1" fill="url(#rad)"/>
            <rect id="c" width="1" height="1" fill="url(#one)"/>
            <rect id="d" width="1" height="1" fill="url(#none)"/>
            """);
        var a = ((SvgGradientPaint)doc.Root.Children[0].Fill).Gradient;
        (a.Radial, a.UserSpace, a.X1, a.X2, a.Y2, a.Spread).Should().Be((false, false, 0, 0.25, 1, SvgSpread.Reflect));
        a.Stops.Select(s => s.Offset).Should().Equal(0, .5, 1);
        a.Stops[1].Color.Should().Be(new SvgColor(128, 0, 0, 255));
        Apply(a.Transform, 0, 0).Should().Be((1, 2));

        var b = ((SvgGradientPaint)doc.Root.Children[1].Fill).Gradient;
        (b.Radial, b.UserSpace, b.Cx, b.Cy, b.R, b.Fx, b.Fy).Should().Be((true, true, 1, 2, 3, 4, null));
        doc.Root.Children[2].Fill.Should().Be(new SvgSolidPaint(new SvgColor(255, 0, 255, 0)));
        doc.Root.Children[3].Fill.Should().Be(SvgNonePaint.Instance);
    }

    [Fact]
    public void Illustrators_switch_wrapper_is_read()
    {
        var node = Only("""
            <switch>
              <foreignObject requiredExtensions="http://ns.adobe.com/AdobeIllustrator/10.0/"><x/></foreignObject>
              <g><rect width="1" height="1"/></g>
            </switch>
            """);
        node.Children.Single().Children.Single().Shape.Should().NotBeNull();
    }

    // ---- currentColor -----------------------------------------------------------------------------------

    [Fact]
    public void Current_colour_follows_the_theme_unless_the_file_sets_color()
    {
        var themed = Read("<rect width=\"1\" height=\"1\" fill=\"none\" stroke=\"currentColor\"/>");
        themed.Root.Children.Single().Stroke.Should().Be(SvgCurrentColorPaint.Instance);
        (themed.UsesCurrentColor, themed.SetsOwnColor, themed.FollowsThemeColor).Should().Be((true, false, true));

        // A color the file sets wins: the paint is that colour already, and the theme has no effect.
        var own = Read("<g color=\"#f00\"><rect width=\"1\" height=\"1\" fill=\"currentColor\"/></g>");
        own.Root.Children.Single().Children.Single().Fill.Should().Be(new SvgSolidPaint(new SvgColor(255, 255, 0, 0)));
        (own.UsesCurrentColor, own.SetsOwnColor, own.FollowsThemeColor).Should().Be((true, true, false));

        // Set on one element only: the others still follow the theme.
        var mixed = Read("<rect color=\"#f00\" width=\"1\" height=\"1\" fill=\"currentColor\"/><rect width=\"1\" height=\"1\" fill=\"currentColor\"/>");
        (mixed.Root.Children[0].Fill is SvgSolidPaint, mixed.Root.Children[1].Fill is SvgCurrentColorPaint, mixed.FollowsThemeColor).Should().Be((true, true, true));

        var none = Read("<rect width=\"1\" height=\"1\" fill=\"#fff\"/>");
        (none.UsesCurrentColor, none.SetsOwnColor, none.FollowsThemeColor).Should().Be((false, false, false));

        // Set at the root, in a rule or in a style attribute, it is the same.
        Read("<rect width=\"1\" height=\"1\" fill=\"currentColor\"/>", Open.Replace("viewBox", "style=\"color:#00f\" viewBox", StringComparison.Ordinal))
            .FollowsThemeColor.Should().BeFalse();
    }

    [Theory]
    [InlineData("<rect width=\"1\" height=\"1\" fill=\"currentColor\"/>", false)]
    [InlineData("<rect width=\"1\" height=\"1\" fill=\"none\" stroke=\"currentColor\"/>", false)]
    [InlineData("<rect width=\"1\" height=\"1\" fill=\"#fff\"/>", true)]
    [InlineData("<rect width=\"1\" height=\"1\" fill=\"currentColor\" stroke=\"#00f\"/>", true)]
    [InlineData("<rect width=\"1\" height=\"1\"/>", true)]
    [InlineData("<g color=\"#f00\"><rect width=\"1\" height=\"1\" fill=\"currentColor\"/></g>", true)]
    [InlineData("<rect width=\"1\" height=\"1\" fill=\"none\"/>", false)]
    public void An_icon_is_only_in_the_themes_colour_when_nothing_it_draws_has_a_colour_of_its_own(string body, bool hasFixedColour) =>
        Read(body).HasFixedColour.Should().Be(hasFixedColour);

    // ---- real icons' shapes of file ---------------------------------------------------------------------

    [Fact]
    public void Reads_the_way_real_exporters_write_files()
    {
        // Lucide: outline strokes in currentColor.
        var lucide = Read("""
            <path d="M12 3v12"/><path d="m8 11 4 4 4-4"/>
            """, "<svg xmlns=\"http://www.w3.org/2000/svg\" width=\"24\" height=\"24\" viewBox=\"0 0 24 24\" fill=\"none\" stroke=\"currentColor\" stroke-width=\"2\" stroke-linecap=\"round\" stroke-linejoin=\"round\">");
        lucide.Root.Children.Should().HaveCount(2).And.OnlyContain(n => n.Stroke is SvgCurrentColorPaint && n.Fill is SvgNonePaint);

        // Inkscape: its own namespaces are skipped, whatever they hold.
        var inkscape = SvgReader.Read("icons/ink.svg", """
            <?xml version="1.0" encoding="UTF-8" standalone="no"?>
            <svg xmlns="http://www.w3.org/2000/svg" xmlns:inkscape="http://www.inkscape.org/namespaces/inkscape"
                 xmlns:sodipodi="http://sodipodi.sourceforge.net/DTD/sodipodi-0.dtd" xmlns:rdf="http://www.w3.org/1999/02/22-rdf-syntax-ns#"
                 width="16" height="16" viewBox="0 0 16 16">
              <sodipodi:namedview inkscape:zoom="8"/>
              <metadata><rdf:RDF><rdf:Description/></rdf:RDF></metadata>
              <g inkscape:label="Layer 1" inkscape:groupmode="layer"><path d="M1 1h14v14H1z" style="fill:#000;stroke:none"/></g>
            </svg>
            """);
        inkscape.Elements.Should().Be(3);

        // Illustrator: a DOCTYPE with entities that nothing uses is skipped, never read.
        var illustrator = SvgReader.Read("icons/ai.svg", """
            <?xml version="1.0" encoding="utf-8"?>
            <!DOCTYPE svg PUBLIC "-//W3C//DTD SVG 1.1//EN" "http://www.w3.org/Graphics/SVG/1.1/DTD/svg11.dtd" [
              <!ENTITY ns_extend "http://ns.adobe.com/Extensibility/1.0/">
            ]>
            <svg version="1.1" xmlns="http://www.w3.org/2000/svg" x="0px" y="0px" width="16px" height="16px" viewBox="0 0 16 16"><rect width="4" height="4"/></svg>
            """);
        illustrator.Root.Children.Should().ContainSingle();
    }

    // ---- refused ----------------------------------------------------------------------------------------

    [Theory]
    [InlineData("<defs><pattern id=\"p\" width=\"1\" height=\"1\"/></defs><rect width=\"5\" height=\"5\" fill=\"url(#p)\"/>", "<pattern>")]
    [InlineData("<image href=\"x.png\" width=\"4\" height=\"4\"/>", "<image>")]
    [InlineData("<text>hi</text>", "<text>")]
    [InlineData("<g><tspan/></g>", "<tspan>")]
    [InlineData("<symbol id=\"s\"/>", "<symbol>")]
    [InlineData("<marker id=\"m\"/>", "<marker>")]
    [InlineData("<foreignObject width=\"1\" height=\"1\"/>", "<foreignObject>")]
    [InlineData("<animate attributeName=\"x\"/>", "<animate>")]
    [InlineData("<set attributeName=\"x\"/>", "<set>")]
    [InlineData("<svg viewBox=\"0 0 1 1\"/>", "nested <svg>")]
    [InlineData("<frobnicate/>", "<frobnicate>")]
    [InlineData("<defs><symbol id=\"s\"/></defs><use href=\"#s\"/>", "<use> of <symbol>")]
    [InlineData("<use href=\"other.svg#a\"/>", "<use> of something outside the file")]
    [InlineData("<use href=\"#nothing\"/>", "which isn't in the file")]
    [InlineData("<use href=\"https://example.com/a.svg#a\"/>", "<use> of something outside the file")]
    [InlineData("<rect width=\"1\" height=\"1\" marker-end=\"url(#m)\"/>", "marker-end")]
    [InlineData("<rect width=\"1\" height=\"1\" mask=\"url(#m)\"/>", "mask")]
    [InlineData("<rect width=\"1\" height=\"1\" filter=\"url(#f)\"/>", "filter")]
    [InlineData("<rect width=\"1\" height=\"1\" style=\"filter:blur(2px)\"/>", "filter")]
    [InlineData("<rect width=\"1\" height=\"1\" style=\"mix-blend-mode:plus-lighter\"/>", "mix-blend-mode on <rect>")]
    [InlineData("<rect width=\"1\" height=\"1\" fill=\"url(https://example.com/a.svg#g)\"/>", "isn't a reference to something in the file")]
    [InlineData("<rect width=\"1\" height=\"1\" fill=\"url(#nothing)\"/>", "isn't in the file")]
    [InlineData("<defs><clipPath id=\"c\" clipPathUnits=\"objectBoundingBox\"/></defs><g clip-path=\"url(#c)\"/>", "objectBoundingBox")]
    [InlineData("<defs><clipPath id=\"c\"><text/></clipPath></defs><g clip-path=\"url(#c)\"/>", "<text> in a <clipPath>")]
    [InlineData("<g clip-path=\"url(#nothing)\"/>", "clip-path")]
    [InlineData("<rect width=\"1em\" height=\"1\"/>", "the unit \"em\"")]
    [InlineData("<rect width=\"1\" height=\"1\" stroke-width=\"5%\"/>", "percentage")]
    [InlineData("<rect width=\"50%\" height=\"1\"/>", "percentage")]
    [InlineData("<switch><g systemLanguage=\"fr\"/><g/></switch>", "<switch>")]
    [InlineData("<defs><linearGradient id=\"g\"><stop stop-color=\"currentColor\"/></linearGradient></defs><rect width=\"1\" height=\"1\" fill=\"url(#g)\"/>", "stop-color")]
    [InlineData("<defs><linearGradient id=\"g\" gradientUnits=\"userSpaceOnUse\"><stop/><stop/></linearGradient></defs><rect width=\"1\" height=\"1\" fill=\"url(#g)\"/>", "without x2")]
    [InlineData("<defs><radialGradient id=\"g\" fr=\"2\"><stop/><stop/></radialGradient></defs><rect width=\"1\" height=\"1\" fill=\"url(#g)\"/>", "fr")]
    [InlineData("<style>@import url(https://example.com/a.css);</style>", "@")]
    [InlineData("<style>g > path { fill: red }</style>", "selector")]
    [InlineData("<style>a:hover { fill: red }</style>", "selector")]
    [InlineData("<style>[x] { fill: red }</style>", "selector")]
    public void Refuses_by_name(string body, string reason) => RefusedBody(body, reason);

    [Fact]
    public void Refuses_a_file_that_is_not_svg()
    {
        Refused("<html xmlns=\"http://www.w3.org/2000/svg\"/>", "<svg>");
        Refused("<svg viewBox=\"0 0 1 1\"/>", "<svg> in the SVG namespace");
        Refused("<svg xmlns=\"http://www.w3.org/2000/svg\"", "isn't valid XML");
        Refused("", "isn't valid XML");
        Refused("not xml at all", "isn't valid XML");
        Refused("<svg xmlns=\"http://www.w3.org/2000/svg\"/>", "no viewBox and no width and height");
        Refused("<svg xmlns=\"http://www.w3.org/2000/svg\" viewBox=\"0 0 0 4\"/>", "viewBox");
        Refused("<svg xmlns=\"http://www.w3.org/2000/svg\" viewBox=\"0 0 4\"/>", "viewBox");
        Refused("<svg xmlns=\"http://www.w3.org/2000/svg\" width=\"0\" height=\"4\"/>", "0");
        Refused("<svg xmlns=\"http://www.w3.org/2000/svg\" viewBox=\"0 0 4 4\" preserveAspectRatio=\"xMinYMin slice\"/>", "preserveAspectRatio");
    }

    [Fact]
    public void The_message_names_the_file()
    {
        var act = () => SvgReader.Read("icons/folder.svg", Open + "<pattern/>" + Close);
        var ex = act.Should().Throw<SvgRefusedException>().Which;
        ex.Message.Should().Be("\"icons/folder.svg\": <pattern> isn't supported");
        (ex.FileName, ex.Reason).Should().Be(("icons/folder.svg", "<pattern> isn't supported"));
    }

    [Fact]
    public void Colour_names_match_Avalonias()
    {
        SvgColors.Names.Should().HaveCount(148);
        foreach (var name in SvgColors.Names)
        {
            // Avalonia only knows the gray spellings of the names CSS spells both ways, and not rebeccapurple (CSS 4;
            // Reads_each_kind_of_colour checks that one).
            if (name == "rebeccapurple") continue;
            Avalonia.Media.Color.TryParse(name.Replace("grey", "gray", StringComparison.Ordinal), out var expected).Should().BeTrue(name);
            SvgColors.TryGet(name, out var actual).Should().BeTrue(name);
            actual.Should().Be(new SvgColor(expected.A, expected.R, expected.G, expected.B), name);
        }
    }

    // ---- limits and hostile files -----------------------------------------------------------------------

    private static string Rects(int count) => string.Concat(Enumerable.Repeat("<rect width=\"1\" height=\"1\"/>", count));

    private static string Nested(int levels) =>
        string.Concat(Enumerable.Repeat("<g>", levels)) + "<rect width=\"1\" height=\"1\"/>" + string.Concat(Enumerable.Repeat("</g>", levels));

    /// <summary>Runs <paramref name="act"/>, which must refuse the file, and fast.</summary>
    private static void RefusedQuickly(string svg, string reason)
    {
        var watch = Stopwatch.StartNew();
        var act = () => SvgReader.Read("icons/hostile.svg", svg);
        act.Should().Throw<SvgRefusedException>().Which.Message.Should().Contain(reason);
        watch.Elapsed.Should().BeLessThan(TimeSpan.FromSeconds(3));
    }

    [Fact]
    public void A_file_over_the_size_limit_is_refused()
    {
        var padding = new string(' ', SvgLimits.MaxFileBytes);
        RefusedQuickly(Open + "<!--" + padding + "-->" + Close, $"larger than {SvgLimits.MaxFileBytes} bytes");
        // At the limit it is read.
        var exactly = Open + Close;
        var atLimit = exactly + new string(' ', SvgLimits.MaxFileBytes - exactly.Length);
        SvgReader.Read("icons/a.svg", atLimit).Elements.Should().Be(1);
    }

    [Fact]
    public void Elements_are_limited_and_counted_again_for_each_use()
    {
        // The svg itself is the first element.
        SvgReader.Read("icons/a.svg", Open + Rects(SvgLimits.MaxElements - 1) + Close).Elements.Should().Be(SvgLimits.MaxElements);
        RefusedQuickly(Open + Rects(SvgLimits.MaxElements) + Close, $"more than {SvgLimits.MaxElements} elements");

        // A use puts its target in again: 100 uses of a group of 30 shapes is 3,200 elements.
        var group = "<g id=\"a\">" + Rects(30) + "</g>";
        RefusedQuickly(Open + "<defs>" + group + "</defs>" + string.Concat(Enumerable.Repeat("<use href=\"#a\"/>", 100)) + Close, "more than");
    }

    [Fact]
    public void Elements_of_any_kind_are_limited_before_anything_is_read()
    {
        RefusedQuickly(Open + string.Concat(Enumerable.Repeat("<x/>", SvgLimits.MaxXmlElements + 1)) + Close, $"more than {SvgLimits.MaxXmlElements} elements");
    }

    [Fact]
    public void Nesting_is_limited()
    {
        // The shape is one level below the innermost group.
        Read(Nested(SvgLimits.MaxDepth - 1)).Elements.Should().Be(SvgLimits.MaxDepth + 1);
        RefusedQuickly(Open + Nested(SvgLimits.MaxDepth) + Close, $"nested more than {SvgLimits.MaxDepth} deep");
        // As deep as the file size allows (about 18,000 levels): stopped by the XML guard, not by running out of stack.
        RefusedQuickly(Open + Nested(15_000) + Close, "nested more than");
    }

    [Fact]
    public void Path_data_is_limited()
    {
        var atLimit = "M0 0" + string.Concat(Enumerable.Repeat("l1 1", (SvgLimits.MaxPathChars - 4) / 4));
        atLimit.Length.Should().Be(SvgLimits.MaxPathChars);
        Only($"<path d=\"{atLimit}\"/>").Shape!.Ops.Should().HaveCount(1 + ((SvgLimits.MaxPathChars - 4) / 4));
        RefusedQuickly(Open + $"<path d=\"{atLimit}l\"/>" + Close, $"longer than {SvgLimits.MaxPathChars} characters");
        RefusedQuickly(Open + $"<polyline points=\"{new string('1', SvgLimits.MaxPathChars + 1)}\"/>" + Close, "points");
    }

    [Fact]
    public void Drawn_path_operations_are_limited_counting_repeats()
    {
        // 14,000 operations is fine once and not 20 times over.
        var d = "M0 0" + string.Concat(Enumerable.Repeat("l1 1", 14_000));
        Read($"<path d=\"{d}\"/>").Elements.Should().Be(2);
        RefusedQuickly(Open + $"<defs><path id=\"p\" d=\"{d}\"/></defs>" + string.Concat(Enumerable.Repeat("<use href=\"#p\"/>", 20)) + Close, "path operations");
    }

    [Fact]
    public void Use_is_limited_in_depth_and_a_cycle_is_refused()
    {
        string Chain(int uses)
        {
            // uses = the number of use elements between the top and the shape.
            var sb = new StringBuilder("<defs><rect id=\"u0\" width=\"1\" height=\"1\"/>");
            for (var i = 1; i < uses; i++) sb.Append(CultureInfo.InvariantCulture, $"<use id=\"u{i}\" href=\"#u{i - 1}\"/>");
            return sb.Append(CultureInfo.InvariantCulture, $"</defs><use href=\"#u{uses - 1}\"/>").ToString();
        }

        Read(Chain(SvgLimits.MaxUseDepth)).Elements.Should().BeGreaterThan(SvgLimits.MaxUseDepth);
        RefusedQuickly(Open + Chain(SvgLimits.MaxUseDepth + 1) + Close, $"more than {SvgLimits.MaxUseDepth} deep");
        RefusedQuickly(Open + "<g id=\"a\"><use href=\"#a\"/></g>" + Close, "deep");
        RefusedQuickly(Open + "<use id=\"a\" href=\"#a\"/>" + Close, "deep");
    }

    [Fact]
    public void A_use_that_fans_out_is_stopped_by_the_element_limit_not_run_to_the_end()
    {
        // Each level has ten uses of the one before: 10^7 shapes at the top.
        var sb = new StringBuilder("<defs><rect id=\"a0\" width=\"1\" height=\"1\"/>");
        for (var level = 1; level <= 7; level++)
        {
            sb.Append(CultureInfo.InvariantCulture, $"<g id=\"a{level}\">");
            for (var j = 0; j < 10; j++) sb.Append(CultureInfo.InvariantCulture, $"<use href=\"#a{level - 1}\"/>");
            sb.Append("</g>");
        }

        sb.Append("</defs><use href=\"#a7\"/>");
        RefusedQuickly(Open + sb + Close, "more than");
    }

    [Fact]
    public void Style_attributes_and_rules_are_limited()
    {
        var long_ = "fill:red;" + new string(' ', SvgLimits.MaxStyleAttributeChars);
        RefusedQuickly(Open + $"<rect width=\"1\" height=\"1\" style=\"{long_}\"/>" + Close, "style attribute");

        var rules = string.Concat(Enumerable.Range(0, SvgLimits.MaxCssRules + 1).Select(i => $".c{i}{{fill:red}}"));
        RefusedQuickly(Open + "<style>" + rules + "</style>" + Close, $"more than {SvgLimits.MaxCssRules} style rules");
        // A long selector list counts per selector, and a stylesheet that never ends a rule is stopped, not scanned again and again.
        RefusedQuickly(Open + "<style>" + new string('a', 100_000) + "</style>" + Close, "outside a rule");
        RefusedQuickly(Open + "<style>" + new string('a', 100_000) + "{</style>" + Close, "isn't closed");
    }

    [Fact]
    public void Numbers_that_are_not_finite_or_are_huge_are_refused()
    {
        RefusedBody("<rect width=\"1e400\" height=\"1\"/>", "width");
        RefusedBody("<rect width=\"1e10\" height=\"1\"/>", "width");
        RefusedBody("<rect width=\"NaN\" height=\"1\"/>", "width");
        RefusedBody("<g opacity=\"abc\"/>", "opacity");
        // Large ones within the limit are accepted, and the size can be that large because it is only scaled.
        Read("", "<svg xmlns=\"http://www.w3.org/2000/svg\" width=\"1000000000\" height=\"1000000000\" viewBox=\"0 0 32 32\">").Width.Should().Be(1e9);
    }

    [Fact]
    public void A_dtd_is_ignored_and_its_entities_are_not_expanded()
    {
        // The entity bomb: ten levels, each ten of the one before. Nothing is expanded, so this is not a memory problem;
        // using an entity at all is refused, with a reason.
        var sb = new StringBuilder("<!DOCTYPE svg [<!ENTITY a \"aaaaaaaaaa\">");
        for (var i = 1; i < 9; i++) sb.Append(CultureInfo.InvariantCulture, $"<!ENTITY e{i} \"{string.Concat(Enumerable.Repeat(i == 1 ? "&a;" : $"&e{i - 1};", 10))}\">");
        sb.Append("]>");
        var bomb = sb + Open + "<desc>&e8;</desc>" + Close;
        RefusedQuickly(bomb, "entity declared in its DTD");

        // An entity in an attribute value (Illustrator's xmlns) is refused the same way, and one that is declared but not used is fine.
        RefusedQuickly("<!DOCTYPE svg [<!ENTITY ns \"http://www.w3.org/2000/svg\">]><svg xmlns=\"&ns;\" viewBox=\"0 0 1 1\"/>", "entity declared in its DTD");
        SvgReader.Read("icons/a.svg", "<!DOCTYPE svg [<!ENTITY ns \"x\">]>" + Open + Close).Elements.Should().Be(1);

        // An external DTD is never fetched.
        var external = "<!DOCTYPE svg SYSTEM \"http://127.0.0.1:1/never.dtd\">" + Open + Rects(1) + Close;
        var watch = Stopwatch.StartNew();
        SvgReader.Read("icons/a.svg", external).Elements.Should().Be(2);
        watch.Elapsed.Should().BeLessThan(TimeSpan.FromSeconds(3));
    }

    [Fact]
    public void A_large_dash_list_or_gradient_or_selector_list_is_not_slow()
    {
        var dashes = string.Join(' ', Enumerable.Repeat("0.5", 20_000));
        var watch = Stopwatch.StartNew();
        Only($"<rect width=\"1\" height=\"1\" stroke=\"#000\" stroke-dasharray=\"{dashes}\"/>").Dashes.Should().HaveCount(20_000);
        var stops = string.Concat(Enumerable.Repeat("<stop offset=\"0.5\" stop-color=\"#c00\"/>", 3000));
        Read($"<defs><linearGradient id=\"g\">{stops}</linearGradient></defs><rect width=\"1\" height=\"1\" fill=\"url(#g)\"/>");
        var selectors = string.Join(',', Enumerable.Range(0, 1000).Select(i => $".c{i}")) + "{fill:red}";
        Read($"<style>{selectors}</style><rect class=\"c5\" width=\"1\" height=\"1\"/>").Root.Children.Single().Fill.Should().Be(new SvgSolidPaint(new SvgColor(255, 255, 0, 0)));
        watch.Elapsed.Should().BeLessThan(TimeSpan.FromSeconds(3));
    }

    [Fact]
    public void Mutated_files_are_read_or_refused_and_nothing_else()
    {
        const string sample = """
            <svg xmlns="http://www.w3.org/2000/svg" xmlns:xlink="http://www.w3.org/1999/xlink" width="24px" height="24" viewBox="0 0 24 24" fill="none" stroke="currentColor">
              <style>.a{fill:#f00;stroke-width:2} #b{opacity:.5} rect{stroke-dasharray:1 2}</style>
              <defs>
                <linearGradient id="g" x1="0" x2="1" gradientTransform="rotate(45)"><stop offset="0" stop-color="#f00"/><stop offset="100%" stop-color="rgb(0,0,255)" stop-opacity=".5"/></linearGradient>
                <clipPath id="c"><circle cx="12" cy="12" r="10"/></clipPath>
                <path id="p" d="M2 2 l4 4 h-4 v-4 z m10 10 a2 2 0 1 1 4 0 c1 1 2 2 3 3 s1 1 2 2 q1 1 2 2 t2 2"/>
              </defs>
              <g clip-path="url(#c)" transform="translate(1 1) scale(1.5)" opacity="0.8"><use href="#p" x="1" y="2" class="a"/>
              <rect id="b" class="a" x="1" y="1" width="10" height="10" rx="2" fill="url(#g)"/><polygon points="1,2 3,4 5,6"/><line x1="0" y1="0" x2="5" y2="5"/></g>
            </svg>
            """;
        SvgReader.Read("icons/s.svg", sample).Elements.Should().BeGreaterThan(5); // the unmutated sample is read
        var alphabet = "<>/=\"' #;:,.()-+0123456789eE%abcxyzMLHVCSQTAZmlhvcsqtaz!&{}[]@*\n".ToCharArray();
        var random = new Random(599);
        var watch = Stopwatch.StartNew();
        for (var i = 0; i < 4000; i++)
        {
            var text = new StringBuilder(sample);
            for (var edits = random.Next(1, 5); edits > 0; edits--)
            {
                var at = random.Next(text.Length);
                switch (random.Next(3))
                {
                    case 0: text.Remove(at, Math.Min(random.Next(1, 8), text.Length - at)); break;
                    case 1: text.Insert(at, alphabet[random.Next(alphabet.Length)]); break;
                    default: text[at] = alphabet[random.Next(alphabet.Length)]; break;
                }
            }

            try
            {
                SvgReader.Read("icons/m.svg", text.ToString());
            }
            catch (SvgRefusedException)
            {
                // A refusal is the other allowed answer.
            }
            catch (Exception ex)
            {
                Assert.Fail($"mutation {i} threw {ex.GetType().Name}: {ex.Message}\n{text}");
            }
        }

        watch.Elapsed.Should().BeLessThan(TimeSpan.FromSeconds(30));
    }
}
