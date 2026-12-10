namespace PolyTerm.App.Icons.Svg;

// Masks, filters and blend modes (issue #601). The spec is the comment on #573; the numbers behind the limits are in the
// comments on #571. Whatever isn't supported is refused with the file's name and the element or property, as in the rest
// of the reader, and every limit is checked here, so a hostile file is refused before anything is drawn.
internal sealed partial class SvgReader
{
    private static readonly HashSet<string> s_unsupportedInputs = ["BackgroundImage", "BackgroundAlpha", "FillPaint", "StrokePaint"];

    private readonly HashSet<SvgElement> _resolvingMasks = [];
    private readonly Dictionary<SvgElement, SvgFilter> _filters = [];

    // ---- blend modes ------------------------------------------------------------------------------------

    private static SvgBlendMode ReadBlendMode(string value, string what)
    {
        var mode = value.Trim().ToLowerInvariant() switch
        {
            "normal" or "" or "inherit" => SvgBlendMode.Normal,
            "multiply" => SvgBlendMode.Multiply,
            "screen" => SvgBlendMode.Screen,
            "darken" => SvgBlendMode.Darken,
            "lighten" => SvgBlendMode.Lighten,
            "overlay" => SvgBlendMode.Overlay,
            "color-dodge" => SvgBlendMode.ColorDodge,
            "color-burn" => SvgBlendMode.ColorBurn,
            "hard-light" => SvgBlendMode.HardLight,
            "soft-light" => SvgBlendMode.SoftLight,
            "difference" => SvgBlendMode.Difference,
            "exclusion" => SvgBlendMode.Exclusion,
            "hue" => SvgBlendMode.Hue,
            "saturation" => SvgBlendMode.Saturation,
            "color" => SvgBlendMode.Color,
            "luminosity" => SvgBlendMode.Luminosity,
            _ => (SvgBlendMode?)null,
        };
        return mode ?? throw new SvgRefusedException($"{what}: \"{SvgValues.Shorten(value)}\" isn't a blend mode that is supported");
    }

    // ---- masks ------------------------------------------------------------------------------------------

    private SvgMask ReadMask(string value, string element, int depth)
    {
        var what = $"mask on <{element}>";
        var id = SvgValues.UrlId(value) ?? throw new SvgRefusedException($"{what}: \"{SvgValues.Shorten(value)}\" isn't a reference to something in the file");
        if (!_ids.TryGetValue(id, out var mask) || !mask.IsSvg || mask.Name != "mask")
            throw new SvgRefusedException($"{what}: \"{SvgValues.Shorten(value)}\" isn't a <mask> in the file");
        if (++_maskedElements > SvgLimits.MaxMaskedElements)
            throw new SvgRefusedException($"more than {SvgLimits.MaxMaskedElements} elements have a mask (counting repeats from <use>)");
        if (!_resolvingMasks.Add(mask)) throw new SvgRefusedException($"{what}: the <mask> \"{SvgValues.Shorten(id)}\" uses itself");
        try
        {
            var decl = Declarations(mask);
            var userSpace = mask.Attribute("maskUnits")?.Trim() == "userSpaceOnUse";
            var (x, y, w, h) = ReadRegion(mask, userSpace, "<mask>");

            // The mask's shapes inherit from the mask element, not from the element it masks.
            var style = new Style();
            ApplyDeclarations(style, decl);
            var root = new SvgNode();
            BuildChildren(mask, style, root, depth + 1);
            return new SvgMask
            {
                UserSpace = userSpace,
                ContentBoundingBox = mask.Attribute("maskContentUnits")?.Trim() == "objectBoundingBox",
                Luminance = decl.GetValueOrDefault("mask-type")?.Trim() != "alpha",
                X = x,
                Y = y,
                Width = w,
                Height = h,
                Root = root,
            };
        }
        finally
        {
            _resolvingMasks.Remove(mask);
        }
    }

