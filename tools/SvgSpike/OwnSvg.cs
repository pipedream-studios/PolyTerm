// Spike for #571: an own reader for a safe subset of SVG. Throwaway code: it exists to measure how much of
// real icon packs such a subset covers, and what it costs. Anything outside the subset is refused with a
// reason (SvgRefused), never silently dropped.

using System.Globalization;
using System.Text.RegularExpressions;
using System.Xml;
using System.Xml.Linq;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Media;
using Avalonia.Media.Immutable;

namespace SvgSpike;

public sealed class SvgRefused(string reason) : Exception(reason);

/// <summary>What the reader accepts. Each switch is one step up in features, so the results can say what each adds.</summary>
public sealed class SvgOptions
{
    public bool Gradients { get; init; }
    public bool Use { get; init; }
    public bool ClipPath { get; init; }
    /// <summary>Luminance and alpha masks. Needs the Skia painter.</summary>
    public bool Masks { get; init; }
    /// <summary>Filter effects (blur, offset, flood, colour matrix, blend, composite, merge). Needs the Skia painter.</summary>
    public bool Filters { get; init; }
    public int MaxFilterPrimitives { get; init; } = 24;
    public double MaxBlur { get; init; } = 256;
    /// <summary>Largest blur as a multiple of the viewBox's longer side.</summary>
    public double MaxBlurPerViewBox { get; init; } = 1;
    public double MaxMorphology { get; init; } = 4;
    /// <summary>How many filtered elements may sit inside each other (each is a layer, and the costs multiply).</summary>
    public int MaxFilterNesting { get; init; } = 4;
    /// <summary>Size of a filter graph counted as a tree (a result used twice counts twice).</summary>
    public int MaxFilterGraph { get; init; } = 128;
    public int MaxFilterUses { get; init; } = 128;
    public int MaxMaskUses { get; init; } = 128;
    /// <summary>False refuses any file with a DOCTYPE. True ignores the DTD (entities in it are not expanded).</summary>
    public bool AllowDoctype { get; init; } = true;
    /// <summary>True resolves currentColor from the file's own <c>color</c> property, as a browser does. False leaves it to the theme.</summary>
    public bool CurrentColorFromFile { get; init; }
    /// <summary>Decided 2026-12-10: a <c>color</c> the file sets itself wins over the theme; <c>currentColor</c> with no <c>color</c> in the file follows the theme.</summary>
    public bool FileColorWins { get; init; }
    public int MaxBytes { get; init; } = 256 * 1024;
    public int MaxElements { get; init; } = 4000;
    public int MaxDepth { get; init; } = 32;
    public int MaxPathChars { get; init; } = 200_000;
}

internal abstract record Paint;
internal sealed record NonePaint : Paint { public static readonly NonePaint Instance = new(); }
internal sealed record SolidPaint(Color Color) : Paint;
internal sealed record CurrentColorPaint : Paint { public static readonly CurrentColorPaint Instance = new(); }
internal sealed record GradientPaint(GradientDef Def) : Paint;

internal sealed class GradientDef
{
    public bool Radial;
    public bool UserSpace;
    public double X1, Y1 = 0, X2 = 1, Y2 = 0;       // linear (bounding-box defaults)
    public double Cx = .5, Cy = .5, R = .5, Fx = double.NaN, Fy = double.NaN;
    public Matrix Transform = Matrix.Identity;
    public GradientSpreadMethod Spread = GradientSpreadMethod.Pad;
    public List<(double Offset, Color Color)> Stops = [];
}

/// <summary>One drawing step: a transform, a clip, a group opacity, and a shape and/or children.</summary>
internal sealed class SvgNode
{
    public Matrix Transform = Matrix.Identity;
    public double Opacity = 1;
    public Geometry? Clip;
    public Geometry? Shape;
    /// <summary>The same shape as normalised path data, for the Skia painter (which does not use Avalonia's parser).</summary>
    public string? Data;
    public bool EvenOdd, StrokeFirst, Crisp;
    public List<ClipPart>? ClipParts;
    public MaskDef? Mask;
    public FilterDef? Filter;
    /// <summary>mix-blend-mode, when not normal.</summary>
    public string? Blend;
    public Paint Fill = NonePaint.Instance;
    public double FillOpacity = 1;
    public Paint Stroke = NonePaint.Instance;
    public double StrokeOpacity = 1;
    public double StrokeWidth = 1;
    public PenLineCap Cap = PenLineCap.Flat;
    public PenLineJoin Join = PenLineJoin.Miter;
    public double MiterLimit = 4;
    public double[]? Dashes;
    public double DashOffset;
    public List<SvgNode> Children = [];
}

public sealed class SvgDocument
{
    internal SvgNode Root = new();
    /// <summary>The size the file asks for, in px.</summary>
    public double Width, Height;
    public Rect ViewBox;
    public bool PreserveNone;
    public int Elements, MaxDepthSeen;
    /// <summary>Counts for choosing limits: filtered elements, masked elements, the largest filter graph (as a tree), the largest blur and morphology radius.</summary>
    public int FilterUses, MaskUses, MaxFilterGraph;
    /// <summary>Set by the Skia painter when a draw stopped because the layers it needed cost more than the budget.</summary>
    public bool BudgetExceeded;
    /// <summary>The layer cost of the last draw (device pixels times filter primitives), for choosing the budget.</summary>
    public long LayerCost;
    public double MaxBlur, MaxMorph;
    public bool HadDoctype;
    /// <summary>Features seen that were drawn (not refused), for the census.</summary>
    public HashSet<string> Features { get; } = [];
}

public sealed partial class SvgReader(SvgOptions options)
{
    private static readonly XNamespace Svg = "http://www.w3.org/2000/svg";
    private static readonly XNamespace XLink = "http://www.w3.org/1999/xlink";

    private readonly Dictionary<string, XElement> _ids = new(StringComparer.Ordinal);
    private readonly List<CssRule> _rules = [];
    private SvgDocument _doc = new();
    private int _useDepth, _filterNest;

