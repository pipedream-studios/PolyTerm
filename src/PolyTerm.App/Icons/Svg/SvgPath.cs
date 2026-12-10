using System.Globalization;

namespace PolyTerm.App.Icons.Svg;

/// <summary>The operations of an <see cref="SvgPath"/>, and how many values each takes from <see cref="SvgPath.Values"/>.</summary>
internal enum SvgPathOp : byte
{
    /// <summary>x, y.</summary>
    Move,

    /// <summary>x, y.</summary>
    Line,

    /// <summary>Two control points and the end: x1, y1, x2, y2, x, y.</summary>
    Cubic,

    /// <summary>A control point and the end: x1, y1, x, y.</summary>
    Quad,

    /// <summary>An elliptical arc, as SVG writes it: rx, ry, rotation in degrees, large-arc flag (0 or 1), sweep flag (0 or 1), x, y.</summary>
    Arc,

    /// <summary>No values.</summary>
    Close,
}

/// <summary>
/// An outline: operations and their values, all in absolute coordinates (relative commands, <c>H</c>, <c>V</c>, <c>S</c> and
/// <c>T</c> are already worked out). Never empty.
/// </summary>
internal sealed class SvgPath
{
    public SvgPath(SvgPathOp[] ops, double[] values)
    {
        Ops = ops;
        Values = values;
    }

    public SvgPathOp[] Ops { get; }

    public double[] Values { get; }

    /// <summary>How many values <paramref name="op"/> takes.</summary>
    public static int ValueCount(SvgPathOp op) => op switch
    {
        SvgPathOp.Move or SvgPathOp.Line => 2,
        SvgPathOp.Cubic => 6,
        SvgPathOp.Quad => 4,
        SvgPathOp.Arc => 7,
        _ => 0,
    };
}

/// <summary>Collects the operations of a path as they are read.</summary>
internal sealed class SvgPathBuilder
{
    private readonly List<SvgPathOp> _ops = [];
    private readonly List<double> _values = [];

    public int Count => _ops.Count;

    public void Move(double x, double y) => Add(SvgPathOp.Move, x, y);

    public void Line(double x, double y) => Add(SvgPathOp.Line, x, y);

    public void Cubic(double x1, double y1, double x2, double y2, double x, double y) => Add(SvgPathOp.Cubic, x1, y1, x2, y2, x, y);

    public void Quad(double x1, double y1, double x, double y) => Add(SvgPathOp.Quad, x1, y1, x, y);

    public void Arc(double rx, double ry, double rotation, bool large, bool sweep, double x, double y) =>
        Add(SvgPathOp.Arc, rx, ry, rotation, large ? 1 : 0, sweep ? 1 : 0, x, y);

    public void Close() => Add(SvgPathOp.Close);

    private void Add(SvgPathOp op, params double[] values)
    {
        _ops.Add(op);
        _values.AddRange(values);
    }

    /// <summary>The path, or null if it draws nothing: no operations, or only moves.</summary>
    public SvgPath? Build() =>
        _ops.Any(o => o is not SvgPathOp.Move) ? new SvgPath([.. _ops], [.. _values]) : null;
}

