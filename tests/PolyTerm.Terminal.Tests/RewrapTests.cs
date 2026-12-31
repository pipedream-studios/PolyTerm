using System.Text;
using AwesomeAssertions;
using Microsoft.Extensions.Logging.Abstractions;
using PolyTerm.Terminal;
using Xunit;

namespace PolyTerm.Terminal.Tests;

/// <summary>Lines that wrapped by themselves are wrapped again when the terminal changes size (issue #882).</summary>
public sealed class RewrapTests
{
    private static TerminalEmulator Make(int cols, int rows, string output, int scrollback = 100)
    {
        var emulator = new TerminalEmulator(cols, rows, scrollback, NullLogger<TerminalEmulator>.Instance);
        Feed(emulator, output);
        return emulator;
    }

    private static void Feed(TerminalEmulator emulator, string output) => emulator.Feed(Encoding.UTF8.GetBytes(output));

    private static string Text(IEnumerable<Cell> cells) =>
        string.Concat(cells.Where(c => !c.IsContinuation).Select(c => c.IsBlank ? " " : char.ConvertFromUtf32(c.Codepoint))).TrimEnd();

    private static string[] Screen(TerminalEmulator emulator)
    {
        var cells = emulator.GetScreenSnapshot();
        return [.. Enumerable.Range(0, emulator.Rows).Select(r => Text(Enumerable.Range(0, emulator.Cols).Select(c => cells[r, c])))];
    }

    private static string[] History(TerminalEmulator emulator) =>
        [.. Enumerable.Range(0, emulator.ScrollbackLineCount).Select(i => Text(emulator.GetScrollbackLine(i)))];

    private static (int Row, int Col) Cursor(TerminalEmulator emulator) => (emulator.CursorRow, emulator.CursorCol);

    [Fact]
    public void ALongLine_WrapsWhenNarrower_AndJoinsUpAgainWhenWider()
    {
        var e = Make(10, 4, "abcdefgh\r\nxy");

        e.Resize(5, 4);
        Screen(e).Should().Equal("abcde", "fgh", "xy", "");
        Cursor(e).Should().Be((2, 2));

        e.Resize(10, 4);
        Screen(e).Should().Equal("abcdefgh", "xy", "", "");
        Cursor(e).Should().Be((1, 2));
    }

    [Fact]
    public void LinesTheProgramEnded_StaySeparate_EvenWhenFull()
    {
        var e = Make(5, 4, "abcde\r\nfghij\r\n");
        e.Resize(20, 4);
        Screen(e).Should().Equal("abcde", "fghij", "", "");
    }

    [Fact]
    public void Scrollback_IsWrappedAgain_AndComesBackWhenThereIsRoom()
    {
        var e = Make(10, 3, "0123456789ABCDEF\r\nsecond\r\nthird\r\n$ ");
        History(e).Should().Equal("0123456789", "ABCDEF");

        e.Resize(4, 3);
        History(e).Should().Equal("0123", "4567", "89AB", "CDEF", "seco", "nd");
        Screen(e).Should().Equal("thir", "d", "$");

        e.Resize(20, 4);
        History(e).Should().BeEmpty();
        Screen(e).Should().Equal("0123456789ABCDEF", "second", "third", "$");
        Cursor(e).Should().Be((3, 2));
    }

    [Fact]
    public void ALineThatIsPartlyInTheScrollback_IsJoined()
    {
        var e = Make(4, 2, "abcdefghijkl");
        History(e).Should().Equal("abcd");

        e.Resize(12, 2);
        History(e).Should().BeEmpty();
        Screen(e).Should().Equal("abcdefghijkl", "");
        Feed(e, "\r\nx");
        Screen(e).Should().Equal("abcdefghijkl", "x");
    }

