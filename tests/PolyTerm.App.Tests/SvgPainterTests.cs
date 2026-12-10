using System.Globalization;
using Avalonia;
using Avalonia.Headless.XUnit;
using Avalonia.Media;
using Avalonia.Skia.Helpers;
using AwesomeAssertions;
using PolyTerm.App.Icons.Svg;
using SkiaSharp;
using Xunit;

namespace PolyTerm.App.Tests;

/// <summary>
/// The SVG painter (issue #600): files go through the reader, are drawn on a Skia canvas and the pixels are checked.
/// A viewBox of 32 drawn at 32 pixels has one drawing unit to a pixel, so the pixel at (x, y) is the unit square
/// from (x, y), and shapes with whole-number edges have crisp edges. The painter's goldens are in #603.
/// </summary>
public sealed class SvgPainterTests
{
    private const string Open32 = "<svg xmlns=\"http://www.w3.org/2000/svg\" xmlns:xlink=\"http://www.w3.org/1999/xlink\" viewBox=\"0 0 32 32\">";
    private static readonly SKColor Black = new(0, 0, 0);

    private static SvgDocument Read(string body, string open = Open32) => SvgReader.Read("icons/test.svg", open + body + "</svg>");

    private static SKBitmap Draw(SvgDocument doc, int size, SKColor? current = null, SKRect? target = null, float canvasScale = 1)
    {
        using var surface = SKSurface.Create(new SKImageInfo(size, size, SKColorType.Rgba8888, SKAlphaType.Premul));
        surface.Canvas.Clear(SKColors.Transparent);
        surface.Canvas.Scale(canvasScale);
        var result = SvgPainter.Draw(surface.Canvas, doc, target ?? new SKRect(0, 0, size / canvasScale, size / canvasScale), current ?? Black);
        result.Should().Be(SvgDrawResult.Drawn);
        return SKBitmap.FromImage(surface.Snapshot());
    }

    private static SKBitmap Render(string body, int size = 32, SKColor? current = null, string open = Open32) => Draw(Read(body, open), size, current);

    private static string F(string format, params object[] args) => string.Format(CultureInfo.InvariantCulture, format, args);

    private static void IsTransparent(SKBitmap bitmap, int x, int y) => bitmap.GetPixel(x, y).Alpha.Should().Be(0, $"pixel ({x}, {y})");

    private static void Is(SKBitmap bitmap, int x, int y, SKColor expected, int tolerance = 2)
    {
        var p = bitmap.GetPixel(x, y);
        p.Alpha.Should().BeInRange((byte)Math.Max(0, expected.Alpha - tolerance), (byte)Math.Min(255, expected.Alpha + tolerance), $"alpha of ({x}, {y})");
        p.Red.Should().BeInRange((byte)Math.Max(0, expected.Red - tolerance), (byte)Math.Min(255, expected.Red + tolerance), $"red of ({x}, {y})");
        p.Green.Should().BeInRange((byte)Math.Max(0, expected.Green - tolerance), (byte)Math.Min(255, expected.Green + tolerance), $"green of ({x}, {y})");
        p.Blue.Should().BeInRange((byte)Math.Max(0, expected.Blue - tolerance), (byte)Math.Min(255, expected.Blue + tolerance), $"blue of ({x}, {y})");
    }

    private static readonly SKColor Red = new(204, 0, 0);
    private static readonly SKColor Blue = new(0, 102, 204);

    // ---- fills and colours -----------------------------------------------------------------------------

    [Fact]
    public void Fills_a_shape_with_the_colour_in_the_file_and_leaves_the_rest_clear()
    {
        using var bitmap = Render("<rect x=\"4\" y=\"4\" width=\"16\" height=\"16\" fill=\"#c00\"/>");
        Is(bitmap, 4, 4, Red);
        Is(bitmap, 19, 19, Red);
        IsTransparent(bitmap, 3, 10);
        IsTransparent(bitmap, 20, 10);
        IsTransparent(bitmap, 10, 20);
    }