/// <summary>
/// Reads SVG path data with its own tokenizer. Avalonia's parser isn't an SVG one (a relative <c>m</c> after <c>z</c> lands
/// in the wrong place, and compact forms such as <c>a1 1 0 00.5.5</c> fail), so the data is turned into absolute
/// operations here. Anything malformed refuses the file, where a browser would draw up to the error.
/// </summary>
internal static class SvgPathParser
{
    public static SvgPath? Parse(string d)
    {
        if (d.Length > SvgLimits.MaxPathChars)
            throw new SvgRefusedException($"path data is longer than {SvgLimits.MaxPathChars} characters");

        var builder = new SvgPathBuilder();
        var i = 0;
        double cx = 0, cy = 0, sx = 0, sy = 0; // the current point, and where the subpath started
        double lx = 0, ly = 0;                 // the last control point, which S and T reflect
        var cmd = ' ';
        var prev = ' ';

        while (true)
        {
            SkipSeparators(d, ref i);
            if (i >= d.Length) break;
            var c = d[i];
            if (char.IsAsciiLetter(c))
            {
                cmd = c;
                i++;
            }
            else if (cmd is ' ' or 'Z' or 'z')
            {
                throw Bad("a command was expected", i);
            }
            else if (cmd == 'M')
            {
                cmd = 'L'; // more pairs after a moveto are linetos
            }
            else if (cmd == 'm')
            {
                cmd = 'l';
            }

            var relative = char.IsAsciiLetterLower(cmd);
            var op = char.ToUpperInvariant(cmd);
            if (builder.Count == 0 && op != 'M') throw Bad("it must start with a moveto", i);
            var ox = relative ? cx : 0;
            var oy = relative ? cy : 0;

            switch (op)
            {
                case 'M':
                {
                    var x = Num(d, ref i) + ox;
                    var y = Num(d, ref i) + oy;
                    builder.Move(x, y);
                    cx = sx = x;
                    cy = sy = y;
                    prev = 'M';
                    break;
                }
                case 'L':
                {
                    var x = Num(d, ref i) + ox;
                    var y = Num(d, ref i) + oy;
                    builder.Line(x, y);
                    cx = x;
                    cy = y;
                    prev = 'L';
                    break;
                }
                case 'H':
                {
                    var x = Num(d, ref i) + ox;
                    builder.Line(x, cy);
                    cx = x;
                    prev = 'L';
                    break;
                }
                case 'V':
                {
                    var y = Num(d, ref i) + oy;
                    builder.Line(cx, y);
                    cy = y;
                    prev = 'L';
                    break;
                }
                case 'C':
                {
                    var x1 = Num(d, ref i) + ox;
                    var y1 = Num(d, ref i) + oy;
                    var x2 = Num(d, ref i) + ox;
                    var y2 = Num(d, ref i) + oy;
                    var x = Num(d, ref i) + ox;
                    var y = Num(d, ref i) + oy;
                    builder.Cubic(x1, y1, x2, y2, x, y);
                    lx = x2;
                    ly = y2;
                    cx = x;
                    cy = y;
                    prev = 'C';
                    break;
                }
                case 'S':
                {
                    var x2 = Num(d, ref i) + ox;
                    var y2 = Num(d, ref i) + oy;
                    var x = Num(d, ref i) + ox;
                    var y = Num(d, ref i) + oy;
                    var x1 = prev == 'C' ? (2 * cx) - lx : cx;
                    var y1 = prev == 'C' ? (2 * cy) - ly : cy;
                    builder.Cubic(x1, y1, x2, y2, x, y);
                    lx = x2;
                    ly = y2;
                    cx = x;
                    cy = y;
                    prev = 'C';
                    break;
                }
                case 'Q':
                {
                    var x1 = Num(d, ref i) + ox;
                    var y1 = Num(d, ref i) + oy;
                    var x = Num(d, ref i) + ox;
                    var y = Num(d, ref i) + oy;
                    builder.Quad(x1, y1, x, y);
                    lx = x1;
                    ly = y1;
                    cx = x;
                    cy = y;
                    prev = 'Q';
                    break;
                }
                case 'T':
                {
                    var x = Num(d, ref i) + ox;
                    var y = Num(d, ref i) + oy;
                    var x1 = prev == 'Q' ? (2 * cx) - lx : cx;
                    var y1 = prev == 'Q' ? (2 * cy) - ly : cy;
                    builder.Quad(x1, y1, x, y);
                    lx = x1;
                    ly = y1;
                    cx = x;
                    cy = y;
                    prev = 'Q';
                    break;
                }
                case 'A':
                {
                    var rx = Math.Abs(Num(d, ref i));
                    var ry = Math.Abs(Num(d, ref i));
                    var rotation = Num(d, ref i);
                    var large = Flag(d, ref i);
                    var sweep = Flag(d, ref i);
                    var x = Num(d, ref i) + ox;
                    var y = Num(d, ref i) + oy;
                    if (rx == 0 || ry == 0) builder.Line(x, y); // the spec's rule: a flat arc is a straight line
                    else builder.Arc(rx, ry, rotation, large, sweep, x, y);
                    cx = x;
                    cy = y;
                    prev = 'A';
                    break;
                }
                case 'Z':
                    builder.Close();
                    cx = sx;
                    cy = sy;
                    prev = 'Z';
                    break;
                default:
                    throw Bad($"'{cmd}' isn't a path command", i - 1);
            }
        }

        return builder.Build();
    }

    private static SvgRefusedException Bad(string why, int at) =>
        new($"path data is not valid, at character {at.ToString(CultureInfo.InvariantCulture)}: {why}");

    private static void SkipSeparators(string d, ref int i)
    {
        while (i < d.Length && (char.IsWhiteSpace(d[i]) || d[i] == ',')) i++;
    }

    private static double Num(string d, ref int i)
    {
        SkipSeparators(d, ref i);
        var at = i;
        if (!SvgValues.TryScanNumber(d, ref i, out var value)) throw Bad("a number was expected", at);
        return value;
    }

    private static bool Flag(string d, ref int i)
    {
        SkipSeparators(d, ref i);
        if (i >= d.Length || d[i] is not ('0' or '1')) throw Bad("an arc flag (0 or 1) was expected", i);
        return d[i++] == '1';
    }
}