    [Fact]
    public void GoingNarrowAndBack_LosesNothing_WithAFullScrollback()
    {
        var e = Make(20, 3, string.Concat(Enumerable.Range(0, 50).Select(i => $"line {i} is this long\r\n")), scrollback: 10);
        var before = History(e).Concat(Screen(e)).ToArray();

        e.Resize(3, 3);
        e.Resize(20, 3);

        History(e).Concat(Screen(e)).Should().Equal(before);
        Feed(e, "a\r\nb\r\n");
        e.ScrollbackLineCount.Should().BeLessThanOrEqualTo(11);
    }

    [Fact]
    public void AShorterScreen_KeepsTheTopRowsInTheScrollback()
    {
        var e = Make(10, 4, "a\r\nb\r\nc\r\nd");
        e.Resize(10, 2);
        History(e).Should().Equal("a", "b");
        Screen(e).Should().Equal("c", "d");
        Cursor(e).Should().Be((1, 1));

        e.Resize(10, 4);
        Screen(e).Should().Equal("a", "b", "c", "d");
    }

    [Fact]
    public void AfterClearing_WhatWasThereDoesNotComeBack()
    {
        var e = Make(10, 3, "a\r\nb\r\nc\r\nd\r\n\u001b[H\u001b[2J$ ");
        e.Resize(12, 5);
        Screen(e).Should().Equal("$", "", "", "", "");
        Cursor(e).Should().Be((0, 2));
    }

    [Theory]
    [InlineData("\u001b[H\u001b[2J")]
    [InlineData("\u001b[H\u001b[J")]
    [InlineData("\u001b[2;1H\u001b[1J\u001b[H")]
    [InlineData("\u001b[H\u001b[L")]
    [InlineData("\u001b[H\u001b[2M")]
    [InlineData("\u001b[H\u001bM")]
    [InlineData("\u001b[2S\u001b[H")]
    [InlineData("\u001bc")]
    public void AScrollbackLineWhoseRestIsGone_IsNotJoinedToWhatComesThere(string sequence)
    {
        var e = Make(4, 2, "abcdefghijkl" + sequence + "new");
        e.Resize(12, 2);
        History(e).Concat(Screen(e)).Should().Contain("abcd").And.Contain("new");
    }

    [Fact]
    public void ALineErasedToItsEnd_IsNotJoinedToTheNextRow()
    {
        var e = Make(4, 3, "abcdef\u001b[1;3H\u001b[K");
        e.Resize(8, 3);
        Screen(e).Should().Equal("ab", "ef", "");
    }

    [Fact]
    public void WideCharacters_StayWhole_AndTheGapTheyLeaveIsNotText()
    {
        var e = Make(10, 4, "a日本語b");
        e.Resize(4, 4);
        Screen(e).Should().Equal("a日", "本語", "b", "");
        e.Resize(5, 4);
        Screen(e).Should().Equal("a日本", "語b", "", "");
        e.Resize(1, 4);
        e.Resize(10, 4);
        Screen(e).Should().Equal("a日本語b", "", "", "");
        var cells = e.GetScreenSnapshot();
        cells[0, 1].IsWide.Should().BeTrue();
        cells[0, 2].IsContinuation.Should().BeTrue();

        // The same gap, left while printing.
        e = Make(4, 4, "abc日");
        e.Resize(10, 4);
        Screen(e)[0].Should().Be("abc日");
    }

    [Fact]
    public void Colours_MoveWithTheirCharacters_AndErasedColourDoesNotWrap()
    {
        var e = Make(8, 3, "abcd\u001b[31mef\u001b[44m\u001b[K\u001b[0m\r\nx");
        e.Resize(4, 3);
        Screen(e).Should().Equal("abcd", "ef", "x");
        var cells = e.GetScreenSnapshot();
        cells[0, 3].Attribute.Foreground.Should().Be(TerminalColor.Default);
        cells[1, 0].Attribute.Foreground.Should().Be(TerminalColor.Named(1));
        cells[1, 3].Attribute.Background.Should().Be(TerminalColor.Named(4));

        e = Make(8, 3, "ab\u001b[44m\u001b[K\u001b[0m\r\nx");
        e.Resize(4, 3);
        Screen(e).Should().Equal("ab", "x", "");
    }

