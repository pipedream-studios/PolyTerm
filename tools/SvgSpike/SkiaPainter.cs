// Draws an SvgDocument straight onto an SKCanvas. Spike for #571: Avalonia's DrawingContext has no luminance mask and no
// filter graph, but the canvas under it is Skia, so a custom draw operation can use layers, blend modes and image filters.

using Avalonia;
using Avalonia.Media;
using SkiaSharp;

namespace SvgSpike;

internal static class SkiaPainter
{
    private const int MaxLayerDepth = 24;

    public static void Draw(SKCanvas canvas, SvgDocument doc, SKRect target, SKColor current)
    {
        var tw = target.Width; var th = target.Height;
        var vb = doc.ViewBox;
        double vsx = doc.Width / vb.Width, vsy = doc.Height / vb.Height;
        Matrix fit;
        if (doc.PreserveNone) fit = Matrix.CreateTranslation(-vb.X, -vb.Y) * Matrix.CreateScale(vsx, vsy);
        else
        {
            var s = Math.Min(vsx, vsy);
            fit = Matrix.CreateTranslation(-vb.X, -vb.Y) * Matrix.CreateScale(s, s)
                  * Matrix.CreateTranslation((doc.Width - vb.Width * s) / 2, (doc.Height - vb.Height * s) / 2);
        }
        canvas.Save();
        canvas.ClipRect(target);
        canvas.Translate(target.Left, target.Top);
        canvas.Concat(Sk(fit * Matrix.CreateScale(tw / doc.Width, th / doc.Height)));
        // Layers (opacity, mask, filter) cost by their area in device pixels. The budget bounds the total, whatever the file says.
        var area = Math.Max(1.0, Math.Ceiling(target.Width) * Math.Ceiling(target.Height));
        var ctx = new Ctx(current, new SKRect((float)vb.X, (float)vb.Y, (float)vb.Right, (float)vb.Bottom)) { Budget = (long)Math.Min(BudgetFactor * area, BudgetMax) };
        try { DrawChildren(canvas, doc.Root, ctx, 0); }
        catch (BudgetExceeded) { doc.BudgetExceeded = true; }
        doc.LayerCost = ctx.Spent;
        canvas.Restore();
    }

    /// <summary>Total layer area allowed, as a multiple of the drawing's own area, and in absolute pixels.</summary>
    public static double BudgetFactor { get; set; } = 400;
    public static long BudgetMax { get; set; } = 64_000_000;

    private sealed class BudgetExceeded : Exception;

    private sealed record Ctx(SKColor Current, SKRect Viewport)
    {
        public long Budget;
        public long Spent;
        /// <summary>A layer costs its area in device pixels, times how many filter primitives run on it (1 for opacity and masks).</summary>
        public void Spend(SKCanvas canvas, int weight = 1, double marginUser = 0)
        {
            var b = canvas.DeviceClipBounds;
            // Skia widens a filter's input by the blur's reach, so the layer it allocates is larger than the region.
            var m = Math.Min(marginUser * Math.Abs(canvas.TotalMatrix.ScaleX), 1e5);
            var cost = (long)((Math.Max(1, b.Width) + 2 * m) * (Math.Max(1, b.Height) + 2 * m)) * weight;
            Spent += cost;
            Budget -= cost;
            if (Budget < 0) throw new BudgetExceeded();
        }
    }

    // Avalonia's A * B applies A first (row vectors); Skia's matrices are column-based. One matrix converts directly.
    private static SKMatrix Sk(Matrix m) => new((float)m.M11, (float)m.M21, (float)m.M31, (float)m.M12, (float)m.M22, (float)m.M32, 0, 0, 1);

    private static void DrawChildren(SKCanvas canvas, SvgNode n, Ctx ctx, int layers)
    {
        foreach (var c in n.Children) DrawNode(canvas, c, ctx, layers);
    }

