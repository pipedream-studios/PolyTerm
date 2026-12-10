using System.Globalization;
using System.Text;
using AwesomeAssertions;
using PolyTerm.App.Icons.Svg;
using Xunit;

namespace PolyTerm.App.Tests;

/// <summary>
/// Every reason the SVG reader gives for refusing a file (issue #603), one file for each, with the whole reason checked:
/// the message is what a person importing an icon set reads, so it has to say what is wrong. The reader's other tests
/// check behaviour and limits; this one is the list of what a refusal says, so a reason that is reworded, merged or
/// lost shows up here.
/// </summary>
public sealed class SvgRefusalMessageTests
{
    private const string Ns = "xmlns=\"http://www.w3.org/2000/svg\"";
    private const string Open = "<svg " + Ns + " xmlns:xlink=\"http://www.w3.org/1999/xlink\" viewBox=\"0 0 24 24\">";
    private const string Close = "</svg>";

    private static string Reason(string svg)
    {
        var act = () => SvgReader.Read("icons/x.svg", svg);
        var message = act.Should().Throw<SvgRefusedException>().Which.Message;
        message.Should().StartWith("\"icons/x.svg\": ");
        return message["\"icons/x.svg\": ".Length..];
    }

    // ---- the file and its root ------------------------------------------------------------------------

    [Theory]
    [InlineData("<html " + Ns + "/>", "the root element isn't <svg> in the SVG namespace")]
    [InlineData("<svg viewBox=\"0 0 1 1\"/>", "the root element isn't <svg> in the SVG namespace")]
    [InlineData("<svg " + Ns + "/>", "it has no viewBox and no width and height")]
    [InlineData("<svg " + Ns + " width=\"4\"/>", "it has no viewBox and no width and height")]
    [InlineData("<svg " + Ns + " width=\"0\" height=\"4\"/>", "its width or height is 0")]
    [InlineData("<svg " + Ns + " viewBox=\"0 0 0 4\"/>", "viewBox: \"0 0 0 4\" isn't four numbers with a width and height above 0")]
    [InlineData("<svg " + Ns + " viewBox=\"0 0 4\"/>", "viewBox: \"0 0 4\" isn't four numbers with a width and height above 0")]
    [InlineData("<svg " + Ns + " viewBox=\"0 0 4 4\" preserveAspectRatio=\"xMinYMin slice\"/>", "preserveAspectRatio=\"xMinYMin slice\" isn't supported (only the default and none are)")]
    [InlineData("<!DOCTYPE svg [<!ENTITY a \"b\">]><svg " + Ns + " viewBox=\"0 0 1 1\"><desc>&a;</desc></svg>", "it uses an entity declared in its DTD, and DTDs are not read")]
    public void The_file_and_its_root(string svg, string reason) => Reason(svg).Should().Be(reason);

    [Theory]
    [InlineData("", "it isn't valid XML (line 0: Root element is missing")]
    [InlineData("not xml at all", "it isn't valid XML (line 1: Data at the root level is invalid")]
    [InlineData("<svg " + Ns + " viewBox=\"0 0 1 1\"", "it isn't valid XML (line 1: ")]
    public void Text_that_is_not_XML_says_where_and_why(string svg, string start) => Reason(svg).Should().StartWith(start).And.EndWith(")");

