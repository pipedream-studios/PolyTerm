using AwesomeAssertions;
using PolyTerm.App.Surfaces.Terminal;
using PolyTerm.App.Themes;
using Xunit;

namespace PolyTerm.App.Tests;

/// <summary>Which scheme new terminals use, and how the lists say so (issue #681).</summary>
public sealed class SchemeInUseTests
{
    private static readonly TerminalSchemes s_schemes = new([TerminalSchemeTests.Scheme("Prism Dark")]);

    [Theory]
    [InlineData(null, null, "(PolyTerm Dark)")]
    [InlineData(null, "", "(PolyTerm Dark)")]
    [InlineData(null, "nord", "(Nord)")]
    [InlineData(null, "prism dark", "(Prism Dark)")]
    [InlineData(null, "Prism Light", "(Prism Light, not installed: default used)")]
    [InlineData("Dracula", "Prism Dark", "(Dracula)")]
    [InlineData("Gone", "Prism Dark", "(Gone, not installed: default used)")]
    public void Describe_NamesWhatTheChoiceGives(string? appScheme, string? suggested, string expected)
    {
        SchemeInUse.Describe(appScheme, suggested, s_schemes).Should().Be(expected);
    }

    [Theory]
    [InlineData(null, null, TerminalColorScheme.DefaultName)]
    [InlineData(null, "Prism Dark", "Prism Dark")]
    [InlineData(null, "Prism Light", TerminalColorScheme.DefaultName)]
    [InlineData("Nord", "Prism Dark", "Nord")]
    [InlineData("Gone", "Prism Dark", TerminalColorScheme.DefaultName)]
    public void ForNewTerminals_IsWhatATerminalWithNoSchemeOfItsOwnShows(string? appScheme, string? suggested, string expected)
    {
        SchemeInUse.ForNewTerminals(appScheme, suggested, s_schemes).Name.Should().Be(expected);
    }
}