    private static void DrawNode(SKCanvas canvas, SvgNode n, Ctx ctx, int layers)
    {
        var restore = canvas.Save();
        try
        {
            if (!n.Transform.IsIdentity) canvas.Concat(Sk(n.Transform));
            if (n.ClipParts is { } parts)
            {
                using var clip = new SKPath();
                foreach (var part in parts)
                {
                    using var p = Parse(part.Data, part.EvenOdd);
                    if (!part.Transform.IsIdentity) p.Transform(Sk(part.Transform));
                    clip.AddPath(p);
                }
                canvas.ClipPath(clip, SKClipOperation.Intersect, true);
            }

            var needsGroup = n.Opacity < 1 || n.Mask is not null || n.Filter is not null || n.Blend is not null;
            if (needsGroup && layers >= MaxLayerDepth) return;     // the reader's depth limit is 32; layers are the expensive part
            SKRect? box = null;
            SKRect Box() => box ??= BBox(n) ?? SKRect.Empty;

            if (needsGroup)
            {
                using var groupPaint = new SKPaint { Color = SKColors.White.WithAlpha((byte)Math.Round(n.Opacity * 255)) };
                if (n.Blend is not null) groupPaint.BlendMode = Blend(n.Blend);
                ctx.Spend(canvas);
                canvas.SaveLayer(groupPaint);
                if (n.Filter is { } f)
                {
                    var bb = Box();
                    if (!f.UserSpaceUnits && (bb.Width <= 0 || bb.Height <= 0)) { canvas.Restore(); return; }   // no box, no region: nothing drawn
                    var region = Region(f.X, f.Y, f.W, f.H, f.UserSpaceUnits, bb, ctx.Viewport);
                    // Pixels outside the drawing are never seen, so only the part of the region that can reach it is worth filtering.
                    region = Intersect(region, ctx.Viewport, f.Margin, canvas);
                    using var fp = new SKPaint { ImageFilter = BuildFilter(f, region, ctx) };
                    canvas.Save();
                    canvas.ClipRect(region, SKClipOperation.Intersect, true);
                    ctx.Spend(canvas, f.Primitives.Count, f.Margin);
                    canvas.SaveLayer(fp);
                    DrawContent(canvas, n, ctx, layers + 1);
                    canvas.Restore();           // applies the filter
                    canvas.Restore();           // the region clip
                }
                else DrawContent(canvas, n, ctx, layers + 1);

                if (n.Mask is { } m) ApplyMask(canvas, m, Box(), ctx, layers + 1);
                canvas.Restore();               // group opacity
            }
            else DrawContent(canvas, n, ctx, layers);
        }
        finally { canvas.RestoreToCount(restore); }
    }

    private static void DrawContent(SKCanvas canvas, SvgNode n, Ctx ctx, int layers)
    {
        if (n.Data is not null) DrawShape(canvas, n, ctx);
        DrawChildren(canvas, n, ctx, layers);
    }

    // ---- shapes ----------------------------------------------------------------------------------------

    private static SKPath Parse(string data, bool evenOdd)
    {
        var p = SKPath.ParseSvgPathData(data) ?? new SKPath();
        p.FillType = evenOdd ? SKPathFillType.EvenOdd : SKPathFillType.Winding;
        return p;
    }

    private static void DrawShape(SKCanvas canvas, SvgNode n, Ctx ctx)
    {
        using var path = Parse(n.Data!, n.EvenOdd);
        SKRect bounds = path.TightBounds;
        if (n.StrokeFirst) { Stroke(canvas, n, ctx, path, bounds); Fill(canvas, n, ctx, path, bounds); }
        else { Fill(canvas, n, ctx, path, bounds); Stroke(canvas, n, ctx, path, bounds); }
    }

    private static void Fill(SKCanvas canvas, SvgNode n, Ctx ctx, SKPath path, SKRect bounds)
    {
        if (n.Fill is not NonePaint)
        {
            using var paint = Make(n.Fill, n.FillOpacity, ctx, bounds, !n.Crisp);
            if (paint is not null) { paint.Style = SKPaintStyle.Fill; canvas.DrawPath(path, paint); }
        }
    }