    [Fact]
    public void Draws_every_kind_of_shape_and_path_command()
    {
        // One shape each: all drawn in the same place, so one pixel in the middle tells they are all there.
        string[] shapes =
        [
            "<rect x=\"8\" y=\"8\" width=\"16\" height=\"16\"/>",
            "<circle cx=\"16\" cy=\"16\" r=\"8\"/>",
            "<ellipse cx=\"16\" cy=\"16\" rx=\"8\" ry=\"6\"/>",
            "<polygon points=\"8,8 24,8 24,24 8,24\"/>",
            "<path d=\"M8 8H24V24H8Z\"/>",
            "<path d=\"M8 16A8 8 0 0 1 24 16A8 8 0 0 1 8 16Z\"/>",
            "<path d=\"M8 8C8 8 24 8 24 8Q24 24 24 24L8 24Z\"/>",
        ];
        foreach (var shape in shapes)
        {
            using var bitmap = Render(shape);
            Is(bitmap, 16, 16, Black, 0);
        }
    }

    [Fact]
    public void An_arc_follows_the_sweep_and_large_arc_flags()
    {
        // From (8,16) to (24,16) with radius 8: the sweep flag picks the half above or below, the same circle either way.
        using var above = Render("<path d=\"M8 16A8 8 0 0 1 24 16Z\"/>");
        Is(above, 16, 10, Black, 0);
        IsTransparent(above, 16, 22);
        using var below = Render("<path d=\"M8 16A8 8 0 0 0 24 16Z\"/>");
        Is(below, 16, 22, Black, 0);
        IsTransparent(below, 16, 10);
    }

    [Fact]
    public void Even_odd_leaves_the_inner_square_of_two_squares_unfilled()
    {
        const string squares = "M4 4H28V28H4ZM10 10H22V22H10Z";
        using var evenOdd = Render($"<path d=\"{squares}\" fill-rule=\"evenodd\"/>");
        IsTransparent(evenOdd, 16, 16);
        Is(evenOdd, 6, 6, Black, 0);
        using var nonZero = Render($"<path d=\"{squares}\"/>");
        Is(nonZero, 16, 16, Black, 0);
    }

    [Fact]
    public void Current_colour_is_the_one_given_and_the_files_own_colour_wins()
    {
        var themeColour = new SKColor(10, 200, 30);
        using var follows = Render("<rect width=\"16\" height=\"32\" fill=\"currentColor\"/>", current: themeColour);
        Is(follows, 4, 4, themeColour, 0);

        using var own = Render("<g color=\"#06c\"><rect width=\"16\" height=\"32\" fill=\"currentColor\"/></g>", current: themeColour);
        Is(own, 4, 4, Blue, 0);

        // The theme's colour keeps its own alpha, and the shape's opacity multiplies it.
        using var faded = Render("<rect width=\"16\" height=\"32\" fill=\"currentColor\" fill-opacity=\".5\"/>", current: themeColour.WithAlpha(128));
        faded.GetPixel(4, 4).Alpha.Should().BeInRange((byte)63, (byte)65);
    }

    [Fact]
    public void Fill_and_stroke_opacity_are_separate()
    {
        using var bitmap = Render("<rect x=\"8\" y=\"8\" width=\"16\" height=\"16\" fill=\"#c00\" fill-opacity=\".5\" stroke=\"#06c\" stroke-width=\"4\" stroke-opacity=\".25\"/>");
        Is(bitmap, 16, 16, Red.WithAlpha(128), 1);
        Is(bitmap, 7, 16, Blue.WithAlpha(64), 4);       // a quarter-opaque colour is stored premultiplied, so reads back a few steps off
    }

    // ---- strokes -----------------------------------------------------------------------------------------

    [Fact]
    public void Line_caps_decide_how_far_a_line_reaches_past_its_ends()
    {
        const string line = "<path d=\"M10 16H22\" stroke=\"#000\" stroke-width=\"8\" stroke-linecap=\"{0}\" fill=\"none\"/>";
        using var butt = Render(F(line, "butt"));
        IsTransparent(butt, 8, 16);
        using var round = Render(F(line, "round"));
        Is(round, 8, 16, Black, 0);
        IsTransparent(round, 6, 12);
        using var square = Render(F(line, "square"));
        Is(square, 7, 12, Black, 0);
    }