    /// <summary>
    /// The <c>x</c>, <c>y</c>, <c>width</c> and <c>height</c> of a mask or filter: lengths in user space, or fractions of the
    /// bounding box (<c>0.1</c> or <c>10%</c>). Null for any the file leaves out.
    /// </summary>
    private static (double? X, double? Y, double? Width, double? Height) ReadRegion(SvgElement e, bool userSpace, string what)
    {
        double? Coordinate(string name)
        {
            var value = e.Attribute(name);
            if (userSpace) return SvgValues.Length(value, $"{what} {name}");
            if (string.IsNullOrWhiteSpace(value)) return null;
            var s = value.Trim();
            return s.EndsWith('%') ? SvgValues.Number(s[..^1], $"{what} {name}") / 100 : SvgValues.Number(s, $"{what} {name}");
        }

        return (Coordinate("x"), Coordinate("y"), Coordinate("width"), Coordinate("height"));
    }

    // ---- filters ----------------------------------------------------------------------------------------

    private SvgFilter ReadFilterReference(string value, string element)
    {
        var what = $"filter on <{element}>";
        var v = value.Trim();
        var id = SvgValues.UrlId(v);
        if (id is null)
        {
            throw new SvgRefusedException(v.Contains('(', StringComparison.Ordinal) && !v.StartsWith("url(", StringComparison.Ordinal)
                ? $"{what}: \"{SvgValues.Shorten(v)}\" is a filter function, which isn't supported (only a reference to a <filter> in the file is)"
                : $"{what}: \"{SvgValues.Shorten(v)}\" isn't a reference to something in the file");
        }

        if (!_ids.TryGetValue(id, out var filter) || !filter.IsSvg || filter.Name != "filter")
            throw new SvgRefusedException($"{what}: \"{SvgValues.Shorten(v)}\" isn't a <filter> in the file");
        if (++_filteredElements > SvgLimits.MaxFilteredElements)
            throw new SvgRefusedException($"more than {SvgLimits.MaxFilteredElements} elements have a filter (counting repeats from <use>)");

        if (!_filters.TryGetValue(filter, out var read))
        {
            read = ReadFilter(filter);
            _filters[filter] = read;
        }

        // A filter that is used again counts again, as a shape that <use> repeats does.
        _elements += read.ElementCount;
        if (_elements > SvgLimits.MaxElements) throw new SvgRefusedException($"it has more than {SvgLimits.MaxElements} elements");
        return read;
    }