    private static void Stroke(SKCanvas canvas, SvgNode n, Ctx ctx, SKPath path, SKRect bounds)
    {
        if (n.Stroke is not NonePaint && n.StrokeWidth > 0)
        {
            using var paint = Make(n.Stroke, n.StrokeOpacity, ctx, bounds, !n.Crisp);
            if (paint is null) return;
            paint.Style = SKPaintStyle.Stroke;
            paint.StrokeWidth = (float)n.StrokeWidth;
            paint.StrokeCap = n.Cap switch { PenLineCap.Round => SKStrokeCap.Round, PenLineCap.Square => SKStrokeCap.Square, _ => SKStrokeCap.Butt };
            paint.StrokeJoin = n.Join switch { PenLineJoin.Round => SKStrokeJoin.Round, PenLineJoin.Bevel => SKStrokeJoin.Bevel, _ => SKStrokeJoin.Miter };
            paint.StrokeMiter = (float)n.MiterLimit;
            if (n.Dashes is { Length: > 0 } d && d.All(x => x >= 0))
            {
                var iv = (d.Length % 2 == 1 ? d.Concat(d) : d).Select(x => (float)x).ToArray();
                paint.PathEffect = SKPathEffect.CreateDash(iv, (float)n.DashOffset);
            }
            canvas.DrawPath(path, paint);
        }
    }

    private static SKPaint? Make(Paint paint, double opacity, Ctx ctx, SKRect bounds, bool antialias)
    {
        var p = new SKPaint { IsAntialias = antialias };
        switch (paint)
        {
            case SolidPaint s: p.Color = Sk(s.Color, opacity); return p;
            case CurrentColorPaint: p.Color = ctx.Current.WithAlpha((byte)Math.Round(ctx.Current.Alpha * opacity)); return p;
            case GradientPaint { Def: var g }:
                if (g.Stops.Count == 0) { p.Dispose(); return null; }
                if (g.Stops.Count == 1) { p.Color = Sk(g.Stops[0].Color, opacity); return p; }
                if (!g.UserSpace && (bounds.Width <= 0 || bounds.Height <= 0)) { p.Dispose(); return null; }
                var colors = g.Stops.Select(s => Sk(s.Color, opacity)).ToArray();
                var pos = g.Stops.Select(s => (float)s.Offset).ToArray();
                var tile = g.Spread switch { GradientSpreadMethod.Reflect => SKShaderTileMode.Mirror, GradientSpreadMethod.Repeat => SKShaderTileMode.Repeat, _ => SKShaderTileMode.Clamp };
                // gradient space -> user space: the gradient's own transform, then (for bounding-box units) the unit square onto the box.
                var m = g.Transform;
                if (!g.UserSpace) m = m * Matrix.CreateScale(bounds.Width, bounds.Height) * Matrix.CreateTranslation(bounds.Left, bounds.Top);
                var local = Sk(m);
                if (g.Radial)
                {
                    var fx = double.IsNaN(g.Fx) ? g.Cx : g.Fx; var fy = double.IsNaN(g.Fy) ? g.Cy : g.Fy;
                    var centre = new SKPoint((float)g.Cx, (float)g.Cy);
                    p.Shader = fx == g.Cx && fy == g.Cy
                        ? SKShader.CreateRadialGradient(centre, (float)g.R, colors, pos, tile, local)
                        : SKShader.CreateTwoPointConicalGradient(new SKPoint((float)fx, (float)fy), 0, centre, (float)g.R, colors, pos, tile, local);
                }
                else p.Shader = SKShader.CreateLinearGradient(new SKPoint((float)g.X1, (float)g.Y1), new SKPoint((float)g.X2, (float)g.Y2), colors, pos, tile, local);
                return p;
            default: p.Dispose(); return null;
        }
    }

    private static SKColor Sk(Color c, double opacity = 1) => new(c.R, c.G, c.B, (byte)Math.Round(c.A * opacity));

    // ---- bounding box ----------------------------------------------------------------------------------

