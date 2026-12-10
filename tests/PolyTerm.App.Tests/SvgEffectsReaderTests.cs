using System.Diagnostics;
using System.Globalization;
using System.Text;
using AwesomeAssertions;
using PolyTerm.App.Icons.Svg;
using Xunit;

namespace PolyTerm.App.Tests;

/// <summary>
/// Masks, filters and blend modes in the SVG reader (issue #601): what is read, what is refused by name, and the limits that
/// stop a hostile file before anything is drawn. Nothing here needs a window.
/// </summary>
public sealed class SvgEffectsReaderTests
{
    private const string Open = "<svg xmlns=\"http://www.w3.org/2000/svg\" xmlns:xlink=\"http://www.w3.org/1999/xlink\" viewBox=\"0 0 24 24\">";
    private const string Close = "</svg>";
    private const string Box = "<rect width=\"10\" height=\"10\"";

    private static SvgDocument Read(string body) => SvgReader.Read("icons/test.svg", Open + body + Close);

    private static SvgNode Only(string body) => Read(body).Root.Children.Single();

    private static SvgFilter FilterOf(string primitives, string attributes = "") =>
        Only($"<defs><filter id=\"f\"{attributes}>{primitives}</filter></defs>{Box} filter=\"url(#f)\"/>").Filter!;

    private static T Primitive<T>(string primitive, string attributes = "")
        where T : SvgFilterPrimitive => FilterOf(primitive, attributes).Primitives.Should().ContainSingle().Which.Should().BeOfType<T>().Subject;

    private static void Refused(string body, string reason)
    {
        var act = () => Read(body);
        act.Should().Throw<SvgRefusedException>().Which.Message.Should().StartWith("\"icons/test.svg\": ").And.Contain(reason);
    }

    private static void RefusedFilter(string primitives, string reason, string attributes = "") =>
        Refused($"<defs><filter id=\"f\"{attributes}>{primitives}</filter></defs>{Box} filter=\"url(#f)\"/>", reason);

    // ---- mix-blend-mode ---------------------------------------------------------------------------------

    [Theory]
    [InlineData("multiply", "Multiply")]
    [InlineData("screen", "Screen")]
    [InlineData("darken", "Darken")]
    [InlineData("lighten", "Lighten")]
    [InlineData("overlay", "Overlay")]
    [InlineData("color-dodge", "ColorDodge")]
    [InlineData("color-burn", "ColorBurn")]
    [InlineData("hard-light", "HardLight")]
    [InlineData("soft-light", "SoftLight")]
    [InlineData("difference", "Difference")]
    [InlineData("exclusion", "Exclusion")]
    [InlineData("hue", "Hue")]
    [InlineData("saturation", "Saturation")]
    [InlineData("color", "Color")]
    [InlineData("luminosity", "Luminosity")]
    [InlineData("normal", "Normal")]
    public void Reads_all_sixteen_blend_modes_as_style_or_attribute(string value, string expected)
    {
        Only($"{Box} style=\"mix-blend-mode:{value}\"/>").BlendMode.ToString().Should().Be(expected);
        Only($"{Box} mix-blend-mode=\"{value}\"/>").BlendMode.ToString().Should().Be(expected);
    }

    [Fact]
    public void A_blend_mode_belongs_to_the_group_it_is_set_on_and_is_not_inherited()
    {
        var group = Only($"<g style=\"mix-blend-mode:screen\">{Box}/></g>");
        group.BlendMode.Should().Be(SvgBlendMode.Screen);
        group.Children.Single().BlendMode.Should().Be(SvgBlendMode.Normal);
    }

    [Fact]
    public void Refuses_a_blend_mode_it_does_not_know_and_names_it()
    {
        Refused($"{Box} style=\"mix-blend-mode:plus-lighter\"/>", "mix-blend-mode on <rect>: \"plus-lighter\"");
        Refused($"<g mix-blend-mode=\"nonsense\">{Box}/></g>", "mix-blend-mode on <g>");
    }

    // ---- masks ------------------------------------------------------------------------------------------

