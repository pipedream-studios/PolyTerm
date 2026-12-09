using System.Globalization;
using System.Text;

namespace SvgSpike;

/// <summary>
/// Rewrites SVG path data to absolute M, L, C, Q, A and Z commands, with its own tokenizer. Avalonia's own path
/// parser is not an SVG one: it puts a relative <c>m</c> after <c>z</c> in the wrong place, and it is not
/// built for the compact forms minifiers write (<c>a1 1 0 00.5.5</c>). Throws FormatException on anything malformed.
/// </summary>
internal static class PathData
{
    public static string Normalise(string d)
    {
        var sb = new StringBuilder(d.Length + 16);
        int i = 0;
        double cx = 0, cy = 0, sx = 0, sy = 0;       // current point, subpath start
        double lcx = 0, lcy = 0;                     // last control point, for S and T
        char cmd = ' ', prev = ' ';
        var started = false;

        void Skip() { while (i < d.Length && (char.IsWhiteSpace(d[i]) || d[i] == ',')) i++; }
        bool NumberNext() { Skip(); return i < d.Length && (char.IsDigit(d[i]) || d[i] is '+' or '-' or '.'); }
        double Num()
        {
            Skip();
            var s = i;
            if (i < d.Length && d[i] is '+' or '-') i++;
            var digits = 0;
            while (i < d.Length && char.IsDigit(d[i])) { i++; digits++; }
            if (i < d.Length && d[i] == '.') { i++; while (i < d.Length && char.IsDigit(d[i])) { i++; digits++; } }
            if (digits == 0) throw new FormatException("number expected at " + s);
            if (i < d.Length && d[i] is 'e' or 'E')
            {
                var save = i; i++;
                if (i < d.Length && d[i] is '+' or '-') i++;
                var e = 0; while (i < d.Length && char.IsDigit(d[i])) { i++; e++; }
                if (e == 0) i = save;
            }
            return double.Parse(d.AsSpan(s, i - s), NumberStyles.Float, CultureInfo.InvariantCulture);
        }
        bool Flag()
        {
            Skip();
            if (i >= d.Length || d[i] is not ('0' or '1')) throw new FormatException("arc flag expected");
            return d[i++] == '1';
        }
        void F(double v) => sb.Append(' ').Append(v.ToString("R", CultureInfo.InvariantCulture));

        while (true)
        {
            Skip();
            if (i >= d.Length) break;
            var c = d[i];
            if (char.IsLetter(c)) { cmd = c; i++; }
            else if (cmd == ' ' || cmd is 'Z' or 'z') throw new FormatException("command expected at " + i);
            else if (cmd == 'M') cmd = 'L';
            else if (cmd == 'm') cmd = 'l';

            var rel = char.IsLower(cmd);
            var up = char.ToUpperInvariant(cmd);
            if (!started && up != 'M') throw new FormatException("path must start with a moveto");
            double ox = rel ? cx : 0, oy = rel ? cy : 0;

            switch (up)
            {
                case 'M':
                {
                    var x = Num() + ox; var y = Num() + oy;
                    sb.Append('M'); F(x); F(y);
                    cx = sx = x; cy = sy = y; started = true; prev = 'M';
                    break;
                }
                case 'L':
                {
                    var x = Num() + ox; var y = Num() + oy;
                    sb.Append('L'); F(x); F(y); cx = x; cy = y; prev = 'L';
                    break;
                }
                case 'H':
                {
                    var x = Num() + ox;
                    sb.Append('L'); F(x); F(cy); cx = x; prev = 'L';
                    break;
                }
                case 'V':
                {
                    var y = Num() + oy;
                    sb.Append('L'); F(cx); F(y); cy = y; prev = 'L';
                    break;
                }
                case 'C':
                {
                    double x1 = Num() + ox, y1 = Num() + oy, x2 = Num() + ox, y2 = Num() + oy, x = Num() + ox, y = Num() + oy;
                    sb.Append('C'); F(x1); F(y1); F(x2); F(y2); F(x); F(y);
                    lcx = x2; lcy = y2; cx = x; cy = y; prev = 'C';
                    break;
                }
                case 'S':
                {
                    double x2 = Num() + ox, y2 = Num() + oy, x = Num() + ox, y = Num() + oy;
                    var (x1, y1) = prev == 'C' ? (2 * cx - lcx, 2 * cy - lcy) : (cx, cy);
                    sb.Append('C'); F(x1); F(y1); F(x2); F(y2); F(x); F(y);
                    lcx = x2; lcy = y2; cx = x; cy = y; prev = 'C';
                    break;
                }
                case 'Q':
                {
                    double x1 = Num() + ox, y1 = Num() + oy, x = Num() + ox, y = Num() + oy;
                    sb.Append('Q'); F(x1); F(y1); F(x); F(y);
                    lcx = x1; lcy = y1; cx = x; cy = y; prev = 'Q';
                    break;
                }
                case 'T':
                {
                    double x = Num() + ox, y = Num() + oy;
                    var (x1, y1) = prev == 'Q' ? (2 * cx - lcx, 2 * cy - lcy) : (cx, cy);
                    sb.Append('Q'); F(x1); F(y1); F(x); F(y);
                    lcx = x1; lcy = y1; cx = x; cy = y; prev = 'Q';
                    break;
                }
                case 'A':
                {
                    double rx = Math.Abs(Num()), ry = Math.Abs(Num()), rot = Num();
                    var large = Flag(); var sweep = Flag();
                    double x = Num() + ox, y = Num() + oy;
                    if (rx == 0 || ry == 0) { sb.Append('L'); F(x); F(y); }
                    else
                    {
                        sb.Append('A'); F(rx); F(ry); F(rot);
                        sb.Append(large ? " 1" : " 0").Append(sweep ? " 1" : " 0"); F(x); F(y);
                    }
                    cx = x; cy = y; prev = 'A';
                    break;
                }
                case 'Z':
                    sb.Append('Z'); cx = sx; cy = sy; prev = 'Z';
                    break;
                default:
                    throw new FormatException($"unknown path command '{cmd}'");
            }
            // A command letter alone is only allowed for Z.
            if (up != 'Z' && sb.Length == 0) throw new FormatException("empty path");
        }
        if (!started) return "M0 0";
        return sb.ToString();
    }
}