    /// <summary>The object bounding box in the node's own user space: fill geometry only, children mapped by their transforms.</summary>
    private static SKRect? BBox(SvgNode n)
    {
        SKRect? r = null;
        if (n.Data is not null)
        {
            using var p = Parse(n.Data, n.EvenOdd);
            var b = p.TightBounds;
            if (!p.IsEmpty) r = b;
        }
        foreach (var c in n.Children)
        {
            if (BBox(c) is not { } cb) continue;
            var mapped = Sk(c.Transform).MapRect(cb);
            if (r is null) r = mapped; else { var u = r.Value; u.Union(mapped); r = u; }
        }
        return r;
    }

    /// <summary>The region cut to what can reach the visible drawing. The viewport is in the root's user space, the region in the node's, so the
    /// node's space is found through the canvas matrix: the visible rectangle is mapped back into it.</summary>
    private static SKRect Intersect(SKRect region, SKRect viewport, double margin, SKCanvas canvas)
    {
        if (Environment.GetEnvironmentVariable("SPIKE_NOCLAMP") == "1") return region;
        if (!canvas.TotalMatrix.TryInvert(out var inv)) return region;
        var visible = canvas.DeviceClipBounds;                 // device pixels
        var local = inv.MapRect(new SKRect(visible.Left, visible.Top, visible.Right, visible.Bottom));
        margin = Math.Min(margin, Math.Max(viewport.Width, viewport.Height));      // blur from further away than the drawing is wide is a rounding error
        local.Inflate((float)margin, (float)margin);
        return SKRect.Intersect(region, local);
    }

    private static SKRect Region(double x, double y, double w, double h, bool userSpace, SKRect box, SKRect viewport)
    {
        if (userSpace)
        {
            var left = double.IsInfinity(x) ? viewport.Left - viewport.Width * .1 : x;
            var top = double.IsInfinity(y) ? viewport.Top - viewport.Height * .1 : y;
            var width = double.IsInfinity(w) ? viewport.Width * 1.2 : w;
            var height = double.IsInfinity(h) ? viewport.Height * 1.2 : h;
            return new SKRect((float)left, (float)top, (float)(left + width), (float)(top + height));
        }
        return new SKRect((float)(box.Left + x * box.Width), (float)(box.Top + y * box.Height),
                          (float)(box.Left + (x + w) * box.Width), (float)(box.Top + (y + h) * box.Height));
    }

    // ---- masks -----------------------------------------------------------------------------------------

    private static void ApplyMask(SKCanvas canvas, MaskDef m, SKRect box, Ctx ctx, int layers)
    {
        if ((!m.UserSpaceUnits || m.ContentBoundingBox) && (box.Width <= 0 || box.Height <= 0))
        {
            // Bounding-box units need a box. With none, the spec says the element is not drawn: clear the layer.
            using var clear = new SKPaint { BlendMode = SKBlendMode.Clear };
            canvas.DrawPaint(clear);
            return;
        }
        var region = Region(m.X, m.Y, m.W, m.H, m.UserSpaceUnits, box, ctx.Viewport);
        using var paint = new SKPaint { BlendMode = SKBlendMode.DstIn };
        if (m.Luminance) paint.ColorFilter = SKColorFilter.CreateLumaColor();
        // The layer must be as large as the group's own, then cut to the mask's region inside it: DstIn removes the group
        // outside the region, because the mask has no content there.
        ctx.Spend(canvas);
        canvas.SaveLayer(paint);
        canvas.ClipRect(region, SKClipOperation.Intersect, true);
        if (m.ContentBoundingBox) { canvas.Translate(box.Left, box.Top); canvas.Scale(box.Width, box.Height); }
        DrawChildren(canvas, m.Root, ctx, layers);
        canvas.Restore();           // the mask layer, composited with DstIn
    }

    // ---- filters ---------------------------------------------------------------------------------------

