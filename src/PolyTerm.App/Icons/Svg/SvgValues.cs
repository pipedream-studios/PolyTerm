using System.Globalization;

namespace PolyTerm.App.Icons.Svg;

/// <summary>
/// Numbers, lengths, lists, transforms and colours as SVG writes them. Written by hand rather than with regular expressions,
/// because the text is untrusted and a pattern that backtracks can take seconds on a 128 KiB attribute. Anything malformed throws
/// <see cref="SvgRefusedException"/>: a file is refused rather than drawn with a value guessed.
/// </summary>
internal static class SvgValues
{
    /// <summary>
    /// Reads the number at <paramref name="i"/> (sign, digits, fraction, exponent) and moves past it. False, with
    /// <paramref name="i"/> unmoved, if there isn't one, or it isn't finite or is beyond <see cref="SvgLimits.MaxMagnitude"/>.
    /// </summary>
    public static bool TryScanNumber(ReadOnlySpan<char> s, ref int i, out double value)
    {
        value = 0;
        var start = i;
        var j = i;
        if (j < s.Length && s[j] is '+' or '-') j++;
        var digits = 0;
        while (j < s.Length && char.IsAsciiDigit(s[j]))
        {
            j++;
            digits++;
        }

        if (j < s.Length && s[j] == '.')
        {
            j++;
            while (j < s.Length && char.IsAsciiDigit(s[j]))
            {
                j++;
                digits++;
            }
        }

        if (digits == 0) return false;
        if (j < s.Length && s[j] is 'e' or 'E')
        {
            // An exponent only if digits follow; otherwise the e starts a unit (1em).
            var k = j + 1;
            if (k < s.Length && s[k] is '+' or '-') k++;
            var exponent = 0;
            while (k < s.Length && char.IsAsciiDigit(s[k]))
            {
                k++;
                exponent++;
            }

            if (exponent > 0) j = k;
        }

        if (!double.TryParse(s[start..j], NumberStyles.Float, CultureInfo.InvariantCulture, out value)
            || !double.IsFinite(value) || Math.Abs(value) > SvgLimits.MaxMagnitude)
            return false;
        i = j;
        return true;
    }

    /// <summary>A whole value that is one number.</summary>
    public static double Number(string value, string what)
    {
        var s = value.Trim();
        var i = 0;
        if (!TryScanNumber(s, ref i, out var n) || i != s.Length) throw new SvgRefusedException($"{what}: \"{Shorten(value)}\" isn't a number");
        return n;
    }

    /// <summary>A number list: numbers separated by spaces and commas, which may be left out where a sign or a dot starts the next.</summary>
    public static List<double> Numbers(string value, string what)
    {
        var list = new List<double>();
        var i = 0;
        while (true)
        {
            SkipSeparators(value, ref i);
            if (i >= value.Length) return list;
            if (!TryScanNumber(value, ref i, out var n)) throw new SvgRefusedException($"{what}: \"{Shorten(value)}\" isn't a list of numbers");
            list.Add(n);
        }
    }

    /// <summary>
    /// <c>opacity</c> and the other 0 to 1 values: a number or a percentage, kept between 0 and 1.
    /// </summary>
    public static double Opacity(string value, string what)
    {
        var s = value.Trim();
        if (s.EndsWith('%')) return Math.Clamp(Number(s[..^1], what) / 100, 0, 1);
        return Math.Clamp(Number(s, what), 0, 1);
    }

    /// <summary>
    /// A length in px: a number, or one with <c>px</c>, <c>mm</c>, <c>cm</c>, <c>in</c>, <c>pt</c> or <c>pc</c> (96 px to the inch).
    /// <c>em</c>, <c>ex</c> and other units depend on text, so they refuse the file. A percentage is null if
    /// <paramref name="allowPercent"/> and a refusal if not. Null too for a missing value.
    /// </summary>
    public static double? Length(string? value, string what, bool allowPercent = false)
    {
        if (string.IsNullOrWhiteSpace(value)) return null;
        var s = value.Trim();
        var i = 0;
        if (!TryScanNumber(s, ref i, out var n)) throw new SvgRefusedException($"{what}: \"{Shorten(value)}\" isn't a length");
        var unit = s[i..].Trim();
        if (unit.Length == 0 || unit.Equals("px", StringComparison.OrdinalIgnoreCase)) return n;
        if (unit == "%")
            return allowPercent ? null : throw new SvgRefusedException($"{what}: percentage lengths aren't supported");
        double? factor = unit.ToLowerInvariant() switch
        {
            "mm" => 96 / 25.4,
            "cm" => 96 / 2.54,
            "in" => 96,
            "pt" => 96 / 72.0,
            "pc" => 16,
            _ => null,
        };
        return factor is { } f ? n * f : throw new SvgRefusedException($"{what}: the unit \"{Shorten(unit)}\" isn't supported");
    }

