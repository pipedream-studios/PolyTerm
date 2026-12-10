using SkiaSharp;

namespace PolyTerm.App.Icons.Svg;

/// <summary>How a draw ended (issue #600).</summary>
internal enum SvgDrawResult
{
    /// <summary>The whole icon is on the canvas.</summary>
    Drawn,

    /// <summary>
    /// The icon asked for more layers than <see cref="SvgPainter.BudgetFactor"/> allows. Nothing of it is on the canvas:
    /// an icon that is too costly to draw counts as broken, it isn't shown with parts missing.
    /// </summary>
    OverBudget,

    /// <summary>The renderer under the window isn't Skia, so there is no canvas to draw on.</summary>
    NoSkia,
}

/// <summary>
/// Draws the tree the SVG reader makes (<see cref="SvgDocument"/>) on a Skia canvas: fills, strokes with caps, joins,
/// miter limits and dashes, gradients, clip paths, group opacity, <c>paint-order</c>, and the document's
/// <c>viewBox</c> and <c>preserveAspectRatio</c>. Avalonia's own drawing API would do most of it, but not what
/// masks, filters and blend modes need (#601), and those are on the Skia canvas under it, so this draws there.
/// </summary>
internal static class SvgPainter
{
    /// <summary>
    /// What layers (group opacity, and later masks and filters) may cost in all, as a multiple of the icon's area in
    /// device pixels. The reader bounds the tree, but a legal tree of 16 nested layers on every shape would still take
    /// seconds, so the draw is bounded too. The most the spike's real files used was 150 times.
    /// </summary>
    public const double BudgetFactor = 400;

    /// <summary>The most layer area in device pixels one icon may use, whatever its size.</summary>
    public const long BudgetMax = 64_000_000;

    /// <summary>
    /// Draws <paramref name="doc"/> into <paramref name="target"/> on <paramref name="canvas"/>. The document is fitted
    /// inside the target keeping its shape and centred, as an image with <c>Stretch.Uniform</c> is, and nothing is
    /// drawn outside it. A <c>currentColor</c> the file doesn't set itself is <paramref name="current"/>.
    /// </summary>
    /// <returns>
    /// <see cref="SvgDrawResult.Drawn"/>, or <see cref="SvgDrawResult.OverBudget"/> with the canvas as it was: a draw
    /// that can run out of budget goes through a layer that is thrown away when it does.
    /// </returns>
    public static SvgDrawResult Draw(SKCanvas canvas, SvgDocument doc, SKRect target, SKColor current)
    {
        if (target.Width <= 0 || target.Height <= 0 || doc.Width <= 0 || doc.Height <= 0
            || doc.ViewBox.Width <= 0 || doc.ViewBox.Height <= 0)
        {
            return SvgDrawResult.Drawn;
        }

        var saved = canvas.Save();
        try
        {
            // The document's own box, as large as fits the target and centred in it. An icon is clipped to it, as an
            // svg element clips what is outside its viewport.
            var scale = Math.Min(target.Width / doc.Width, target.Height / doc.Height);
            var width = (float)(doc.Width * scale);
            var height = (float)(doc.Height * scale);
            var left = target.Left + ((target.Width - width) / 2);
            var top = target.Top + ((target.Height - height) / 2);
            canvas.ClipRect(new SKRect(left, top, left + width, top + height), antialias: true);
            if (canvas.IsClipEmpty) return SvgDrawResult.Drawn;
            canvas.Translate(left, top);
            canvas.Scale((float)scale);
            FitViewBox(canvas, doc);

            var device = canvas.DeviceClipBounds;
            var area = Math.Max(1, (long)device.Width * device.Height);
            var pass = new Pass(canvas, current, (long)Math.Min(BudgetFactor * area, BudgetMax));

            if (!NeedsLayer(doc.Root)) return pass.DrawNode(doc.Root) ? SvgDrawResult.Drawn : SvgDrawResult.OverBudget;

            // Something below needs a layer, so the draw can run out of budget half way. It goes through one more
            // layer, which is emptied and then composited when it does, so that nothing of it is shown.
            pass.Spend();
            var layer = canvas.SaveLayer();
            if (pass.DrawNode(doc.Root))
            {
                canvas.RestoreToCount(layer);
                return SvgDrawResult.Drawn;
            }

            canvas.RestoreToCount(layer + 1);
            canvas.Clear(SKColors.Transparent);
            canvas.RestoreToCount(layer);
            return SvgDrawResult.OverBudget;
        }
        finally
        {
            canvas.RestoreToCount(saved);
        }
    }