    [Fact]
    public void Reads_a_mask_with_its_defaults()
    {
        var node = Only($"<defs><mask id=\"m\"><rect width=\"24\" height=\"24\" fill=\"#fff\"/></mask></defs>{Box} fill=\"#c00\" mask=\"url(#m)\"/>");
        var mask = node.Mask!;
        (mask.UserSpace, mask.ContentBoundingBox, mask.Luminance).Should().Be((false, false, true));
        (mask.X, mask.Y, mask.Width, mask.Height).Should().Be((null, null, null, null));
        mask.Root.Children.Should().ContainSingle().Which.Fill.Should().Be(new SvgSolidPaint(new SvgColor(255, 255, 255, 255)));
    }

    [Fact]
    public void A_mask_is_only_drawn_through_the_elements_that_use_it()
    {
        var doc = Read($"<defs><mask id=\"m\"><rect width=\"24\" height=\"24\"/></mask></defs><mask id=\"n\"><rect width=\"5\" height=\"5\"/></mask>{Box}/>");
        doc.Root.Children.Should().ContainSingle();
        doc.Elements.Should().Be(2); // the svg and the rect
    }

    [Fact]
    public void Reads_the_mask_region_units_and_type()
    {
        var bbox = Only($"<defs><mask id=\"m\" x=\"-5%\" y=\"0\" width=\"1.5\" height=\"110%\" maskContentUnits=\"objectBoundingBox\"><rect/></mask></defs>{Box} mask=\"url(#m)\"/>").Mask!;
        (bbox.UserSpace, bbox.ContentBoundingBox).Should().Be((false, true));
        (bbox.X, bbox.Y, bbox.Width, bbox.Height).Should().Be((-0.05, 0, 1.5, 1.1));

        var user = Only($"<defs><mask id=\"m\" maskUnits=\"userSpaceOnUse\" x=\"2\" y=\"3\" width=\"10\" height=\"11\"><rect/></mask></defs>{Box} mask=\"url(#m)\"/>").Mask!;
        (user.UserSpace, user.ContentBoundingBox).Should().Be((true, false));
        (user.X, user.Y, user.Width, user.Height).Should().Be((2, 3, 10, 11));

        Only($"<defs><mask id=\"m\" style=\"mask-type:alpha\"><rect/></mask></defs>{Box} mask=\"url(#m)\"/>").Mask!.Luminance.Should().BeFalse();
        Only($"<defs><mask id=\"m\" mask-type=\"alpha\"><rect/></mask></defs>{Box} mask=\"url(#m)\"/>").Mask!.Luminance.Should().BeFalse();
        Only($"<defs><mask id=\"m\" mask-type=\"luminance\"><rect/></mask></defs>{Box} mask=\"url(#m)\"/>").Mask!.Luminance.Should().BeTrue();
    }

    [Fact]
    public void A_masks_shapes_take_their_style_from_the_mask_and_not_from_the_masked_element()
    {
        var node = Only($"<defs><mask id=\"m\" fill=\"#0f0\"><rect width=\"4\" height=\"4\"/></mask></defs><g fill=\"#c00\" mask=\"url(#m)\">{Box}/></g>");
        node.Mask!.Root.Children.Single().Fill.Should().Be(new SvgSolidPaint(new SvgColor(255, 0, 255, 0)));
        node.Children.Single().Fill.Should().Be(new SvgSolidPaint(new SvgColor(255, 204, 0, 0)));
    }

    [Fact]
    public void A_mask_on_a_use_repeats_with_each_use_and_each_counts()
    {
        var doc = Read($"<defs><mask id=\"m\"><rect width=\"24\" height=\"24\"/></mask><g id=\"a\" mask=\"url(#m)\">{Box}/></g></defs><use href=\"#a\"/><use href=\"#a\" x=\"5\"/>");
        doc.Root.Children.Should().HaveCount(2);
        doc.Root.Children.Select(c => c.Children.Single().Mask).Should().AllSatisfy(m => m.Should().NotBeNull());

        // The svg, then for each use: the use, the group, its rect and the rect inside the mask. Repeats count, as a use's do.
        doc.Elements.Should().Be(1 + (2 * 4));
    }

