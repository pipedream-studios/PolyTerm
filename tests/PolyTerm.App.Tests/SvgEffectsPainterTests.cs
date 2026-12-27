using System.Diagnostics;
using System.Globalization;
using System.Text;
using AwesomeAssertions;
using PolyTerm.App.Icons.Svg;
using SkiaSharp;
using Xunit;

namespace PolyTerm.App.Tests;

/// <summary>
/// Masks, filters and blend modes drawn by the SVG painter (issue #601). A viewBox of 32 drawn at 32 pixels has one drawing unit
/// to a pixel, so the pixel at (x, y) is the unit square from (x, y). The real-icon comparison with resvg and Chromium is the
/// one-off corpus check in the PR; the hand-made cases against resvg are in <see cref="SvgCaseTests"/>.
/// </summary>
public sealed class SvgEffectsPainterTests
{
    private const string Open32 = "<svg xmlns=\"http://www.w3.org/2000/svg\" xmlns:xlink=\"http://www.w3.org/1999/xlink\" viewBox=\"0 0 32 32\">";
    private static readonly SKColor Black = new(0, 0, 0);
    private static readonly SKColor Red = new(204, 0, 0);
    private static readonly SKColor Blue = new(0, 0, 255);
    private static readonly SKColor Green = new(0, 255, 0);

    private static SvgDocument Read(string body) => SvgReader.Read("icons/effects.svg", Open32 + body + "</svg>");

    private static SKBitmap Draw(SvgDocument doc, int size = 32, SKColor? backdrop = null)
    {
        using var surface = SKSurface.Create(new SKImageInfo(size, size, SKColorType.Rgba8888, SKAlphaType.Premul));
        surface.Canvas.Clear(backdrop ?? SKColors.Transparent);
        SvgPainter.Draw(surface.Canvas, doc, new SKRect(0, 0, size, size), Black).Should().Be(SvgDrawResult.Drawn);
        return SKBitmap.FromImage(surface.Snapshot());
    }

    private static SKBitmap Render(string body, int size = 32, SKColor? backdrop = null) => Draw(Read(body), size, backdrop);

    private static string F(string format, params object[] args) => string.Format(CultureInfo.InvariantCulture, format, args);

    private static void Clear(SKBitmap b, int x, int y) => b.GetPixel(x, y).Alpha.Should().BeLessThanOrEqualTo(2, $"pixel ({x}, {y}) is clear");

    private static void Is(SKBitmap b, int x, int y, SKColor expected, int tolerance = 3)
    {
        var p = b.GetPixel(x, y);
        p.Alpha.Should().BeInRange((byte)Math.Max(0, expected.Alpha - tolerance), (byte)Math.Min(255, expected.Alpha + tolerance), $"alpha of ({x}, {y})");
        p.Red.Should().BeInRange((byte)Math.Max(0, expected.Red - tolerance), (byte)Math.Min(255, expected.Red + tolerance), $"red of ({x}, {y})");
        p.Green.Should().BeInRange((byte)Math.Max(0, expected.Green - tolerance), (byte)Math.Min(255, expected.Green + tolerance), $"green of ({x}, {y})");
        p.Blue.Should().BeInRange((byte)Math.Max(0, expected.Blue - tolerance), (byte)Math.Min(255, expected.Blue + tolerance), $"blue of ({x}, {y})");
    }

    private static void AlphaIs(SKBitmap b, int x, int y, int alpha, int tolerance = 4) =>
        b.GetPixel(x, y).Alpha.Should().BeInRange((byte)Math.Max(0, alpha - tolerance), (byte)Math.Min(255, alpha + tolerance), $"alpha of ({x}, {y})");

    // A red square from 8 to 24 on both axes, the element most tests put an effect on.
    private const string Square = "x=\"8\" y=\"8\" width=\"16\" height=\"16\" fill=\"#c00\"";

    // ---- masks ------------------------------------------------------------------------------------------

    [Fact]
    public void A_luminance_mask_shows_the_element_where_the_mask_is_bright()
    {
        using var b = Render(F("<defs><mask id=\"m\"><rect x=\"0\" y=\"0\" width=\"16\" height=\"32\" fill=\"#fff\"/></mask></defs><rect {0} mask=\"url(#m)\"/>", Square));
        Is(b, 10, 16, Red);
        Clear(b, 20, 16);
        Clear(b, 2, 16);
    }

