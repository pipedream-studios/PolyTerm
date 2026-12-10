using System.Globalization;
using System.Text;

namespace PolyTerm.App.Icons.Svg;

/// <summary>
/// Turns an SVG icon file into a small drawing tree (<see cref="SvgDocument"/>), or refuses it with a reason (issue #599; the
/// spec is the comment on #573). It reads a bounded subset of SVG: whatever is outside the subset throws
/// <see cref="SvgRefusedException"/> naming the file and the element or property, so a file is never drawn with parts missing.
/// The files are untrusted: every limit in <see cref="SvgLimits"/> is checked while reading, no address is opened,
/// nothing is run and no DTD is read. There is no Avalonia in here, so it is tested without a window.
/// </summary>
/// <remarks>
/// Masks, filters and <c>mix-blend-mode</c> (issue #601) are read in <c>SvgReader.Effects.cs</c>.
/// </remarks>
internal sealed partial class SvgReader
{
    private static readonly HashSet<string> s_ignored = ["defs", "title", "desc", "metadata", "style", "namedview", "script"];
    private static readonly HashSet<string> s_shapes = ["path", "rect", "circle", "ellipse", "line", "polyline", "polygon"];

    private readonly Dictionary<string, SvgElement> _ids = new(StringComparer.Ordinal);
    private readonly SvgStyleSheet _sheet = new();
    private readonly Dictionary<SvgElement, SvgPaint> _gradients = [];
    private readonly Dictionary<SvgElement, SvgPath?> _shapePaths = [];
    private readonly Dictionary<SvgElement, IReadOnlyList<SvgClipPart>> _clips = [];
    private SvgRect _viewBox;
    private int _elements;
    private int _useDepth;
    private int _pathOps;
    private int _filterNest;
    private int _maskedElements;
    private int _filteredElements;
    private bool _usesCurrentColor;
    private bool _setsOwnColor;
    private bool _followsThemeColor;
    private bool _hasFixedColour;

    private SvgReader()
    {
    }

    /// <summary>Reads the file. <paramref name="fileName"/> is only for messages.</summary>
    /// <exception cref="SvgRefusedException">The file can't be drawn: the message says why.</exception>
    public static SvgDocument Read(string fileName, byte[] bytes)
    {
        try
        {
            return new SvgReader().Read(bytes);
        }
        catch (SvgRefusedException ex) when (ex.FileName is null)
        {
            throw new SvgRefusedException(fileName, ex.Reason);
        }
    }

    public static SvgDocument Read(string fileName, string svg) => Read(fileName, Encoding.UTF8.GetBytes(svg));

    private SvgDocument Read(byte[] bytes)
    {
        var root = SvgXml.Read(bytes);
        if (root.Name != "svg" || !root.IsSvg) throw new SvgRefusedException("the root element isn't <svg> in the SVG namespace");

        Index(root);
        var (width, height, stretch) = ReadRootSize(root);
        var rootNode = BuildNode(root, new Style(), 0) ?? new SvgNode();
        return new SvgDocument
        {
            Root = rootNode,
            Width = width,
            Height = height,
            ViewBox = _viewBox,
            StretchToFit = stretch,
            Elements = _elements,
            UsesCurrentColor = _usesCurrentColor,
            SetsOwnColor = _setsOwnColor,
            FollowsThemeColor = _followsThemeColor,
            HasFixedColour = _hasFixedColour,
        };
    }

    /// <summary>Notes every id, and reads the style rules, before anything is drawn (a rule can come after what it styles).</summary>
    private void Index(SvgElement root)
    {
        var pending = new Stack<SvgElement>();
        pending.Push(root);
        while (pending.Count > 0)
        {
            var e = pending.Pop();
            if (e.Attribute("id") is { Length: > 0 } id) _ids.TryAdd(id, e);
            if (e.IsSvg && e.Name == "style") _sheet.Add(e.Text);
            foreach (var child in e.Children) pending.Push(child);
        }
    }

