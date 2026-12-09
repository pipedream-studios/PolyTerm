// Masks and filter effects for the spike (#571): reading only. SkiaPainter draws them.

using System.Xml.Linq;
using Avalonia;
using Avalonia.Media;

namespace SvgSpike;

internal sealed record ClipPart(string Data, bool EvenOdd, Matrix Transform);

internal sealed class MaskDef
{
    public bool UserSpaceUnits, ContentBoundingBox, Luminance = true;
    public double X = -.1, Y = -.1, W = 1.2, H = 1.2;
    public SvgNode Root = new();
}

internal sealed class FilterDef
{
    public bool UserSpaceUnits;
    public double X = -.1, Y = -.1, W = 1.2, H = 1.2;
    /// <summary>User units outside the drawing from which a primitive can still bring pixels into view.</summary>
    public double Margin;
    public List<FilterPrimitive> Primitives = [];
}

internal sealed class FilterPrimitive
{
    public string Kind = "";
    public string? In, In2, Result;
    public bool Linear = true;                  // color-interpolation-filters, default linearRGB
    public Dictionary<string, string> Attr = new();
    public double? X, Y, W, H;                  // primitive subregion, user space
    public Color Flood = Colors.Black;
}

public sealed partial class SvgReader
{
    private readonly HashSet<string> _resolving = [];

    private static readonly HashSet<string> BlendModes =
        ["normal", "multiply", "screen", "darken", "lighten", "overlay", "color-dodge", "color-burn", "hard-light", "soft-light",
         "difference", "exclusion", "hue", "saturation", "color", "luminosity"];

    private MaskDef ResolveMask(string value, int depth)
    {
        if (!options.Masks) throw new SvgRefused("mask");
        var id = UrlId(value) ?? throw new SvgRefused("mask value");
        if (!_ids.TryGetValue(id, out var m) || m.Name != Svg + "mask") throw new SvgRefused("mask target");
        if (!_resolving.Add("mask:" + id)) throw new SvgRefused("mask refers to itself");
        try
        {
            if (++_doc.MaskUses > options.MaxMaskUses) throw new SvgRefused($"more than {options.MaxMaskUses} masks used");
            _doc.Features.Add("mask");
            var decl = Declarations(m);
            var def = new MaskDef
            {
                UserSpaceUnits = m.Attribute("maskUnits")?.Value == "userSpaceOnUse",
                ContentBoundingBox = m.Attribute("maskContentUnits")?.Value == "objectBoundingBox",
                Luminance = decl.GetValueOrDefault("mask-type") != "alpha",
            };
            if (!def.Luminance) _doc.Features.Add("mask-alpha");
            double Coord(string name, double fallback) =>
                m.Attribute(name)?.Value is { } v ? (def.UserSpaceUnits ? Length(v) ?? throw new SvgRefused("mask " + name) : Fraction(v)) : (def.UserSpaceUnits ? double.NaN : fallback);
            def.X = Coord("x", -.1); def.Y = Coord("y", -.1); def.W = Coord("width", 1.2); def.H = Coord("height", 1.2);
            if (def.UserSpaceUnits)
            {
                // Default -10%/120% of the viewport; only worth guessing when the file gives the box, otherwise use the whole drawing.
                if (double.IsNaN(def.X)) def.X = double.NegativeInfinity;
                if (double.IsNaN(def.Y)) def.Y = double.NegativeInfinity;
                if (double.IsNaN(def.W)) def.W = double.PositiveInfinity;
                if (double.IsNaN(def.H)) def.H = double.PositiveInfinity;
            }
            var style = new Style();
            ApplyDeclarations(style, decl, m);
            Walk(m, style, def.Root, depth + 1);
            return def;
        }
        finally { _resolving.Remove("mask:" + id); }
    }

    /// <summary>A bounding-box-unit number: "0.5" or "50%".</summary>
    private static double Fraction(string v) => v.Trim().EndsWith('%') ? Number(v.Trim()[..^1]) / 100 : Number(v);