    [Fact]
    public void A_grey_mask_lets_through_as_much_as_its_brightness()
    {
        using var b = Render(F("<defs><mask id=\"m\"><rect width=\"32\" height=\"32\" fill=\"#808080\"/></mask></defs><rect {0} mask=\"url(#m)\"/>", Square));
        AlphaIs(b, 16, 16, 128, 3);
        using var black = Render(F("<defs><mask id=\"m\"><rect width=\"32\" height=\"32\" fill=\"#000\"/></mask></defs><rect {0} mask=\"url(#m)\"/>", Square));
        Clear(black, 16, 16);
    }

    [Fact]
    public void A_mask_counts_the_opacity_of_what_it_draws_as_well_as_its_brightness()
    {
        using var b = Render(F("<defs><mask id=\"m\"><rect width=\"32\" height=\"32\" fill=\"#fff\" fill-opacity=\"0.25\"/></mask></defs><rect {0} mask=\"url(#m)\"/>", Square));
        AlphaIs(b, 16, 16, 64, 3);
    }

    [Fact]
    public void An_alpha_mask_ignores_the_colour_of_the_mask()
    {
        using var b = Render(F("<defs><mask id=\"m\" style=\"mask-type:alpha\"><rect width=\"16\" height=\"32\" fill=\"#000\"/></mask></defs><rect {0} mask=\"url(#m)\"/>", Square));
        Is(b, 10, 16, Red);
        Clear(b, 20, 16);
    }

    [Fact]
    public void A_mask_region_in_bounding_box_units_cuts_the_element_to_a_part_of_its_box()
    {
        // The element's box is 8 to 24: the region is its left half.
        using var b = Render(F("<defs><mask id=\"m\" x=\"0\" y=\"0\" width=\"0.5\" height=\"1\"><rect width=\"32\" height=\"32\" fill=\"#fff\"/></mask></defs><rect {0} mask=\"url(#m)\"/>", Square));
        Is(b, 10, 16, Red);
        Clear(b, 18, 16);
        Is(b, 10, 22, Red);
    }

    [Fact]
    public void A_mask_region_in_user_units_is_in_the_elements_own_coordinates()
    {
        using var b = Render(F("<defs><mask id=\"m\" maskUnits=\"userSpaceOnUse\" x=\"0\" y=\"0\" width=\"16\" height=\"32\"><rect width=\"32\" height=\"32\" fill=\"#fff\"/></mask></defs><rect {0} mask=\"url(#m)\"/>", Square));
        Is(b, 10, 16, Red);
        Clear(b, 18, 16);
    }

    [Fact]
    public void Mask_content_in_bounding_box_units_is_drawn_in_fractions_of_the_elements_box()
    {
        // The mask's rect covers the left half of the element's box, whatever size the element is.
        using var b = Render(F("<defs><mask id=\"m\" maskContentUnits=\"objectBoundingBox\"><rect width=\"0.5\" height=\"1\" fill=\"#fff\"/></mask></defs><rect {0} mask=\"url(#m)\"/>", Square));
        Is(b, 10, 16, Red);
        Clear(b, 18, 16);
    }

    [Fact]
    public void A_mask_on_a_moved_group_moves_with_it()
    {
        using var b = Render("<defs><mask id=\"m\"><rect width=\"8\" height=\"16\" fill=\"#fff\"/></mask></defs><g transform=\"translate(10 4)\" mask=\"url(#m)\"><rect width=\"16\" height=\"16\" fill=\"#c00\"/></g>");
        Is(b, 12, 10, Red);
        Clear(b, 20, 10);
        Clear(b, 4, 10);
    }

    [Fact]
    public void A_mask_on_an_element_without_a_box_shows_nothing_in_bounding_box_units()
    {
        using var b = Render("<defs><mask id=\"m\"><rect width=\"32\" height=\"32\" fill=\"#fff\"/></mask></defs><path d=\"M4 16 H28\" stroke=\"#c00\" stroke-width=\"4\" mask=\"url(#m)\"/>");
        for (var x = 0; x < 32; x++) Clear(b, x, 16);

        // In user units the mask needs no box, and the line shows.
        using var user = Render("<defs><mask id=\"m\" maskUnits=\"userSpaceOnUse\" x=\"0\" y=\"0\" width=\"32\" height=\"32\"><rect width=\"32\" height=\"32\" fill=\"#fff\"/></mask></defs><path d=\"M4 16 H28\" stroke=\"#c00\" stroke-width=\"4\" mask=\"url(#m)\"/>");
        Is(user, 16, 16, Red);
    }