    [Fact]
    public void The_size_the_elements_and_the_nesting_are_limited()
    {
        Reason(Open + "<!--" + new string(' ', SvgLimits.MaxFileBytes) + "-->" + Close).Should().Be($"it is larger than {SvgLimits.MaxFileBytes} bytes");
        Reason(Open + string.Concat(Enumerable.Repeat("<x/>", SvgLimits.MaxXmlElements + 1)) + Close).Should().Be($"it has more than {SvgLimits.MaxXmlElements} elements");
        Reason(Open + string.Concat(Enumerable.Repeat("<g>", SvgLimits.MaxXmlDepth + 1)) + string.Concat(Enumerable.Repeat("</g>", SvgLimits.MaxXmlDepth + 1)) + Close)
            .Should().Be($"its elements are nested more than {SvgLimits.MaxXmlDepth} deep");
        Reason(Open + string.Concat(Enumerable.Repeat("<rect width=\"1\" height=\"1\"/>", SvgLimits.MaxElements)) + Close).Should().Be($"it has more than {SvgLimits.MaxElements} elements");
        Reason(Open + string.Concat(Enumerable.Repeat("<g>", SvgLimits.MaxDepth + 1)) + "<rect width=\"1\" height=\"1\"/>" + string.Concat(Enumerable.Repeat("</g>", SvgLimits.MaxDepth + 1)) + Close)
            .Should().Be($"its elements are nested more than {SvgLimits.MaxDepth} deep");
    }

    // ---- elements ---------------------------------------------------------------------------------------

    [Theory]
    [InlineData("<text>a</text>", "<text> isn't supported")]
    [InlineData("<image href=\"a.png\"/>", "<image> isn't supported")]
    [InlineData("<svg " + Ns + " viewBox=\"0 0 1 1\"/>", "a nested <svg> isn't supported")]
    [InlineData("<switch><g systemLanguage=\"en\"/></switch>", "<switch> isn't supported, except Illustrator's wrapper around its content")]
    [InlineData("<rect width=\"1\" height=\"1\" marker-end=\"url(#m)\"/>", "marker-end on <rect> isn't supported (markers)")]
    [InlineData("<path d=\"M0 0\" style=\"marker-start:url(#m)\"/>", "marker-start on <path> isn't supported (markers)")]
    [InlineData("<g color=\"nope\"/>", "color: \"nope\" isn't a colour")]
    [InlineData("<rect width=\"1\" height=\"1\" stroke-width=\"50%\"/>", "stroke-width: percentage lengths aren't supported")]
    public void Elements_and_properties(string body, string reason) => Reason(Open + body + Close).Should().Be(reason);

    [Fact]
    public void Styles_and_style_attributes()
    {
        Reason(Open + "<rect width=\"1\" height=\"1\" style=\"" + new string(' ', SvgLimits.MaxStyleAttributeChars + 1) + "\"/>" + Close)
            .Should().Be($"a style attribute on <rect> is longer than {SvgLimits.MaxStyleAttributeChars} characters");
        Reason(Open + "<style>" + string.Concat(Enumerable.Range(0, SvgLimits.MaxCssRules + 1).Select(i => $".c{i}{{fill:red}}")) + "</style>" + Close)
            .Should().Be($"it has more than {SvgLimits.MaxCssRules} style rules");
        Reason(Open + "<style>@media print { a { fill: red } }</style>" + Close).Should().Be("a style rule starting with @ (@import, @media, @font-face) isn't supported");
        Reason(Open + "<style>fill:red</style>" + Close).Should().Be("style text outside a rule isn't supported");
        Reason(Open + "<style>.a{fill:red</style>" + Close).Should().Be("a style rule isn't closed");
        Reason(Open + "<style>.a{.b{fill:red}}</style>" + Close).Should().Be("rules inside rules in a style element aren't supported");
        Reason(Open + "<style>a b{fill:red}</style>" + Close).Should().Contain("isn't supported (only tag, class and id selectors are)");
    }

    // ---- numbers, lengths, transforms, paint -----------------------------------------------------------------

