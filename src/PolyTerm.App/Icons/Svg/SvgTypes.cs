namespace PolyTerm.App.Icons.Svg;

// The drawing tree the SVG reader produces (issue #599). Nothing here uses Avalonia or SkiaSharp, so the reader is
// tested without a window; the painter (#600) turns these into Skia calls.

/// <summary>
/// An affine transform of the plane, in the order Avalonia and Skia write it: a point goes to
/// (x * M11 + y * M21 + M31, x * M12 + y * M22 + M32). <c>a * b</c> applies <c>a</c> first and then <c>b</c>.
/// </summary>
internal readonly record struct SvgMatrix(double M11, double M12, double M21, double M22, double M31, double M32)
{
    public static SvgMatrix Identity { get; } = new(1, 0, 0, 1, 0, 0);

    public bool IsIdentity => this == Identity;

    public static SvgMatrix Translate(double x, double y) => new(1, 0, 0, 1, x, y);

    public static SvgMatrix Scale(double x, double y) => new(x, 0, 0, y, 0, 0);

    public static SvgMatrix Rotate(double radians) =>
        new(Math.Cos(radians), Math.Sin(radians), -Math.Sin(radians), Math.Cos(radians), 0, 0);

    public static SvgMatrix Skew(double radiansX, double radiansY) =>
        new(1, Math.Tan(radiansY), Math.Tan(radiansX), 1, 0, 0);

    public static SvgMatrix operator *(SvgMatrix a, SvgMatrix b) => new(
        (a.M11 * b.M11) + (a.M12 * b.M21),
        (a.M11 * b.M12) + (a.M12 * b.M22),
        (a.M21 * b.M11) + (a.M22 * b.M21),
        (a.M21 * b.M12) + (a.M22 * b.M22),
        (a.M31 * b.M11) + (a.M32 * b.M21) + b.M31,
        (a.M31 * b.M12) + (a.M32 * b.M22) + b.M32);

    public static SvgMatrix Multiply(SvgMatrix a, SvgMatrix b) => a * b;
}

internal readonly record struct SvgColor(byte A, byte R, byte G, byte B)
{
    public static SvgColor Black { get; } = new(255, 0, 0, 0);

    public static SvgColor Transparent { get; } = new(0, 0, 0, 0);

    public SvgColor WithOpacity(double opacity) => this with { A = (byte)Math.Round(A * Math.Clamp(opacity, 0, 1), MidpointRounding.AwayFromZero) };
}

internal readonly record struct SvgRect(double X, double Y, double Width, double Height);

internal enum SvgLineCap : byte { Butt, Round, Square }

internal enum SvgLineJoin : byte { Miter, Round, Bevel }

internal enum SvgSpread : byte { Pad, Reflect, Repeat }

/// <summary>What a shape is filled or stroked with.</summary>
internal abstract record SvgPaint;

internal sealed record SvgNonePaint : SvgPaint
{
    public static SvgNonePaint Instance { get; } = new();
}

internal sealed record SvgSolidPaint(SvgColor Color) : SvgPaint;

/// <summary>
/// <c>currentColor</c> that the theme decides: the file sets no <c>color</c> for it. When the file does set one,
/// the reader has already made this a <see cref="SvgSolidPaint"/> of it, because the file's colour wins.
/// </summary>
internal sealed record SvgCurrentColorPaint : SvgPaint
{
    public static SvgCurrentColorPaint Instance { get; } = new();
}

internal sealed record SvgGradientPaint(SvgGradient Gradient) : SvgPaint;

internal readonly record struct SvgGradientStop(double Offset, SvgColor Color);

/// <summary>
/// A linear or radial gradient with its attributes resolved through any <c>href</c> chain. Coordinates are
/// fractions of the shape's bounding box unless <see cref="UserSpace"/>. It has at least two stops: a gradient with
/// none is no paint and one with one stop is a solid colour, both settled by the reader.
/// </summary>
internal sealed class SvgGradient
{
    public bool Radial { get; init; }

    public bool UserSpace { get; init; }

    /// <summary>Linear: the line from (X1, Y1) to (X2, Y2).</summary>
    public double X1 { get; init; }

    public double Y1 { get; init; }

    public double X2 { get; init; } = 1;

    public double Y2 { get; init; }

    /// <summary>Radial: the centre, the radius and the focal point (null for the centre).</summary>
    public double Cx { get; init; } = .5;

    public double Cy { get; init; } = .5;

    public double R { get; init; } = .5;

    public double? Fx { get; init; }

    public double? Fy { get; init; }

    public SvgMatrix Transform { get; init; } = SvgMatrix.Identity;