    [Fact]
    public void A_mask_and_group_opacity_apply_together()
    {
        using var b = Render(F("<defs><mask id=\"m\"><rect width=\"32\" height=\"32\" fill=\"#fff\"/></mask></defs><g opacity=\"0.5\" mask=\"url(#m)\"><rect {0}/></g>", Square));
        AlphaIs(b, 16, 16, 128, 3);
    }

    [Fact]
    public void A_mask_can_use_a_gradient_for_a_fade()
    {
        using var b = Render(F("<defs><linearGradient id=\"g\" gradientUnits=\"userSpaceOnUse\" x1=\"8\" x2=\"24\"><stop offset=\"0\" stop-color=\"#000\"/><stop offset=\"1\" stop-color=\"#fff\"/></linearGradient><mask id=\"m\"><rect width=\"32\" height=\"32\" fill=\"url(#g)\"/></mask></defs><rect {0} mask=\"url(#m)\"/>", Square));
        b.GetPixel(9, 16).Alpha.Should().BeLessThan(40);
        b.GetPixel(22, 16).Alpha.Should().BeGreaterThan(215);
    }

    // ---- blend modes ------------------------------------------------------------------------------------

    [Fact]
    public void A_blend_mode_blends_the_group_with_what_is_under_it_in_the_icon()
    {
        // Red (204, 0, 0) under blue (0, 102, 204): screen is the lighter of both added, multiply is 0 in each channel here.
        const string Under = "<rect x=\"4\" y=\"4\" width=\"16\" height=\"16\" fill=\"#c00\"/>";
        using var screen = Render(Under + "<rect x=\"12\" y=\"12\" width=\"16\" height=\"16\" fill=\"#0066cc\" style=\"mix-blend-mode:screen\"/>");
        Is(screen, 16, 16, new SKColor(204, 102, 204));
        Is(screen, 6, 6, Red);
        Is(screen, 26, 26, new SKColor(0, 102, 204));

        using var multiply = Render(Under + "<rect x=\"12\" y=\"12\" width=\"16\" height=\"16\" fill=\"#0066cc\" style=\"mix-blend-mode:multiply\"/>");
        Is(multiply, 16, 16, new SKColor(0, 0, 0));
        Is(multiply, 26, 26, new SKColor(0, 102, 204));
    }

    [Fact]
    public void A_blend_mode_never_blends_with_what_is_behind_the_icon()
    {
        // The window behind the icon is not part of the drawing: multiply against green would give (0, 102, 0).
        using var b = Render("<rect x=\"8\" y=\"8\" width=\"16\" height=\"16\" fill=\"#0066cc\" style=\"mix-blend-mode:multiply\"/>", backdrop: new SKColor(0, 255, 0));
        Is(b, 16, 16, new SKColor(0, 102, 204));
        Is(b, 2, 2, Green);
    }

    [Theory]
    [InlineData("normal")]
    [InlineData("multiply")]
    [InlineData("screen")]
    [InlineData("darken")]
    [InlineData("lighten")]
    [InlineData("overlay")]
    [InlineData("color-dodge")]
    [InlineData("color-burn")]
    [InlineData("hard-light")]
    [InlineData("soft-light")]
    [InlineData("difference")]
    [InlineData("exclusion")]
    [InlineData("hue")]
    [InlineData("saturation")]
    [InlineData("color")]
    [InlineData("luminosity")]
    public void Draws_every_blend_mode_and_leaves_the_part_with_nothing_under_it_as_it_is(string mode)
    {
        using var b = Render($"<rect x=\"4\" y=\"4\" width=\"16\" height=\"16\" fill=\"#c00\"/><rect x=\"12\" y=\"12\" width=\"16\" height=\"16\" fill=\"#0066cc\" style=\"mix-blend-mode:{mode}\"/>");
        Is(b, 26, 26, new SKColor(0, 102, 204));
        Is(b, 6, 6, Red);
        if (mode != "normal") b.GetPixel(16, 16).Should().NotBe(new SKColor(0, 102, 204), "the overlap is blended");
    }

    // ---- filters ----------------------------------------------------------------------------------------