    private FilterDef ResolveFilter(string value)
    {
        if (!options.Filters) throw new SvgRefused("filter");
        var id = UrlId(value) ?? throw new SvgRefused("filter value");
        if (!_ids.TryGetValue(id, out var f) || f.Name != Svg + "filter") throw new SvgRefused("filter target");
        if (_doc.FilterUses >= options.MaxFilterUses) throw new SvgRefused($"more than {options.MaxFilterUses} filtered elements");
        if ((f.Attribute(XLink + "href") ?? f.Attribute("href")) is not null) throw new SvgRefused("filter href");
        if (f.Attribute("primitiveUnits")?.Value == "objectBoundingBox") throw new SvgRefused("primitiveUnits=objectBoundingBox");
        _doc.Features.Add("filter");
        var fdecl = Declarations(f);
        var def = new FilterDef { UserSpaceUnits = f.Attribute("filterUnits")?.Value == "userSpaceOnUse" };
        double Coord(string name, double fallback) =>
            f.Attribute(name)?.Value is { } v ? (def.UserSpaceUnits ? Length(v) ?? throw new SvgRefused("filter " + name) : Fraction(v)) : fallback;
        def.X = Coord("x", def.UserSpaceUnits ? double.NegativeInfinity : -.1);
        def.Y = Coord("y", def.UserSpaceUnits ? double.NegativeInfinity : -.1);
        def.W = Coord("width", def.UserSpaceUnits ? double.PositiveInfinity : 1.2);
        def.H = Coord("height", def.UserSpaceUnits ? double.PositiveInfinity : 1.2);
        var linearDefault = fdecl.GetValueOrDefault("color-interpolation-filters") != "sRGB";

        var names = new HashSet<string>(StringComparer.Ordinal);
        var costs = new Dictionary<string, double>(StringComparer.Ordinal);
        double prevCost = 1;
        foreach (var child in f.Elements())
        {
            if (child.Name.Namespace != Svg) continue;
            var kind = child.Name.LocalName;
            if (kind is "title" or "desc" or "metadata") continue;
            if (!kind.StartsWith("fe", StringComparison.Ordinal)) throw new SvgRefused($"<{kind}> in a filter");
            if (def.Primitives.Count >= options.MaxFilterPrimitives) throw new SvgRefused($"more than {options.MaxFilterPrimitives} filter primitives");
            if (++_doc.Elements > options.MaxElements) throw new SvgRefused($"more than {options.MaxElements} elements");
            var d = Declarations(child);
            var p = new FilterPrimitive { Kind = kind, Attr = d };
            p.In = d.GetValueOrDefault("in"); p.In2 = d.GetValueOrDefault("in2"); p.Result = d.GetValueOrDefault("result");
            p.Linear = d.TryGetValue("color-interpolation-filters", out var cif) ? cif != "sRGB" : linearDefault;
            foreach (var input in new[] { p.In, p.In2 })
            {
                if (input is null or "SourceGraphic" or "SourceAlpha") continue;
                if (input is "BackgroundImage" or "BackgroundAlpha" or "FillPaint" or "StrokePaint") throw new SvgRefused("filter input " + input);
                if (!names.Contains(input)) throw new SvgRefused("filter input names a later or missing result");
            }
            if (d.TryGetValue("x", out var sx)) p.X = Length(sx) ?? throw new SvgRefused("filter primitive x");
            if (d.TryGetValue("y", out var sy)) p.Y = Length(sy) ?? throw new SvgRefused("filter primitive y");
            if (d.TryGetValue("width", out var sw)) p.W = Length(sw) ?? throw new SvgRefused("filter primitive width");
            if (d.TryGetValue("height", out var sh)) p.H = Length(sh) ?? throw new SvgRefused("filter primitive height");
            if (p.X is not null || p.Y is not null || p.W is not null || p.H is not null) _doc.Features.Add("fe-subregion");

            switch (kind)
            {
                case "feFlood" or "feDropShadow":
                    var fc = d.GetValueOrDefault("flood-color") ?? "black";
                    if (fc.Equals("currentColor", StringComparison.OrdinalIgnoreCase)) throw new SvgRefused("flood-color currentColor");
                    var c = ParseColor(fc) ?? throw new SvgRefused("flood-color");
                    var fo = d.TryGetValue("flood-opacity", out var fov) ? Math.Clamp(Number(fov), 0, 1) : 1;
                    p.Flood = Color.FromArgb((byte)Math.Round(c.A * fo), c.R, c.G, c.B);
                    if (kind == "feDropShadow") Blur(p);
                    break;
                case "feOffset": Number(d.GetValueOrDefault("dx") ?? "0"); Number(d.GetValueOrDefault("dy") ?? "0"); break;
                case "feGaussianBlur": Blur(p); break;
                case "feColorMatrix":
                    var type = d.GetValueOrDefault("type") ?? "matrix";
                    if (type is not ("matrix" or "saturate" or "hueRotate" or "luminanceToAlpha")) throw new SvgRefused("feColorMatrix type");
                    if (type == "matrix" && Numbers(d.GetValueOrDefault("values") ?? "").Count != 20) throw new SvgRefused("feColorMatrix values");
                    break;
                case "feBlend":
                    if (!BlendModes.Contains(d.GetValueOrDefault("mode") ?? "normal")) throw new SvgRefused("feBlend mode");
                    break;
                case "feComposite":
                    if ((d.GetValueOrDefault("operator") ?? "over") is not ("over" or "in" or "out" or "atop" or "xor" or "arithmetic")) throw new SvgRefused("feComposite operator");
                    break;
                case "feMerge":
                    // Inputs are in the feMergeNode children; keep their names in Attr as in0, in1, ...
                    var i = 0;
                    foreach (var node in child.Elements(Svg + "feMergeNode"))
                    {
                        var inn = node.Attribute("in")?.Value ?? "";
                        if (inn is "BackgroundImage" or "BackgroundAlpha" or "FillPaint" or "StrokePaint") throw new SvgRefused("filter input " + inn);
                        if (inn.Length > 0 && inn is not ("SourceGraphic" or "SourceAlpha") && !names.Contains(inn)) throw new SvgRefused("filter input names a later or missing result");
                        p.Attr["in" + i++] = inn;
                        if (i > 16) throw new SvgRefused("feMerge with more than 16 inputs");
                    }
                    p.Attr["count"] = i.ToString();
                    break;
                case "feMorphology":
                    var r = Numbers(d.GetValueOrDefault("radius") ?? "0");
                    if (r.Any(x => x < 0 || x > options.MaxMorphology)) throw new SvgRefused("feMorphology radius");
                    break;
                default:
                    throw new SvgRefused($"<{kind}>");
            }
            // The size of the graph if it were walked as a tree: each use of an input counts that input's whole tree again.
            double InputCost(string? n) => n switch { null or "" => prevCost, "SourceGraphic" => 1, "SourceAlpha" => 2, _ => costs[n] };
            var cost = kind switch
            {
                "feFlood" => 1,
                "feMerge" => 1 + Enumerable.Range(0, int.Parse(p.Attr["count"])).Sum(k => InputCost(p.Attr["in" + k])),
                "feBlend" or "feComposite" => 1 + InputCost(p.In) + InputCost(p.In2),
                _ => 1 + InputCost(p.In),
            };
            prevCost = Math.Min(cost, 1e9);
            if (p.Result is not null) costs[p.Result] = prevCost;
            _doc.Features.Add(kind);
            def.Primitives.Add(p);
            if (p.Result is not null) names.Add(p.Result);
        }
        if (def.Primitives.Count == 0) throw new SvgRefused("empty filter");
        if (prevCost > options.MaxFilterGraph) throw new SvgRefused($"filter graph larger than {options.MaxFilterGraph}");
        _doc.MaxFilterGraph = Math.Max(_doc.MaxFilterGraph, (int)prevCost);
        _doc.FilterUses++;
        // How far outside the visible drawing a primitive can still bring pixels in: three sigmas of blur, the offset, the morphology radius.
        foreach (var p in def.Primitives)
        {
            var sigma = p.Kind is "feGaussianBlur" or "feDropShadow" ? Numbers(p.Attr.GetValueOrDefault("stdDeviation") ?? "0").DefaultIfEmpty(0).Max() : 0;
            var shift = p.Kind is "feOffset" or "feDropShadow" ? Math.Abs(Number(p.Attr.GetValueOrDefault("dx") ?? "0")) + Math.Abs(Number(p.Attr.GetValueOrDefault("dy") ?? "0")) : 0;
            var morph = p.Kind == "feMorphology" ? Numbers(p.Attr.GetValueOrDefault("radius") ?? "0").DefaultIfEmpty(0).Max() : 0;
            def.Margin += 3 * sigma + shift + morph;
        }
        foreach (var p in def.Primitives)
        {
            if (p.Kind is "feGaussianBlur" or "feDropShadow") _doc.MaxBlur = Math.Max(_doc.MaxBlur, Numbers(p.Attr.GetValueOrDefault("stdDeviation") ?? "0").DefaultIfEmpty(0).Max());
            if (p.Kind == "feMorphology") _doc.MaxMorph = Math.Max(_doc.MaxMorph, Numbers(p.Attr.GetValueOrDefault("radius") ?? "0").DefaultIfEmpty(0).Max());
        }
        return def;
    }

    private void Blur(FilterPrimitive p)
    {
        var s = Numbers(p.Attr.GetValueOrDefault("stdDeviation") ?? "0");
        if (s.Count is < 1 or > 2 || s.Any(x => x < 0)) throw new SvgRefused("stdDeviation");
        if (s.Any(x => x > options.MaxBlur)) throw new SvgRefused($"stdDeviation over {options.MaxBlur}");
        // A blur wider than the whole drawing is a flat smear; real icons stay under 0.4 of it.
        var size = Math.Max(_doc.ViewBox.Width, _doc.ViewBox.Height);
        if (s.Any(x => x > options.MaxBlurPerViewBox * size)) throw new SvgRefused("stdDeviation larger than the drawing");
    }
}