    [Fact]
    public void Line_joins_and_the_miter_limit_decide_the_shape_of_a_corner()
    {
        // A sharp corner at (16, 8), ratio of the miter to the width about 2.2: a point above it for miter, none for bevel or round.
        const string corner = "<path d=\"M8 24L16 8L24 24\" stroke=\"#000\" stroke-width=\"6\" stroke-linejoin=\"{0}\" {1} fill=\"none\"/>";
        using var miter = Render(F(corner, "miter", ""));
        Is(miter, 16, 3, Black, 0);
        using var bevel = Render(F(corner, "bevel", ""));
        IsTransparent(bevel, 16, 3);
        using var round = Render(F(corner, "round", ""));
        IsTransparent(round, 16, 3);
        using var limited = Render(F(corner, "miter", "stroke-miterlimit=\"2\""));
        IsTransparent(limited, 16, 3);
    }

    [Fact]
    public void A_dashed_line_has_gaps_where_the_pattern_has_them()
    {
        // 4 on and 2 off from x = 4: on for 4..8, 10..14, 16..20.
        using var bitmap = Render("<path d=\"M4 16H28\" stroke=\"#000\" stroke-width=\"3\" stroke-dasharray=\"4 2\" fill=\"none\"/>");
        Is(bitmap, 5, 16, Black, 0);
        IsTransparent(bitmap, 8, 16);
        IsTransparent(bitmap, 9, 16);
        Is(bitmap, 10, 16, Black, 0);

        using var shifted = Render("<path d=\"M4 16H28\" stroke=\"#000\" stroke-width=\"3\" stroke-dasharray=\"4 2\" stroke-dashoffset=\"4\" fill=\"none\"/>");
        IsTransparent(shifted, 4, 16);
        IsTransparent(shifted, 5, 16);
        Is(shifted, 6, 16, Black, 0);
    }

    [Fact]
    public void Paint_order_puts_the_stroke_under_the_fill()
    {
        // The stroke's inner half is under or over the fill, so the pixel just inside the edge shows which.
        const string rect = "<rect x=\"8\" y=\"8\" width=\"16\" height=\"16\" fill=\"#c00\" stroke=\"#06c\" stroke-width=\"8\" {0}/>";
        using var normal = Render(F(rect, ""));
        Is(normal, 10, 16, Blue, 0);
        using var strokeFirst = Render(F(rect, "paint-order=\"stroke\""));
        Is(strokeFirst, 10, 16, Red, 0);
        Is(strokeFirst, 6, 16, Blue, 0);
    }

    // ---- gradients ---------------------------------------------------------------------------------------

    [Fact]
    public void A_linear_gradient_in_user_space_runs_from_one_colour_to_the_next()
    {
        using var bitmap = Render(
            "<defs><linearGradient id=\"g\" gradientUnits=\"userSpaceOnUse\" x1=\"4\" y1=\"0\" x2=\"28\" y2=\"0\"><stop offset=\"0\" stop-color=\"#f00\"/><stop offset=\".5\" stop-color=\"#0f0\"/><stop offset=\"1\" stop-color=\"#00f\"/></linearGradient></defs>"
            + "<rect x=\"2\" y=\"8\" width=\"28\" height=\"16\" fill=\"url(#g)\"/>");
        Is(bitmap, 2, 16, new SKColor(255, 0, 0), 4);                   // before the start: the first stop's colour carries on
        Is(bitmap, 15, 16, new SKColor(0, 255, 0), 12);
        Is(bitmap, 29, 16, new SKColor(0, 0, 255), 4);
        var quarter = bitmap.GetPixel(10, 16);
        (quarter.Red > 60 && quarter.Green > 60 && quarter.Blue < 10).Should().BeTrue($"a quarter of the way is red and green mixed, got {quarter}");
    }