    private static string Filtered(string primitives, string filterAttributes = "", string element = $"<rect {Square}")
        => $"<defs><filter id=\"f\"{filterAttributes}>{primitives}</filter></defs>{element} filter=\"url(#f)\"/>";

    // A region well outside the element, so that moves and growth are not cut off.
    private const string Roomy = " x=\"-1\" y=\"-1\" width=\"3\" height=\"3\"";

    [Fact]
    public void A_flood_fills_the_filter_region_and_nothing_outside_it()
    {
        // The default region is the box plus 10% on each side: 6.4 to 25.6, which takes in the whole pixels 6 to 25 as browsers do.
        using var b = Render(Filtered("<feFlood flood-color=\"#00f\"/>"));
        Is(b, 6, 16, Blue);
        Is(b, 16, 16, Blue);
        Is(b, 25, 16, Blue);
        Clear(b, 5, 16);
        Clear(b, 26, 16);
        Clear(b, 3, 16);
    }

    [Fact]
    public void A_filter_region_in_user_units_stands_on_its_own()
    {
        using var b = Render(Filtered("<feFlood flood-color=\"#00f\"/>", " filterUnits=\"userSpaceOnUse\" x=\"0\" y=\"0\" width=\"10\" height=\"10\"", "<rect x=\"20\" y=\"20\" width=\"8\" height=\"8\" fill=\"#c00\""));
        Is(b, 5, 5, Blue);
        Clear(b, 15, 5);
        Clear(b, 24, 24);
    }

    [Fact]
    public void A_flood_with_a_subregion_is_cut_to_it()
    {
        using var b = Render(Filtered("<feFlood flood-color=\"#00f\" x=\"10\" y=\"10\" width=\"4\" height=\"4\"/>"));
        Is(b, 11, 11, Blue);
        Clear(b, 15, 11);
        Clear(b, 8, 8);
    }

    /// <summary>Skia has no filter for a negative size, which used to throw on the render thread (issue #770).</summary>
    [Theory]
    [InlineData("<feFlood flood-color=\"#00f\" height=\"-8\"/>")]
    [InlineData("<feFlood flood-color=\"#00f\" width=\"-8\"/>")]
    [InlineData("<feFlood flood-color=\"#00f\" width=\"0\"/>")]
    [InlineData("<feFlood flood-color=\"#00f\" x=\"100\"/>")]
    [InlineData("<feOffset dx=\"0\" dy=\"0\" width=\"-1\" height=\"-1\"/>")]
    public void A_primitive_whose_rectangle_has_no_size_draws_nothing(string primitive)
    {
        using var b = Render(Filtered(primitive));
        Clear(b, 16, 16);
        Clear(b, 7, 7);
    }

    [Fact]
    public void An_offset_moves_the_drawing()
    {
        using var b = Render(Filtered("<feOffset dx=\"8\" dy=\"0\"/>", Roomy, "<rect x=\"4\" y=\"10\" width=\"8\" height=\"8\" fill=\"#c00\""));
        Clear(b, 6, 14);
        Is(b, 14, 14, Red);
        Clear(b, 22, 14);
    }

    [Fact]
    public void A_blur_softens_the_edge_and_keeps_the_middle()
    {
        using var b = Render(Filtered("<feGaussianBlur stdDeviation=\"2\"/>", Roomy));
        Is(b, 16, 16, Red);
        var edge = b.GetPixel(8, 16).Alpha;
        edge.Should().BeInRange((byte)90, (byte)220, "half way through the edge");
        b.GetPixel(5, 16).Alpha.Should().BeInRange((byte)1, (byte)60, "the halo outside the box");
        Clear(b, 0, 16);
    }

    [Fact]
    public void A_colour_matrix_recolours_with_its_offset_column_between_0_and_1()
    {
        using var b = Render(Filtered("<feColorMatrix values=\"0 0 0 0 0  0 0 0 0 1  0 0 0 0 0  0 0 0 1 0\"/>"));
        Is(b, 16, 16, Green);
        Clear(b, 3, 16);
    }

    [Fact]
    public void An_identity_matrix_gives_the_colour_back_after_going_through_linear_RGB_and_back()
    {
        using var linear = Render(Filtered("<feColorMatrix/>"));
        Is(linear, 16, 16, Red, 2);
        using var srgb = Render(Filtered("<feColorMatrix/>", " color-interpolation-filters=\"sRGB\""));
        Is(srgb, 16, 16, Red, 1);
    }