    /// <summary>Lengths separated by spaces and commas (<c>stroke-dasharray</c>).</summary>
    public static List<double> Lengths(string value, string what)
    {
        var list = new List<double>();
        foreach (var part in value.Split([' ', ',', '\t', '\r', '\n'], StringSplitOptions.RemoveEmptyEntries))
            list.Add(Length(part, what) ?? throw new SvgRefusedException($"{what}: \"{Shorten(part)}\" isn't a length"));
        return list;
    }

    /// <summary>
    /// A transform list: <c>matrix</c>, <c>translate</c>, <c>scale</c>, <c>rotate</c>, <c>skewX</c> and <c>skewY</c>, written with or
    /// without spaces between them. The list applies right to left, as SVG says.
    /// </summary>
    public static SvgMatrix Transform(string value)
    {
        var total = SvgMatrix.Identity;
        var i = 0;
        while (true)
        {
            SkipSeparators(value, ref i);
            if (i >= value.Length) return total;
            var nameStart = i;
            while (i < value.Length && char.IsAsciiLetter(value[i])) i++;
            var name = value[nameStart..i];
            while (i < value.Length && char.IsWhiteSpace(value[i])) i++;
            if (name.Length == 0 || i >= value.Length || value[i] != '(')
                throw new SvgRefusedException($"transform: \"{Shorten(value)}\" isn't a transform list");
            i++;
            var close = value.IndexOf(')', i);
            if (close < 0) throw new SvgRefusedException($"transform: \"{Shorten(value)}\" has a bracket that isn't closed");
            var n = Numbers(value[i..close], "transform");
            i = close + 1;
            var step = (name, n.Count) switch
            {
                ("matrix", 6) => new SvgMatrix(n[0], n[1], n[2], n[3], n[4], n[5]),
                ("translate", 1) => SvgMatrix.Translate(n[0], 0),
                ("translate", 2) => SvgMatrix.Translate(n[0], n[1]),
                ("scale", 1) => SvgMatrix.Scale(n[0], n[0]),
                ("scale", 2) => SvgMatrix.Scale(n[0], n[1]),
                ("rotate", 1) => SvgMatrix.Rotate(Radians(n[0])),
                ("rotate", 3) => SvgMatrix.Translate(-n[1], -n[2]) * SvgMatrix.Rotate(Radians(n[0])) * SvgMatrix.Translate(n[1], n[2]),
                ("skewX", 1) => SvgMatrix.Skew(Radians(n[0]), 0),
                ("skewY", 1) => SvgMatrix.Skew(0, Radians(n[0])),
                _ => throw new SvgRefusedException($"transform: {Shorten(name)}() with {n.Count} values isn't a transform"),
            };
            // The list applies right to left, so each step is applied after the ones already read.
            total = step * total;
        }
    }

    private static double Radians(double degrees) => degrees * Math.PI / 180;

    /// <summary>
    /// <c>var(--name, fallback)</c> is the fallback: custom properties are never read. Figma writes <c>fill="var(--fill-0, #B88CD9)"</c>
    /// and means the colour. Anything that isn't a <c>var()</c> comes back unchanged.
    /// </summary>
    public static string VarFallback(string value)
    {
        var s = value.Trim();
        if (!s.StartsWith("var(", StringComparison.Ordinal) || !s.EndsWith(')')) return value;
        var inner = s[4..^1];
        var comma = inner.IndexOf(',', StringComparison.Ordinal);
        var name = comma < 0 ? inner.Trim() : inner[..comma].Trim();
        if (comma < 0 || !name.StartsWith("--", StringComparison.Ordinal)) return value;
        return inner[(comma + 1)..].Trim();
    }