    private sealed record CssRule(string? Tag, string? Id, string[] Classes, Dictionary<string, string> Declarations, int Order)
    {
        public int Specificity => (Id is null ? 0 : 100) + Classes.Length * 10 + (Tag is null ? 0 : 1);
    }

    /// <summary>Style that is inherited, resolved for one element.</summary>
    private sealed class Style
    {
        public Paint Fill = new SolidPaint(Colors.Black);
        public Paint Stroke = NonePaint.Instance;
        public double FillOpacity = 1, StrokeOpacity = 1, StrokeWidth = 1, MiterLimit = 4, DashOffset;
        public bool EvenOdd, ClipEvenOdd, StrokeFirst, Crisp;
        public PenLineCap Cap = PenLineCap.Flat;
        public PenLineJoin Join = PenLineJoin.Miter;
        public double[]? Dashes;
        public Color Color = Colors.Black;
        /// <summary>True once the file itself sets <c>color</c> on this element or an ancestor.</summary>
        public bool ColorSet;
        public bool Visible = true;

        public Style Clone() => (Style)MemberwiseClone();
    }

    public SvgDocument Read(string svg)
    {
        if (svg.Length > options.MaxBytes) throw new SvgRefused($"larger than {options.MaxBytes} characters");
        _doc = new SvgDocument();
        XDocument xml;
        try
        {
            var settings = new XmlReaderSettings
            {
                DtdProcessing = DtdProcessing.Ignore,
                XmlResolver = null,
                MaxCharactersFromEntities = 0,
                MaxCharactersInDocument = options.MaxBytes,
            };
            if (svg.Contains("<!DOCTYPE", StringComparison.Ordinal))
            {
                _doc.HadDoctype = true;
                if (!options.AllowDoctype) throw new SvgRefused("has a DOCTYPE");
                svg = ExpandSimpleEntities(svg);
            }
            using var reader = XmlReader.Create(new StringReader(svg), settings);
            xml = XDocument.Load(reader, LoadOptions.None);
        }
        catch (XmlException e) { throw new SvgRefused("xml: " + e.Message.Split('.')[0]); }

        var root = xml.Root ?? throw new SvgRefused("empty");
        if (root.Name != Svg + "svg") throw new SvgRefused("root is not svg");

        // Pass 1: ids, and <style> rules.
        foreach (var e in root.DescendantsAndSelf())
        {
            if (e.Attribute("id")?.Value is { Length: > 0 } id) _ids.TryAdd(id, e);
            if (e.Name == Svg + "style") ReadCss(e.Value);
        }

        ReadRootSize(root);
        var style = new Style();
        ApplyDeclarations(style, Declarations(root), root);
        _doc.Root = new SvgNode();
        Walk(root, style, _doc.Root, 0);
        if (_doc.Elements > options.MaxElements) throw new SvgRefused($"more than {options.MaxElements} elements");
        return _doc;
    }

    // ---- root size -------------------------------------------------------------------------------------

    private void ReadRootSize(XElement root)
    {
        Rect? vb = null;
        if (root.Attribute("viewBox")?.Value is { } v)
        {
            var n = Numbers(v);
            if (n.Count != 4 || n[2] <= 0 || n[3] <= 0) throw new SvgRefused("bad viewBox");
            vb = new Rect(n[0], n[1], n[2], n[3]);
        }
        double? w = Length(root.Attribute("width")?.Value, allowPercent: true), h = Length(root.Attribute("height")?.Value, allowPercent: true);
        if (vb is null && (w is null || h is null)) throw new SvgRefused("no size");
        _doc.ViewBox = vb ?? new Rect(0, 0, w!.Value, h!.Value);
        _doc.Width = w ?? (h is { } hh ? hh * vb!.Value.Width / vb.Value.Height : vb!.Value.Width);
        _doc.Height = h ?? (w is { } ww ? ww * vb!.Value.Height / vb.Value.Width : vb!.Value.Height);
        if (_doc.Width <= 0 || _doc.Height <= 0) throw new SvgRefused("zero size");
        var par = root.Attribute("preserveAspectRatio")?.Value?.Trim();
        if (par is not (null or "" or "xMidYMid" or "xMidYMid meet" or "none"))
            throw new SvgRefused("preserveAspectRatio " + par);
        _doc.PreserveNone = par == "none";
    }

    // ---- the walk --------------------------------------------------------------------------------------

    private static readonly HashSet<string> Ignored = ["defs", "title", "desc", "metadata", "style", "namedview", "script"];
    private static readonly HashSet<string> Shapes = ["path", "rect", "circle", "ellipse", "line", "polyline", "polygon"];