    private SvgFilter ReadFilter(SvgElement filter)
    {
        if (filter.Href is not null) throw new SvgRefusedException("a <filter> with an href isn't supported");
        if (filter.Attribute("primitiveUnits")?.Trim() == "objectBoundingBox") throw new SvgRefusedException("primitiveUnits=\"objectBoundingBox\" isn't supported");

        var decl = Declarations(filter);
        var userSpace = filter.Attribute("filterUnits")?.Trim() == "userSpaceOnUse";
        var (x, y, w, h) = ReadRegion(filter, userSpace, "<filter>");
        var linearDefault = decl.GetValueOrDefault("color-interpolation-filters")?.Trim() != "sRGB";
        var drawingSize = Math.Max(_viewBox.Width, _viewBox.Height);

        var primitives = new List<SvgFilterPrimitive>();
        var names = new HashSet<string>(StringComparer.Ordinal);
        var costs = new Dictionary<string, double>(StringComparer.Ordinal);
        double previousCost = 1; // the element's own drawing
        var margin = 0.0;
        var elements = 0;
        foreach (var child in filter.Children)
        {
            if (!child.IsSvg || child.Name is "title" or "desc" or "metadata") continue;
            var kind = child.Name;
            if (!kind.StartsWith("fe", StringComparison.Ordinal)) throw new SvgRefusedException($"<{kind}> in a <filter> isn't supported");
            if (primitives.Count >= SvgLimits.MaxFilterPrimitives)
                throw new SvgRefusedException($"a <filter> has more than {SvgLimits.MaxFilterPrimitives} primitives");
            elements++;

            var d = Declarations(child);
            var inputs = new List<string?>();

            double Number(string name, double fallback) =>
                d.TryGetValue(name, out var v) && v.Length > 0 ? SvgValues.Number(v, $"<{kind}> {name}") : fallback;

            string? Input(string? raw)
            {
                if (string.IsNullOrWhiteSpace(raw)) return null;
                var name = raw.Trim();
                if (name is SvgFilterInputs.SourceGraphic or SvgFilterInputs.SourceAlpha) return name;
                if (s_unsupportedInputs.Contains(name)) throw new SvgRefusedException($"<{kind}>: the input \"{name}\" isn't supported");
                if (!names.Contains(name)) throw new SvgRefusedException($"<{kind}>: its input \"{SvgValues.Shorten(name)}\" isn't the result of an earlier primitive");
                return name;
            }

            var input = Input(d.GetValueOrDefault("in"));
            inputs.Add(input);
            string? input2 = null;
            SvgFilterPrimitive primitive;
            switch (kind)
            {
                case "feFlood":
                    primitive = new SvgFeFlood(FloodColor(d, kind));
                    break;
                case "feOffset":
                    primitive = new SvgFeOffset(Number("dx", 0), Number("dy", 0));
                    margin += Math.Abs(Number("dx", 0)) + Math.Abs(Number("dy", 0));
                    break;
                case "feGaussianBlur":
                {
                    var (sx, sy) = StdDeviation(d, kind, 0, drawingSize);
                    primitive = new SvgFeGaussianBlur(sx, sy);
                    margin += 3 * Math.Max(sx, sy);
                    break;
                }

                case "feDropShadow":
                {
                    // Unlike the others, a drop shadow has defaults: 2 for the offset and the blur.
                    var (sx, sy) = StdDeviation(d, kind, 2, drawingSize);
                    primitive = new SvgFeDropShadow(Number("dx", 2), Number("dy", 2), sx, sy, FloodColor(d, kind));
                    margin += 3 * Math.Max(sx, sy) + Math.Abs(Number("dx", 2)) + Math.Abs(Number("dy", 2));
                    break;
                }

                case "feColorMatrix":
                    primitive = new SvgFeColorMatrix(ColorMatrix(d));
                    break;
                case "feBlend":
                    input2 = Input(d.GetValueOrDefault("in2"));
                    primitive = new SvgFeBlend(ReadBlendMode(d.GetValueOrDefault("mode") ?? "normal", "<feBlend> mode"), input2);
                    break;
                case "feComposite":
                    input2 = Input(d.GetValueOrDefault("in2"));
                    primitive = new SvgFeComposite(
                        (d.GetValueOrDefault("operator") ?? "over").Trim() switch
                        {
                            "over" => SvgCompositeOperator.Over,
                            "in" => SvgCompositeOperator.In,
                            "out" => SvgCompositeOperator.Out,
                            "atop" => SvgCompositeOperator.Atop,
                            "xor" => SvgCompositeOperator.Xor,
                            "arithmetic" => SvgCompositeOperator.Arithmetic,
                            var other => throw new SvgRefusedException($"<feComposite> operator \"{SvgValues.Shorten(other)}\" isn't supported"),
                        },
                        input2,
                        Number("k1", 0),
                        Number("k2", 0),
                        Number("k3", 0),
                        Number("k4", 0));
                    break;
                case "feMerge":
                    inputs.Clear();
                    foreach (var node in child.Children)
                    {
                        if (!node.IsSvg || node.Name is "title" or "desc") continue;
                        if (node.Name != "feMergeNode") throw new SvgRefusedException($"<{node.Name}> in an <feMerge> isn't supported");
                        if (inputs.Count >= SvgLimits.MaxMergeInputs) throw new SvgRefusedException($"an <feMerge> has more than {SvgLimits.MaxMergeInputs} inputs");
                        inputs.Add(Input(node.Attribute("in")));
                        elements++;
                    }

                    primitive = new SvgFeMerge(inputs.ToArray());
                    break;
                case "feMorphology":
                {
                    var (rx, ry) = MorphologyRadius(d);
                    primitive = new SvgFeMorphology(
                        (d.GetValueOrDefault("operator") ?? "erode").Trim() switch
                        {
                            "erode" => false,
                            "dilate" => true,
                            var other => throw new SvgRefusedException($"<feMorphology> operator \"{SvgValues.Shorten(other)}\" isn't supported"),
                        },
                        rx,
                        ry);
                    margin += Math.Max(rx, ry);
                    break;
                }

                default:
                    throw new SvgRefusedException($"<{kind}> in a <filter> isn't supported");
            }

            primitive = primitive with
            {
                In = kind == "feMerge" ? null : input,
                Result = string.IsNullOrWhiteSpace(d.GetValueOrDefault("result")) ? null : d["result"].Trim(),
                LinearRgb = d.TryGetValue("color-interpolation-filters", out var cif) ? cif.Trim() != "sRGB" : linearDefault,
                X = SvgValues.Length(d.GetValueOrDefault("x"), $"<{kind}> x"),
                Y = SvgValues.Length(d.GetValueOrDefault("y"), $"<{kind}> y"),
                Width = SvgValues.Length(d.GetValueOrDefault("width"), $"<{kind}> width"),
                Height = SvgValues.Length(d.GetValueOrDefault("height"), $"<{kind}> height"),
            };

            // The size of the graph if it were walked as a tree: each use of an input counts that input's whole tree again.
            double CostOf(string? name) => name switch
            {
                null => previousCost,
                SvgFilterInputs.SourceGraphic => 1,
                SvgFilterInputs.SourceAlpha => 2,
                _ => costs[name],
            };
            var cost = 1 + kind switch
            {
                "feFlood" => 0,
                "feMerge" => inputs.Sum(CostOf),
                "feBlend" or "feComposite" => CostOf(input) + CostOf(input2),
                _ => CostOf(input),
            };
            previousCost = Math.Min(cost, 1e9);
            if (primitive.Result is { } result)
            {
                costs[result] = previousCost;
                names.Add(result);
            }

            primitives.Add(primitive);
        }

        if (primitives.Count == 0) throw new SvgRefusedException("a <filter> has no primitives");
        if (previousCost > SvgLimits.MaxFilterGraph)
            throw new SvgRefusedException($"a <filter>'s graph is larger than {SvgLimits.MaxFilterGraph} (a result that two primitives use counts twice)");

        return new SvgFilter
        {
            UserSpace = userSpace,
            X = x,
            Y = y,
            Width = w,
            Height = h,
            Margin = margin,
            ElementCount = elements,
            Primitives = primitives,
        };
    }