    // ---- the root ---------------------------------------------------------------------------------------

    private (double Width, double Height, bool Stretch) ReadRootSize(SvgElement root)
    {
        SvgRect? viewBox = null;
        if (root.Attribute("viewBox") is { } vb)
        {
            var n = SvgValues.Numbers(vb, "viewBox");
            if (n.Count != 4 || n[2] <= 0 || n[3] <= 0) throw new SvgRefusedException($"viewBox: \"{SvgValues.Shorten(vb)}\" isn't four numbers with a width and height above 0");
            viewBox = new SvgRect(n[0], n[1], n[2], n[3]);
        }

        var w = SvgValues.Length(root.Attribute("width"), "width", allowPercent: true);
        var h = SvgValues.Length(root.Attribute("height"), "height", allowPercent: true);
        if (viewBox is null && (w is null || h is null)) throw new SvgRefusedException("it has no viewBox and no width and height");
        _viewBox = viewBox ?? new SvgRect(0, 0, w!.Value, h!.Value);
        var width = w ?? (h is { } hh ? hh * _viewBox.Width / _viewBox.Height : _viewBox.Width);
        var height = h ?? (w is { } ww ? ww * _viewBox.Height / _viewBox.Width : _viewBox.Height);
        if (width <= 0 || height <= 0) throw new SvgRefusedException("its width or height is 0");

        var par = root.Attribute("preserveAspectRatio")?.Trim();
        if (par is not (null or "" or "xMidYMid" or "xMidYMid meet" or "none"))
            throw new SvgRefusedException($"preserveAspectRatio=\"{SvgValues.Shorten(par)}\" isn't supported (only the default and none are)");
        return (width, height, par == "none");
    }

    // ---- the walk ---------------------------------------------------------------------------------------

    /// <summary>The paint, stroke and text properties that are inherited, as they stand at one element.</summary>
    private sealed class Style
    {
        public SvgPaint Fill { get; set; } = new SvgSolidPaint(SvgColor.Black);

        public SvgPaint Stroke { get; set; } = SvgNonePaint.Instance;

        public double FillOpacity { get; set; } = 1;

        public double StrokeOpacity { get; set; } = 1;

        public double StrokeWidth { get; set; } = 1;

        public double MiterLimit { get; set; } = 4;

        public double DashOffset { get; set; }

        public bool EvenOdd { get; set; }

        public bool StrokeFirst { get; set; }

        public bool Crisp { get; set; }

        public SvgLineCap Cap { get; set; }

        public SvgLineJoin Join { get; set; }

        public double[]? Dashes { get; set; }

        /// <summary>What <c>currentColor</c> means, when <see cref="ColorSet"/>.</summary>
        public SvgColor Color { get; set; } = SvgColor.Black;

        /// <summary>The file sets <c>color</c> on this element or one above it.</summary>
        public bool ColorSet { get; set; }

        public bool Visible { get; set; } = true;

        public Style Clone() => (Style)MemberwiseClone();
    }