    private static SKImageFilter? BuildFilter(FilterDef f, SKRect region, Ctx ctx)
    {
        var results = new Dictionary<string, (SKImageFilter? F, bool Linear)>(StringComparer.Ordinal);
        (SKImageFilter? F, bool Linear) source = (null, false);
        var prev = source;

        (SKImageFilter? F, bool Linear) Input(string? name) => name switch
        {
            null or "" => prev,
            "SourceGraphic" => source,
            "SourceAlpha" => (SKImageFilter.CreateColorFilter(AlphaOnly(), null), false),
            _ => results[name],
        };
        static SKImageFilter? Convert((SKImageFilter? F, bool Linear) x, bool linear) =>
            x.Linear == linear ? x.F
            : SKImageFilter.CreateColorFilter(linear ? SKColorFilter.CreateSrgbToLinearGamma() : SKColorFilter.CreateLinearToSrgbGamma(), x.F);

        foreach (var p in f.Primitives)
        {
            var lin = p.Linear;
            SKImageFilter? result;
            switch (p.Kind)
            {
                case "feFlood":
                    result = SKImageFilter.CreateShader(SKShader.CreateColor(Sk(p.Flood)), false, region);
                    lin = false;
                    break;
                case "feOffset":
                    result = SKImageFilter.CreateOffset(Num(p, "dx"), Num(p, "dy"), Convert(Input(p.In), lin));
                    break;
                case "feGaussianBlur":
                    var (sx, sy) = Std(p);
                    result = sx <= 0 && sy <= 0 ? Convert(Input(p.In), lin) : SKImageFilter.CreateBlur(sx, sy, SKShaderTileMode.Decal, Convert(Input(p.In), lin));
                    break;
                case "feDropShadow":
                    var (dx, dy) = Std(p);
                    result = SKImageFilter.CreateDropShadow(Num(p, "dx"), Num(p, "dy"), dx, dy, Sk(p.Flood), Convert(Input(p.In), lin));
                    break;
                case "feColorMatrix":
                    result = SKImageFilter.CreateColorFilter(SKColorFilter.CreateColorMatrix(Matrix20(p)), Convert(Input(p.In), lin));
                    break;
                case "feBlend":
                    result = SKImageFilter.CreateBlendMode(Blend(p.Attr.GetValueOrDefault("mode") ?? "normal"), Convert(Input(p.In2), lin), Convert(Input(p.In), lin));
                    break;
                case "feComposite":
                    var op = p.Attr.GetValueOrDefault("operator") ?? "over";
                    var fg = Convert(Input(p.In), lin); var bg = Convert(Input(p.In2), lin);
                    result = op == "arithmetic"
                        ? SKImageFilter.CreateArithmetic(Num(p, "k1"), Num(p, "k2"), Num(p, "k3"), Num(p, "k4"), true, bg, fg)
                        : SKImageFilter.CreateBlendMode(op switch { "in" => SKBlendMode.SrcIn, "out" => SKBlendMode.SrcOut, "atop" => SKBlendMode.SrcATop, "xor" => SKBlendMode.Xor, _ => SKBlendMode.SrcOver }, bg, fg);
                    break;
                case "feMerge":
                    var count = int.Parse(p.Attr["count"]);
                    result = SKImageFilter.CreateMerge(Enumerable.Range(0, count).Select(i => Convert(Input(p.Attr["in" + i]), lin)).ToArray());
                    break;
                case "feMorphology":
                    var r = Numbers(p.Attr.GetValueOrDefault("radius") ?? "0");
                    var (rx, ry) = ((int)Math.Round(r[0]), (int)Math.Round(r.Count > 1 ? r[1] : r[0]));
                    var input = Convert(Input(p.In), lin);
                    result = (p.Attr.GetValueOrDefault("operator") ?? "erode") == "dilate" ? SKImageFilter.CreateDilate(rx, ry, input) : SKImageFilter.CreateErode(rx, ry, input);
                    break;
                default: throw new InvalidOperationException(p.Kind);
            }
            if (p.X is not null || p.Y is not null || p.W is not null || p.H is not null)
            {
                var x = (float)(p.X ?? region.Left); var y = (float)(p.Y ?? region.Top);
                var w = (float)(p.W ?? (region.Right - x)); var h = (float)(p.H ?? (region.Bottom - y));
                result = SKImageFilter.CreateOffset(0, 0, result, new SKRect(x, y, x + w, y + h));
            }
            prev = (result, lin);
            if (p.Result is not null) results[p.Result] = prev;
        }
        return Convert(prev, false);
    }