    private void Walk(XElement element, Style parent, SvgNode into, int depth)
    {
        if (depth > options.MaxDepth) throw new SvgRefused($"nesting deeper than {options.MaxDepth}");
        _doc.MaxDepthSeen = Math.Max(_doc.MaxDepthSeen, depth);
        foreach (var child in element.Elements())
        {
            if (child.Name.Namespace != Svg) continue;          // sodipodi:, inkscape:, rdf:, etc.: not drawn
            var name = child.Name.LocalName;
            if (Ignored.Contains(name)) continue;
            if (++_doc.Elements > options.MaxElements) throw new SvgRefused($"more than {options.MaxElements} elements");

            var decl = Declarations(child);
            if (decl.GetValueOrDefault("display") == "none") continue;
            RefuseUnsupportedProperties(decl);

            var style = parent.Clone();
            ApplyDeclarations(style, decl, child);
            var node = new SvgNode { Transform = ParseTransform(child.Attribute("transform")?.Value, decl) };
            if (decl.TryGetValue("opacity", out var op)) node.Opacity = Math.Clamp(Number(op), 0, 1);
            if (decl.GetValueOrDefault("clip-path") is { } clip && clip != "none") node.Clip = ResolveClip(clip, node);
            if (decl.GetValueOrDefault("mix-blend-mode") is { } blend && blend is not ("normal" or "" or "inherit"))
            {
                if (!options.Filters || !BlendModes.Contains(blend)) throw new SvgRefused("mix-blend-mode");
                node.Blend = blend;
                _doc.Features.Add("mix-blend-mode");
            }
            if (decl.GetValueOrDefault("mask") is { } mask && mask != "none") node.Mask = ResolveMask(mask, depth);
            if (decl.GetValueOrDefault("filter") is { } filter && filter != "none")
            {
                node.Filter = ResolveFilter(filter);
                if (_filterNest + 1 > options.MaxFilterNesting) throw new SvgRefused($"filters nested deeper than {options.MaxFilterNesting}");
            }
            var nested = node.Filter is not null;
            if (nested) _filterNest++;

            switch (name)
            {
                case "g" or "a":
                    _doc.Features.Add("group");
                    Walk(child, style, node, depth + 1);
                    break;
                case "switch":
                    // Illustrator wraps its content in <switch> with a <foreignObject> for its own extensions first. Draw the first
                    // child that needs no extension and isn't a foreignObject; refuse a switch that tests anything else.
                    var pick = child.Elements().FirstOrDefault(c => c.Name.Namespace == Svg && c.Name.LocalName != "foreignObject"
                                                                   && c.Attribute("requiredExtensions") is null);
                    if (pick is null || child.Elements().Any(c => c.Attribute("systemLanguage") is not null || c.Attribute("requiredFeatures") is not null))
                        throw new SvgRefused("<switch>");
                    _doc.Features.Add("switch");
                    Walk(new XElement(Svg + "g", pick), style, node, depth + 1);
                    break;
                case "svg":
                    throw new SvgRefused("nested <svg>");
                case "mask" when options.Masks: continue;       // only used by reference
                case "filter" when options.Filters: continue;
                case "symbol" or "marker" or "pattern" or "mask" or "filter" or "image" or "text" or "foreignObject"
                    or "animate" or "set" or "animateTransform" or "animateMotion" or "tspan" or "textPath" or "view" or "cursor":
                    throw new SvgRefused($"<{name}>");
                case "linearGradient" or "radialGradient" or "clipPath": continue;   // only used by reference
                case "use":
                    if (!options.Use) throw new SvgRefused("<use>");
                    ReadUse(child, style, node, depth);
                    break;
                default:
                    if (!Shapes.Contains(name)) throw new SvgRefused($"<{name}>");
                    if (!style.Visible) continue;
                    ReadShape(child, name, style, node);
                    break;
            }
            if (nested) _filterNest--;
            into.Children.Add(node);
        }
    }

    private void ReadUse(XElement use, Style style, SvgNode node, int depth)
    {
        var href = (use.Attribute(XLink + "href") ?? use.Attribute("href"))?.Value;
        if (href is null || !href.StartsWith('#')) throw new SvgRefused("<use> of something outside the file");
        if (!_ids.TryGetValue(href[1..], out var target)) throw new SvgRefused("<use> of a missing id");
        if (target.Name == Svg + "symbol" || target.Name == Svg + "svg") throw new SvgRefused("<use> of a symbol");
        if (++_useDepth > 8) throw new SvgRefused("<use> nested too deep");
        _doc.Features.Add("use");
        var offset = Matrix.CreateTranslation(Length(use.Attribute("x")?.Value) ?? 0, Length(use.Attribute("y")?.Value) ?? 0);
        node.Transform = offset * node.Transform;
        // Draw the target as if it were this element's only child.
        var holder = new XElement(Svg + "g", new XElement(target));
        Walk(holder, style, node, depth + 1);
        _useDepth--;
    }

    private static readonly string[] RefusedProps = ["marker-start", "marker-mid", "marker-end"];

    private static void RefuseUnsupportedProperties(Dictionary<string, string> decl)
    {
        foreach (var p in RefusedProps)
            if (decl.TryGetValue(p, out var v) && v is not ("none" or "normal" or ""))
                throw new SvgRefused(p);
    }

    // ---- shapes ----------------------------------------------------------------------------------------

    private void ReadShape(XElement e, string name, Style style, SvgNode node)
    {
        var data = ShapeData(e, name);
        node.Data = data;
        node.EvenOdd = style.EvenOdd;
        node.StrokeFirst = style.StrokeFirst;
        node.Crisp = style.Crisp;
        try { node.Shape = Geometry.Parse((style.EvenOdd ? "F0 " : "F1 ") + data); }
        catch (FormatException ex) { throw new SvgRefused("bad path data: " + ex.Message); }
        node.Fill = Resolve(style.Fill, style);
        node.FillOpacity = style.FillOpacity;
        node.Stroke = Resolve(style.Stroke, style);
        node.StrokeOpacity = style.StrokeOpacity;
        node.StrokeWidth = style.StrokeWidth;
        node.Cap = style.Cap;
        node.Join = style.Join;
        node.MiterLimit = style.MiterLimit;
        node.Dashes = style.Dashes;
        node.DashOffset = style.DashOffset;
        if (style.Fill is CurrentColorPaint || style.Stroke is CurrentColorPaint) _doc.Features.Add("currentColor");
    }

    private Paint Resolve(Paint p, Style s) =>
        p is CurrentColorPaint && (options.CurrentColorFromFile || (options.FileColorWins && s.ColorSet)) ? new SolidPaint(s.Color) : p;

    private string ShapeData(XElement e, string name)
    {
        try
        {
            switch (name)
            {
                case "path":
                    var d = e.Attribute("d")?.Value ?? "";
                    if (d.Length > options.MaxPathChars) throw new SvgRefused("path data longer than limit");
                    return d.Length == 0 ? "M0 0" : Environment.GetEnvironmentVariable("SPIKE_RAW_PATHS") == "1" ? d : PathData.Normalise(d);
                case "line":
                    return $"M{F(L(e, "x1", 0))} {F(L(e, "y1", 0))}L{F(L(e, "x2", 0))} {F(L(e, "y2", 0))}";
                case "polyline" or "polygon":
                    var n = Numbers(e.Attribute("points")?.Value ?? "");
                    if (n.Count % 2 != 0) n.RemoveAt(n.Count - 1);
                    if (n.Count < 4) return "M0 0";
                    var pts = n.Chunk(2).Select(p => $"{F(p[0])} {F(p[1])}").ToList();
                    return $"M{pts[0]}L{string.Join(' ', pts.Skip(1))}" + (name == "polygon" ? "Z" : "");
                case "circle":
                    return Ellipse(L(e, "cx", 0), L(e, "cy", 0), L(e, "r", 0), L(e, "r", 0));
                case "ellipse":
                    return Ellipse(L(e, "cx", 0), L(e, "cy", 0), L(e, "rx", 0), L(e, "ry", 0));
                default:
                    return Rect(e);
            }
        }
        catch (FormatException ex) { throw new SvgRefused("bad shape: " + ex.Message); }
    }