    /// <summary>The node for <paramref name="e"/> and everything in it, or null if it draws nothing at all (<c>display:none</c>, hidden).</summary>
    private SvgNode? BuildNode(SvgElement e, Style parent, int depth)
    {
        if (depth > SvgLimits.MaxDepth) throw new SvgRefusedException($"its elements are nested more than {SvgLimits.MaxDepth} deep");
        if (++_elements > SvgLimits.MaxElements) throw new SvgRefusedException($"it has more than {SvgLimits.MaxElements} elements");
        if (!e.IsSvg) throw new SvgRefusedException($"<{e.Name}> isn't an SVG element");
        var name = e.Name;
        var decl = Declarations(e);
        if (decl.GetValueOrDefault("display") == "none") return null;
        RefuseUnsupportedProperties(name, decl);

        var style = parent.Clone();
        ApplyDeclarations(style, decl);
        var node = new SvgNode();
        if (decl.GetValueOrDefault("transform") is { } transform) node.Transform = SvgValues.Transform(transform);
        if (decl.GetValueOrDefault("opacity") is { } opacity && opacity is not ("inherit" or ""))
            node.Opacity = SvgValues.Opacity(opacity, "opacity");
        if (decl.GetValueOrDefault("clip-path") is { } clip && clip != "none") node.Clip = ResolveClip(clip);
        if (decl.GetValueOrDefault("mix-blend-mode") is { } blend) node.BlendMode = ReadBlendMode(blend, $"mix-blend-mode on <{name}>");
        if (decl.GetValueOrDefault("mask") is { } mask && mask != "none") node.Mask = ReadMask(mask, name, depth);
        if (decl.GetValueOrDefault("filter") is { } filter && filter != "none") node.Filter = ReadFilterReference(filter, name);

        var filtered = node.Filter is not null;
        if (filtered && ++_filterNest > SvgLimits.MaxFilterNesting)
            throw new SvgRefusedException($"filtered elements are nested more than {SvgLimits.MaxFilterNesting} deep");
        try
        {
            switch (name)
            {
                case "svg" when depth == 0:
                case "g" or "a":
                    BuildChildren(e, style, node, depth + 1);
                    break;
                case "svg":
                    throw new SvgRefusedException("a nested <svg> isn't supported");
                case "switch":
                    // Illustrator wraps its content in a switch whose first child is a foreignObject for its own extensions.
                    // Draw the first child that needs no extension, and refuse a switch that tests anything else.
                    var pick = e.SvgChildren.FirstOrDefault(c => c.Name != "foreignObject" && c.Attribute("requiredExtensions") is null);
                    if (pick is null || e.Children.Any(c => c.Attribute("systemLanguage") is not null || c.Attribute("requiredFeatures") is not null))
                        throw new SvgRefusedException("<switch> isn't supported, except Illustrator's wrapper around its content");
                    if (BuildNode(pick, style, depth + 1) is { } picked) node.Children.Add(picked);
                    break;
                case "use":
                    ReadUse(e, style, node, depth);
                    break;
                default:
                    if (!s_shapes.Contains(name)) throw new SvgRefusedException($"<{name}> isn't supported");
                    if (!style.Visible) return null;
                    ReadShape(e, style, node);
                    break;
            }
        }
        finally
        {
            if (filtered) _filterNest--;
        }

        return node;
    }

    /// <summary>The children of a group (or a mask) as nodes. What is only used by reference is skipped.</summary>
    private void BuildChildren(SvgElement parent, Style style, SvgNode into, int depth)
    {
        foreach (var child in parent.Children)
        {
            if (!child.IsSvg || s_ignored.Contains(child.Name)) continue;
            if (child.Name is "linearGradient" or "radialGradient" or "clipPath" or "mask" or "filter") continue; // only used by reference
            if (BuildNode(child, style, depth) is { } built) into.Children.Add(built);
        }
    }

    private void ReadUse(SvgElement use, Style style, SvgNode node, int depth)
    {
        var href = use.Href;
        if (href is null || !href.StartsWith('#')) throw new SvgRefusedException("<use> of something outside the file isn't supported");
        if (!_ids.TryGetValue(href[1..], out var target)) throw new SvgRefusedException($"<use> of \"{SvgValues.Shorten(href)}\", which isn't in the file");
        if (!target.IsSvg || target.Name is "symbol" or "svg") throw new SvgRefusedException($"<use> of <{target.Name}> isn't supported");
        if (_useDepth >= SvgLimits.MaxUseDepth) throw new SvgRefusedException($"<use> inside <use> more than {SvgLimits.MaxUseDepth} deep");

        // As if the target were the only child of a group moved by the use's x and y (after the use's own transform).
        var x = SvgValues.Length(use.Attribute("x"), "use x") ?? 0;
        var y = SvgValues.Length(use.Attribute("y"), "use y") ?? 0;
        node.Transform = SvgMatrix.Translate(x, y) * node.Transform;
        _useDepth++;
        try
        {
            if (BuildNode(target, style, depth + 1) is { } built) node.Children.Add(built);
        }
        finally
        {
            _useDepth--;
        }
    }