    [Theory]
    [InlineData("<rect width=\"abc\" height=\"1\"/>", "<rect> width: \"abc\" isn't a length")]
    [InlineData("<rect width=\"50%\" height=\"1\"/>", "<rect> width: percentage lengths aren't supported")]
    [InlineData("<rect width=\"5ex\" height=\"1\"/>", "<rect> width: the unit \"ex\" isn't supported")]
    [InlineData("<rect width=\"1\" height=\"1\" stroke-width=\"x\"/>", "stroke-width: \"x\" isn't a length")]
    [InlineData("<rect width=\"1\" height=\"1\" stroke-dasharray=\"1 x\"/>", "stroke-dasharray: \"x\" isn't a length")]
    [InlineData("<g opacity=\"abc\"/>", "opacity: \"abc\" isn't a number")]
    [InlineData("<rect width=\"1e400\" height=\"1\"/>", "<rect> width: \"1e400\" isn't a length")]
    [InlineData("<g transform=\"nope\"/>", "transform: \"nope\" isn't a transform list")]
    [InlineData("<g transform=\"scale(1\"/>", "transform: \"scale(1\" has a bracket that isn't closed")]
    [InlineData("<g transform=\"scale(1 2 3)\"/>", "transform: scale() with 3 values isn't a transform")]
    [InlineData("<rect width=\"1\" height=\"1\" fill=\"nope\"/>", "fill: \"nope\" isn't a colour that is supported")]
    [InlineData("<rect width=\"1\" height=\"1\" fill=\"hsl(1,2%,3%)\"/>", "fill: \"hsl(1,2%,3%)\" isn't a colour that is supported")]
    [InlineData("<rect width=\"1\" height=\"1\" fill=\"url(x)\"/>", "fill: \"url(x)\" isn't a reference to something in the file")]
    [InlineData("<rect width=\"1\" height=\"1\" fill=\"url(#nope)\"/>", "fill: \"url(#nope)\" isn't in the file")]
    [InlineData("<rect id=\"r\" width=\"1\" height=\"1\" fill=\"url(#r)\"/>", "fill: <rect> as a paint isn't supported (only gradients are)")]
    [InlineData("<polyline points=\"1 x\"/>", "<polyline> points: \"1 x\" isn't a list of numbers")]
    public void Numbers_lengths_transforms_and_paint(string body, string reason) => Reason(Open + body + Close).Should().Be(reason);

    // ---- use, clip paths, gradients -------------------------------------------------------------------------

    [Theory]
    [InlineData("<use href=\"a.svg#x\"/>", "<use> of something outside the file isn't supported")]
    [InlineData("<use/>", "<use> of something outside the file isn't supported")]
    [InlineData("<use href=\"#nope\"/>", "<use> of \"#nope\", which isn't in the file")]
    [InlineData("<symbol id=\"s\"/><use href=\"#s\"/>", "<symbol> isn't supported")]
    [InlineData("<rect id=\"r\" width=\"1\" height=\"1\" clip-path=\"url(x)\"/>", "clip-path: \"url(x)\" isn't a reference to something in the file")]
    [InlineData("<rect width=\"1\" height=\"1\" clip-path=\"url(#nope)\"/>", "clip-path: \"url(#nope)\" isn't a <clipPath> in the file")]
    [InlineData("<defs><clipPath id=\"c\" clipPathUnits=\"objectBoundingBox\"><rect width=\"1\" height=\"1\"/></clipPath></defs><rect width=\"1\" height=\"1\" clip-path=\"url(#c)\"/>", "clipPathUnits=\"objectBoundingBox\" isn't supported")]
    [InlineData("<defs><clipPath id=\"d\"><rect width=\"1\" height=\"1\"/></clipPath><clipPath id=\"c\" clip-path=\"url(#d)\"><rect width=\"1\" height=\"1\"/></clipPath></defs><rect width=\"1\" height=\"1\" clip-path=\"url(#c)\"/>", "a <clipPath> with a clip-path of its own isn't supported")]
    [InlineData("<defs><g id=\"g\"/><clipPath id=\"c\"><use href=\"#g\"/></clipPath></defs><rect width=\"1\" height=\"1\" clip-path=\"url(#c)\"/>", "a <use> in a <clipPath> of something that isn't a shape isn't supported")]
    [InlineData("<defs><clipPath id=\"c\"><g/></clipPath></defs><rect width=\"1\" height=\"1\" clip-path=\"url(#c)\"/>", "<g> in a <clipPath> isn't supported")]
    [InlineData("<defs><linearGradient id=\"g\" href=\"#nope\"/></defs><rect width=\"1\" height=\"1\" fill=\"url(#g)\"/>", "a gradient's href \"#nope\" isn't another gradient in the file")]
    [InlineData("<defs><linearGradient id=\"g\" gradientUnits=\"userSpaceOnUse\" x1=\"0\" y1=\"0\" y2=\"1\"/></defs><rect width=\"1\" height=\"1\" fill=\"url(#g)\"/>", "a userSpaceOnUse gradient without x2 isn't supported")]
    [InlineData("<defs><radialGradient id=\"g\" fr=\"0.2\"/></defs><rect width=\"1\" height=\"1\" fill=\"url(#g)\"/>", "a gradient with fr isn't supported")]
    [InlineData("<defs><linearGradient id=\"g\" gradientUnits=\"userSpaceOnUse\" x1=\"0%\" x2=\"1\" y1=\"0\" y2=\"1\"/></defs><rect width=\"1\" height=\"1\" fill=\"url(#g)\"/>", "gradient x1: a percentage in a userSpaceOnUse gradient isn't supported")]
    [InlineData("<defs><linearGradient id=\"g\"><stop stop-color=\"currentColor\"/></linearGradient></defs><rect width=\"1\" height=\"1\" fill=\"url(#g)\"/>", "stop-color: currentColor isn't supported")]
    [InlineData("<defs><linearGradient id=\"g\"><stop stop-color=\"nope\"/></linearGradient></defs><rect width=\"1\" height=\"1\" fill=\"url(#g)\"/>", "stop-color: \"nope\" isn't a colour that is supported")]
    public void Use_clip_paths_and_gradients(string body, string reason) => Reason(Open + body + Close).Should().Be(reason);