    private static SvgColor FloodColor(Dictionary<string, string> d, string kind)
    {
        var value = SvgValues.VarFallback(d.GetValueOrDefault("flood-color") ?? "black").Trim();
        if (value.Equals("currentColor", StringComparison.OrdinalIgnoreCase)) throw new SvgRefusedException($"<{kind}> flood-color: currentColor isn't supported");
        var color = SvgValues.ParseColor(value) ?? throw new SvgRefusedException($"<{kind}> flood-color: \"{SvgValues.Shorten(value)}\" isn't a colour that is supported");
        var opacity = d.TryGetValue("flood-opacity", out var o) && o.Length > 0 ? SvgValues.Opacity(o, $"<{kind}> flood-opacity") : 1;
        return color.WithOpacity(opacity);
    }

    /// <summary><c>stdDeviation</c>: one number or two, none negative, and not wider than the limits say.</summary>
    private static (double X, double Y) StdDeviation(Dictionary<string, string> d, string kind, double fallback, double drawingSize)
    {
        if (!d.TryGetValue("stdDeviation", out var value) || value.Length == 0) return (fallback, fallback);
        var n = SvgValues.Numbers(value, $"<{kind}> stdDeviation");
        if (n.Count is < 1 or > 2 || n.Any(v => v < 0))
            throw new SvgRefusedException($"<{kind}> stdDeviation: \"{SvgValues.Shorten(value)}\" isn't one or two numbers that are 0 or more");
        if (n.Any(v => v > SvgLimits.MaxBlur))
            throw new SvgRefusedException($"<{kind}> stdDeviation is over {SvgLimits.MaxBlur}");
        if (n.Any(v => v > SvgLimits.MaxBlurPerDrawing * drawingSize))
            throw new SvgRefusedException($"<{kind}> stdDeviation is larger than the drawing");
        return (n[0], n.Count > 1 ? n[1] : n[0]);
    }