    private static string Ellipse(double cx, double cy, double rx, double ry) =>
        rx <= 0 || ry <= 0 ? "M0 0"
        // As the SVG spec: start at the right-most point and go clockwise, so dashes begin where a browser starts them.
        : $"M{F(cx + rx)} {F(cy)}A{F(rx)} {F(ry)} 0 1 1 {F(cx - rx)} {F(cy)}A{F(rx)} {F(ry)} 0 1 1 {F(cx + rx)} {F(cy)}Z";

    private static string Rect(XElement e)
    {
        double x = L(e, "x", 0), y = L(e, "y", 0), w = L(e, "width", 0), h = L(e, "height", 0);
        if (w <= 0 || h <= 0) return "M0 0";
        double? rxa = e.Attribute("rx") is null ? null : L(e, "rx", 0), rya = e.Attribute("ry") is null ? null : L(e, "ry", 0);
        var rx = Math.Min(rxa ?? rya ?? 0, w / 2);
        var ry = Math.Min(rya ?? rxa ?? 0, h / 2);
        if (rx <= 0 || ry <= 0) return $"M{F(x)} {F(y)}H{F(x + w)}V{F(y + h)}H{F(x)}Z";
        var c = $"A{F(rx)} {F(ry)} 0 0 1 ";
        return $"M{F(x + rx)} {F(y)}H{F(x + w - rx)}{c}{F(x + w)} {F(y + ry)}V{F(y + h - ry)}{c}{F(x + w - rx)} {F(y + h)}" +
               $"H{F(x + rx)}{c}{F(x)} {F(y + h - ry)}V{F(y + ry)}{c}{F(x + rx)} {F(y)}Z";
    }

    // ---- clip paths ------------------------------------------------------------------------------------

    private Geometry ResolveClip(string value, SvgNode node)
    {
        if (!options.ClipPath) throw new SvgRefused("clip-path");
        var id = UrlId(value) ?? throw new SvgRefused("clip-path value");
        if (!_ids.TryGetValue(id, out var cp) || cp.Name != Svg + "clipPath") throw new SvgRefused("clip-path target");
        if (cp.Attribute("clipPathUnits")?.Value == "objectBoundingBox") throw new SvgRefused("clipPathUnits=objectBoundingBox");
        if (cp.Attribute("clip-path") is not null) throw new SvgRefused("clipPath with its own clip-path");
        _doc.Features.Add("clipPath");
        var group = new GeometryGroup { FillRule = FillRule.NonZero };
        node.ClipParts = [];
        foreach (var child in cp.Elements())
        {
            if (child.Name.Namespace != Svg) continue;
            var shape = child;
            var decl = Declarations(child);
            var t = ParseTransform(child.Attribute("transform")?.Value, decl);
            if (child.Name.LocalName == "use")
            {
                // A <use> in a clipPath may name a shape (not a group): it clips by that shape, moved by x, y and the use's transform.
                var href = (child.Attribute(XLink + "href") ?? child.Attribute("href"))?.Value;
                if (href is null || !href.StartsWith('#') || !_ids.TryGetValue(href[1..], out shape) || !Shapes.Contains(shape.Name.LocalName))
                    throw new SvgRefused("<use> in a clipPath of something that is not a shape");
                var sdecl = Declarations(shape);
                var move = Matrix.CreateTranslation(Length(child.Attribute("x")?.Value) ?? 0, Length(child.Attribute("y")?.Value) ?? 0);
                t = ParseTransform(shape.Attribute("transform")?.Value, sdecl) * move * t;
                if (!decl.ContainsKey("clip-rule") || sdecl.ContainsKey("clip-rule")) decl = sdecl;
            }
            else if (!Shapes.Contains(child.Name.LocalName)) throw new SvgRefused($"<{child.Name.LocalName}> in a clipPath");
            var rule = decl.GetValueOrDefault("clip-rule") == "evenodd";
            Geometry g;
            var cdata = ShapeData(shape, shape.Name.LocalName);
            try { g = Geometry.Parse((rule ? "F0 " : "F1 ") + cdata); }
            catch (FormatException ex) { throw new SvgRefused("bad clip path data: " + ex.Message); }
            node.ClipParts.Add(new ClipPart(cdata, rule, t));
            if (!t.IsIdentity) g.Transform = new MatrixTransform(t);
            group.Children.Add(g);
        }
        return group;
    }

    // ---- style -----------------------------------------------------------------------------------------

    private void ReadCss(string css)
    {
        css = CssComment().Replace(css, "");
        if (css.Contains('@')) throw new SvgRefused("css at-rule");
        var order = _rules.Count;
        foreach (Match m in CssRuleRx().Matches(css))
        {
            var decls = ParseDeclarations(m.Groups[2].Value);
            foreach (var sel in m.Groups[1].Value.Split(','))
            {
                var s = sel.Trim();
                var match = SimpleSelector().Match(s);
                if (!match.Success) throw new SvgRefused("css selector '" + (s.Length > 30 ? s[..30] : s) + "'");
                var tag = match.Groups["tag"].Success && match.Groups["tag"].Value != "*" ? match.Groups["tag"].Value : null;
                string? id = null; var classes = new List<string>();
                foreach (Capture c in match.Groups["q"].Captures)
                    if (c.Value[0] == '#') id = c.Value[1..]; else classes.Add(c.Value[1..]);
                _rules.Add(new CssRule(tag, id, classes.ToArray(), decls, order++));
            }
        }
        _doc.Features.Add("css");
    }