    private static void RefuseUnsupportedProperties(string element, Dictionary<string, string> decl)
    {
        foreach (var property in new[] { "marker-start", "marker-mid", "marker-end" })
        {
            if (decl.TryGetValue(property, out var value) && value is not ("none" or "normal" or ""))
                throw new SvgRefusedException($"{property} on <{element}> isn't supported (markers)");
        }
    }

    // ---- style ------------------------------------------------------------------------------------------

    /// <summary>The element's properties: presentation attributes, then style rules by specificity, then the <c>style</c> attribute.</summary>
    private Dictionary<string, string> Declarations(SvgElement e)
    {
        if (e.Declared is { } done) return done;
        var d = new Dictionary<string, string>(StringComparer.Ordinal);
        foreach (var (key, value) in e.Attributes)
        {
            if (key is not ("style" or "class" or "id")) d[key] = value.Trim();
        }

        _sheet.ApplyTo(e, d);
        if (e.Attribute("style") is { } style)
        {
            if (style.Length > SvgLimits.MaxStyleAttributeChars)
                throw new SvgRefusedException($"a style attribute on <{e.Name}> is longer than {SvgLimits.MaxStyleAttributeChars} characters");
            foreach (var (key, value) in SvgStyleSheet.ParseDeclarations(style)) d[key] = value;
        }

        e.Declared = d;
        return d;
    }

    private void ApplyDeclarations(Style s, Dictionary<string, string> d)
    {
        // color first: currentColor in fill and stroke means the colour in force at the element.
        if (d.TryGetValue("color", out var color) && color is not ("inherit" or "" or "currentColor"))
        {
            s.Color = SvgValues.ParseColor(color) ?? throw new SvgRefusedException($"color: \"{SvgValues.Shorten(color)}\" isn't a colour");
            s.ColorSet = true;
            _setsOwnColor = true;
        }

        foreach (var (key, value) in d)
        {
            if (value is "inherit" or "") continue;
            switch (key)
            {
                case "fill": s.Fill = ParsePaint(value, "fill"); break;
                case "stroke": s.Stroke = ParsePaint(value, "stroke"); break;
                case "fill-opacity": s.FillOpacity = SvgValues.Opacity(value, key); break;
                case "stroke-opacity": s.StrokeOpacity = SvgValues.Opacity(value, key); break;
                case "stroke-width": s.StrokeWidth = SvgValues.Length(value, key) ?? throw new SvgRefusedException("stroke-width: percentage lengths aren't supported"); break;
                case "stroke-miterlimit": s.MiterLimit = Math.Max(1, SvgValues.Number(value, key)); break;
                case "stroke-linecap": s.Cap = value switch { "round" => SvgLineCap.Round, "square" => SvgLineCap.Square, _ => SvgLineCap.Butt }; break;
                case "stroke-linejoin": s.Join = value switch { "round" => SvgLineJoin.Round, "bevel" => SvgLineJoin.Bevel, _ => SvgLineJoin.Miter }; break;
                case "fill-rule": s.EvenOdd = value == "evenodd"; break;
                case "stroke-dasharray": s.Dashes = Dashes(value); break;
                case "stroke-dashoffset": s.DashOffset = SvgValues.Length(value, key) ?? 0; break;
                case "visibility": s.Visible = value == "visible"; break;
                case "shape-rendering": s.Crisp = value is "crispEdges" or "optimizeSpeed"; break;
                case "paint-order": s.StrokeFirst = StrokeBeforeFill(value); break;
            }
        }
    }