    private static float Num(FilterPrimitive p, string name) =>
        p.Attr.TryGetValue(name, out var v) && float.TryParse(v, System.Globalization.NumberStyles.Float, System.Globalization.CultureInfo.InvariantCulture, out var n) ? n : 0;

    private static List<double> Numbers(string v) =>
        System.Text.RegularExpressions.Regex.Matches(v, @"[-+]?(?:\d+\.?\d*|\.\d+)(?:[eE][-+]?\d+)?")
            .Select(m => double.Parse(m.Value, System.Globalization.CultureInfo.InvariantCulture)).ToList();

    private static (float X, float Y) Std(FilterPrimitive p)
    {
        var s = Numbers(p.Attr.GetValueOrDefault("stdDeviation") ?? "0");
        return ((float)s[0], (float)(s.Count > 1 ? s[1] : s[0]));
    }

    private static SKColorFilter AlphaOnly() => SKColorFilter.CreateColorMatrix([0, 0, 0, 0, 0, 0, 0, 0, 0, 0, 0, 0, 0, 0, 0, 0, 0, 0, 1, 0]);

    private static float[] Matrix20(FilterPrimitive p)
    {
        var type = p.Attr.GetValueOrDefault("type") ?? "matrix";
        var v = Numbers(p.Attr.GetValueOrDefault("values") ?? "");
        switch (type)
        {
            case "saturate":
                var s = (float)(v.Count > 0 ? v[0] : 1);
                return [.213f + .787f * s, .715f - .715f * s, .072f - .072f * s, 0, 0,
                        .213f - .213f * s, .715f + .285f * s, .072f - .072f * s, 0, 0,
                        .213f - .213f * s, .715f - .715f * s, .072f + .928f * s, 0, 0,
                        0, 0, 0, 1, 0];
            case "hueRotate":
                var a = (v.Count > 0 ? v[0] : 0) * Math.PI / 180; var c = (float)Math.Cos(a); var si = (float)Math.Sin(a);
                return [.213f + c * .787f - si * .213f, .715f - c * .715f - si * .715f, .072f - c * .072f + si * .928f, 0, 0,
                        .213f - c * .213f + si * .143f, .715f + c * .285f + si * .140f, .072f - c * .072f - si * .283f, 0, 0,
                        .213f - c * .213f - si * .787f, .715f - c * .715f + si * .715f, .072f + c * .928f + si * .072f, 0, 0,
                        0, 0, 0, 1, 0];
            case "luminanceToAlpha":
                return [0, 0, 0, 0, 0, 0, 0, 0, 0, 0, 0, 0, 0, 0, 0, .2125f, .7154f, .0721f, 0, 0];
            default:
                // The offset column is 0..1 in SVG; SkiaSharp's matrix takes it the same way (checked by a test file).
                return v.Select(x => (float)x).ToArray();
        }
    }

    private static SKBlendMode Blend(string mode) => mode switch
    {
        "multiply" => SKBlendMode.Multiply, "screen" => SKBlendMode.Screen, "darken" => SKBlendMode.Darken, "lighten" => SKBlendMode.Lighten,
        "overlay" => SKBlendMode.Overlay, "color-dodge" => SKBlendMode.ColorDodge, "color-burn" => SKBlendMode.ColorBurn,
        "hard-light" => SKBlendMode.HardLight, "soft-light" => SKBlendMode.SoftLight, "difference" => SKBlendMode.Difference,
        "exclusion" => SKBlendMode.Exclusion, "hue" => SKBlendMode.Hue, "saturation" => SKBlendMode.Saturation,
        "color" => SKBlendMode.Color, "luminosity" => SKBlendMode.Luminosity, _ => SKBlendMode.SrcOver,
    };
}