    [Theory]
    [InlineData("<rect width=\"1\" height=\"1\" mask=\"url(#nothing)\"/>", "isn't a <mask> in the file")]
    [InlineData("<rect id=\"r\" width=\"1\" height=\"1\"/><rect width=\"1\" height=\"1\" mask=\"url(#r)\"/>", "isn't a <mask> in the file")]
    [InlineData("<rect width=\"1\" height=\"1\" mask=\"url(https://example.com/a.svg#m)\"/>", "isn't a reference to something in the file")]
    [InlineData("<rect width=\"1\" height=\"1\" mask=\"url(a.svg#m)\"/>", "isn't a reference to something in the file")]
    [InlineData("<defs><mask id=\"m\"><rect width=\"1\" height=\"1\" mask=\"url(#m)\"/></mask></defs><rect width=\"1\" height=\"1\" mask=\"url(#m)\"/>", "uses itself")]
    [InlineData("<defs><mask id=\"a\"><rect width=\"1\" height=\"1\" mask=\"url(#b)\"/></mask><mask id=\"b\"><rect width=\"1\" height=\"1\" mask=\"url(#a)\"/></mask></defs><rect width=\"1\" height=\"1\" mask=\"url(#a)\"/>", "uses itself")]
    [InlineData("<defs><mask id=\"m\"><text>x</text></mask></defs><rect width=\"1\" height=\"1\" mask=\"url(#m)\"/>", "<text> isn't supported")]
    [InlineData("<defs><mask id=\"m\" maskUnits=\"userSpaceOnUse\" x=\"5%\"><rect/></mask></defs><rect width=\"1\" height=\"1\" mask=\"url(#m)\"/>", "percentage")]
    public void Refuses_a_mask_it_cannot_draw_and_says_why(string body, string reason) => Refused(body, reason);

    [Fact]
    public void Refuses_more_masked_elements_than_the_limit_counting_repeats()
    {
        var sb = new StringBuilder("<defs><mask id=\"m\"><rect width=\"1\" height=\"1\"/></mask></defs>");
        for (var i = 0; i < SvgLimits.MaxMaskedElements; i++) sb.Append("<rect width=\"1\" height=\"1\" mask=\"url(#m)\"/>");
        Read(sb.ToString()).Root.Children.Should().HaveCount(SvgLimits.MaxMaskedElements);

        sb.Append("<rect width=\"1\" height=\"1\" mask=\"url(#m)\"/>");
        Refused(sb.ToString(), $"more than {SvgLimits.MaxMaskedElements} elements have a mask");
    }

    [Fact]
    public void Refuses_a_chain_of_masks_that_goes_too_deep()
    {
        var sb = new StringBuilder("<defs>");
        for (var i = 1; i <= 30; i++) sb.Append(CultureInfo.InvariantCulture, $"<mask id=\"m{i}\"><rect width=\"24\" height=\"24\" mask=\"url(#m{i + 1})\"/></mask>");
        sb.Append("<mask id=\"m31\"><rect width=\"24\" height=\"24\"/></mask></defs><rect width=\"20\" height=\"20\" mask=\"url(#m1)\"/>");
        Refused(sb.ToString(), "nested more than");
    }

    // ---- filters: the primitives ------------------------------------------------------------------------

    [Fact]
    public void Reads_the_filter_region_and_units()
    {
        var f = FilterOf("<feOffset dx=\"1\"/>");
        (f.UserSpace, f.X, f.Y, f.Width, f.Height).Should().Be((false, null, null, null, null));

        var box = FilterOf("<feOffset dx=\"1\"/>", " x=\"-20%\" y=\"-0.5\" width=\"150%\" height=\"2\"");
        (box.X, box.Y, box.Width, box.Height).Should().Be((-0.2, -0.5, 1.5, 2));

        var user = FilterOf("<feOffset dx=\"1\"/>", " filterUnits=\"userSpaceOnUse\" x=\"-4\" y=\"-4\" width=\"40\" height=\"40\"");
        (user.UserSpace, user.X, user.Y, user.Width, user.Height).Should().Be((true, -4, -4, 40, 40));
    }

    [Fact]
    public void Reads_a_gaussian_blur_with_one_deviation_or_two()
    {
        var one = Primitive<SvgFeGaussianBlur>("<feGaussianBlur stdDeviation=\"2.5\"/>");
        (one.StdDeviationX, one.StdDeviationY).Should().Be((2.5, 2.5));
        var two = Primitive<SvgFeGaussianBlur>("<feGaussianBlur stdDeviation=\"1 3\"/>");
        (two.StdDeviationX, two.StdDeviationY).Should().Be((1, 3));
        var none = Primitive<SvgFeGaussianBlur>("<feGaussianBlur/>");
        (none.StdDeviationX, none.StdDeviationY).Should().Be((0, 0));
    }