    /// <summary>The <c>viewBox</c> onto the document's box, keeping its shape unless the file says <c>none</c>.</summary>
    private static void FitViewBox(SKCanvas canvas, SvgDocument doc)
    {
        var box = doc.ViewBox;
        var sx = doc.Width / box.Width;
        var sy = doc.Height / box.Height;
        if (doc.StretchToFit)
        {
            canvas.Scale((float)sx, (float)sy);
        }
        else
        {
            var s = Math.Min(sx, sy);
            canvas.Translate((float)((doc.Width - (box.Width * s)) / 2), (float)((doc.Height - (box.Height * s)) / 2));
            canvas.Scale((float)s);
        }

        canvas.Translate((float)-box.X, (float)-box.Y);
    }

    /// <summary>
    /// Whether <paramref name="node"/> or anything under it is a group that fades as one and so needs a layer. A shape
    /// with only a fill or only a stroke fades by its paint's alpha instead, which looks the same and costs nothing.
    /// </summary>
    private static bool NeedsLayer(SvgNode node)
    {
        if (node.Opacity < 1 && !FadesByPaint(node)) return true;
        foreach (var child in node.Children)
        {
            if (NeedsLayer(child)) return true;
        }

        return false;
    }

    private static bool FadesByPaint(SvgNode node) =>
        node.Children.Count == 0 && !(HasFill(node) && HasStroke(node));

    private static bool HasFill(SvgNode node) => node.Fill is not SvgNonePaint;

    private static bool HasStroke(SvgNode node) => node.Stroke is not SvgNonePaint && node.StrokeWidth > 0;

    // The reader's matrix is in the order Avalonia writes it: x' = x * M11 + y * M21 + M31. Skia's takes the same numbers by row.
    private static SKMatrix Sk(SvgMatrix m) => new((float)m.M11, (float)m.M21, (float)m.M31, (float)m.M12, (float)m.M22, (float)m.M32, 0, 0, 1);

    private static SKColor Sk(SvgColor c, double opacity = 1) => new(c.R, c.G, c.B, (byte)Math.Round(c.A * Math.Clamp(opacity, 0, 1)));

    /// <summary>One draw: the canvas, the colour <c>currentColor</c> means, and what is left of the layer budget.</summary>
    private sealed class Pass(SKCanvas canvas, SKColor current, long budget)
    {
        private long _budget = budget;

        /// <summary>A layer costs its area in device pixels, where it is clipped to the visible part of the icon.</summary>
        public bool Spend()
        {
            var bounds = canvas.DeviceClipBounds;
            _budget -= Math.Max(1, (long)bounds.Width) * Math.Max(1, bounds.Height);
            return _budget >= 0;
        }

        private bool DrawChildren(SvgNode node)
        {
            foreach (var child in node.Children)
            {
                if (!DrawNode(child)) return false;
            }

            return true;
        }

        /// <returns>False when the layer budget ran out: what is drawn so far is to be thrown away.</returns>
        public bool DrawNode(SvgNode node)
        {
            var saved = canvas.Save();
            try
            {
                if (!node.Transform.IsIdentity) canvas.Concat(Sk(node.Transform));
                if (node.Clip is { } parts)
                {
                    // A clip with no shapes shows nothing.
                    if (parts.Count == 0) return true;
                    using var clip = ClipPath(parts);
                    canvas.ClipPath(clip, SKClipOperation.Intersect, antialias: true);
                    if (canvas.IsClipEmpty) return true;
                }

                var opacity = Math.Clamp(node.Opacity, 0, 1);
                if (opacity >= 1) return DrawContent(node, 1);
                if (FadesByPaint(node)) return DrawContent(node, opacity);

                if (!Spend()) return false;
                using var fade = new SKPaint { Color = SKColors.White.WithAlpha((byte)Math.Round(opacity * 255)) };
                canvas.SaveLayer(fade);
                return DrawContent(node, 1);
            }
            finally
            {
                canvas.RestoreToCount(saved);
            }
        }