    [Fact]
    public void Use_depth_gradient_chains_and_drawn_operations_are_limited()
    {
        var uses = new StringBuilder("<defs><rect id=\"u0\" width=\"1\" height=\"1\"/>");
        for (var i = 1; i <= SvgLimits.MaxUseDepth; i++) uses.Append(CultureInfo.InvariantCulture, $"<use id=\"u{i}\" href=\"#u{i - 1}\"/>");
        Reason(Open + uses + $"</defs><use href=\"#u{SvgLimits.MaxUseDepth}\"/>" + Close).Should().Be($"<use> inside <use> more than {SvgLimits.MaxUseDepth} deep");

        var gradients = new StringBuilder("<defs>");
        for (var i = 0; i <= SvgLimits.MaxGradientChain; i++) gradients.Append(CultureInfo.InvariantCulture, $"<linearGradient id=\"g{i}\" href=\"#g{i + 1}\"/>");
        gradients.Append(CultureInfo.InvariantCulture, $"<linearGradient id=\"g{SvgLimits.MaxGradientChain + 1}\"/></defs><rect width=\"1\" height=\"1\" fill=\"url(#g0)\"/>");
        Reason(Open + gradients + Close).Should().Be($"a gradient refers to others more than {SvgLimits.MaxGradientChain} deep");

        var d = "M0 0" + string.Concat(Enumerable.Repeat("l1 1", 14_000));
        Reason(Open + $"<defs><path id=\"p\" d=\"{d}\"/></defs>" + string.Concat(Enumerable.Repeat("<use href=\"#p\"/>", 20)) + Close)
            .Should().Be($"it draws more than {SvgLimits.MaxDrawnPathOps} path operations (counting repeats from <use>)");
        Reason(Open + $"<path d=\"M0 0{string.Concat(Enumerable.Repeat("l1 1", SvgLimits.MaxPathChars / 4))}\"/>" + Close).Should().Be($"path data is longer than {SvgLimits.MaxPathChars} characters");
        Reason(Open + $"<polygon points=\"{new string('1', SvgLimits.MaxPathChars + 1)}\"/>" + Close).Should().Be($"the points of <polygon> are longer than {SvgLimits.MaxPathChars} characters");
    }