    [Fact]
    public void A_bounding_box_gradient_follows_the_shape_and_its_own_transform()
    {
        const string stops = "<stop offset=\"0\" stop-color=\"#f00\"/><stop offset=\"1\" stop-color=\"#00f\"/>";
        using var plain = Render($"<defs><linearGradient id=\"g\" x1=\"0\" y1=\"0\" x2=\"1\" y2=\"0\">{stops}</linearGradient></defs><rect x=\"8\" y=\"8\" width=\"16\" height=\"16\" fill=\"url(#g)\"/>");
        plain.GetPixel(8, 16).Red.Should().BeGreaterThan(plain.GetPixel(8, 16).Blue);
        plain.GetPixel(23, 16).Blue.Should().BeGreaterThan(plain.GetPixel(23, 16).Red);

        // scale(2 1) makes the gradient twice as wide as the box, so at the box's right edge it is only half way.
        using var stretched = Render($"<defs><linearGradient id=\"g\" x1=\"0\" y1=\"0\" x2=\"1\" y2=\"0\" gradientTransform=\"scale(2 1)\">{stops}</linearGradient></defs><rect x=\"8\" y=\"8\" width=\"16\" height=\"16\" fill=\"url(#g)\"/>");
        var edge = stretched.GetPixel(23, 16);
        (edge.Red, edge.Blue).Should().Match<(byte Red, byte Blue)>(c => Math.Abs(c.Red - c.Blue) < 40);
    }

    [Fact]
    public void A_radial_gradient_is_centred_on_its_centre_and_a_gradient_on_a_flat_shape_paints_nothing()
    {
        using var radial = Render(
            "<defs><radialGradient id=\"g\"><stop offset=\"0\" stop-color=\"#f00\"/><stop offset=\"1\" stop-color=\"#00f\"/></radialGradient></defs>"
            + "<rect x=\"4\" y=\"4\" width=\"24\" height=\"24\" fill=\"url(#g)\"/>");
        radial.GetPixel(16, 16).Red.Should().BeGreaterThan(225);
        radial.GetPixel(4, 4).Blue.Should().BeGreaterThan(225);

        using var flat = Render(
            "<defs><linearGradient id=\"g\"><stop offset=\"0\" stop-color=\"#f00\"/><stop offset=\"1\" stop-color=\"#00f\"/></linearGradient></defs>"
            + "<path d=\"M4 16H28\" stroke=\"url(#g)\" stroke-width=\"4\" fill=\"none\"/>");
        IsTransparent(flat, 16, 16);
    }

    // ---- clip paths, use and opacity -----------------------------------------------------------------------

    [Fact]
    public void A_clip_path_cuts_the_shape_to_its_outline()
    {
        using var bitmap = Render("<defs><clipPath id=\"c\"><circle cx=\"16\" cy=\"16\" r=\"10\"/></clipPath></defs><rect width=\"32\" height=\"32\" fill=\"#c00\" clip-path=\"url(#c)\"/>");
        Is(bitmap, 16, 16, Red);
        IsTransparent(bitmap, 1, 1);
        IsTransparent(bitmap, 30, 30);
    }

    [Fact]
    public void A_clip_path_of_several_shapes_keeps_each_ones_fill_rule()
    {
        // Two squares in one clip path with even-odd: the first with a hole, the second alone beside it.
        using var bitmap = Render(
            "<defs><clipPath id=\"c\"><path clip-rule=\"evenodd\" d=\"M2 2H18V18H2ZM6 6H14V14H6Z\"/><rect x=\"20\" y=\"20\" width=\"10\" height=\"10\"/></clipPath></defs>"
            + "<rect width=\"32\" height=\"32\" fill=\"#c00\" clip-path=\"url(#c)\"/>");
        Is(bitmap, 3, 3, Red);
        IsTransparent(bitmap, 10, 10);
        Is(bitmap, 25, 25, Red);
        IsTransparent(bitmap, 19, 4);
    }