    [Fact]
    public void Composite_in_cuts_a_flood_to_the_shape()
    {
        using var b = Render(Filtered("<feFlood flood-color=\"#00f\" result=\"f\"/><feComposite in=\"f\" in2=\"SourceAlpha\" operator=\"in\"/>"));
        Is(b, 16, 16, Blue);
        Clear(b, 7, 16);
    }

    [Fact]
    public void An_arithmetic_composite_adds_its_inputs()
    {
        // k2 and k3 of one half each: the average of the drawing and an offset copy of it, so a half-covered pixel is half red.
        using var b = Render(Filtered("<feOffset dx=\"8\" result=\"o\"/><feComposite in=\"SourceGraphic\" in2=\"o\" operator=\"arithmetic\" k2=\"0.5\" k3=\"0.5\"/>", Roomy, "<rect x=\"4\" y=\"10\" width=\"8\" height=\"8\" fill=\"#c00\""));
        AlphaIs(b, 6, 14, 128, 4);
        AlphaIs(b, 14, 14, 128, 4);
    }

    [Fact]
    public void A_merge_layers_its_inputs_in_order()
    {
        using var b = Render(Filtered("<feOffset dx=\"6\" result=\"o\"/><feMerge><feMergeNode in=\"o\"/><feMergeNode in=\"SourceGraphic\"/></feMerge>", Roomy, "<rect x=\"4\" y=\"10\" width=\"8\" height=\"8\" fill=\"#c00\""));
        Is(b, 6, 14, Red);
        Is(b, 14, 14, Red);
        Clear(b, 18, 14);
    }

    [Fact]
    public void A_blend_primitive_multiplies_the_drawing_with_a_flood()
    {
        using var b = Render(Filtered("<feFlood flood-color=\"#0066cc\" result=\"f\"/><feBlend in=\"SourceGraphic\" in2=\"f\" mode=\"multiply\"/>", Roomy));
        // Red over a blue flood, multiplied: (204 * 0, 0 * 102, 0 * 204) is black where they overlap, and the flood's own colour elsewhere.
        Is(b, 16, 16, new SKColor(0, 0, 0), 4);
        Is(b, 4, 16, new SKColor(0, 102, 204), 4);
    }

    [Fact]
    public void Morphology_grows_and_shrinks_the_shape()
    {
        using var dilated = Render(Filtered("<feMorphology operator=\"dilate\" radius=\"2\"/>", Roomy));
        Is(dilated, 6, 16, Red);
        Clear(dilated, 4, 16);
        using var eroded = Render(Filtered("<feMorphology operator=\"erode\" radius=\"2\"/>", Roomy));
        Clear(eroded, 9, 16);
        Is(eroded, 12, 16, Red);
        Clear(eroded, 6, 16);
    }

    [Fact]
    public void A_drop_shadow_goes_under_the_drawing()
    {
        using var b = Render(Filtered("<feDropShadow dx=\"4\" dy=\"0\" stdDeviation=\"0\" flood-color=\"#00f\"/>", Roomy, "<rect x=\"4\" y=\"8\" width=\"8\" height=\"16\" fill=\"#c00\""));
        Is(b, 6, 16, Red);
        Is(b, 14, 16, Blue);
        Clear(b, 20, 16);
    }

    [Fact]
    public void A_filter_comes_before_the_clip_so_the_clip_cuts_what_the_filter_made()
    {
        // The blur reaches far enough in at x = 12 to be nearly solid. If the clip came first, the blur would start at the cut.
        using var b = Render(F("<defs><filter id=\"f\" x=\"-1\" y=\"-1\" width=\"3\" height=\"3\"><feGaussianBlur stdDeviation=\"2\"/></filter><clipPath id=\"c\"><rect x=\"12\" y=\"0\" width=\"20\" height=\"32\"/></clipPath></defs><rect {0} filter=\"url(#f)\" clip-path=\"url(#c)\"/>", Square));
        b.GetPixel(12, 16).Alpha.Should().BeGreaterThan(215);
        Clear(b, 10, 16);
        Is(b, 18, 16, Red);
    }