    public SvgSpread Spread { get; init; }

    public IReadOnlyList<SvgGradientStop> Stops { get; init; } = [];
}

/// <summary>One shape of a clip path: its outline, its fill rule and the transform that moves it into the clipped element's space.</summary>
internal sealed record SvgClipPart(SvgPath Path, bool EvenOdd, SvgMatrix Transform);

/// <summary>The blend modes of <c>mix-blend-mode</c> and <c>feBlend</c>.</summary>
internal enum SvgBlendMode : byte
{
    Normal,
    Multiply,
    Screen,
    Darken,
    Lighten,
    Overlay,
    ColorDodge,
    ColorBurn,
    HardLight,
    SoftLight,
    Difference,
    Exclusion,
    Hue,
    Saturation,
    Color,
    Luminosity,
}

/// <summary>
/// A <c>mask</c> (issue #601). The element it masks shows through where the mask is bright (a luminance mask) or
/// opaque (<c>mask-type:alpha</c>). The mask's region is a rectangle that nothing outside shows through.
/// </summary>
internal sealed class SvgMask
{
    /// <summary><c>maskUnits="userSpaceOnUse"</c>: the region is in the masked element's own units, not fractions of its bounding box.</summary>
    public bool UserSpace { get; init; }

    /// <summary><c>maskContentUnits="objectBoundingBox"</c>: the mask's shapes are drawn in fractions of the masked element's bounding box.</summary>
    public bool ContentBoundingBox { get; init; }

    /// <summary>False for <c>mask-type:alpha</c>.</summary>
    public bool Luminance { get; init; } = true;

    /// <summary>
    /// The region; null where the file gives none, which is -10% and 120% of the bounding box, or of the drawing's
    /// own box for user-space units. In bounding-box units these are fractions (<c>10%</c> is 0.1).
    /// </summary>
    public double? X { get; init; }

    public double? Y { get; init; }

    public double? Width { get; init; }

    public double? Height { get; init; }

    /// <summary>What the mask draws.</summary>
    public required SvgNode Root { get; init; }
}

/// <summary>The two inputs of a filter primitive that aren't the name of an earlier result.</summary>
internal static class SvgFilterInputs
{
    public const string SourceGraphic = "SourceGraphic";

    public const string SourceAlpha = "SourceAlpha";
}

/// <summary>
/// A <c>filter</c> (issue #601): a region, and primitives that work on the element's drawing in order. The inputs of a
/// primitive are <see cref="SvgFilterInputs"/>, the name of an earlier result, or null for the primitive before it
/// (the element's drawing for the first).
/// </summary>
internal sealed class SvgFilter
{
    /// <summary><c>filterUnits="userSpaceOnUse"</c>.</summary>
    public bool UserSpace { get; init; }

    /// <summary>As for <see cref="SvgMask"/>: null where the file gives none.</summary>
    public double? X { get; init; }

    public double? Y { get; init; }

    public double? Width { get; init; }

    public double? Height { get; init; }

    /// <summary>How far outside the drawing a primitive can still bring pixels into view, in user units: three sigmas of blur, the offsets, the morphology radii.</summary>
    public double Margin { get; init; }

    /// <summary>What this filter counts for in the file's element limit each time it is used: its primitives and their <c>feMergeNode</c>s.</summary>
    public int ElementCount { get; init; }

    public required IReadOnlyList<SvgFilterPrimitive> Primitives { get; init; }
}

/// <summary>One step of a filter. The subregion is in user units; null for the parts the file leaves out (the filter's region).</summary>
internal abstract record SvgFilterPrimitive
{
    public string? In { get; init; }

    public string? Result { get; init; }

    /// <summary><c>color-interpolation-filters</c>: false for <c>sRGB</c>.</summary>
    public bool LinearRgb { get; init; } = true;

    public double? X { get; init; }

    public double? Y { get; init; }

    public double? Width { get; init; }

    public double? Height { get; init; }

    public bool HasSubregion => X is not null || Y is not null || Width is not null || Height is not null;
}

internal sealed record SvgFeFlood(SvgColor Color) : SvgFilterPrimitive;

internal sealed record SvgFeOffset(double Dx, double Dy) : SvgFilterPrimitive;

internal sealed record SvgFeGaussianBlur(double StdDeviationX, double StdDeviationY) : SvgFilterPrimitive;

internal sealed record SvgFeDropShadow(double Dx, double Dy, double StdDeviationX, double StdDeviationY, SvgColor Color) : SvgFilterPrimitive;

/// <summary>A colour matrix in the order Skia takes it: four rows of red, green, blue, alpha and an offset between 0 and 1.</summary>
internal sealed record SvgFeColorMatrix(float[] Matrix) : SvgFilterPrimitive;