    [Fact]
    public void Reads_offset_flood_and_drop_shadow_with_their_own_defaults()
    {
        var offset = Primitive<SvgFeOffset>("<feOffset dx=\"1.5\" dy=\"-2\"/>");
        (offset.Dx, offset.Dy).Should().Be((1.5, -2));
        Primitive<SvgFeOffset>("<feOffset/>").Should().Be(new SvgFeOffset(0, 0));

        Primitive<SvgFeFlood>("<feFlood flood-color=\"#ff0000\" flood-opacity=\"0.5\"/>").Color.Should().Be(new SvgColor(128, 255, 0, 0));
        Primitive<SvgFeFlood>("<feFlood style=\"flood-color:rgb(0,0,255)\"/>").Color.Should().Be(new SvgColor(255, 0, 0, 255));
        Primitive<SvgFeFlood>("<feFlood/>").Color.Should().Be(SvgColor.Black);
        Primitive<SvgFeFlood>("<feFlood flood-color=\"var(--c, #0f0)\"/>").Color.Should().Be(new SvgColor(255, 0, 255, 0));

        var shadow = Primitive<SvgFeDropShadow>("<feDropShadow dx=\"1\" dy=\"3\" stdDeviation=\"2 4\" flood-color=\"#000\" flood-opacity=\"0.25\"/>");
        (shadow.Dx, shadow.Dy, shadow.StdDeviationX, shadow.StdDeviationY, shadow.Color).Should().Be((1, 3, 2, 4, new SvgColor(64, 0, 0, 0)));
        var plain = Primitive<SvgFeDropShadow>("<feDropShadow/>");
        (plain.Dx, plain.Dy, plain.StdDeviationX, plain.StdDeviationY).Should().Be((2, 2, 2, 2));
    }

    [Fact]
    public void Reads_the_four_kinds_of_colour_matrix_as_twenty_numbers()
    {
        var matrix = Primitive<SvgFeColorMatrix>("<feColorMatrix values=\"0 0 0 0 1  0 0 0 0 0  0 0 0 0 0  0 0 0 1 0\"/>").Matrix;
        matrix.Should().Equal(0, 0, 0, 0, 1, 0, 0, 0, 0, 0, 0, 0, 0, 0, 0, 0, 0, 0, 1, 0);

        // Left out, a matrix does nothing; saturate 1 and hueRotate 0 do nothing; saturate 0 is grey.
        Primitive<SvgFeColorMatrix>("<feColorMatrix/>").Matrix.Should().Equal(1, 0, 0, 0, 0, 0, 1, 0, 0, 0, 0, 0, 1, 0, 0, 0, 0, 0, 1, 0);
        var full = Primitive<SvgFeColorMatrix>("<feColorMatrix type=\"saturate\"/>").Matrix;
        full[0].Should().BeApproximately(1, 1e-5f);
        full[1].Should().BeApproximately(0, 1e-5f);
        full[6].Should().BeApproximately(1, 1e-5f);
        var grey = Primitive<SvgFeColorMatrix>("<feColorMatrix type=\"saturate\" values=\"0\"/>").Matrix;
        grey[0].Should().BeApproximately(.213f, 1e-5f);
        grey[1].Should().BeApproximately(.715f, 1e-5f);
        Primitive<SvgFeColorMatrix>("<feColorMatrix type=\"hueRotate\" values=\"0\"/>").Matrix[0].Should().BeApproximately(1, 1e-5f);
        Primitive<SvgFeColorMatrix>("<feColorMatrix type=\"luminanceToAlpha\"/>").Matrix.Skip(15).Take(3).Should().Equal(.2125f, .7154f, .0721f);
    }