    [Fact]
    public void A_filter_comes_before_the_mask_and_the_opacity()
    {
        using var b = Render(F("<defs><filter id=\"f\"><feFlood flood-color=\"#00f\"/></filter><mask id=\"m\" maskUnits=\"userSpaceOnUse\" x=\"0\" y=\"0\" width=\"16\" height=\"32\"><rect width=\"32\" height=\"32\" fill=\"#fff\"/></mask></defs><rect {0} filter=\"url(#f)\" mask=\"url(#m)\" opacity=\"0.5\"/>", Square));
        AlphaIs(b, 10, 16, 128, 3);
        b.GetPixel(10, 16).Blue.Should().BeGreaterThan(250);
        Clear(b, 20, 16);
    }

    [Fact]
    public void A_filter_on_an_element_with_no_box_draws_nothing_in_bounding_box_units_and_something_in_user_units()
    {
        const string Line = "<path d=\"M4 16 H28\" stroke=\"#c00\" stroke-width=\"4\"";
        using var none = Render($"<defs><filter id=\"f\"><feOffset dx=\"1\"/></filter></defs>{Line} filter=\"url(#f)\"/>");
        for (var x = 0; x < 32; x++) Clear(none, x, 16);

        using var user = Render($"<defs><filter id=\"f\" filterUnits=\"userSpaceOnUse\" x=\"0\" y=\"0\" width=\"32\" height=\"32\"><feOffset dx=\"1\"/></filter></defs>{Line} filter=\"url(#f)\"/>");
        Is(user, 16, 16, Red);
    }

    [Fact]
    public void A_filter_works_at_other_sizes_and_under_a_scaled_canvas()
    {
        using var big = Render(Filtered("<feColorMatrix values=\"0 0 0 0 0  0 0 0 0 1  0 0 0 0 0  0 0 0 1 0\"/>"), size: 128);
        Is(big, 64, 64, Green);
        Clear(big, 12, 64);
        Is(big, 36, 64, Green);
    }

    [Fact]
    public void Blur_is_in_the_drawings_units_so_it_grows_with_the_icon()
    {
        using var small = Render(Filtered("<feGaussianBlur stdDeviation=\"2\"/>", Roomy), size: 32);
        using var large = Render(Filtered("<feGaussianBlur stdDeviation=\"2\"/>", Roomy), size: 128);
        // The halo outside the square's left edge (drawing units 0 to 8) holds the same total light at any size.
        double Halo(SKBitmap bitmap, int scale) => Enumerable.Range(0, 8 * scale).Sum(x => bitmap.GetPixel(x, 16 * scale).Alpha) / (double)scale;
        var a = Halo(small, 1);
        var b = Halo(large, 4);
        a.Should().BeGreaterThan(100);
        Math.Abs(a - b).Should().BeLessThan(a * 0.15, "the 32 pixel icon samples the halo coarsely");
    }

    // ---- limits -----------------------------------------------------------------------------------------

    [Fact]
    public void An_icon_that_asks_for_more_layers_than_the_budget_allows_draws_nothing_and_says_so()
    {
        // 128 filtered elements, each blurred as widely as the drawing and with a morphology after it, over a region 11 times the box.
        var sb = new StringBuilder("<defs><filter id=\"f\" x=\"-5\" y=\"-5\" width=\"11\" height=\"11\"><feGaussianBlur stdDeviation=\"32\"/><feMorphology operator=\"dilate\" radius=\"4\"/></filter></defs>");
        for (var i = 0; i < SvgLimits.MaxFilteredElements; i++) sb.Append("<rect width=\"30\" height=\"30\" fill=\"#c00\" filter=\"url(#f)\"/>");
        var doc = Read(sb.ToString());

        using var surface = SKSurface.Create(new SKImageInfo(64, 64, SKColorType.Rgba8888, SKAlphaType.Premul));
        surface.Canvas.Clear(new SKColor(0, 255, 0));
        var sw = Stopwatch.StartNew();
        SvgPainter.Draw(surface.Canvas, doc, new SKRect(0, 0, 64, 64), Black).Should().Be(SvgDrawResult.OverBudget);
        sw.Elapsed.Should().BeLessThan(TimeSpan.FromSeconds(5));

        // The canvas is as it was: no part of the icon is left on it.
        using var after = SKBitmap.FromImage(surface.Snapshot());
        Is(after, 32, 32, Green, 0);
        Is(after, 2, 2, Green, 0);
    }