    [Fact]
    public void Use_draws_the_shape_again_where_it_is_asked_to()
    {
        using var bitmap = Render("<defs><path id=\"p\" d=\"M0 0h10v10h-10z\" fill=\"#06c\"/></defs><use href=\"#p\" x=\"4\" y=\"4\"/><use xlink:href=\"#p\" x=\"16\" y=\"16\"/>");
        Is(bitmap, 5, 5, Blue);
        Is(bitmap, 20, 20, Blue);
        IsTransparent(bitmap, 5, 20);
    }

    [Fact]
    public void A_group_fades_as_one_picture_so_its_overlaps_do_not_show()
    {
        using var bitmap = Render("<g opacity=\".5\"><rect x=\"4\" y=\"4\" width=\"16\" height=\"16\" fill=\"#c00\"/><rect x=\"12\" y=\"12\" width=\"16\" height=\"16\" fill=\"#06c\"/></g>");
        Is(bitmap, 6, 6, Red.WithAlpha(128), 1);
        // The blue square is on top of the red one, and the group is faded once: half as visible, not three quarters.
        Is(bitmap, 16, 16, Blue.WithAlpha(128), 1);
        Is(bitmap, 26, 26, Blue.WithAlpha(128), 1);
    }

    [Fact]
    public void Nested_groups_multiply_their_opacity()
    {
        using var bitmap = Render("<g opacity=\".5\"><g opacity=\".5\"><rect x=\"4\" y=\"4\" width=\"16\" height=\"16\" fill=\"#c00\"/><rect x=\"8\" y=\"8\" width=\"16\" height=\"16\" fill=\"#c00\"/></g></g>");
        Is(bitmap, 6, 6, Red.WithAlpha(64), 1);
    }

    [Fact]
    public void A_shape_with_only_a_fill_fades_the_same_as_a_group_would()
    {
        using var alone = Render("<rect x=\"4\" y=\"4\" width=\"16\" height=\"16\" fill=\"#c00\" opacity=\".5\"/>");
        using var grouped = Render("<g opacity=\".5\"><rect x=\"4\" y=\"4\" width=\"16\" height=\"16\" fill=\"#c00\"/><rect x=\"28\" y=\"28\" width=\"2\" height=\"2\" fill=\"#c00\"/></g>");
        Is(alone, 8, 8, Red.WithAlpha(128), 1);
        Is(grouped, 8, 8, Red.WithAlpha(128), 1);

        // A shape with both a fill and a stroke fades as one: where the stroke's inner half overlaps the fill, the fill doesn't show through.
        using var both = Render("<rect x=\"8\" y=\"8\" width=\"16\" height=\"16\" fill=\"#c00\" stroke=\"#06c\" stroke-width=\"8\" opacity=\".5\"/>");
        Is(both, 10, 16, Blue.WithAlpha(128), 1);
    }

    // ---- size and position ----------------------------------------------------------------------------------

    [Fact]
    public void Draws_sharp_at_any_size_and_on_a_scaled_canvas()
    {
        var doc = Read("<rect x=\"8\" y=\"8\" width=\"16\" height=\"16\" fill=\"#c00\"/>");
        using var big = Draw(doc, 64);
        Is(big, 16, 16, Red);
        Is(big, 47, 47, Red);
        IsTransparent(big, 15, 32);
        IsTransparent(big, 48, 32);

        // A canvas at 2 times (a high-DPI screen) with the target in logical units draws the same pixels.
        using var scaled = Draw(doc, 64, canvasScale: 2);
        Is(scaled, 16, 16, Red);
        IsTransparent(scaled, 15, 32);
    }

    [Fact]
    public void Draws_inside_the_target_wherever_it_is_and_nothing_outside_it()
    {
        using var bitmap = Draw(Read("<rect x=\"-10\" y=\"-10\" width=\"60\" height=\"60\" fill=\"#c00\"/>"), 40, target: new SKRect(8, 8, 24, 24));
        IsTransparent(bitmap, 7, 12);
        Is(bitmap, 8, 8, Red);
        Is(bitmap, 23, 23, Red);
        IsTransparent(bitmap, 24, 12);
        IsTransparent(bitmap, 12, 24);
    }