    [GeneratedRegex(@"/\*.*?\*/", RegexOptions.Singleline)] private static partial Regex CssComment();
    [GeneratedRegex(@"([^{}]+)\{([^{}]*)\}")] private static partial Regex CssRuleRx();
    [GeneratedRegex(@"^(?<tag>\*|[a-zA-Z][\w-]*)?(?<q>[.#][\w-]+)*$")] private static partial Regex SimpleSelector();

    private static Dictionary<string, string> ParseDeclarations(string text)
    {
        var d = new Dictionary<string, string>(StringComparer.Ordinal);
        foreach (var part in text.Split(';'))
        {
            var i = part.IndexOf(':');
            if (i <= 0) continue;
            var v = part[(i + 1)..].Trim();
            if (v.EndsWith("!important", StringComparison.Ordinal)) v = v[..^10].Trim();
            d[part[..i].Trim()] = v;
        }
        return d;
    }

    /// <summary>Presentation attributes, then matching CSS rules by specificity, then the style attribute.</summary>
    private Dictionary<string, string> Declarations(XElement e)
    {
        var d = new Dictionary<string, string>(StringComparer.Ordinal);
        foreach (var a in e.Attributes())
            if (a.Name.Namespace == XNamespace.None && a.Name.LocalName is not ("style" or "class" or "id"))
                d[a.Name.LocalName] = a.Value.Trim();
        if (_rules.Count > 0)
        {
            var classes = (e.Attribute("class")?.Value ?? "").Split(' ', StringSplitOptions.RemoveEmptyEntries);
            var id = e.Attribute("id")?.Value;
            foreach (var r in _rules.OrderBy(r => r.Specificity).ThenBy(r => r.Order))
                if ((r.Tag is null || r.Tag == e.Name.LocalName) && (r.Id is null || r.Id == id) && r.Classes.All(classes.Contains))
                    foreach (var kv in r.Declarations) d[kv.Key] = kv.Value;
        }
        if (e.Attribute("style")?.Value is { } st)
        {
            if (st.Length > 4096) throw new SvgRefused("style attribute longer than 4096");
            foreach (var kv in ParseDeclarations(st)) d[kv.Key] = kv.Value;
        }
        return d;
    }

    private void ApplyDeclarations(Style s, Dictionary<string, string> d, XElement e)
    {
        // `color` first: currentColor in fill and stroke means the colour in force at the element.
        if (d.TryGetValue("color", out var color) && ParseColor(color) is { } parsed) { s.Color = parsed; s.ColorSet = true; }
        foreach (var (key, value) in d)
        {
            if (value is "inherit" or "") continue;
            switch (key)
            {
                case "fill": s.Fill = ParsePaint(value); break;
                case "stroke": s.Stroke = ParsePaint(value); break;
                case "fill-opacity": s.FillOpacity = Math.Clamp(Number(value), 0, 1); break;
                case "stroke-opacity": s.StrokeOpacity = Math.Clamp(Number(value), 0, 1); break;
                case "stroke-width": s.StrokeWidth = Length(value) ?? throw new SvgRefused("stroke-width unit"); break;
                case "stroke-miterlimit": s.MiterLimit = Math.Max(1, Number(value)); break;
                case "stroke-linecap": s.Cap = value switch { "round" => PenLineCap.Round, "square" => PenLineCap.Square, _ => PenLineCap.Flat }; break;
                case "stroke-linejoin": s.Join = value switch { "round" => PenLineJoin.Round, "bevel" => PenLineJoin.Bevel, _ => PenLineJoin.Miter }; break;
                case "fill-rule": s.EvenOdd = value == "evenodd"; break;
                case "stroke-dasharray":
                    s.Dashes = value == "none" ? null : Numbers(value).ToArray();
                    if (s.Dashes is { Length: 0 } || s.Dashes?.All(x => x == 0) == true) s.Dashes = null;
                    break;
                case "stroke-dashoffset": s.DashOffset = Length(value) ?? 0; break;
                case "visibility": s.Visible = value == "visible"; break;
                case "shape-rendering": s.Crisp = value is "crispEdges" or "optimizeSpeed"; break;
                case "paint-order":
                    // Missing keywords follow in the default order (fill, stroke, markers); stroke before fill means stroke first.
                    var order = value.Split(' ', StringSplitOptions.RemoveEmptyEntries).ToList();
                    foreach (var k in new[] { "fill", "stroke", "markers" }) if (!order.Contains(k)) order.Add(k);
                    s.StrokeFirst = value != "normal" && order.IndexOf("stroke") < order.IndexOf("fill");
                    break;
            }
        }
    }

    /// <summary>
    /// <c>var(--name, fallback)</c>: custom properties are not read, so the fallback is what the value is. Figma exports write
    /// <c>fill="var(--fill-0, #B88CD9)"</c> and mean the colour.
    /// </summary>
    private static string VarFallback(string value)
    {
        var m = VarRx().Match(value.Trim());
        return m.Success ? m.Groups[1].Value.Trim() : value;
    }

    [GeneratedRegex(@"^var\(\s*--[\w-]+\s*,\s*(.+)\)$")] private static partial Regex VarRx();

    private Paint ParsePaint(string value)
    {
        value = VarFallback(value).Trim();
        if (value == "none") return NonePaint.Instance;
        if (value.Equals("currentColor", StringComparison.OrdinalIgnoreCase)) return CurrentColorPaint.Instance;
        if (value.StartsWith("url(", StringComparison.Ordinal))
        {
            var id = UrlId(value) ?? throw new SvgRefused("paint url");
            if (!options.Gradients) throw new SvgRefused("gradient or pattern paint");
            if (!_ids.TryGetValue(id, out var target)) throw new SvgRefused("paint server missing");
            if (target.Name != Svg + "linearGradient" && target.Name != Svg + "radialGradient")
                throw new SvgRefused("paint server <" + target.Name.LocalName + ">");
            return new GradientPaint(ReadGradient(target));
        }
        return ParseColor(value) is { } c ? new SolidPaint(c) : throw new SvgRefused("colour '" + (value.Length > 24 ? value[..24] : value) + "'");
    }

