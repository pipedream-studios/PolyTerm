using Avalonia.Headless.XUnit;
using Avalonia.Media;
using AwesomeAssertions;
using PolyTerm.IconImport;
using Xunit;

namespace PolyTerm.App.Tests;

/// <summary>
/// Covers the dev-time icon importer's SVG flattening (issue #450). The tool isn't in the solution, so
/// the test project compiles its source file in.
/// </summary>
public sealed class SvgPathDataTests
{
    private static string One(string element) =>
        SvgPathData.FromSvg($"""<svg xmlns="http://www.w3.org/2000/svg" viewBox="0 0 24 24">{element}</svg>""").Single();

    [Theory]
    [InlineData("""<path d="m7 11 2-2" />""", "m7 11 2-2")]
    [InlineData("""<line x1="1" y1="2" x2="3.5" y2="4" />""", "M1 2L3.5 4")]
    [InlineData("""<polyline points="1,2 3,4 5,6" />""", "M1 2L3 4 5 6")]
    [InlineData("""<polygon points="1 2 3 4 5 6" />""", "M1 2L3 4 5 6Z")]
    [InlineData("""<circle cx="12" cy="12" r="10" />""", "M2 12A10 10 0 1 0 22 12A10 10 0 1 0 2 12Z")]
    [InlineData("""<ellipse cx="12" cy="5" rx="9" ry="3" />""", "M3 5A9 3 0 1 0 21 5A9 3 0 1 0 3 5Z")]
    [InlineData("""<rect x="3" y="3" width="18" height="18" />""", "M3 3H21V21H3Z")]
    [InlineData("""<rect width="4" height="2" />""", "M0 0H4V2H0Z")]
    [InlineData("""<rect x="3" y="3" width="18" height="18" rx="2" />""",
        "M5 3H19A2 2 0 0 1 21 5V19A2 2 0 0 1 19 21H5A2 2 0 0 1 3 19V5A2 2 0 0 1 5 3Z")]
    [InlineData("""<rect width="4" height="2" ry="9" />""",
        "M2 0H2A2 1 0 0 1 4 1V1A2 1 0 0 1 2 2H2A2 1 0 0 1 0 1V1A2 1 0 0 1 2 0Z")]
    public void EachShape_BecomesPathData(string element, string expected) => One(element).Should().Be(expected);

    [AvaloniaFact]
    public void ElementsKeepTheirOrder_AndAvaloniaParsesThem()
    {
        var paths = SvgPathData.FromSvg(
            """<svg viewBox="0 0 24 24"><circle cx="4" cy="4" r="1" /><path d="M1 1h2" /><rect width="2" height="2" rx="1" /></svg>""");

        paths.Should().HaveCount(3);
        paths[1].Should().Be("M1 1h2");
        foreach (var path in paths)
            StreamGeometry.Parse(path).Should().NotBeNull();
    }

    [Theory]
    [InlineData("""<g><path d="M0 0" /></g>""")]
    [InlineData("""<text>x</text>""")]
    [InlineData("""<path d="M0 0" transform="rotate(45)" />""")]
    [InlineData("""<circle cx="1" cy="1" r="1" fill="currentColor" />""")]
    [InlineData("""<path />""")]
    [InlineData("""<polyline points="1 2 3" />""")]
    [InlineData("")]
    public void AnythingElse_Throws_RatherThanBeingDropped(string content)
    {
        var act = () => SvgPathData.FromSvg($"<svg>{content}</svg>");

        act.Should().Throw<FormatException>();
    }
}
