using System.Text;
using Microsoft.Extensions.Logging.Abstractions;
using PolyTerm.Terminal;
using Xunit;

namespace PolyTerm.Terminal.Tests;

/// <summary>Titles outside plain ASCII, and both ways to end an OSC (issue #862).</summary>
public class OscTitleTests
{
    private readonly TerminalEmulator _term = new(80, 24, 100, NullLogger<TerminalEmulator>.Instance);
    private readonly List<string> _titles = [];

    public OscTitleTests() => _term.TitleChanged += (_, title) => _titles.Add(title);

    private string FirstLine() => string.Concat(Enumerable.Range(0, 20).Select(c => _term.GetScreenSnapshot()[0, c].Codepoint + " "));

    [Theory]
    [InlineData("◐ Tea")] // E2 97 90: 0x90 is the 8-bit DCS
    [InlineData("◑ Tea")]
    [InlineData("✳ Tea")] // E2 9C B3: 0x9C is the 8-bit ST
    [InlineData("é Tea")]
    [InlineData("” ⛵ Tea")] // 0x9D, the 8-bit OSC, and 0x9B, the 8-bit CSI
    [InlineData("🍵 Tea")]
    [InlineData("Tea")]
    public void ATitle_ArrivesWhole_WithEitherEnding_AndPrintsNothing(string title)
    {
        var blank = FirstLine();
        foreach (var end in new[] { "\a", "\u001b\\" })
        {
            var sent = Encoding.UTF8.GetBytes($"\u001b]0;{title}{end}");
            _term.Feed(sent);
            foreach (var b in sent) _term.Feed([b]); // and split anywhere
        }

        Assert.Equal([title, title, title, title], _titles);
        Assert.Equal((0, 0), (_term.CursorCol, _term.CursorRow));
        Assert.Equal(blank, FirstLine());
    }

    [Fact]
    public void AnotherSequenceInsideATitle_AbandonsTheTitle_AndStillWorks()
    {
        _term.Feed("\u001b]0;half\u001b[3;5H"u8);
        Assert.Empty(_titles);
        Assert.Equal((4, 2), (_term.CursorCol, _term.CursorRow));

        _term.Feed("\u001b]0;half\u001b]0;whole\u001b\\"u8);
        Assert.Equal(["whole"], _titles);
    }

    [Fact]
    public void BytesThatArentUtf8_ShowAsTheReplacementCharacter()
    {
        _term.Feed([.. "\u001b]0;a"u8, 0xFF, .. "b\a"u8]);
        Assert.Equal(["a\uFFFDb"], _titles);
    }
}