    [Fact]
    public void Reads_blend_composite_merge_and_morphology()
    {
        var blend = Primitive<SvgFeBlend>("<feBlend mode=\"multiply\" in=\"SourceGraphic\" in2=\"SourceAlpha\"/>");
        (blend.Mode, blend.In, blend.In2).Should().Be((SvgBlendMode.Multiply, "SourceGraphic", "SourceAlpha"));
        Primitive<SvgFeBlend>("<feBlend/>").Mode.Should().Be(SvgBlendMode.Normal);

        var composite = Primitive<SvgFeComposite>("<feComposite operator=\"arithmetic\" k1=\"0\" k2=\"1\" k3=\"-0.5\" k4=\"0.25\"/>");
        (composite.Operator, composite.K1, composite.K2, composite.K3, composite.K4).Should().Be((SvgCompositeOperator.Arithmetic, 0, 1, -0.5, 0.25));
        Primitive<SvgFeComposite>("<feComposite/>").Operator.Should().Be(SvgCompositeOperator.Over);
        foreach (var (name, op) in new[] { ("in", SvgCompositeOperator.In), ("out", SvgCompositeOperator.Out), ("atop", SvgCompositeOperator.Atop), ("xor", SvgCompositeOperator.Xor) })
            Primitive<SvgFeComposite>($"<feComposite operator=\"{name}\"/>").Operator.Should().Be(op);

        var merge = FilterOf("<feOffset result=\"a\"/><feMerge><feMergeNode in=\"a\"/><feMergeNode/><feMergeNode in=\"SourceGraphic\"/></feMerge>").Primitives[1];
        merge.Should().BeOfType<SvgFeMerge>().Which.Inputs.Should().Equal("a", null, "SourceGraphic");

        var erode = Primitive<SvgFeMorphology>("<feMorphology radius=\"2\"/>");
        (erode.Dilate, erode.RadiusX, erode.RadiusY).Should().Be((false, 2, 2));
        var dilate = Primitive<SvgFeMorphology>("<feMorphology operator=\"dilate\" radius=\"1 3\"/>");
        (dilate.Dilate, dilate.RadiusX, dilate.RadiusY).Should().Be((true, 1, 3));

        // No radius, or none above 0, turns it off; a radius on one axis only is 1 on the other, as browsers do.
        Primitive<SvgFeMorphology>("<feMorphology/>").Should().Be(new SvgFeMorphology(false, 0, 0));
        Primitive<SvgFeMorphology>("<feMorphology radius=\"-2\"/>").Should().Be(new SvgFeMorphology(false, 0, 0));
        var oneAxis = Primitive<SvgFeMorphology>("<feMorphology radius=\"2 0\"/>");
        (oneAxis.RadiusX, oneAxis.RadiusY).Should().Be((2, 1));
    }

    [Fact]
    public void Reads_inputs_results_subregions_and_the_colour_space_of_each_primitive()
    {
        var filter = FilterOf(
            "<feOffset dx=\"1\" result=\"shifted\" x=\"1\" y=\"2\" width=\"10\" height=\"11\"/>"
            + "<feGaussianBlur in=\"shifted\" stdDeviation=\"1\" color-interpolation-filters=\"sRGB\"/>"
            + "<feFlood style=\"color-interpolation-filters:linearRGB\"/>",
            " color-interpolation-filters=\"sRGB\"");
        var shifted = filter.Primitives[0];
        (shifted.In, shifted.Result, shifted.X, shifted.Y, shifted.Width, shifted.Height, shifted.HasSubregion).Should().Be((null, "shifted", 1, 2, 10, 11, true));
        filter.Primitives[1].In.Should().Be("shifted");
        filter.Primitives.Select(p => p.LinearRgb).Should().Equal(false, false, true);
        filter.Primitives[1].HasSubregion.Should().BeFalse();

        // The default is linearRGB.
        FilterOf("<feOffset/>").Primitives.Single().LinearRgb.Should().BeTrue();
    }

    [Fact]
    public void Works_out_how_far_a_filter_reaches_beyond_the_drawing()
    {
        // Three deviations of the widest blur, the offsets and the morphology radius, added up.
        var filter = FilterOf("<feGaussianBlur stdDeviation=\"2 1\"/><feOffset dx=\"-3\" dy=\"1\"/><feMorphology radius=\"1\"/>");
        filter.Margin.Should().Be((3 * 2) + 4 + 1);
        FilterOf("<feFlood/>").Margin.Should().Be(0);
        FilterOf("<feDropShadow dx=\"1\" dy=\"1\" stdDeviation=\"2\"/>").Margin.Should().Be(6 + 2);
    }

    // ---- filters: refused -------------------------------------------------------------------------------

    [Theory]
    [InlineData("feTurbulence")]
    [InlineData("feImage")]
    [InlineData("feDisplacementMap")]
    [InlineData("feComponentTransfer")]
    [InlineData("feTile")]
    [InlineData("feDiffuseLighting")]
    [InlineData("feSpecularLighting")]
    [InlineData("feConvolveMatrix")]
    public void Refuses_the_primitives_it_does_not_have_by_name(string primitive) =>
        RefusedFilter($"<{primitive}/>", $"<{primitive}> in a <filter> isn't supported");

