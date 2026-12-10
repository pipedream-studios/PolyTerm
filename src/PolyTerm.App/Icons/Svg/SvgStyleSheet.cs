namespace PolyTerm.App.Icons.Svg;

/// <summary>
/// The file's <c>style</c> elements: rules with tag, class and id selectors, which is what icon exporters write. Anything else
/// (combinators, pseudo-classes, attribute selectors, <c>@</c> rules) refuses the file by name rather than being matched wrongly.
/// Written by hand, not with regular expressions, so a hostile stylesheet can't make it slow.
/// </summary>
internal sealed class SvgStyleSheet
{
    private sealed record Rule(string? Tag, string? Id, string[] Classes, Dictionary<string, string> Declarations, int Order)
    {
        public int Specificity => (Id is null ? 0 : 100) + (Classes.Length * 10) + (Tag is null ? 0 : 1);
    }

    private readonly List<Rule> _rules = [];
    private bool _sorted = true;

    public bool IsEmpty => _rules.Count == 0;

    /// <summary>Reads the rules in one <c>style</c> element's text.</summary>
    public void Add(string css)
    {
        css = StripComments(css);
        if (css.Contains('@', StringComparison.Ordinal))
            throw new SvgRefusedException("a style rule starting with @ (@import, @media, @font-face) isn't supported");

        var pos = 0;
        while (true)
        {
            var open = css.IndexOf('{', pos);
            if (open < 0)
            {
                if (!string.IsNullOrWhiteSpace(css[pos..])) throw new SvgRefusedException("style text outside a rule isn't supported");
                return;
            }

            var close = css.IndexOf('}', open);
            if (close < 0) throw new SvgRefusedException("a style rule isn't closed");
            if (css.IndexOf('{', open + 1, close - open - 1) >= 0) throw new SvgRefusedException("rules inside rules in a style element aren't supported");

            var declarations = ParseDeclarations(css[(open + 1)..close]);
            foreach (var selector in css[pos..open].Split(','))
            {
                if (_rules.Count >= SvgLimits.MaxCssRules) throw new SvgRefusedException($"it has more than {SvgLimits.MaxCssRules} style rules");
                _rules.Add(ParseSelector(selector.Trim(), declarations, _rules.Count));
                _sorted = false;
            }

            pos = close + 1;
        }
    }

    /// <summary>Adds the declarations of every rule that matches <paramref name="element"/>, least specific first so the later one wins.</summary>
    public void ApplyTo(SvgElement element, Dictionary<string, string> into)
    {
        if (_rules.Count == 0) return;
        if (!_sorted)
        {
            _rules.Sort((a, b) => a.Specificity != b.Specificity ? a.Specificity.CompareTo(b.Specificity) : a.Order.CompareTo(b.Order));
            _sorted = true;
        }

        var classes = (element.Attribute("class") ?? "").Split(' ', StringSplitOptions.RemoveEmptyEntries);
        var id = element.Attribute("id");
        foreach (var rule in _rules)
        {
            if ((rule.Tag is null || rule.Tag == element.Name) && (rule.Id is null || rule.Id == id) && rule.Classes.All(classes.Contains))
                foreach (var (key, value) in rule.Declarations) into[key] = value;
        }
    }

    /// <summary><c>name: value; name: value</c> as a map. <c>!important</c> is dropped (it can't change which rule wins here).</summary>
    public static Dictionary<string, string> ParseDeclarations(string text)
    {
        var result = new Dictionary<string, string>(StringComparer.Ordinal);
        foreach (var part in text.Split(';'))
        {
            var colon = part.IndexOf(':', StringComparison.Ordinal);
            if (colon <= 0) continue;
            var value = part[(colon + 1)..].Trim();
            if (value.EndsWith("!important", StringComparison.Ordinal)) value = value[..^"!important".Length].Trim();
            result[part[..colon].Trim()] = value;
        }

        return result;
    }

    private static Rule ParseSelector(string selector, Dictionary<string, string> declarations, int order)
    {
        if (selector.Length is 0 or > 100) throw Unsupported(selector);
        string? tag = null;
        string? id = null;
        var classes = new List<string>();
        var i = 0;
        if (selector[0] == '*')
        {
            i = 1;
        }
        else if (IsNameChar(selector[0]) && selector[0] != '-')
        {
            while (i < selector.Length && IsNameChar(selector[i])) i++;
            tag = selector[..i];
        }

        while (i < selector.Length)
        {
            var kind = selector[i++];
            var start = i;
            while (i < selector.Length && IsNameChar(selector[i])) i++;
            if (kind is not ('.' or '#') || i == start) throw Unsupported(selector);
            var name = selector[start..i];
            if (kind == '.') classes.Add(name);
            else id = name;
        }

        return new Rule(tag, id, [.. classes], declarations, order);
    }

    private static bool IsNameChar(char c) => char.IsAsciiLetterOrDigit(c) || c is '-' or '_';

    private static SvgRefusedException Unsupported(string selector) =>
        new($"the style selector \"{SvgValues.Shorten(selector)}\" isn't supported (only tag, class and id selectors are)");

    private static string StripComments(string css)
    {
        if (!css.Contains("/*", StringComparison.Ordinal)) return css;
        var sb = new System.Text.StringBuilder(css.Length);
        var pos = 0;
        while (pos < css.Length)
        {
            var start = css.IndexOf("/*", pos, StringComparison.Ordinal);
            if (start < 0)
            {
                sb.Append(css, pos, css.Length - pos);
                break;
            }

            sb.Append(css, pos, start - pos);
            var end = css.IndexOf("*/", start + 2, StringComparison.Ordinal);
            if (end < 0) break;
            pos = end + 2;
        }

        return sb.ToString();
    }
}