    private static (double X, double Y) MorphologyRadius(Dictionary<string, string> d)
    {
        if (!d.TryGetValue("radius", out var value) || value.Length == 0) return (0, 0);
        var n = SvgValues.Numbers(value, "<feMorphology> radius");
        if (n.Count is < 1 or > 2) throw new SvgRefusedException($"<feMorphology> radius: \"{SvgValues.Shorten(value)}\" isn't one or two numbers");
        if (n.Any(v => v > SvgLimits.MaxMorphologyRadius))
            throw new SvgRefusedException($"<feMorphology> radius is over {SvgLimits.MaxMorphologyRadius}");
        double rx = Math.Max(0, n[0]), ry = Math.Max(0, n.Count > 1 ? n[1] : n[0]);

        // A radius of 0 or less on both axes turns the primitive off. On one axis, browsers use 1 (the spec doesn't say).
        if (rx > 0 && ry == 0) ry = 1;
        if (ry > 0 && rx == 0) rx = 1;
        return (rx, ry);
    }

    private static readonly float[] s_identityMatrix = [1, 0, 0, 0, 0, 0, 1, 0, 0, 0, 0, 0, 1, 0, 0, 0, 0, 0, 1, 0];

    /// <summary>The 20 numbers of an <c>feColorMatrix</c> in whichever <c>type</c> it is written.</summary>
    private static float[] ColorMatrix(Dictionary<string, string> d)
    {
        var type = (d.GetValueOrDefault("type") ?? "matrix").Trim();
        var values = d.TryGetValue("values", out var text) && text.Length > 0 ? SvgValues.Numbers(text, "<feColorMatrix> values") : [];
        switch (type)
        {
            case "matrix":
                if (values.Count == 0) return s_identityMatrix;
                if (values.Count != 20) throw new SvgRefusedException($"<feColorMatrix> values: {values.Count} numbers, where a matrix takes 20");
                return [.. values.Select(v => (float)v)];
            case "saturate":
            {
                if (values.Count > 1) throw new SvgRefusedException("<feColorMatrix> values: saturate takes one number");
                var s = (float)(values.Count == 1 ? values[0] : 1);
                return
                [
                    .213f + (.787f * s), .715f - (.715f * s), .072f - (.072f * s), 0, 0,
                    .213f - (.213f * s), .715f + (.285f * s), .072f - (.072f * s), 0, 0,
                    .213f - (.213f * s), .715f - (.715f * s), .072f + (.928f * s), 0, 0,
                    0, 0, 0, 1, 0,
                ];
            }

            case "hueRotate":
            {
                if (values.Count > 1) throw new SvgRefusedException("<feColorMatrix> values: hueRotate takes one number");
                var angle = (values.Count == 1 ? values[0] : 0) * Math.PI / 180;
                var c = (float)Math.Cos(angle);
                var s = (float)Math.Sin(angle);
                return
                [
                    .213f + (c * .787f) - (s * .213f), .715f - (c * .715f) - (s * .715f), .072f - (c * .072f) + (s * .928f), 0, 0,
                    .213f - (c * .213f) + (s * .143f), .715f + (c * .285f) + (s * .140f), .072f - (c * .072f) - (s * .283f), 0, 0,
                    .213f - (c * .213f) - (s * .787f), .715f - (c * .715f) + (s * .715f), .072f + (c * .928f) + (s * .072f), 0, 0,
                    0, 0, 0, 1, 0,
                ];
            }

            case "luminanceToAlpha":
                return [0, 0, 0, 0, 0, 0, 0, 0, 0, 0, 0, 0, 0, 0, 0, .2125f, .7154f, .0721f, 0, 0];
            default:
                throw new SvgRefusedException($"<feColorMatrix> type \"{SvgValues.Shorten(type)}\" isn't supported");
        }
    }
}