    [Fact]
    public void TheCursor_WaitingBehindAFullRow_CarriesOnInTheRightPlace()
    {
        var e = Make(5, 3, "abcde");
        e.Resize(10, 3);
        Cursor(e).Should().Be((0, 5));
        e.Resize(5, 3);
        Cursor(e).Should().Be((0, 4));
        Feed(e, "f");
        Screen(e).Should().Equal("abcde", "f", "");
    }

    [Fact]
    public void TheCursor_InTheMiddleOfALine_StaysOnItsCharacter()
    {
        var e = Make(12, 3, "abcdefghij\u001b[1;8H");
        e.Resize(5, 3);
        Cursor(e).Should().Be((1, 2));
        Feed(e, "H");
        Screen(e)[1].Should().Be("fgHij");
    }

    [Fact]
    public void AFullScreenProgram_IsCutAndNotRewrapped_WhileTheMainScreenBehindItIs()
    {
        var e = Make(10, 4, "abcdefgh\r\n$ \u001b[?1049h\u001b[Hfullscreen");
        e.Resize(5, 4);
        Screen(e).Should().Equal("fulls", "", "", "");

        Feed(e, "\u001b[?1049lx");
        Screen(e).Should().Equal("abcde", "fgh", "$ x", "");
    }

    [Fact]
    public void WindowsConsoleLayer_GetsNothingBackFromTheScrollback()
    {
        // It announces itself, then draws its whole screen again after a resize.
        var e = Make(4, 2, "\u001b[?9001habcdefghijkl");
        e.Resize(12, 3);
        History(e).Should().Equal("abcd");
        Screen(e).Should().Equal("efghijkl", "", "");
        Feed(e, "\u001b[Hefghijkl\u001b[K\r\nb\r\nc\r\nd");
        History(e).Should().Equal("abcd", "efghijkl");
    }

    [Fact]
    public void Positions_MoveWithTheirText()
    {
        var e = Make(10, 3, "one\r\ntwo\r\n0123456789ABCDEF\r\nend");
        var line = e.ScrollbackLineCount; // the row that starts the long line, at the top of the screen
        History(e).Should().Equal("one", "two");
        TerminalPosition[] places = [new(1, 1), new(line, 8), new(line + 1, 2), new(1, 9)];

        e.Resize(5, 3, places);

        var rows = History(e).Concat(Screen(e)).ToArray();
        rows[places[0].Line][places[0].Col].Should().Be('w');
        rows[places[1].Line][places[1].Col].Should().Be('8');
        rows[places[2].Line][places[2].Col].Should().Be('C');
        places[3].Should().Be(new TerminalPosition(1, 9), "past the end of its line, it stays there");
    }

    [Fact]
    public void AnySizes_KeepAllTheText_AndTheCursorAfterIt()
    {
        var random = new Random(882);
        for (var run = 0; run < 300; run++)
        {
            var lines = Enumerable.Range(0, random.Next(1, 12))
                .Select(i => string.Concat(Enumerable.Range(0, random.Next(0, 40)).Select(_ => random.Next(5) == 0 ? "日" : ((char)random.Next('a', 'z')).ToString())))
                .ToArray();
            var output = string.Join("\r\n", lines);
            var e = Make(random.Next(2, 30), random.Next(1, 8), output + "$", scrollback: 1000);
            for (var i = 0; i < 6; i++) e.Resize(random.Next(1, 30), random.Next(1, 8));
            e.Resize(90, 8);

            string.Join("\r\n", History(e).Concat(Screen(e))).TrimEnd().Should().Be(output.TrimEnd() + (output.EndsWith('\n') ? "\r\n$" : "$"));
            e.GetScreenSnapshot()[e.CursorRow, e.CursorCol - 1].Codepoint.Should().Be('$');
        }
    }
}