    /// <summary>Dashes as an even-length list, or null for a solid line (none, empty, all zero, or a negative value, which SVG says to ignore).</summary>
    private static double[]? Dashes(string value)
    {
        if (value == "none") return null;
        var list = SvgValues.Lengths(value, "stroke-dasharray");
        if (list.Count == 0 || list.Any(x => x < 0) || list.All(x => x == 0)) return null;
        return list.Count % 2 == 1 ? [.. list, .. list] : [.. list];
    }

    /// <summary>Keywords left out of <c>paint-order</c> follow in the default order (fill, stroke, markers).</summary>
    private static bool StrokeBeforeFill(string value)
    {
        if (value == "normal") return false;
        var order = value.Split(' ', StringSplitOptions.RemoveEmptyEntries).ToList();
        foreach (var keyword in new[] { "fill", "stroke", "markers" })
        {
            if (!order.Contains(keyword)) order.Add(keyword);
        }

        return order.IndexOf("stroke") < order.IndexOf("fill");
    }

    private SvgPaint ParsePaint(string value, string what)
    {
        value = SvgValues.VarFallback(value).Trim();
        if (value == "none") return SvgNonePaint.Instance;
        if (value.Equals("currentColor", StringComparison.OrdinalIgnoreCase)) return SvgCurrentColorPaint.Instance;
        if (value.StartsWith("url(", StringComparison.Ordinal))
        {
            var id = SvgValues.UrlId(value) ?? throw new SvgRefusedException($"{what}: \"{SvgValues.Shorten(value)}\" isn't a reference to something in the file");
            if (!_ids.TryGetValue(id, out var target)) throw new SvgRefusedException($"{what}: \"{SvgValues.Shorten(value)}\" isn't in the file");
            if (!target.IsSvg || target.Name is not ("linearGradient" or "radialGradient"))
                throw new SvgRefusedException($"{what}: <{target.Name}> as a paint isn't supported (only gradients are)");
            return ReadGradient(target);
        }

        return SvgValues.ParseColor(value) is { } c
            ? new SvgSolidPaint(c)
            : throw new SvgRefusedException($"{what}: \"{SvgValues.Shorten(value)}\" isn't a colour that is supported");
    }

    // ---- shapes -----------------------------------------------------------------------------------------

    private void ReadShape(SvgElement e, Style style, SvgNode node)
    {
        node.Shape = ShapePath(e);
        if (node.Shape is { } shape) Charge(shape.Ops.Length);
        node.EvenOdd = style.EvenOdd;
        node.StrokeFirst = style.StrokeFirst;
        node.CrispEdges = style.Crisp;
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
        if (style.Fill is SvgCurrentColorPaint || style.Stroke is SvgCurrentColorPaint) _usesCurrentColor = true;
        if (node.Fill is SvgCurrentColorPaint || node.Stroke is SvgCurrentColorPaint) _followsThemeColor = true;
        if (node.Fill is not (SvgCurrentColorPaint or SvgNonePaint) || node.Stroke is not (SvgCurrentColorPaint or SvgNonePaint))
            _hasFixedColour = true;
    }

    /// <summary>A colour the file chose wins over the theme's: <c>currentColor</c> where the file sets <c>color</c> is that colour.</summary>
    private static SvgPaint Resolve(SvgPaint paint, Style style) =>
        paint is SvgCurrentColorPaint && style.ColorSet ? new SvgSolidPaint(style.Color) : paint;

    private void Charge(int ops)
    {
        _pathOps += ops;
        if (_pathOps > SvgLimits.MaxDrawnPathOps)
            throw new SvgRefusedException($"it draws more than {SvgLimits.MaxDrawnPathOps} path operations (counting repeats from <use>)");
    }

    private SvgPath? ShapePath(SvgElement e)
    {
        if (_shapePaths.TryGetValue(e, out var known)) return known;
        var path = e.Name switch
        {
            "path" => SvgPathParser.Parse(e.Attribute("d") ?? ""),
            "line" => Line(e),
            "polyline" => Poly(e, close: false),
            "polygon" => Poly(e, close: true),
            "circle" => Ellipse(Len(e, "cx"), Len(e, "cy"), Len(e, "r"), Len(e, "r")),
            "ellipse" => Ellipse(Len(e, "cx"), Len(e, "cy"), Len(e, "rx"), Len(e, "ry")),
            _ => Rect(e),
        };
        _shapePaths[e] = path;
        return path;
    }