        private bool DrawContent(SvgNode node, double fade)
        {
            if (node.Shape is not null) DrawShape(node, fade);
            return DrawChildren(node);
        }

        /// <summary>The union of the clip's shapes, each with its own fill rule, in the clipped node's coordinates.</summary>
        private static SKPath ClipPath(IReadOnlyList<SvgClipPart> parts)
        {
            var result = BuildPath(parts[0].Path, parts[0].EvenOdd);
            if (!parts[0].Transform.IsIdentity) result.Transform(Sk(parts[0].Transform));
            for (var i = 1; i < parts.Count; i++)
            {
                using var next = BuildPath(parts[i].Path, parts[i].EvenOdd);
                if (!parts[i].Transform.IsIdentity) next.Transform(Sk(parts[i].Transform));

                // Op settles each shape's own fill rule. If Skia can't (it gives up on some numerically hostile
                // outlines), the shapes are added into one outline instead, which is right unless they overlap with
                // different rules; a clip must never make the icon fail half way.
                var union = result.Op(next, SKPathOp.Union);
                if (union is null) result.AddPath(next);
                else
                {
                    result.Dispose();
                    result = union;
                }
            }

            return result;
        }

        private void DrawShape(SvgNode node, double fade)
        {
            using var path = BuildPath(node.Shape!, node.EvenOdd);
            if (node.StrokeFirst)
            {
                Stroke(node, path, fade);
                Fill(node, path, fade);
            }
            else
            {
                Fill(node, path, fade);
                Stroke(node, path, fade);
            }
        }

        private void Fill(SvgNode node, SKPath path, double fade)
        {
            if (!HasFill(node)) return;
            using var paint = MakePaint(node.Fill, node.FillOpacity * fade, path, !node.CrispEdges);
            if (paint is null) return;
            paint.Style = SKPaintStyle.Fill;
            canvas.DrawPath(path, paint);
        }

        private void Stroke(SvgNode node, SKPath path, double fade)
        {
            if (!HasStroke(node)) return;
            using var paint = MakePaint(node.Stroke, node.StrokeOpacity * fade, path, !node.CrispEdges);
            if (paint is null) return;
            paint.Style = SKPaintStyle.Stroke;
            paint.StrokeWidth = (float)node.StrokeWidth;
            paint.StrokeCap = node.Cap switch { SvgLineCap.Round => SKStrokeCap.Round, SvgLineCap.Square => SKStrokeCap.Square, _ => SKStrokeCap.Butt };
            paint.StrokeJoin = node.Join switch { SvgLineJoin.Round => SKStrokeJoin.Round, SvgLineJoin.Bevel => SKStrokeJoin.Bevel, _ => SKStrokeJoin.Miter };
            paint.StrokeMiter = (float)node.MiterLimit;
            if (node.Dashes is { Length: > 0 } dashes)
            {
                // A dash array Skia won't take (it gives null) draws a solid line, as SVG does for one that adds up to nothing.
                paint.PathEffect = SKPathEffect.CreateDash([.. dashes.Select(d => (float)d)], (float)node.DashOffset);
            }

            canvas.DrawPath(path, paint);
        }