    [Theory]
    [InlineData("<feOffset in=\"BackgroundImage\"/>", "the input \"BackgroundImage\" isn't supported")]
    [InlineData("<feOffset in=\"BackgroundAlpha\"/>", "BackgroundAlpha")]
    [InlineData("<feOffset in=\"FillPaint\"/>", "FillPaint")]
    [InlineData("<feOffset in=\"StrokePaint\"/>", "StrokePaint")]
    [InlineData("<feOffset in=\"nothing\"/>", "its input \"nothing\" isn't the result of an earlier primitive")]
    [InlineData("<feOffset in=\"later\"/><feOffset result=\"later\"/>", "isn't the result of an earlier primitive")]
    [InlineData("<feBlend in2=\"nothing\"/>", "nothing")]
    [InlineData("<feMerge><feMergeNode in=\"nothing\"/></feMerge>", "nothing")]
    [InlineData("<feMerge><feOffset/></feMerge>", "<feOffset> in an <feMerge>")]
    [InlineData("<feFlood flood-color=\"currentColor\"/>", "flood-color: currentColor isn't supported")]
    [InlineData("<feFlood flood-color=\"hsl(0,0%,0%)\"/>", "flood-color")]
    [InlineData("<feColorMatrix type=\"matrix\" values=\"1 2 3\"/>", "3 numbers, where a matrix takes 20")]
    [InlineData("<feColorMatrix type=\"sepia\"/>", "type \"sepia\"")]
    [InlineData("<feColorMatrix type=\"saturate\" values=\"1 2\"/>", "saturate takes one number")]
    [InlineData("<feComposite operator=\"lighter\"/>", "operator \"lighter\"")]
    [InlineData("<feMorphology operator=\"open\" radius=\"1\"/>", "operator \"open\"")]
    [InlineData("<feMorphology radius=\"5\"/>", "radius is over 4")]
    [InlineData("<feMorphology radius=\"1 2 3\"/>", "radius")]
    [InlineData("<feGaussianBlur stdDeviation=\"-1\"/>", "stdDeviation")]
    [InlineData("<feGaussianBlur stdDeviation=\"1 2 3\"/>", "stdDeviation")]
    [InlineData("<feGaussianBlur stdDeviation=\"abc\"/>", "stdDeviation")]
    [InlineData("<feGaussianBlur stdDeviation=\"25\"/>", "stdDeviation is larger than the drawing")]
    [InlineData("<feOffset dx=\"abc\"/>", "dx")]
    [InlineData("<feOffset x=\"5%\"/>", "percentage")]
    [InlineData("<feBlend mode=\"plus-lighter\"/>", "plus-lighter")]
    [InlineData("<animate attributeName=\"x\"/>", "<animate> in a <filter>")]
    [InlineData("<g/>", "<g> in a <filter>")]
    public void Refuses_what_a_filter_primitive_cannot_do_and_says_which(string primitives, string reason) => RefusedFilter(primitives, reason);

    [Fact]
    public void Refuses_a_blur_wider_than_the_limits_even_when_the_drawing_is_large()
    {
        const string big = "<svg xmlns=\"http://www.w3.org/2000/svg\" viewBox=\"0 0 1000 1000\">";
        var act = () => SvgReader.Read("big.svg", big + "<defs><filter id=\"f\"><feGaussianBlur stdDeviation=\"257\"/></filter></defs><rect width=\"9\" height=\"9\" filter=\"url(#f)\"/></svg>");
        act.Should().Throw<SvgRefusedException>().Which.Message.Should().Contain("stdDeviation is over 256");

        SvgReader.Read("big.svg", big + "<defs><filter id=\"f\"><feGaussianBlur stdDeviation=\"256\"/></filter></defs><rect width=\"9\" height=\"9\" filter=\"url(#f)\"/></svg>")
            .Root.Children.Single().Filter.Should().NotBeNull();
    }

