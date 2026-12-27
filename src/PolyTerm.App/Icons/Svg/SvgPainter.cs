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

    /// <summary>Drawing it went wrong, which is a mistake in the painter. The icon counts as broken.</summary>
    Failed,
}

/// <summary>
/// Draws the tree the SVG reader makes (<see cref="SvgDocument"/>) on a Skia canvas: fills, strokes with caps, joins,
/// miter limits and dashes, gradients, clip paths, group opacity, masks, filters, blend modes, <c>paint-order</c>, and the
/// document's <c>viewBox</c> and <c>preserveAspectRatio</c>. Avalonia's own drawing API would do most of it, but not what
/// masks, filters and blend modes need (luminance masks, a filter graph), and those are on the Skia canvas under it, so
/// this draws there.
/// </summary>
internal static class SvgPainter
{
    /// <summary>
    /// What layers (group opacity, masks, filters and blend modes) may cost in all, as a multiple of the icon's area in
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
            var viewBox = new SKRect((float)doc.ViewBox.X, (float)doc.ViewBox.Y, (float)doc.ViewBox.X + (float)doc.ViewBox.Width, (float)doc.ViewBox.Y + (float)doc.ViewBox.Height);
            var pass = new Pass(canvas, current, (long)Math.Min(BudgetFactor * area, BudgetMax), viewBox);

            if (!NeedsLayer(doc.Root)) return pass.DrawNode(doc.Root) ? SvgDrawResult.Drawn : SvgDrawResult.OverBudget;

            // Something below needs a layer, so the draw can run out of budget half way. It goes through one more
            // layer, which is emptied and then composited when it does, so that nothing of it is shown. The layer
            // also isolates the icon: a blend mode blends with the icon's own drawing, never with what is behind it.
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
        if (IsGroupEffect(node)) return true;
        if (node.Opacity < 1 && !FadesByPaint(node)) return true;
        foreach (var child in node.Children)
        {
            if (NeedsLayer(child)) return true;
        }