    private static double Len(SvgElement e, string name) => SvgValues.Length(e.Attribute(name), $"<{e.Name}> {name}") ?? 0;

    private static SvgPath? Line(SvgElement e)
    {
        var b = new SvgPathBuilder();
        b.Move(Len(e, "x1"), Len(e, "y1"));
        b.Line(Len(e, "x2"), Len(e, "y2"));
        return b.Build();
    }

    private static SvgPath? Poly(SvgElement e, bool close)
    {
        var points = e.Attribute("points") ?? "";
        if (points.Length > SvgLimits.MaxPathChars) throw new SvgRefusedException($"the points of <{e.Name}> are longer than {SvgLimits.MaxPathChars} characters");
        var n = SvgValues.Numbers(points, $"<{e.Name}> points");
        if (n.Count % 2 != 0) n.RemoveAt(n.Count - 1); // SVG ignores a last number with no partner
        if (n.Count < 4) return null;
        var b = new SvgPathBuilder();
        b.Move(n[0], n[1]);
        for (var i = 2; i < n.Count; i += 2) b.Line(n[i], n[i + 1]);
        if (close) b.Close();
        return b.Build();
    }

    private static SvgPath? Ellipse(double cx, double cy, double rx, double ry)
    {
        if (rx <= 0 || ry <= 0) return null;
        // As the SVG spec says: from the right-most point, clockwise, so dashes begin where a browser starts them.
        var b = new SvgPathBuilder();
        b.Move(cx + rx, cy);
        b.Arc(rx, ry, 0, true, true, cx - rx, cy);
        b.Arc(rx, ry, 0, true, true, cx + rx, cy);
        b.Close();
        return b.Build();
    }

    private static SvgPath? Rect(SvgElement e)
    {
        double x = Len(e, "x"), y = Len(e, "y"), w = Len(e, "width"), h = Len(e, "height");
        if (w <= 0 || h <= 0) return null;
        // A corner radius that is missing takes the other's value.
        double? rxAttr = e.Attribute("rx") is not null ? Len(e, "rx") : null;
        double? ryAttr = e.Attribute("ry") is not null ? Len(e, "ry") : null;
        var rx = Math.Min(Math.Max(rxAttr ?? ryAttr ?? 0, 0), w / 2);
        var ry = Math.Min(Math.Max(ryAttr ?? rxAttr ?? 0, 0), h / 2);
        var b = new SvgPathBuilder();
        if (rx <= 0 || ry <= 0)
        {
            b.Move(x, y);
            b.Line(x + w, y);
            b.Line(x + w, y + h);
            b.Line(x, y + h);
            b.Close();
            return b.Build();
        }

        b.Move(x + rx, y);
        b.Line(x + w - rx, y);
        b.Arc(rx, ry, 0, false, true, x + w, y + ry);
        b.Line(x + w, y + h - ry);
        b.Arc(rx, ry, 0, false, true, x + w - rx, y + h);
        b.Line(x + rx, y + h);
        b.Arc(rx, ry, 0, false, true, x, y + h - ry);
        b.Line(x, y + ry);
        b.Arc(rx, ry, 0, false, true, x + rx, y);
        b.Close();
        return b.Build();
    }

    // ---- clip paths -------------------------------------------------------------------------------------