    [Theory]
    [InlineData("<rect width=\"1\" height=\"1\" filter=\"url(#nothing)\"/>", "isn't a <filter> in the file")]
    [InlineData("<rect id=\"r\" width=\"1\" height=\"1\"/><rect width=\"1\" height=\"1\" filter=\"url(#r)\"/>", "isn't a <filter> in the file")]
    [InlineData("<rect width=\"1\" height=\"1\" filter=\"url(https://example.com/a.svg#f)\"/>", "isn't a reference to something in the file")]
    [InlineData("<rect width=\"1\" height=\"1\" filter=\"blur(2px)\"/>", "filter on <rect>: \"blur(2px)\" is a filter function")]
    [InlineData("<rect width=\"1\" height=\"1\" style=\"filter:drop-shadow(1px 1px 2px #000)\"/>", "is a filter function")]
    [InlineData("<defs><filter id=\"f\"/></defs><rect width=\"1\" height=\"1\" filter=\"url(#f)\"/>", "has no primitives")]
    [InlineData("<defs><filter id=\"f\" primitiveUnits=\"objectBoundingBox\"><feOffset/></filter></defs><rect width=\"1\" height=\"1\" filter=\"url(#f)\"/>", "primitiveUnits")]
    [InlineData("<defs><filter id=\"g\"><feOffset/></filter><filter id=\"f\" href=\"#g\"/></defs><rect width=\"1\" height=\"1\" filter=\"url(#f)\"/>", "<filter> with an href")]
    [InlineData("<defs><filter id=\"f\" filterUnits=\"userSpaceOnUse\" x=\"-10%\"><feOffset/></filter></defs><rect width=\"1\" height=\"1\" filter=\"url(#f)\"/>", "percentage")]
    public void Refuses_a_filter_it_cannot_draw_and_says_why(string body, string reason) => Refused(body, reason);

    // ---- filters: the limits ----------------------------------------------------------------------------

    [Fact]
    public void Refuses_a_filter_with_more_primitives_than_the_limit()
    {
        FilterOf(string.Concat(Enumerable.Repeat("<feOffset dx=\"1\"/>", SvgLimits.MaxFilterPrimitives))).Primitives.Should().HaveCount(SvgLimits.MaxFilterPrimitives);
        RefusedFilter(string.Concat(Enumerable.Repeat("<feOffset dx=\"1\"/>", SvgLimits.MaxFilterPrimitives + 1)), $"more than {SvgLimits.MaxFilterPrimitives} primitives");
    }

