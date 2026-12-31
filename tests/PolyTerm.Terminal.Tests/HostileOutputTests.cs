using System.Text;
using AwesomeAssertions;
using Microsoft.Extensions.Logging.Abstractions;
using Xunit;

namespace PolyTerm.Terminal.Tests;

/// <summary>
/// Sequences with values that make no sense on the screen there is (issue #770). Each used to throw, which stopped the
/// tab showing anything more.
/// </summary>
public sealed class HostileOutputTests
{
    private static TerminalEmulator Make() => new(10, 5, 100, NullLogger<TerminalEmulator>.Instance);

    private static string Row(TerminalEmulator emulator, int row)
    {
        var cells = emulator.GetScreenSnapshot();
        var text = new StringBuilder();
        for (var col = 0; col < emulator.Cols; col++) text.Append(char.ConvertFromUtf32(cells[row, col].Codepoint));
        return text.ToString();
    }

    [Theory]
    [InlineData("\u001b[9999999P")]
    [InlineData("\u001b[99999999999P")]
    [InlineData("\u001b[9999999X")]
    [InlineData("\u001b[9999999@")]
    [InlineData("\u001b[9999999L")]
    [InlineData("\u001b[9999999M")]
    [InlineData("\u001b[9999999S")]
    [InlineData("\u001b[9999999T")]
    [InlineData("\u001b[?6h\u001b[500r\u001b[H")]
    [InlineData("\u001b[?6h\u001b[4;2r\u001b[H")]
    [InlineData("\u001b[500;600r\n\n\n\n\n\n")]
    public void AfterIt_OutputIsStillShown(string sequence)
    {
        var emulator = Make();
        emulator.Feed(Encoding.UTF8.GetBytes("abcdef\r\u001b[3C" + sequence + "\u001b[?6l\u001b[2;1Hstill"));

        Row(emulator, 1).Should().StartWith("still");
    }

    [Fact]
    public void DeletingMoreThanTheRestOfTheLine_LeavesWhatIsBeforeTheCursor_AndOtherLines()
    {
        var emulator = Make();
        emulator.Feed("one\r\nabcdef\r\nthree\u001b[2;4H\u001b[500P"u8);

        Row(emulator, 0).Should().Be("one       ");
        Row(emulator, 1).Should().Be("abc       ");
        Row(emulator, 2).Should().Be("three     ");
    }

    [Fact]
    public void ErasingMoreThanTheRestOfTheLine_LeavesTheNextLine()
    {
        var emulator = Make();
        emulator.Feed("abcdef\r\nsecond\u001b[1;4H\u001b[15X"u8);

        Row(emulator, 0).Should().Be("abc       ");
        Row(emulator, 1).Should().Be("second    ");
    }

    [Fact]
    public void AScrollRegionThatIsNotOnTheScreen_ChangesNothing()
    {
        var emulator = Make();
        emulator.Feed("\u001b[2;3r\u001b[4;4H\u001b[500r"u8);

        emulator.CursorRow.Should().Be(3);
        emulator.CursorCol.Should().Be(3);
    }

    [Theory]
    [InlineData("\u001b7", "\u001b8")]
    [InlineData("\u001b[s", "\u001b[u")]
    [InlineData("\u001b[?1049h", "\u001b[?1049l")]
    public void ACursorSavedBeforeTheScreenShrank_IsRestoredOntoIt(string save, string restore)
    {
        var emulator = Make();
        emulator.Feed(Encoding.UTF8.GetBytes("\u001b[5;10H" + save));
        emulator.Resize(4, 2);
        emulator.Feed(Encoding.UTF8.GetBytes(restore + "x"));

        // Column 10 of a row that is now 4 wide: the second column of its third row.
        emulator.CursorRow.Should().Be(1);
        Row(emulator, 1).Should().Be(" x  ");
    }
}