    private IReadOnlyList<SvgClipPart> ResolveClip(string value)
    {
        var id = SvgValues.UrlId(value) ?? throw new SvgRefusedException($"clip-path: \"{SvgValues.Shorten(value)}\" isn't a reference to something in the file");
        if (!_ids.TryGetValue(id, out var clipPath) || !clipPath.IsSvg || clipPath.Name != "clipPath")
            throw new SvgRefusedException($"clip-path: \"{SvgValues.Shorten(value)}\" isn't a <clipPath> in the file");
        if (!_clips.TryGetValue(clipPath, out var parts))
        {
            parts = ReadClipPath(clipPath);
            _clips[clipPath] = parts;
        }

        Charge(parts.Sum(p => p.Path.Ops.Length));
        return parts;
    }

    private List<SvgClipPart> ReadClipPath(SvgElement clipPath)
    {
        if (clipPath.Attribute("clipPathUnits") == "objectBoundingBox") throw new SvgRefusedException("clipPathUnits=\"objectBoundingBox\" isn't supported");
        if (clipPath.Attribute("clip-path") is not null) throw new SvgRefusedException("a <clipPath> with a clip-path of its own isn't supported");
        var parts = new List<SvgClipPart>();
        foreach (var child in clipPath.SvgChildren)
        {
            if (++_elements > SvgLimits.MaxElements) throw new SvgRefusedException($"it has more than {SvgLimits.MaxElements} elements");
            var shape = child;
            var decl = Declarations(child);
            if (decl.GetValueOrDefault("display") == "none") continue;
            var transform = SvgValues.Transform(decl.GetValueOrDefault("transform") ?? "");
            if (child.Name == "use")
            {
                // A use in a clipPath may name a shape (not a group): it clips by that shape, moved by x, y and the use's transform.
                var href = child.Href;
                if (href is null || !href.StartsWith('#') || !_ids.TryGetValue(href[1..], out var target) || !target.IsSvg || !s_shapes.Contains(target.Name))
                    throw new SvgRefusedException("a <use> in a <clipPath> of something that isn't a shape isn't supported");
                shape = target;
                var targetDecl = Declarations(target);
                var move = SvgMatrix.Translate(SvgValues.Length(child.Attribute("x"), "use x") ?? 0, SvgValues.Length(child.Attribute("y"), "use y") ?? 0);
                transform = SvgValues.Transform(targetDecl.GetValueOrDefault("transform") ?? "") * move * transform;
                if (!decl.ContainsKey("clip-rule") || targetDecl.ContainsKey("clip-rule")) decl = targetDecl;
            }
            else if (!s_shapes.Contains(child.Name))
            {
                throw new SvgRefusedException($"<{child.Name}> in a <clipPath> isn't supported");
            }

            if (ShapePath(shape) is { } path) parts.Add(new SvgClipPart(path, decl.GetValueOrDefault("clip-rule") == "evenodd", transform));
        }

        return parts;
    }

    // ---- gradients --------------------------------------------------------------------------------------

