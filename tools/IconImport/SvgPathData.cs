using System.Globalization;
using System.Xml.Linq;

namespace PolyTerm.IconImport;

/// <summary>
/// Turns the drawing elements of an SVG icon into path data, one string per element, so an icon set only
/// ever holds paths (issue #450). Handles what Lucide's icons use. Anything else throws rather than
/// being dropped from the icon without a word.
/// </summary>
public static class SvgPathData
{
    /// <summary>The path data for every drawing element in <paramref name="svg"/>, in document order.</summary>
    public static IReadOnlyList<string> FromSvg(string svg)
    {
        var root = XDocument.Parse(svg).Root;
        if (root is null || root.Name.LocalName != "svg") throw new FormatException("Not an SVG document.");
        var paths = root.Elements().Select(FromElement).ToList();
        return paths.Count > 0 ? paths : throw new FormatException("The SVG has nothing to draw.");
    }

    private static string FromElement(XElement element)
    {
        // These change how or where an element is drawn, which path data alone can't keep.
        foreach (var name in new[] { "transform", "fill", "stroke", "stroke-width", "style" })
            if (element.Attribute(name) is not null)
                throw new FormatException($"<{element.Name.LocalName}> has a '{name}' attribute, which isn't supported.");
        if (element.HasElements)
            throw new FormatException($"<{element.Name.LocalName}> has child elements, which aren't supported.");

        return element.Name.LocalName switch
        {
            "path"     => Required(element, "d"),
            "line"     => $"M{N(element, "x1")} {N(element, "y1")}L{N(element, "x2")} {N(element, "y2")}",
            "polyline" => Points(element),
            "polygon"  => Points(element) + "Z",
            "circle"   => Ellipse(Number(element, "cx"), Number(element, "cy"), Number(element, "r"), Number(element, "r")),
            "ellipse"  => Ellipse(Number(element, "cx"), Number(element, "cy"), Number(element, "rx"), Number(element, "ry")),
            "rect"     => Rect(element),
            var other  => throw new FormatException($"<{other}> isn't supported."),
        };
    }

    private static string Points(XElement element)
    {
        var numbers = Required(element, "points")
            .Split([' ', ',', '\t', '\r', '\n'], StringSplitOptions.RemoveEmptyEntries)
            .Select(Parse)
            .ToList();
        if (numbers.Count < 4 || numbers.Count % 2 != 0)
            throw new FormatException($"<{element.Name.LocalName}> needs at least two pairs of points.");
        var points = numbers.Chunk(2).Select(p => $"{F(p[0])} {F(p[1])}").ToList();
        return $"M{points[0]}L{string.Join(' ', points.Skip(1))}";
    }

    /// <summary>Two half-turn arcs, from the leftmost point and back.</summary>
    private static string Ellipse(double cx, double cy, double rx, double ry) =>
        $"M{F(cx - rx)} {F(cy)}A{F(rx)} {F(ry)} 0 1 0 {F(cx + rx)} {F(cy)}A{F(rx)} {F(ry)} 0 1 0 {F(cx - rx)} {F(cy)}Z";

    private static string Rect(XElement element)
    {
        double x = Number(element, "x", 0), y = Number(element, "y", 0);
        double width = Number(element, "width"), height = Number(element, "height");
        // As in SVG: a missing radius takes the other one's value, and neither exceeds half the side.
        var rx = Math.Min(Number(element, "rx", Number(element, "ry", 0)), width / 2);
        var ry = Math.Min(Number(element, "ry", Number(element, "rx", 0)), height / 2);

        if (rx <= 0 || ry <= 0)
            return $"M{F(x)} {F(y)}H{F(x + width)}V{F(y + height)}H{F(x)}Z";

        var corner = $"A{F(rx)} {F(ry)} 0 0 1 ";
        return $"M{F(x + rx)} {F(y)}" +
               $"H{F(x + width - rx)}{corner}{F(x + width)} {F(y + ry)}" +
               $"V{F(y + height - ry)}{corner}{F(x + width - rx)} {F(y + height)}" +
               $"H{F(x + rx)}{corner}{F(x)} {F(y + height - ry)}" +
               $"V{F(y + ry)}{corner}{F(x + rx)} {F(y)}Z";
    }

    private static string Required(XElement element, string name) =>
        element.Attribute(name)?.Value is { Length: > 0 } value
            ? value
            : throw new FormatException($"<{element.Name.LocalName}> has no '{name}'.");

    private static double Number(XElement element, string name) => Parse(Required(element, name));

    private static double Number(XElement element, string name, double fallback) =>
        element.Attribute(name) is { } attribute ? Parse(attribute.Value) : fallback;

    private static string N(XElement element, string name) => F(Number(element, name));

    private static double Parse(string value) => double.Parse(value, NumberStyles.Float, CultureInfo.InvariantCulture);

    private static string F(double value) => value.ToString("0.###", CultureInfo.InvariantCulture);
}