        /// <summary>The paint for a fill or a stroke, or null when it paints nothing (a gradient on a shape with no width or height).</summary>
        private SKPaint? MakePaint(SvgPaint source, double opacity, SKPath path, bool antialias)
        {
            var paint = new SKPaint { IsAntialias = antialias };
            switch (source)
            {
                case SvgSolidPaint solid:
                    paint.Color = Sk(solid.Color, opacity);
                    return paint;
                case SvgCurrentColorPaint:
                    paint.Color = current.WithAlpha((byte)Math.Round(current.Alpha * Math.Clamp(opacity, 0, 1)));
                    return paint;
                case SvgGradientPaint gradient when SetGradient(paint, gradient.Gradient, opacity, path):
                    return paint;
                default:
                    paint.Dispose();
                    return null;
            }
        }

        private static bool SetGradient(SKPaint paint, SvgGradient g, double opacity, SKPath path)
        {
            var bounds = path.TightBounds;
            var matrix = g.Transform;
            if (!g.UserSpace)
            {
                // Fractions of the shape's box: a shape with no width or no height has none, so nothing is painted.
                if (bounds.Width <= 0 || bounds.Height <= 0) return false;
                matrix *= SvgMatrix.Scale(bounds.Width, bounds.Height) * SvgMatrix.Translate(bounds.Left, bounds.Top);
            }

            var colors = g.Stops.Select(s => Sk(s.Color, opacity)).ToArray();
            var positions = g.Stops.Select(s => (float)s.Offset).ToArray();
            var tile = g.Spread switch { SvgSpread.Reflect => SKShaderTileMode.Mirror, SvgSpread.Repeat => SKShaderTileMode.Repeat, _ => SKShaderTileMode.Clamp };
            var local = Sk(matrix);

            if (g.Radial)
            {
                // A circle of no size, or a line of no length, is painted with the last stop's colour.
                if (g.R <= 0)
                {
                    paint.Color = colors[^1];
                    return true;
                }

                var centre = new SKPoint((float)g.Cx, (float)g.Cy);
                var focus = new SKPoint((float)(g.Fx ?? g.Cx), (float)(g.Fy ?? g.Cy));
                paint.Shader = focus == centre
                    ? SKShader.CreateRadialGradient(centre, (float)g.R, colors, positions, tile, local)
                    : SKShader.CreateTwoPointConicalGradient(focus, 0, centre, (float)g.R, colors, positions, tile, local);
            }
            else
            {
                if (g.X1 == g.X2 && g.Y1 == g.Y2)
                {
                    paint.Color = colors[^1];
                    return true;
                }

                paint.Shader = SKShader.CreateLinearGradient(
                    new SKPoint((float)g.X1, (float)g.Y1), new SKPoint((float)g.X2, (float)g.Y2), colors, positions, tile, local);
            }

            return paint.Shader is not null;
        }

        private static SKPath BuildPath(SvgPath source, bool evenOdd)
        {
            var path = new SKPath { FillType = evenOdd ? SKPathFillType.EvenOdd : SKPathFillType.Winding };
            var v = source.Values;
            var at = 0;
            foreach (var op in source.Ops)
            {
                switch (op)
                {
                    case SvgPathOp.Move:
                        path.MoveTo((float)v[at], (float)v[at + 1]);
                        break;
                    case SvgPathOp.Line:
                        path.LineTo((float)v[at], (float)v[at + 1]);
                        break;
                    case SvgPathOp.Cubic:
                        path.CubicTo((float)v[at], (float)v[at + 1], (float)v[at + 2], (float)v[at + 3], (float)v[at + 4], (float)v[at + 5]);
                        break;
                    case SvgPathOp.Quad:
                        path.QuadTo((float)v[at], (float)v[at + 1], (float)v[at + 2], (float)v[at + 3]);
                        break;
                    case SvgPathOp.Arc:
                        path.ArcTo(
                            (float)v[at], (float)v[at + 1], (float)v[at + 2],
                            v[at + 3] != 0 ? SKPathArcSize.Large : SKPathArcSize.Small,
                            v[at + 4] != 0 ? SKPathDirection.Clockwise : SKPathDirection.CounterClockwise,
                            (float)v[at + 5], (float)v[at + 6]);
                        break;
                    case SvgPathOp.Close:
                        path.Close();
                        break;
                }

                at += SvgPath.ValueCount(op);
            }

            return path;
        }
    }
}