/// <summary><c>In</c> is on top of <paramref name="In2"/>.</summary>
internal sealed record SvgFeBlend(SvgBlendMode Mode, string? In2) : SvgFilterPrimitive;

internal enum SvgCompositeOperator : byte { Over, In, Out, Atop, Xor, Arithmetic }

internal sealed record SvgFeComposite(SvgCompositeOperator Operator, string? In2, double K1, double K2, double K3, double K4) : SvgFilterPrimitive;

/// <summary>Layers its inputs, the first at the bottom. A null input is the primitive before it.</summary>
internal sealed record SvgFeMerge(IReadOnlyList<string?> Inputs) : SvgFilterPrimitive;

/// <summary>A radius of 0 on both axes leaves the input as it is.</summary>
internal sealed record SvgFeMorphology(bool Dilate, double RadiusX, double RadiusY) : SvgFilterPrimitive;

/// <summary>
/// One step of the drawing: a transform, a clip and a group opacity applied to everything inside, then the node's own
/// shape (if it has one) and its children.
/// </summary>
internal sealed class SvgNode
{
    public SvgMatrix Transform { get; set; } = SvgMatrix.Identity;

    public double Opacity { get; set; } = 1;

    /// <summary>The union of these shapes, in this node's coordinates (after <see cref="Transform"/>), clips everything. Null for no clip.</summary>
    public IReadOnlyList<SvgClipPart>? Clip { get; set; }

    /// <summary><c>mix-blend-mode</c>: how this node, drawn as a group, blends with what is under it.</summary>
    public SvgBlendMode BlendMode { get; set; }

    /// <summary>The node, drawn as a group, is run through this filter (before its clip, mask and opacity).</summary>
    public SvgFilter? Filter { get; set; }

    /// <summary>The node, drawn as a group, shows through this mask.</summary>
    public SvgMask? Mask { get; set; }

    public SvgPath? Shape { get; set; }

    public bool EvenOdd { get; set; }

    /// <summary><c>paint-order</c> puts the stroke under the fill.</summary>
    public bool StrokeFirst { get; set; }

    /// <summary><c>shape-rendering</c> asks for no anti-aliasing.</summary>
    public bool CrispEdges { get; set; }

    public SvgPaint Fill { get; set; } = SvgNonePaint.Instance;

    public double FillOpacity { get; set; } = 1;

    public SvgPaint Stroke { get; set; } = SvgNonePaint.Instance;

    public double StrokeOpacity { get; set; } = 1;

    public double StrokeWidth { get; set; } = 1;

    public SvgLineCap Cap { get; set; }

    public SvgLineJoin Join { get; set; }

    public double MiterLimit { get; set; } = 4;

    /// <summary>Dash and gap lengths, an even number of them, or null for a solid line.</summary>
    public double[]? Dashes { get; set; }

    public double DashOffset { get; set; }

    public List<SvgNode> Children { get; } = [];
}

/// <summary>A file the reader accepted.</summary>
internal sealed class SvgDocument
{
    public required SvgNode Root { get; init; }

    /// <summary>The size the file asks for, in px.</summary>
    public required double Width { get; init; }

    public required double Height { get; init; }

    /// <summary>The part of the drawing's own coordinates that is shown. Without a <c>viewBox</c>, the whole of Width by Height.</summary>
    public required SvgRect ViewBox { get; init; }

    /// <summary><c>preserveAspectRatio="none"</c>: stretch to the box instead of keeping the shape.</summary>
    public required bool StretchToFit { get; init; }

    /// <summary>Elements drawn, counting repeats from <c>use</c>.</summary>
    public required int Elements { get; init; }

    /// <summary>Some drawn shape's fill or stroke is <c>currentColor</c> (whether or not the file sets its own colour).</summary>
    public required bool UsesCurrentColor { get; init; }

    /// <summary>The file sets <c>color</c> itself on something it draws.</summary>
    public required bool SetsOwnColor { get; init; }

    /// <summary>
    /// Some drawn shape takes its colour from the theme: its paint is <c>currentColor</c> and the file sets no <c>color</c>
    /// for it. False means the theme's foreground and <c>iconColors</c> have no effect on this icon.
    /// </summary>
    public required bool FollowsThemeColor { get; init; }

    /// <summary>
    /// Some drawn shape has a colour that isn't the theme's: a fill or stroke that is a colour or a gradient, or a
    /// <c>currentColor</c> that the file's own <c>color</c> sets. An icon without any is only ever in the theme's colour.
    /// </summary>
    public required bool HasFixedColour { get; init; }
}