    private SvgPaint ReadGradient(SvgElement g)
    {
        if (_gradients.TryGetValue(g, out var known)) return known;

        // Attributes and stops come from the first gradient in the href chain that has them.
        var chain = new List<SvgElement>();
        for (var current = g; current is not null;)
        {
            if (chain.Count >= SvgLimits.MaxGradientChain) throw new SvgRefusedException($"a gradient refers to others more than {SvgLimits.MaxGradientChain} deep");
            chain.Add(current);
            var href = current.Href;
            if (href is null) break;
            if (!href.StartsWith('#') || !_ids.TryGetValue(href[1..], out var next) || !next.IsSvg
                || next.Name is not ("linearGradient" or "radialGradient") || chain.Contains(next))
                throw new SvgRefusedException($"a gradient's href \"{SvgValues.Shorten(href)}\" isn't another gradient in the file");
            current = next;
        }

        string? Attr(string name) => chain.Select(c => c.Attribute(name)).FirstOrDefault(v => v is not null);

        var radial = g.Name == "radialGradient";
        var userSpace = Attr("gradientUnits") == "userSpaceOnUse";
        double Coord(string name, double fallback) => Attr(name) is { } v ? GradientCoord(v, userSpace, name) : fallback;
        // In user space a missing value would be a share of the viewport, which isn't guessed: the file is refused.
        double Required(string name) => Attr(name) is { } v ? GradientCoord(v, true, name) : throw new SvgRefusedException($"a userSpaceOnUse gradient without {name} isn't supported");

        double x1 = 0, y1 = 0, x2 = 1, y2 = 0, cx = .5, cy = .5, r = .5;
        double? fx = null, fy = null;
        if (radial)
        {
            if (userSpace)
            {
                cx = Required("cx");
                cy = Required("cy");
                r = Required("r");
            }
            else
            {
                cx = Coord("cx", .5);
                cy = Coord("cy", .5);
                r = Coord("r", .5);
            }

            if (Attr("fx") is not null) fx = Coord("fx", 0);
            if (Attr("fy") is not null) fy = Coord("fy", 0);
            if (Attr("fr") is { } fr && GradientCoord(fr, userSpace, "fr") > 0) throw new SvgRefusedException("a gradient with fr isn't supported");
        }
        else
        {
            x1 = Coord("x1", 0);
            y1 = Coord("y1", 0);
            x2 = userSpace ? Required("x2") : Coord("x2", 1);
            y2 = Coord("y2", 0);
        }

        var stops = ReadStops(chain.FirstOrDefault(c => c.SvgChildren.Any(s => s.Name == "stop")) ?? g);
        SvgPaint paint = stops.Count switch
        {
            0 => SvgNonePaint.Instance,
            1 => new SvgSolidPaint(stops[0].Color),
            _ => new SvgGradientPaint(new SvgGradient
            {
                Radial = radial,
                UserSpace = userSpace,
                X1 = x1,
                Y1 = y1,
                X2 = x2,
                Y2 = y2,
                Cx = cx,
                Cy = cy,
                R = r,
                Fx = fx,
                Fy = fy,
                Transform = Attr("gradientTransform") is { } t ? SvgValues.Transform(t) : SvgMatrix.Identity,
                Spread = Attr("spreadMethod") switch { "reflect" => SvgSpread.Reflect, "repeat" => SvgSpread.Repeat, _ => SvgSpread.Pad },
                Stops = stops,
            }),
        };
        _gradients[g] = paint;
        return paint;
    }

    private List<SvgGradientStop> ReadStops(SvgElement owner)
    {
        var stops = new List<SvgGradientStop>();
        double last = 0;
        foreach (var stop in owner.SvgChildren.Where(s => s.Name == "stop"))
        {
            var d = Declarations(stop);
            var o = d.GetValueOrDefault("offset") ?? "0";
            var offset = o.EndsWith('%') ? SvgValues.Number(o[..^1], "stop offset") / 100 : SvgValues.Number(o, "stop offset");
            offset = Math.Clamp(offset, last, 1);
            last = offset;
            var colour = SvgValues.VarFallback(d.GetValueOrDefault("stop-color") ?? "black");
            if (colour.Equals("currentColor", StringComparison.OrdinalIgnoreCase)) throw new SvgRefusedException("stop-color: currentColor isn't supported");
            var c = SvgValues.ParseColor(colour) ?? throw new SvgRefusedException($"stop-color: \"{SvgValues.Shorten(colour)}\" isn't a colour that is supported");
            var opacity = d.TryGetValue("stop-opacity", out var so) ? SvgValues.Opacity(so, "stop-opacity") : 1;
            stops.Add(new SvgGradientStop(offset, c.WithOpacity(opacity)));
        }

        return stops;
    }

    private static double GradientCoord(string value, bool userSpace, string what)
    {
        var v = value.Trim();
        if (v.EndsWith('%'))
        {
            if (userSpace) throw new SvgRefusedException($"gradient {what}: a percentage in a userSpaceOnUse gradient isn't supported");
            return SvgValues.Number(v[..^1], $"gradient {what}") / 100;
        }

        return SvgValues.Length(v, $"gradient {what}") ?? 0;
    }
}