    [Fact]
    public void The_heaviest_real_look_of_a_filtered_icon_is_well_inside_the_budget()
    {
        // A drop shadow and a glow on a few shapes, as icon packs have them, at a large size.
        var sb = new StringBuilder("<defs><filter id=\"f\" x=\"-0.3\" y=\"-0.3\" width=\"1.6\" height=\"1.6\"><feGaussianBlur in=\"SourceAlpha\" stdDeviation=\"2\"/><feOffset dx=\"1\" dy=\"2\" result=\"s\"/><feMerge><feMergeNode in=\"s\"/><feMergeNode in=\"SourceGraphic\"/></feMerge></filter></defs>");
        for (var i = 0; i < 20; i++) sb.Append(CultureInfo.InvariantCulture, $"<circle cx=\"{4 + i}\" cy=\"16\" r=\"3\" fill=\"#c00\" filter=\"url(#f)\"/>");
        using var b = Draw(Read(sb.ToString()), 512);
        b.GetPixel(256, 256).Alpha.Should().Be(255);
    }

    [Fact]
    public void Filters_nested_four_deep_with_the_widest_blur_draw_or_stop_quickly()
    {
        var sb = new StringBuilder("<defs><filter id=\"f\" x=\"-5\" y=\"-5\" width=\"11\" height=\"11\"><feGaussianBlur stdDeviation=\"32\"/><feMorphology operator=\"dilate\" radius=\"4\"/></filter></defs>");
        for (var i = 0; i < SvgLimits.MaxFilterNesting; i++) sb.Append("<g filter=\"url(#f)\">");
        sb.Append("<rect width=\"30\" height=\"30\" fill=\"#c00\"/>");
        for (var i = 0; i < SvgLimits.MaxFilterNesting; i++) sb.Append("</g>");
        var doc = Read(sb.ToString());

        using var surface = SKSurface.Create(new SKImageInfo(256, 256, SKColorType.Rgba8888, SKAlphaType.Premul));
        var sw = Stopwatch.StartNew();
        SvgPainter.Draw(surface.Canvas, doc, new SKRect(0, 0, 256, 256), Black).Should().BeOneOf(SvgDrawResult.Drawn, SvgDrawResult.OverBudget);
        sw.Elapsed.Should().BeLessThan(TimeSpan.FromSeconds(5));
    }

    [Fact]
    public void A_filter_region_of_a_hundred_million_units_costs_no_more_than_a_small_one()
    {
        var doc = Read("<defs><filter id=\"f\" filterUnits=\"userSpaceOnUse\" x=\"-100000000\" y=\"-100000000\" width=\"200000000\" height=\"200000000\"><feGaussianBlur stdDeviation=\"8\"/></filter></defs><rect width=\"30\" height=\"30\" fill=\"#c00\" filter=\"url(#f)\"/>");
        var sw = Stopwatch.StartNew();
        using var b = Draw(doc, 256);
        sw.Elapsed.Should().BeLessThan(TimeSpan.FromSeconds(5));

        // A 30-unit square blurred by 8 is not quite solid in the middle (about 89%), but it is there and it is red.
        b.GetPixel(128, 128).Alpha.Should().BeInRange((byte)215, (byte)245);
        b.GetPixel(128, 128).Red.Should().BeGreaterThan(200);
    }

    [Fact]
    public void Mask_and_filter_content_follow_a_live_theme_colour()
    {
        // currentColor in a mask and in a flood is the colour the painter is given, as everywhere else.
        var doc = Read("<g color=\"#00f\"><defs><mask id=\"m\"><rect width=\"32\" height=\"32\" fill=\"currentColor\"/></mask></defs></g><rect x=\"8\" y=\"8\" width=\"16\" height=\"16\" fill=\"currentColor\" mask=\"url(#m)\"/>");
        using var white = Draw(doc);
        AlphaIs(white, 16, 16, 0, 2); // currentColor is black from the theme: a black mask hides everything.

        using var surface = SKSurface.Create(new SKImageInfo(32, 32, SKColorType.Rgba8888, SKAlphaType.Premul));
        SvgPainter.Draw(surface.Canvas, doc, new SKRect(0, 0, 32, 32), new SKColor(255, 255, 255)).Should().Be(SvgDrawResult.Drawn);
        using var lit = SKBitmap.FromImage(surface.Snapshot());
        Is(lit, 16, 16, new SKColor(255, 255, 255));
    }
}