    private static Color? ParseColor(string value)
    {
        value = value.Trim();
        if (value.StartsWith('#'))
        {
            var h = value[1..];
            if (h.Length is 3 or 4) h = string.Concat(h.Select(c => $"{c}{c}"));
            if (h.Length is not (6 or 8) || !uint.TryParse(h, NumberStyles.HexNumber, CultureInfo.InvariantCulture, out var n)) return null;
            return h.Length == 6
                ? Color.FromRgb((byte)(n >> 16), (byte)(n >> 8), (byte)n)
                : Color.FromArgb((byte)n, (byte)(n >> 24), (byte)(n >> 16), (byte)(n >> 8));
        }
        if (value.StartsWith("rgb", StringComparison.OrdinalIgnoreCase))
        {
            var inner = value[(value.IndexOf('(') + 1)..].TrimEnd(')');
            var parts = inner.Split([',', ' ', '/'], StringSplitOptions.RemoveEmptyEntries);
            if (parts.Length is < 3 or > 4) return null;
            static byte B(string p) => p.EndsWith('%') ? (byte)Math.Round(Math.Clamp(double.Parse(p[..^1], CultureInfo.InvariantCulture), 0, 100) * 2.55)
                                                : (byte)Math.Clamp(Math.Round(double.Parse(p, CultureInfo.InvariantCulture)), 0, 255);
            var a = parts.Length == 4 ? (byte)Math.Round(Math.Clamp(parts[3].EndsWith('%') ? double.Parse(parts[3][..^1], CultureInfo.InvariantCulture) / 100 : double.Parse(parts[3], CultureInfo.InvariantCulture), 0, 1) * 255) : (byte)255;
            return Color.FromArgb(a, B(parts[0]), B(parts[1]), B(parts[2]));
        }
        if (value.Equals("transparent", StringComparison.OrdinalIgnoreCase)) return Colors.Transparent;
        return value.Length > 0 && char.IsLetter(value[0]) && Color.TryParse(value, out var named) ? named : null;
    }

    private GradientDef ReadGradient(XElement g)
    {
        _doc.Features.Add("gradient");
        var def = new GradientDef { Radial = g.Name.LocalName == "radialGradient" };
        // Attributes and stops come from the first element in the href chain that has them.
        var chain = new List<XElement>();
        for (var cur = g; cur is not null && chain.Count < 8;)
        {
            chain.Add(cur);
            var href = (cur.Attribute(XLink + "href") ?? cur.Attribute("href"))?.Value;
            if (href is null) break;
            if (!href.StartsWith('#') || !_ids.TryGetValue(href[1..], out var next) || chain.Contains(next)) throw new SvgRefused("gradient href");
            cur = next;
        }
        string? Attr(string name) => chain.Select(c => c.Attribute(name)?.Value).FirstOrDefault(v => v is not null);

        def.UserSpace = Attr("gradientUnits") == "userSpaceOnUse";
        if (Attr("gradientTransform") is { } gt) def.Transform = ParseTransform(gt, new());
        def.Spread = Attr("spreadMethod") switch { "reflect" => GradientSpreadMethod.Reflect, "repeat" => GradientSpreadMethod.Repeat, _ => GradientSpreadMethod.Pad };
        double G(string name, double fallback) => Attr(name) is { } v ? GradientCoord(v, def.UserSpace) : fallback;
        if (def.Radial)
        {
            def.Cx = G("cx", def.UserSpace ? 0 : .5); def.Cy = G("cy", def.UserSpace ? 0 : .5); def.R = G("r", def.UserSpace ? 0 : .5);
            def.Fx = Attr("fx") is null ? double.NaN : G("fx", 0); def.Fy = Attr("fy") is null ? double.NaN : G("fy", 0);
            if (def.UserSpace && Attr("r") is null) throw new SvgRefused("radial gradient without r");
            if (Attr("fr") is { } fr && GradientCoord(fr, def.UserSpace) > 0) throw new SvgRefused("gradient fr");
        }
        else
        {
            def.X1 = G("x1", 0); def.Y1 = G("y1", 0); def.X2 = G("x2", def.UserSpace ? 0 : 1); def.Y2 = G("y2", 0);
            if (def.UserSpace && Attr("x2") is null) throw new SvgRefused("linear gradient without x2");
        }

        var stopsOwner = chain.FirstOrDefault(c => c.Elements(Svg + "stop").Any()) ?? g;
        double last = 0;
        foreach (var stop in stopsOwner.Elements(Svg + "stop"))
        {
            var d = Declarations(stop);
            var o = d.GetValueOrDefault("offset") ?? "0";
            var offset = o.EndsWith('%') ? Number(o[..^1]) / 100 : Number(o);
            offset = Math.Clamp(offset, last, 1); last = offset;
            var sc = d.GetValueOrDefault("stop-color") ?? "black";
            if (sc.Equals("currentColor", StringComparison.OrdinalIgnoreCase)) throw new SvgRefused("stop-color currentColor");
            var c = ParseColor(sc) ?? throw new SvgRefused("stop-color");
            var so = d.TryGetValue("stop-opacity", out var sov) ? Math.Clamp(Number(sov), 0, 1) : 1;
            def.Stops.Add((offset, Color.FromArgb((byte)Math.Round(c.A * so), c.R, c.G, c.B)));
        }
        return def;
    }

    private static double GradientCoord(string v, bool userSpace)
    {
        v = v.Trim();
        if (v.EndsWith('%'))
        {
            if (userSpace) throw new SvgRefused("percent gradient coordinate in userSpaceOnUse");
            return Number(v[..^1]) / 100;
        }
        return Length(v) ?? throw new SvgRefused("gradient length");
    }

    // ---- values ----------------------------------------------------------------------------------------