    /// <summary>The id in <c>url(#id)</c>, or null for any other form (an address, a file).</summary>
    public static string? UrlId(string value)
    {
        var s = value.Trim();
        if (!s.StartsWith("url(", StringComparison.Ordinal)) return null;
        var close = s.IndexOf(')', StringComparison.Ordinal);
        if (close < 0) return null;
        var inner = s[4..close].Trim().Trim('"', '\'').Trim();
        return inner.Length > 1 && inner[0] == '#' && !inner.Any(char.IsWhiteSpace) ? inner[1..] : null;
    }

    /// <summary>
    /// A colour: <c>#rgb</c>, <c>#rgba</c>, <c>#rrggbb</c>, <c>#rrggbbaa</c>, <c>rgb()</c> or <c>rgba()</c> (numbers or percentages,
    /// commas or spaces, an optional <c>/</c> before the alpha), <c>transparent</c> or a CSS colour name. Null for anything else.
    /// <c>currentColor</c> is not a colour here: callers handle it first.
    /// </summary>
    public static SvgColor? ParseColor(string value)
    {
        var s = value.Trim();
        if (s.StartsWith('#'))
        {
            var hex = s[1..];
            if (hex.Length is 3 or 4) hex = string.Concat(hex.Select(c => new string(c, 2)));
            if (hex.Length is not (6 or 8) || !uint.TryParse(hex, NumberStyles.AllowHexSpecifier, CultureInfo.InvariantCulture, out var n)) return null;
            return hex.Length == 6
                ? new SvgColor(255, (byte)(n >> 16), (byte)(n >> 8), (byte)n)
                : new SvgColor((byte)n, (byte)(n >> 24), (byte)(n >> 16), (byte)(n >> 8));
        }

        if (s.StartsWith("rgb", StringComparison.OrdinalIgnoreCase)) return ParseRgb(s);
        if (s.Equals("transparent", StringComparison.OrdinalIgnoreCase)) return SvgColor.Transparent;
        return SvgColors.TryGet(s, out var named) ? named : null;
    }

    private static SvgColor? ParseRgb(string s)
    {
        var open = s.IndexOf('(', StringComparison.Ordinal);
        if (open < 0 || !s.EndsWith(')') || s[..open].Trim() is not ("rgb" or "rgba")) return null;
        var parts = s[(open + 1)..^1].Split([',', ' ', '/', '\t'], StringSplitOptions.RemoveEmptyEntries);
        if (parts.Length is < 3 or > 4) return null;

        static bool Channel(string p, out byte b)
        {
            b = 0;
            var percent = p.EndsWith('%');
            if (!double.TryParse(percent ? p[..^1] : p, NumberStyles.Float, CultureInfo.InvariantCulture, out var v) || !double.IsFinite(v)) return false;
            b = (byte)Math.Round(Math.Clamp(percent ? v * 255 / 100 : v, 0, 255), MidpointRounding.AwayFromZero);
            return true;
        }

        if (!Channel(parts[0], out var r) || !Channel(parts[1], out var g) || !Channel(parts[2], out var b)) return null;
        byte a = 255;
        if (parts.Length == 4)
        {
            var p = parts[3];
            var percent = p.EndsWith('%');
            if (!double.TryParse(percent ? p[..^1] : p, NumberStyles.Float, CultureInfo.InvariantCulture, out var v) || !double.IsFinite(v)) return null;
            a = (byte)Math.Round(Math.Clamp(percent ? v / 100 : v, 0, 1) * 255, MidpointRounding.AwayFromZero);
        }

        return new SvgColor(a, r, g, b);
    }

    private static void SkipSeparators(string s, ref int i)
    {
        while (i < s.Length && (char.IsWhiteSpace(s[i]) || s[i] == ',')) i++;
    }

    /// <summary>The start of <paramref name="value"/>, short enough to put in a message.</summary>
    public static string Shorten(string value) => value.Length > 40 ? value[..40] + "…" : value;
}