    [Fact]
    public void A_wide_document_is_centred_in_a_square_target_and_keeps_its_shape()
    {
        using var bitmap = Render("<rect width=\"24\" height=\"12\" fill=\"#c00\"/>", size: 24, open: "<svg xmlns=\"http://www.w3.org/2000/svg\" width=\"24\" height=\"12\">");
        IsTransparent(bitmap, 12, 5);
        Is(bitmap, 12, 6, Red);
        Is(bitmap, 12, 17, Red);
        IsTransparent(bitmap, 12, 18);
    }

    [Fact]
    public void The_view_box_is_fitted_to_the_documents_size_and_none_stretches_it()
    {
        const string rect = "<rect width=\"5\" height=\"10\" fill=\"#c00\"/>";
        var meet = "<svg xmlns=\"http://www.w3.org/2000/svg\" viewBox=\"0 0 10 10\" width=\"20\" height=\"10\">";
        using var kept = Draw(Read(rect, meet), 20);
        // At 20 by 20 the document is 20 by 10 in the middle, and the square viewBox keeps its shape inside it, centred.
        Is(kept, 7, 8, Red);
        IsTransparent(kept, 4, 8);
        IsTransparent(kept, 11, 8);

        var none = "<svg xmlns=\"http://www.w3.org/2000/svg\" viewBox=\"0 0 10 10\" width=\"20\" height=\"10\" preserveAspectRatio=\"none\">";
        using var stretched = Draw(Read(rect, none), 20);
        Is(stretched, 2, 8, Red);
        Is(stretched, 8, 8, Red);
        IsTransparent(stretched, 12, 8);
    }

    [Fact]
    public void A_view_box_that_does_not_start_at_the_origin_moves_the_drawing()
    {
        using var bitmap = Render("<rect x=\"10\" y=\"10\" width=\"10\" height=\"10\" fill=\"#c00\"/>", size: 20, open: "<svg xmlns=\"http://www.w3.org/2000/svg\" viewBox=\"10 10 10 10\">");
        Is(bitmap, 0, 0, Red);
        Is(bitmap, 19, 19, Red);
    }

    // ---- limits ----------------------------------------------------------------------------------------

    [Fact]
    public void An_icon_whose_layers_cost_more_than_the_budget_draws_nothing_at_all()
    {
        // Each group is a layer the size of the whole icon, and 450 of them are more than 400 times its area.
        var body = string.Concat(Enumerable.Repeat("<g opacity=\".5\"><rect width=\"32\" height=\"32\"/><circle cx=\"16\" cy=\"16\" r=\"8\"/></g>", 450));
        var doc = Read(body);
        using var surface = SKSurface.Create(new SKImageInfo(32, 32, SKColorType.Rgba8888, SKAlphaType.Premul));
        surface.Canvas.Clear(new SKColor(1, 2, 3, 255));

        SvgPainter.Draw(surface.Canvas, doc, new SKRect(0, 0, 32, 32), Black).Should().Be(SvgDrawResult.OverBudget);

        // The canvas is as it was before: not one pixel of the 449 groups that did fit is left on it.
        using var bitmap = SKBitmap.FromImage(surface.Snapshot());
        for (var y = 0; y < 32; y += 3)
        {
            for (var x = 0; x < 32; x += 3) bitmap.GetPixel(x, y).Should().Be(new SKColor(1, 2, 3, 255));
        }

        surface.Canvas.TotalMatrix.Should().Be(SKMatrix.CreateIdentity(), "a refused draw leaves the canvas as it found it");
        surface.Canvas.SaveCount.Should().Be(1);
    }

    [Fact]
    public void An_icon_with_many_layers_that_fit_the_budget_draws()
    {
        var body = string.Concat(Enumerable.Repeat("<g opacity=\".9\"><rect width=\"32\" height=\"32\" fill=\"#c00\"/><circle cx=\"16\" cy=\"16\" r=\"8\"/></g>", 100));
        using var bitmap = Draw(Read(body), 32);
        bitmap.GetPixel(2, 2).Alpha.Should().BeGreaterThan(250);
    }