    private static string? UrlId(string value)
    {
        var m = UrlRx().Match(value);
        return m.Success ? m.Groups[1].Value : null;
    }

    [GeneratedRegex(@"^url\(\s*['""]?#([^'"")\s]+)['""]?\s*\)")] private static partial Regex UrlRx();

    private static string F(double v) => v.ToString("0.####", CultureInfo.InvariantCulture);

    private static double L(XElement e, string name, double fallback)
    {
        var a = e.Attribute(name)?.Value;
        return a is null ? fallback : Length(a) ?? throw new SvgRefused($"unit in {name}");
    }

    private static double Number(string v) =>
        double.TryParse(v.Trim(), NumberStyles.Float, CultureInfo.InvariantCulture, out var n) ? n
        : throw new SvgRefused("number '" + (v.Length > 20 ? v[..20] : v) + "'");

    private static readonly (string Unit, double Factor)[] AbsoluteUnits = [("mm", 96 / 25.4), ("cm", 96 / 2.54), ("in", 96), ("pt", 96 / 72.0), ("pc", 16)];

    /// <summary>A length in px. Unitless, px and the absolute units; em, ex and % are refused, so it never guesses.</summary>
    private static double? Length(string? v, bool allowPercent = false)
    {
        if (string.IsNullOrWhiteSpace(v)) return null;
        v = v.Trim();
        // Absolute units have fixed sizes at 96 per inch. em, ex and % depend on context, so those stay refused.
        foreach (var (unit, factor) in AbsoluteUnits)
            if (v.EndsWith(unit, StringComparison.Ordinal)) return Number(v[..^unit.Length]) * factor;
        if (v.EndsWith("px", StringComparison.Ordinal)) v = v[..^2];
        else if (v.EndsWith('%')) return allowPercent ? null : throw new SvgRefused("percentage length");
        else if (char.IsLetter(v[^1])) throw new SvgRefused("length unit " + new string(v.Where(char.IsLetter).ToArray()));
        return Number(v);
    }

    private static List<double> Numbers(string v)
    {
        var list = new List<double>();
        foreach (Match m in NumRx().Matches(v)) list.Add(double.Parse(m.Value, CultureInfo.InvariantCulture));
        return list;
    }

    [GeneratedRegex(@"[-+]?(?:\d+\.?\d*|\.\d+)(?:[eE][-+]?\d+)?")] private static partial Regex NumRx();
    [GeneratedRegex(@"(\w+)\s*\(([^)]*)\)")] private static partial Regex TransformRx();

    private static Matrix ParseTransform(string? value, Dictionary<string, string> decl)
    {
        value = decl.GetValueOrDefault("transform") ?? value;
        if (string.IsNullOrWhiteSpace(value)) return Matrix.Identity;
        var total = Matrix.Identity;
        foreach (Match m in TransformRx().Matches(value))
        {
            var n = Numbers(m.Groups[2].Value);
            Matrix r;
            switch (m.Groups[1].Value, n.Count)
            {
                case ("matrix", 6): r = new Matrix(n[0], n[1], n[2], n[3], n[4], n[5]); break;
                case ("translate", 1): r = Matrix.CreateTranslation(n[0], 0); break;
                case ("translate", 2): r = Matrix.CreateTranslation(n[0], n[1]); break;
                case ("scale", 1): r = Matrix.CreateScale(n[0], n[0]); break;
                case ("scale", 2): r = Matrix.CreateScale(n[0], n[1]); break;
                case ("rotate", 1): r = Matrix.CreateRotation(n[0] * Math.PI / 180); break;
                case ("rotate", 3): r = Matrix.CreateTranslation(-n[1], -n[2]) * Matrix.CreateRotation(n[0] * Math.PI / 180) * Matrix.CreateTranslation(n[1], n[2]); break;
                case ("skewX", 1): r = Matrix.CreateSkew(n[0] * Math.PI / 180, 0); break;
                case ("skewY", 1): r = Matrix.CreateSkew(0, n[0] * Math.PI / 180); break;
                default: throw new SvgRefused("transform " + m.Groups[1].Value);
            }
            // SVG lists apply right to left; Avalonia's A * B applies A first.
            total = r * total;
        }
        return total;
    }
}

/// <summary>Draws a parsed <see cref="SvgDocument"/>. <c>currentColor</c> is the control's Foreground.</summary>
public sealed class SvgDrawing : Control
{
    public static readonly StyledProperty<IBrush?> ForegroundProperty =
        AvaloniaProperty.Register<SvgDrawing, IBrush?>(nameof(Foreground), Brushes.Black);

    static SvgDrawing() => AffectsRender<SvgDrawing>(ForegroundProperty);

    public IBrush? Foreground { get => GetValue(ForegroundProperty); set => SetValue(ForegroundProperty, value); }
    public SvgDocument? Document { get; set; }
    public int Draws { get; private set; }

    /// <summary>True draws through SkiaSharp in a custom draw operation (needed for masks and filters); false uses DrawingContext.</summary>
    public static bool UseSkia { get; set; } = Environment.GetEnvironmentVariable("SPIKE_SKIA") == "1";

    public override void Render(DrawingContext context)
    {
        if (Document is not { } doc) return;
        Draws++;
        if (UseSkia)
        {
            var c = (Foreground as ISolidColorBrush)?.Color ?? Colors.Black;
            context.Custom(new SkiaDrawOperation(doc, new Rect(0, 0, Bounds.Width, Bounds.Height), c));
            return;
        }
        double tw = Bounds.Width, th = Bounds.Height;
        double sx = tw / doc.Width, sy = th / doc.Height;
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
        var colour = (Foreground as ISolidColorBrush)?.Color ?? Colors.Black;
        using (context.PushClip(new Rect(0, 0, tw, th)))
        using (context.PushTransform(fit * Matrix.CreateScale(sx, sy)))
            Draw(context, doc.Root, colour);
    }