    // ---- masks, blend modes, filters (issue #601) ---------------------------------------------------------------

    [Theory]
    [InlineData("<rect width=\"1\" height=\"1\" mask=\"url(x)\"/>", "mask on <rect>: \"url(x)\" isn't a reference to something in the file")]
    [InlineData("<rect width=\"1\" height=\"1\" mask=\"url(#nope)\"/>", "mask on <rect>: \"url(#nope)\" isn't a <mask> in the file")]
    [InlineData("<rect id=\"r\" width=\"1\" height=\"1\" mask=\"url(#r)\"/>", "mask on <rect>: \"url(#r)\" isn't a <mask> in the file")]
    [InlineData("<defs><mask id=\"m\"><rect width=\"1\" height=\"1\" mask=\"url(#m)\"/></mask></defs><rect width=\"1\" height=\"1\" mask=\"url(#m)\"/>", "mask on <rect>: the <mask> \"m\" uses itself")]
    [InlineData("<rect width=\"1\" height=\"1\" mix-blend-mode=\"nope\"/>", "mix-blend-mode on <rect>: \"nope\" isn't a blend mode that is supported")]
    [InlineData("<rect width=\"1\" height=\"1\" filter=\"blur(2px)\"/>", "filter on <rect>: \"blur(2px)\" is a filter function, which isn't supported (only a reference to a <filter> in the file is)")]
    [InlineData("<rect width=\"1\" height=\"1\" filter=\"nope\"/>", "filter on <rect>: \"nope\" isn't a reference to something in the file")]
    [InlineData("<rect width=\"1\" height=\"1\" filter=\"url(#nope)\"/>", "filter on <rect>: \"url(#nope)\" isn't a <filter> in the file")]
    public void Masks_blend_modes_and_filter_references(string body, string reason) => Reason(Open + body + Close).Should().Be(reason);

    private static string WithFilter(string filterAttributes, string primitives) =>
        Open + $"<defs><filter id=\"f\"{filterAttributes}>{primitives}</filter></defs><rect width=\"1\" height=\"1\" filter=\"url(#f)\"/>" + Close;

    [Theory]
    [InlineData("", "", "a <filter> has no primitives")]
    [InlineData(" href=\"#g\"", "<feOffset/>", "a <filter> with an href isn't supported")]
    [InlineData(" primitiveUnits=\"objectBoundingBox\"", "<feOffset/>", "primitiveUnits=\"objectBoundingBox\" isn't supported")]
    [InlineData("", "<rect/>", "<rect> in a <filter> isn't supported")]
    [InlineData("", "<feImage/>", "<feImage> in a <filter> isn't supported")]
    [InlineData("", "<feOffset in=\"BackgroundImage\"/>", "<feOffset>: the input \"BackgroundImage\" isn't supported")]
    [InlineData("", "<feOffset in=\"later\"/>", "<feOffset>: its input \"later\" isn't the result of an earlier primitive")]
    [InlineData("", "<feComposite operator=\"nope\"/>", "<feComposite> operator \"nope\" isn't supported")]
    [InlineData("", "<feMerge><rect/></feMerge>", "<rect> in an <feMerge> isn't supported")]
    [InlineData("", "<feMorphology operator=\"nope\"/>", "<feMorphology> operator \"nope\" isn't supported")]
    [InlineData("", "<feMorphology radius=\"1 2 3\"/>", "<feMorphology> radius: \"1 2 3\" isn't one or two numbers")]
    [InlineData("", "<feMorphology radius=\"5\"/>", "<feMorphology> radius is over 4")]
    [InlineData("", "<feFlood flood-color=\"currentColor\"/>", "<feFlood> flood-color: currentColor isn't supported")]
    [InlineData("", "<feFlood flood-color=\"nope\"/>", "<feFlood> flood-color: \"nope\" isn't a colour that is supported")]
    [InlineData("", "<feGaussianBlur stdDeviation=\"-1\"/>", "<feGaussianBlur> stdDeviation: \"-1\" isn't one or two numbers that are 0 or more")]
    [InlineData("", "<feGaussianBlur stdDeviation=\"300\"/>", "<feGaussianBlur> stdDeviation is over 256")]
    [InlineData("", "<feGaussianBlur stdDeviation=\"100\"/>", "<feGaussianBlur> stdDeviation is larger than the drawing")]
    [InlineData("", "<feColorMatrix type=\"matrix\" values=\"1 2 3\"/>", "<feColorMatrix> values: 3 numbers, where a matrix takes 20")]
    [InlineData("", "<feColorMatrix type=\"saturate\" values=\"1 2\"/>", "<feColorMatrix> values: saturate takes one number")]
    [InlineData("", "<feColorMatrix type=\"hueRotate\" values=\"1 2\"/>", "<feColorMatrix> values: hueRotate takes one number")]
    [InlineData("", "<feColorMatrix type=\"nope\"/>", "<feColorMatrix> type \"nope\" isn't supported")]
    public void Filters(string filterAttributes, string primitives, string reason) =>
        Reason(WithFilter(filterAttributes, primitives)).Should().Be(reason);