    [Fact]
    public void The_budget_is_counted_in_device_pixels_so_a_small_icon_has_a_small_budget_and_a_large_one_a_capped_one()
    {
        var body = string.Concat(Enumerable.Repeat("<g opacity=\".5\"><rect width=\"32\" height=\"32\"/><circle cx=\"16\" cy=\"16\" r=\"8\"/></g>", 300));
        var doc = Read(body);
        foreach (var size in new[] { 16, 32, 128 })
        {
            using var surface = SKSurface.Create(new SKImageInfo(size, size));
            SvgPainter.Draw(surface.Canvas, doc, new SKRect(0, 0, size, size), Black).Should().Be(SvgDrawResult.Drawn, $"300 layers at {size} px");
        }
    }

    [Fact]
    public void An_icon_with_nothing_to_show_or_no_room_draws_nothing_and_is_not_broken()
    {
        var doc = Read("<rect width=\"10\" height=\"10\" fill=\"none\"/>");
        using var bitmap = Draw(doc, 16);
        IsTransparent(bitmap, 5, 5);

        using var surface = SKSurface.Create(new SKImageInfo(16, 16));
        SvgPainter.Draw(surface.Canvas, doc, new SKRect(4, 4, 4, 10), Black).Should().Be(SvgDrawResult.Drawn);
    }

    // ---- through Avalonia -------------------------------------------------------------------------------------

    [AvaloniaFact]
    public void The_draw_operation_draws_on_the_canvas_under_Avalonia()
    {
        var doc = Read("<rect x=\"8\" y=\"8\" width=\"16\" height=\"16\" fill=\"currentColor\"/>");
        using var surface = SKSurface.Create(new SKImageInfo(40, 40, SKColorType.Rgba8888, SKAlphaType.Premul));
        surface.Canvas.Clear(SKColors.Transparent);
        var broken = new List<SvgDrawResult>();

        // Placed at (4, 4), as an icon in a button is: the canvas has the control's own origin, not the window's.
        using var operation = new SvgDrawOperation(doc, new Rect(4, 4, 32, 32), Color.FromRgb(10, 200, 30), broken.Add);
        var control = new RecordingControl(operation) { Width = 40, Height = 40 };
        control.Measure(new Size(40, 40));
        control.Arrange(new Rect(0, 0, 40, 40));
        DrawingContextHelper.RenderAsync(surface.Canvas, control).GetAwaiter().GetResult();

        using var bitmap = SKBitmap.FromImage(surface.Snapshot());
        Is(bitmap, 12, 12, new SKColor(10, 200, 30), 0);
        Is(bitmap, 27, 27, new SKColor(10, 200, 30), 0);
        IsTransparent(bitmap, 11, 20);
        IsTransparent(bitmap, 28, 20);
        broken.Should().BeEmpty();
    }

    [AvaloniaFact]
    public void The_draw_operation_reports_a_renderer_that_is_not_Skia_and_draws_nothing()
    {
        // The headless app of this assembly has no Skia, so the context has no canvas to lease.
        var doc = Read("<rect width=\"32\" height=\"32\"/>");
        var broken = new List<SvgDrawResult>();
        using var operation = new SvgDrawOperation(doc, new Rect(0, 0, 32, 32), Colors.Black, broken.Add);
        var window = new Avalonia.Controls.Window { Content = new RecordingControl(operation), Width = 32, Height = 32 };
        window.Show();
        Avalonia.Threading.Dispatcher.UIThread.RunJobs();
        Avalonia.Headless.HeadlessWindowExtensions.CaptureRenderedFrame(window);
        window.Close();

        broken.Should().Contain(SvgDrawResult.NoSkia);
    }

    private sealed class RecordingControl(SvgDrawOperation operation) : Avalonia.Controls.Control
    {
        public override void Render(DrawingContext context) => context.Custom(operation);
    }
}