    private static void Draw(DrawingContext ctx, SvgNode n, Color current)
    {
        var pushed = new List<IDisposable>(3);
        if (!n.Transform.IsIdentity) pushed.Add(ctx.PushTransform(n.Transform));
        if (n.Clip is not null) pushed.Add(ctx.PushGeometryClip(n.Clip));
        if (n.Opacity < 1) pushed.Add(ctx.PushOpacity(n.Opacity));
        try
        {
            if (n.Shape is { } shape)
            {
                var bounds = shape.Bounds;
                var fill = MakeBrush(n.Fill, n.FillOpacity, current, bounds);
                IPen? pen = null;
                if (n.StrokeWidth > 0 && MakeBrush(n.Stroke, n.StrokeOpacity, current, bounds) is { } sb)
                {
                    var dash = n.Dashes is { Length: > 0 } d && d.All(x => x >= 0)
                        ? new DashStyle((d.Length % 2 == 1 ? d.Concat(d) : d).Select(x => x / n.StrokeWidth).ToArray(), n.DashOffset / n.StrokeWidth)
                        : null;
                    pen = new Pen(sb, n.StrokeWidth, dash, n.Cap, n.Join, n.MiterLimit);
                }
                if (fill is not null || pen is not null) ctx.DrawGeometry(fill, pen, shape);
            }
            foreach (var c in n.Children) Draw(ctx, c, current);
        }
        finally { for (var i = pushed.Count - 1; i >= 0; i--) pushed[i].Dispose(); }
    }

    private static IBrush? MakeBrush(Paint paint, double opacity, Color current, Rect bounds)
    {
        switch (paint)
        {
            case SolidPaint s: return new ImmutableSolidColorBrush(WithAlpha(s.Color, opacity));
            case CurrentColorPaint: return new ImmutableSolidColorBrush(WithAlpha(current, opacity));
            case GradientPaint { Def: var g }:
                if (g.Stops.Count == 0) return null;
                if (g.Stops.Count == 1) return new ImmutableSolidColorBrush(WithAlpha(g.Stops[0].Color, opacity));
                var stops = new GradientStops();
                foreach (var (o, c) in g.Stops) stops.Add(new GradientStop(c, o));
                var unit = g.UserSpace ? RelativeUnit.Absolute : RelativeUnit.Relative;
                // In absolute units Avalonia measures from the shape's bounds, so userSpaceOnUse coordinates move by them.
                double ox = 0, oy = 0;
                GradientBrush brush;
                if (g.Radial)
                {
                    var fx = double.IsNaN(g.Fx) ? g.Cx : g.Fx; var fy = double.IsNaN(g.Fy) ? g.Cy : g.Fy;
                    brush = new RadialGradientBrush
                    {
                        Center = new RelativePoint(g.Cx + ox, g.Cy + oy, unit),
                        GradientOrigin = new RelativePoint(fx + ox, fy + oy, unit),
                        RadiusX = new RelativeScalar(g.R, unit),
                        RadiusY = new RelativeScalar(g.R, unit),
                    };
                }
                else
                {
                    brush = new LinearGradientBrush
                    {
                        StartPoint = new RelativePoint(g.X1 + ox, g.Y1 + oy, unit),
                        EndPoint = new RelativePoint(g.X2 + ox, g.Y2 + oy, unit),
                    };
                }
                brush.GradientStops = stops;
                brush.SpreadMethod = g.Spread;
                brush.Opacity = opacity;
                brush.TransformOrigin = new RelativePoint(0, 0, RelativeUnit.Absolute);
                // User space: Avalonia measures absolute coordinates from the shape's bounds, so move back by them after the gradient transform.
                // Bounding box: scale to unit space, apply the gradient transform there, scale back.
                var t = g.UserSpace
                    ? g.Transform
                    : Matrix.CreateTranslation(-bounds.X, -bounds.Y) * Matrix.CreateScale(1 / Math.Max(bounds.Width, 1e-9), 1 / Math.Max(bounds.Height, 1e-9)) * g.Transform * Matrix.CreateScale(bounds.Width, bounds.Height) * Matrix.CreateTranslation(bounds.X, bounds.Y);
                if (!t.IsIdentity) brush.Transform = new MatrixTransform(t);
                return brush;
            default: return null;
        }
    }

    private static Color WithAlpha(Color c, double a) => Color.FromArgb((byte)Math.Round(c.A * a), c.R, c.G, c.B);
}

public sealed partial class SvgReader
{
    /// <summary>
    /// Old Illustrator files declare entities in an internal DTD subset (<c>&amp;ns_extend;</c> in <c>xmlns</c> values).
    /// Only plain-text entities, with no markup and no references of their own, are expanded here; the DTD is then
    /// dropped. A SYSTEM or PUBLIC entity, or one that refers to another, is not declared, so the file is refused
    /// as having an undeclared entity.
    /// </summary>
    private string ExpandSimpleEntities(string svg)
    {
        var m = DoctypeRx().Match(svg);
        if (!m.Success) return svg;
        var entities = new Dictionary<string, string>(StringComparer.Ordinal);
        foreach (Match e in EntityRx().Matches(m.Groups[1].Value))
        {
            if (entities.Count >= 32) throw new SvgRefused("more than 32 entities");
            entities[e.Groups[1].Value] = e.Groups[2].Success ? e.Groups[2].Value : e.Groups[3].Value;
        }
        var body = svg.Remove(m.Index, m.Length);
        foreach (var (name, value) in entities)
        {
            if (value.Length > 256) throw new SvgRefused("entity longer than 256 characters");
            body = body.Replace("&" + name + ";", value, StringComparison.Ordinal);
            if (body.Length > options.MaxBytes) throw new SvgRefused("entities expand the file past the size limit");
        }
        return body;
    }

    [GeneratedRegex(@"<!DOCTYPE[^\[>]*\[(.*?)\]\s*>", RegexOptions.Singleline)] private static partial Regex DoctypeRx();
    [GeneratedRegex(@"<!ENTITY\s+([\w.-]+)\s+(?:""([^""<&]*)""|'([^'<&]*)')\s*>")] private static partial Regex EntityRx();
}