    [Fact]
    public void Counts_a_filter_graph_as_a_tree_and_refuses_one_that_doubles_at_every_step()
    {
        static string Doubling(int steps)
        {
            var sb = new StringBuilder("<feOffset dx=\"1\" result=\"r0\"/>");
            for (var i = 1; i <= steps; i++)
                sb.Append(CultureInfo.InvariantCulture, $"<feComposite in=\"r{i - 1}\" in2=\"r{i - 1}\" operator=\"arithmetic\" k2=\"0.5\" k3=\"0.5\" result=\"r{i}\"/>");
            return sb.ToString();
        }

        // 1 + 1, then each step is 1 + twice the one before: 2, 5, 11, 23, 47, 95 and 191.
        FilterOf(Doubling(5)).Primitives.Should().HaveCount(6);
        RefusedFilter(Doubling(6), "graph is larger than 128");
        RefusedFilter(Doubling(23), "graph is larger than 128");

        // Merges that name the one before, 16 times over.
        var merges = new StringBuilder("<feOffset dx=\"1\" result=\"r0\"/>");
        for (var i = 1; i <= 23; i++)
            merges.Append(CultureInfo.InvariantCulture, $"<feMerge result=\"r{i}\">{string.Concat(Enumerable.Repeat($"<feMergeNode in=\"r{i - 1}\"/>", 16))}</feMerge>");
        RefusedFilter(merges.ToString(), "graph is larger than 128");
    }

    [Fact]
    public void Refuses_a_merge_with_too_many_inputs()
    {
        FilterOf($"<feMerge>{string.Concat(Enumerable.Repeat("<feMergeNode/>", SvgLimits.MaxMergeInputs))}</feMerge>");
        RefusedFilter($"<feMerge>{string.Concat(Enumerable.Repeat("<feMergeNode/>", SvgLimits.MaxMergeInputs + 1))}</feMerge>", "more than 16 inputs");
    }

    [Fact]
    public void Refuses_more_filtered_elements_than_the_limit_counting_repeats()
    {
        var sb = new StringBuilder("<defs><filter id=\"f\"><feOffset dx=\"1\"/></filter></defs>");
        for (var i = 0; i < SvgLimits.MaxFilteredElements; i++) sb.Append("<rect width=\"1\" height=\"1\" filter=\"url(#f)\"/>");
        Read(sb.ToString()).Root.Children.Should().HaveCount(SvgLimits.MaxFilteredElements);

        sb.Append("<rect width=\"1\" height=\"1\" filter=\"url(#f)\"/>");
        Refused(sb.ToString(), $"more than {SvgLimits.MaxFilteredElements} elements have a filter");
    }

    [Fact]
    public void Refuses_a_filter_used_by_a_use_that_repeats_ten_times_seven_levels_deep()
    {
        var sb = new StringBuilder("<defs><filter id=\"f\"><feGaussianBlur stdDeviation=\"1\"/></filter><g id=\"a0\" filter=\"url(#f)\"><rect width=\"20\" height=\"20\"/></g>");
        for (var i = 1; i <= 7; i++)
            sb.Append(CultureInfo.InvariantCulture, $"<g id=\"a{i}\" filter=\"url(#f)\">{string.Concat(Enumerable.Repeat($"<use href=\"#a{i - 1}\"/>", 10))}</g>");
        sb.Append("</defs><use href=\"#a7\"/>");
        Refused(sb.ToString(), "filtered elements are nested more than 4 deep");
    }

    [Fact]
    public void Allows_filtered_elements_nested_four_deep_and_refuses_five()
    {
        string Nested(int depth) =>
            "<defs><filter id=\"f\"><feGaussianBlur stdDeviation=\"1\"/></filter></defs>"
            + string.Concat(Enumerable.Repeat("<g filter=\"url(#f)\">", depth)) + "<rect width=\"10\" height=\"10\"/>" + string.Concat(Enumerable.Repeat("</g>", depth));

        // The svg, the groups and the rect, and the filter's one primitive each time a group uses it.
        Read(Nested(SvgLimits.MaxFilterNesting)).Elements.Should().Be(1 + SvgLimits.MaxFilterNesting + 1 + SvgLimits.MaxFilterNesting);
        Refused(Nested(SvgLimits.MaxFilterNesting + 1), "nested more than 4 deep");
    }

    [Fact]
    public void Counts_a_filter_as_elements_each_time_it_is_used()
    {
        var primitives = string.Concat(Enumerable.Repeat("<feOffset dx=\"1\"/>", 20));
        var sb = new StringBuilder($"<defs><filter id=\"f\">{primitives}</filter></defs>");
        for (var i = 0; i < 100; i++) sb.Append("<rect width=\"1\" height=\"1\" filter=\"url(#f)\"/>");

        // 100 shapes and 100 times 20 primitives is over the 2,000 elements allowed.
        Refused(sb.ToString(), "more than 2000 elements");
    }

    [Fact]
    public void Refuses_a_hostile_file_quickly_and_leaves_the_rest_of_the_work_undone()
    {
        var sw = Stopwatch.StartNew();
        var sb = new StringBuilder("<defs><filter id=\"f\"><feGaussianBlur stdDeviation=\"20\"/></filter></defs>");
        for (var i = 0; i < 1500; i++) sb.Append("<rect width=\"20\" height=\"20\" filter=\"url(#f)\"/>");
        Refused(sb.ToString(), "more than 128 elements have a filter");
        sw.Elapsed.Should().BeLessThan(TimeSpan.FromSeconds(5));
    }

    [Fact]
    public void A_filter_or_mask_outside_defs_is_not_drawn_by_itself()
    {
        var doc = Read($"<filter id=\"f\"><feOffset dx=\"1\"/></filter><mask id=\"m\"><rect width=\"1\" height=\"1\"/></mask>{Box}/>");
        doc.Root.Children.Should().ContainSingle();
    }

    [Fact]
    public void A_filter_without_a_blend_or_mask_still_has_no_effect_on_the_other_properties()
    {
        var node = Only($"<defs><filter id=\"f\"><feOffset dx=\"1\"/></filter></defs><g opacity=\"0.5\" filter=\"url(#f)\" style=\"mix-blend-mode:multiply\">{Box}/></g>");
        (node.Opacity, node.BlendMode, node.Filter is not null, node.Mask is null).Should().Be((0.5, SvgBlendMode.Multiply, true, true));
    }
}