        return false;
    }

    /// <summary>A mask, a filter or a blend mode works on the node as a whole, so the node is drawn into a layer of its own.</summary>
    private static bool IsGroupEffect(SvgNode node) =>
        node.Mask is not null || node.Filter is not null || node.BlendMode != SvgBlendMode.Normal;

    private static bool FadesByPaint(SvgNode node) =>
        node.Children.Count == 0 && !(HasFill(node) && HasStroke(node));

    private static bool HasFill(SvgNode node) => node.Fill is not SvgNonePaint;

    private static bool HasStroke(SvgNode node) => node.Stroke is not SvgNonePaint && node.StrokeWidth > 0;

    // The reader's matrix is in the order Avalonia writes it: x' = x * M11 + y * M21 + M31. Skia's takes the same numbers by row.
    private static SKMatrix Sk(SvgMatrix m) => new((float)m.M11, (float)m.M21, (float)m.M31, (float)m.M12, (float)m.M22, (float)m.M32, 0, 0, 1);

    private static SKBlendMode Sk(SvgBlendMode mode) => mode switch
    {
        SvgBlendMode.Multiply => SKBlendMode.Multiply,
        SvgBlendMode.Screen => SKBlendMode.Screen,
        SvgBlendMode.Darken => SKBlendMode.Darken,
        SvgBlendMode.Lighten => SKBlendMode.Lighten,
        SvgBlendMode.Overlay => SKBlendMode.Overlay,
        SvgBlendMode.ColorDodge => SKBlendMode.ColorDodge,
        SvgBlendMode.ColorBurn => SKBlendMode.ColorBurn,
        SvgBlendMode.HardLight => SKBlendMode.HardLight,
        SvgBlendMode.SoftLight => SKBlendMode.SoftLight,
        SvgBlendMode.Difference => SKBlendMode.Difference,
        SvgBlendMode.Exclusion => SKBlendMode.Exclusion,
        SvgBlendMode.Hue => SKBlendMode.Hue,
        SvgBlendMode.Saturation => SKBlendMode.Saturation,
        SvgBlendMode.Color => SKBlendMode.Color,
        SvgBlendMode.Luminosity => SKBlendMode.Luminosity,
        _ => SKBlendMode.SrcOver,
    };

    private static SKColor Sk(SvgColor c, double opacity = 1) => new(c.R, c.G, c.B, (byte)Math.Round(c.A * Math.Clamp(opacity, 0, 1)));

    /// <summary>One draw: the canvas, the colour <c>currentColor</c> means, and what is left of the layer budget.</summary>
    private sealed class Pass(SKCanvas canvas, SKColor current, long budget, SKRect viewBox)
    {
        private long _budget = budget;
        private readonly Dictionary<SvgNode, SKRect?> _boxes = [];

        /// <summary>
        /// A layer costs its area in device pixels, where it is clipped to the visible part of the icon. A filter's layer
        /// costs that once for each primitive, and Skia widens it by the reach of the filter (<paramref name="margin"/>,
        /// in the node's units), so that is counted too.
        /// </summary>
        public bool Spend(int weight = 1, double margin = 0)
        {
            var bounds = canvas.DeviceClipBounds;
            var reach = Math.Min(margin * Math.Abs(canvas.TotalMatrix.ScaleX), 1e5);
            _budget -= (long)((Math.Max(1, (long)bounds.Width) + (2 * reach)) * (Math.Max(1, (long)bounds.Height) + (2 * reach))) * weight;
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

                    // A filter comes before the clip, which cuts what the filter made rather than what it works on.
                    if (node.Filter is null)
                    {
                        using var clip = ClipPath(parts);
                        canvas.ClipPath(clip, SKClipOperation.Intersect, antialias: true);
                        if (canvas.IsClipEmpty) return true;
                    }
                }

                var opacity = Math.Clamp(node.Opacity, 0, 1);
                if (IsGroupEffect(node)) return DrawGroup(node, opacity);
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

        // ---- masks, filters and blend modes (issue #601) -------------------------------------------------

        /// <summary>
        /// A node with a mask, a filter or a blend mode, drawn into a layer of its own. In the order the SVG spec gives:
        /// the filter, then the clip, then the mask, and last the layer is composited with the node's opacity and blend mode.
        /// The caller's <c>RestoreToCount</c> closes the layer.
        /// </summary>
        private bool DrawGroup(SvgNode node, double opacity)
        {
            if (!Spend()) return false;
            using var paint = new SKPaint
            {
                Color = SKColors.White.WithAlpha((byte)Math.Round(opacity * 255)),
                BlendMode = Sk(node.BlendMode),
            };
            canvas.SaveLayer(paint);

            if (!(node.Filter is { } filter ? DrawFiltered(node, filter) : DrawContent(node, 1))) return false;
            if (node.Filter is not null && node.Clip is { } parts) CutOutside(parts);
            return node.Mask is not { } mask || ApplyMask(node, mask);
        }

        /// <summary>
        /// The node drawn into a layer that the filter then works on, inside the filter's region. The region is cut to what can reach
        /// the visible part of the icon (the drawing and the filter's own reach), so a region of a billion units costs no more than one of ten.
        /// </summary>
        private bool DrawFiltered(SvgNode node, SvgFilter filter)
        {
            var box = BoundingBox(node);

            // Fractions of a bounding box that has no width or no height make no region, and the node isn't drawn.
            if (!filter.UserSpace && (box is not { Width: > 0, Height: > 0 })) return true;
            var region = Region(filter.X, filter.Y, filter.Width, filter.Height, filter.UserSpace, box ?? SKRect.Empty);
            region = AlignToPixels(VisibleReach(region, filter.Margin));
            if (region.Width <= 0 || region.Height <= 0) return true;

            canvas.Save();
            canvas.ClipRect(region, SKClipOperation.Intersect, antialias: true);
            if (canvas.IsClipEmpty) return true;
            if (!Spend(filter.Primitives.Count, filter.Margin)) return false;

            var temporaries = new List<IDisposable>();
            try
            {
                using var paint = new SKPaint { ImageFilter = BuildFilter(filter, region, temporaries) };
                canvas.SaveLayer(paint);
                if (!DrawContent(node, 1)) return false;
                canvas.Restore(); // the filter runs here
                canvas.Restore(); // the region
                return true;
            }
            finally
            {
                foreach (var t in temporaries) t.Dispose();
            }
        }

        /// <summary>Clears what is outside the clip from the layer.</summary>
        private void CutOutside(IReadOnlyList<SvgClipPart> parts)
        {
            using var clip = ClipPath(parts);
            clip.FillType = clip.FillType == SKPathFillType.EvenOdd ? SKPathFillType.InverseEvenOdd : SKPathFillType.InverseWinding;
            using var erase = new SKPaint { BlendMode = SKBlendMode.Clear, IsAntialias = true };
            canvas.DrawPath(clip, erase);
        }

        /// <summary>
        /// Keeps the layer where the mask lets it through. The mask is drawn into a layer that is composited with DstIn, so the
        /// layer below stays where the mask is bright (or opaque). That layer is opened before the region clip, so that what
        /// is outside the mask's region, where the mask has nothing, is taken away too.
        /// </summary>
        private bool ApplyMask(SvgNode node, SvgMask mask)
        {
            var box = BoundingBox(node);
            if ((!mask.UserSpace || mask.ContentBoundingBox) && box is not { Width: > 0, Height: > 0 })
            {
                // Bounding-box units without a box: the node is not drawn.
                canvas.Clear(SKColors.Transparent);
                return true;
            }

            var region = Region(mask.X, mask.Y, mask.Width, mask.Height, mask.UserSpace, box ?? SKRect.Empty);
            if (!Spend()) return false;
            using var paint = new SKPaint { BlendMode = SKBlendMode.DstIn };
            if (mask.Luminance) paint.ColorFilter = SKColorFilter.CreateLumaColor();
            canvas.SaveLayer(paint);
            canvas.ClipRect(region, SKClipOperation.Intersect, antialias: true);
            if (mask.ContentBoundingBox && box is { } b)
            {
                canvas.Translate(b.Left, b.Top);
                canvas.Scale(b.Width, b.Height);
            }

            if (!DrawChildren(mask.Root)) return false;
            canvas.Restore(); // the mask, composited
            return true;
        }

        /// <summary>
        /// The region of a mask or filter. Bounding-box units are fractions of <paramref name="box"/>, -10% and 120% where the file gives none;
        /// in user units what the file leaves out is the same share of the drawing's own box.
        /// </summary>
        private SKRect Region(double? x, double? y, double? width, double? height, bool userSpace, SKRect box)
        {
            var frame = userSpace ? viewBox : box;
            var left = userSpace ? x ?? frame.Left - (frame.Width * .1) : frame.Left + (frame.Width * (x ?? -.1));
            var top = userSpace ? y ?? frame.Top - (frame.Height * .1) : frame.Top + (frame.Height * (y ?? -.1));
            var w = userSpace ? width ?? frame.Width * 1.2 : frame.Width * (width ?? 1.2);
            var h = userSpace ? height ?? frame.Height * 1.2 : frame.Height * (height ?? 1.2);
            return new SKRect((float)left, (float)top, (float)(left + w), (float)(top + h));
        }

        /// <summary>
        /// <paramref name="region"/> cut to the part that can reach the visible icon: what the canvas shows, widened by
        /// <paramref name="margin"/> (the filter's reach, never more than the drawing's longer side), in the node's units.
        /// </summary>
        private SKRect VisibleReach(SKRect region, double margin)
        {
            if (!canvas.TotalMatrix.TryInvert(out var inverse)) return region;
            var shown = canvas.DeviceClipBounds;
            var local = inverse.MapRect(new SKRect(shown.Left, shown.Top, shown.Right, shown.Bottom));
            var reach = (float)Math.Min(margin, Math.Max(viewBox.Width, viewBox.Height));
            local.Inflate(reach, reach);
            return SKRect.Intersect(region, local);
        }

        /// <summary>
        /// A filter's region is a whole number of device pixels, as browsers and resvg make it, so an edge of the region that
        /// falls inside a pixel takes in the whole pixel instead of a share of it. Only where the canvas is scaled and moved,
        /// not turned or sheared: there the region is left as it is.
        /// </summary>
        private SKRect AlignToPixels(SKRect region)
        {
            var m = canvas.TotalMatrix;
            if (region.Width <= 0 || region.Height <= 0 || m.SkewX != 0 || m.SkewY != 0 || m.ScaleX <= 0 || m.ScaleY <= 0 || !m.TryInvert(out var inverse)) return region;
            var device = m.MapRect(region);
            var whole = new SKRect(MathF.Floor(device.Left), MathF.Floor(device.Top), MathF.Ceiling(device.Right), MathF.Ceiling(device.Bottom));
            return inverse.MapRect(whole);
        }

        /// <summary>The bounding box of a node's shapes and its children's, without strokes, in the node's own coordinates. Null for none.</summary>
        private SKRect? BoundingBox(SvgNode node)
        {
            if (_boxes.TryGetValue(node, out var known)) return known;
            SKRect? box = null;
            if (node.Shape is not null)
            {
                using var path = BuildPath(node.Shape, node.EvenOdd);
                if (!path.IsEmpty) box = path.TightBounds;
            }

            foreach (var child in node.Children)
            {
                if (BoundingBox(child) is not { } childBox) continue;
                var mapped = Sk(child.Transform).MapRect(childBox);
                if (box is { } so)
                {
                    so.Union(mapped);
                    box = so;
                }
                else
                {
                    box = mapped;
                }
            }

            _boxes[node] = box;
            return box;
        }

        private static SKImageFilter? BuildFilter(SvgFilter filter, SKRect region, List<IDisposable> temporaries)
        {
            // Each step's result, and whether it is in linear RGB, which is how SVG works on colours unless the file says sRGB.
            var results = new Dictionary<string, (SKImageFilter? Filter, bool Linear)>(StringComparer.Ordinal);
            (SKImageFilter? Filter, bool Linear) source = (null, false);
            var previous = source;

            T Keep<T>(T value)
                where T : IDisposable
            {
                // Skia returns null for a filter it can't make, whatever SkiaSharp's types say.
                if (value is not null) temporaries.Add(value);
                return value!;
            }

            (SKImageFilter? Filter, bool Linear) Input(string? name) => name switch
            {
                null => previous,
                SvgFilterInputs.SourceGraphic => source,
                SvgFilterInputs.SourceAlpha => (Keep(SKImageFilter.CreateColorFilter(Keep(SKColorFilter.CreateColorMatrix(s_alphaOnly)), null)), false),
                _ => results.GetValueOrDefault(name, source),
            };

            SKImageFilter? In(string? name, bool linear)
            {
                var (f, isLinear) = Input(name);
                if (isLinear == linear) return f;
                var gamma = Keep(linear ? SKColorFilter.CreateSrgbToLinearGamma() : SKColorFilter.CreateLinearToSrgbGamma());
                return Keep(SKImageFilter.CreateColorFilter(gamma, f));
            }

            foreach (var p in filter.Primitives)
            {
                var linear = p.LinearRgb;
                SKImageFilter? result;
                switch (p)
                {
                    case SvgFeFlood flood:
                        result = Keep(SKImageFilter.CreateShader(Keep(SKShader.CreateColor(Sk(flood.Color))), false, region));
                        linear = false;
                        break;
                    case SvgFeOffset offset:
                        result = Keep(SKImageFilter.CreateOffset((float)offset.Dx, (float)offset.Dy, In(p.In, linear)));
                        break;
                    case SvgFeGaussianBlur blur:
                        result = blur.StdDeviationX <= 0 && blur.StdDeviationY <= 0
                            ? In(p.In, linear)
                            : Keep(SKImageFilter.CreateBlur((float)blur.StdDeviationX, (float)blur.StdDeviationY, SKShaderTileMode.Decal, In(p.In, linear)));
                        break;
                    case SvgFeDropShadow shadow:
                        result = Keep(SKImageFilter.CreateDropShadow(
                            (float)shadow.Dx, (float)shadow.Dy, (float)shadow.StdDeviationX, (float)shadow.StdDeviationY, Sk(shadow.Color), In(p.In, linear)));
                        break;
                    case SvgFeColorMatrix matrix:
                        result = Keep(SKImageFilter.CreateColorFilter(Keep(SKColorFilter.CreateColorMatrix(matrix.Matrix)), In(p.In, linear)));
                        break;
                    case SvgFeBlend blend:
                        result = Keep(SKImageFilter.CreateBlendMode(Sk(blend.Mode), In(blend.In2, linear), In(p.In, linear)));
                        break;
                    case SvgFeComposite composite:
                    {
                        var top = In(p.In, linear);
                        var bottom = In(composite.In2, linear);
                        result = composite.Operator == SvgCompositeOperator.Arithmetic
                            ? Keep(SKImageFilter.CreateArithmetic((float)composite.K1, (float)composite.K2, (float)composite.K3, (float)composite.K4, true, bottom, top))
                            : Keep(SKImageFilter.CreateBlendMode(
                                composite.Operator switch
                                {
                                    SvgCompositeOperator.In => SKBlendMode.SrcIn,
                                    SvgCompositeOperator.Out => SKBlendMode.SrcOut,
                                    SvgCompositeOperator.Atop => SKBlendMode.SrcATop,
                                    SvgCompositeOperator.Xor => SKBlendMode.Xor,
                                    _ => SKBlendMode.SrcOver,
                                },
                                bottom,
                                top));
                        break;
                    }

                    case SvgFeMerge merge:
                        // A null input is the element's own drawing, which merge takes as a filter that moves it by nothing.
                        result = Keep(SKImageFilter.CreateMerge([.. merge.Inputs.Select(i => In(i, linear) ?? Keep(SKImageFilter.CreateOffset(0, 0, null)))]));
                        break;
                    case SvgFeMorphology morphology:
                    {
                        var input = In(p.In, linear);
                        if (morphology.RadiusX <= 0 && morphology.RadiusY <= 0)
                        {
                            result = input;
                            break;
                        }

                        var rx = Math.Max(1, (int)Math.Round(morphology.RadiusX, MidpointRounding.AwayFromZero));
                        var ry = Math.Max(1, (int)Math.Round(morphology.RadiusY, MidpointRounding.AwayFromZero));
                        result = Keep(morphology.Dilate ? SKImageFilter.CreateDilate(rx, ry, input) : SKImageFilter.CreateErode(rx, ry, input));
                        break;
                    }

                    default:
                        throw new InvalidOperationException($"{p.GetType().Name} has no drawing");
                }

                if (p.HasSubregion)
                {
                    // The primitive's output is cut to its own rectangle; what the file leaves out is the filter's region.
                    var x = (float)(p.X ?? region.Left);
                    var y = (float)(p.Y ?? region.Top);
                    var w = (float)(p.Width ?? (region.Right - x));
                    var h = (float)(p.Height ?? (region.Bottom - y));
                    // A rectangle with no size leaves nothing. Skia has no filter for a negative one: it returns null.
                    result = w > 0 && h > 0
                        ? Keep(SKImageFilter.CreateOffset(0, 0, result, new SKRect(x, y, x + w, y + h)))
                        : Keep(SKImageFilter.CreateShader(Keep(SKShader.CreateColor(SKColors.Transparent)), false, region));
                }

                previous = (result, linear);
                if (p.Result is { } name) results[name] = previous;
            }

            // The filter's output is drawn as sRGB.
            if (previous.Linear) return Keep(SKImageFilter.CreateColorFilter(Keep(SKColorFilter.CreateLinearToSrgbGamma()), previous.Filter));
            return previous.Filter;
        }

        private static readonly float[] s_alphaOnly = [0, 0, 0, 0, 0, 0, 0, 0, 0, 0, 0, 0, 0, 0, 0, 0, 0, 0, 1, 0];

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