    [Fact]
    public void Filter_and_mask_counts_are_limited()
    {
        var primitives = string.Concat(Enumerable.Repeat("<feOffset/>", SvgLimits.MaxFilterPrimitives + 1));
        Reason(WithFilter("", primitives)).Should().Be($"a <filter> has more than {SvgLimits.MaxFilterPrimitives} primitives");

        var inputs = string.Concat(Enumerable.Repeat("<feMergeNode/>", SvgLimits.MaxMergeInputs + 1));
        Reason(WithFilter("", $"<feMerge>{inputs}</feMerge>")).Should().Be($"an <feMerge> has more than {SvgLimits.MaxMergeInputs} inputs");

        var doubling = "<feOffset result=\"r0\"/>" + string.Concat(Enumerable.Range(1, 10).Select(i => $"<feComposite in=\"r{i - 1}\" in2=\"r{i - 1}\" result=\"r{i}\"/>"));
        Reason(WithFilter("", doubling)).Should().Be($"a <filter>'s graph is larger than {SvgLimits.MaxFilterGraph} (a result that two primitives use counts twice)");

        var filtered = string.Concat(Enumerable.Repeat("<rect width=\"1\" height=\"1\" filter=\"url(#f)\"/>", SvgLimits.MaxFilteredElements + 1));
        Reason(Open + "<defs><filter id=\"f\"><feOffset/></filter></defs>" + filtered + Close)
            .Should().Be($"more than {SvgLimits.MaxFilteredElements} elements have a filter (counting repeats from <use>)");

        var masked = string.Concat(Enumerable.Repeat("<rect width=\"1\" height=\"1\" mask=\"url(#m)\"/>", SvgLimits.MaxMaskedElements + 1));
        Reason(Open + "<defs><mask id=\"m\"><rect width=\"1\" height=\"1\"/></mask></defs>" + masked + Close)
            .Should().Be($"more than {SvgLimits.MaxMaskedElements} elements have a mask (counting repeats from <use>)");

        var nested = string.Concat(Enumerable.Repeat("<g filter=\"url(#f)\">", SvgLimits.MaxFilterNesting + 1)) + "<rect width=\"1\" height=\"1\"/>" + string.Concat(Enumerable.Repeat("</g>", SvgLimits.MaxFilterNesting + 1));
        Reason(Open + "<defs><filter id=\"f\"><feOffset/></filter></defs>" + nested + Close).Should().Be($"filtered elements are nested more than {SvgLimits.MaxFilterNesting} deep");
    }
}
