using System.Text;
using AwesomeAssertions;
using PolyTerm.App.McpBridge;
using Xunit;

namespace PolyTerm.App.Tests;

/// <summary>
/// Covers <see cref="TerminalOutputBuffer"/>'s escape-sequence stripping - the text MCP clients get back
/// from terminal_execute/terminal_read. ESC used to be dropped as a control character before the
/// stripping regex ran, so sequences were never matched and their parameter text leaked through.
/// </summary>
public sealed class TerminalOutputBufferTests
{
    private static string[] Feed(params string[] chunks)
    {
        var buffer = new TerminalOutputBuffer();
        foreach (var chunk in chunks)
            buffer.Append(Encoding.UTF8.GetBytes(chunk));
        return buffer.GetRecentLines(100);
    }

    [Fact]
    public void BashPrompt_WithBracketedPasteTitleAndColours_IsStrippedToPlainText()
    {
        // Captured from a real Debian bash session over SSH (the default PS1 with colour + xterm title).
        var lines = Feed("\x1B[?2004h\x1B]0;rob@destiny: ~\x07\x1B[01;32mrob@destiny\x1B[00m:\x1B[01;34m~\x1B[00m$ hostname\r\n\x1B[?2004ldestiny\r\n");

        lines.Should().Equal("rob@destiny:~$ hostname", "destiny");
    }

    [Fact]
    public void OscTerminatedByStringTerminator_IsStripped()
    {
        Feed("\x1B]2;some title\x1B\\after\n").Should().Equal("after");
    }

    [Fact]
    public void UnterminatedOsc_IsStrippedToEndOfLine()
    {
        Feed("before\x1B]0;never terminated\n").Should().Equal("before");
    }

    [Fact]
    public void CharsetDesignation_IsStripped()
    {
        // tput sgr0 on many terminfo entries emits ESC ( B alongside the SGR reset.
        Feed("\x1B[1mbold\x1B(B\x1B[m plain\n").Should().Equal("bold plain");
    }

    /// <summary>Only the ESC of these used to go, so PowerShell 7's prompt read "=PS /home/me>" (issue #878).</summary>
    [Theory]
    [InlineData("\x1B=")]   // keypad mode on
    [InlineData("\x1B>")]   // keypad mode off
    [InlineData("\x1B" + "7")] // save the cursor
    [InlineData("\x1B" + "8")] // restore the cursor
    [InlineData("\x1B" + "c")] // reset
    [InlineData("\x1BM")]   // up a line
    [InlineData("\x1B#8")]  // screen alignment test
    [InlineData("\x1B%G")]  // switch to UTF-8
    [InlineData("\x1B(%5")] // a character set with a two-character name
    public void ShortEscapeCode_IsStrippedWhole_HoweverItArrives(string code)
    {
        Feed($"a{code}PS /home/me>\n").Should().Equal("aPS /home/me>");

        for (var split = 1; split < code.Length; split++)
            Feed("a" + code[..split], code[split..] + "PS /home/me>\n").Should().Equal("aPS /home/me>");

        var buffer = new TerminalOutputBuffer();
        buffer.Append(Encoding.UTF8.GetBytes($"\x1B[?1h{code}PS /home/me> "));
        buffer.PendingLine.Should().Be("PS /home/me> ");
    }

    [Fact]
    public void EscapeSequenceSplitAcrossAppendCalls_IsStillStripped()
    {
        Feed("x\x1B[01;", "32mgreen\x1B[0m\n").Should().Equal("xgreen");
    }

    [Fact]
    public void WindowsConhostOutput_PositionedWithCursorMoves_IsSplitIntoLines()
    {
        // Captured from Windows 11 OpenSSH (cmd under ConPTY) running "hostname & whoami & ver": after the
        // first "\r\n", conhost moves to later rows with ESC[row;colH instead of emitting newlines.
        var lines = Feed(
            "hostname & whoami & ver\r\nTengen\r\n\x1B]0;Administrator: C:\\WINDOWS\\system32\\conhost.exe - whoami  \x07\x1B[?25ltengen\\ulgri" +
            "\x1B[8;1HMicrosoft Windows [Version 10.0.26200.9711]\x1B[10;1Hulgri@TENGEN C:\\Users\\ulgri>\n");

        lines.Should().Equal(
            "hostname & whoami & ver",
            "Tengen",
            "tengen\\ulgri",
            "Microsoft Windows [Version 10.0.26200.9711]",
            "ulgri@TENGEN C:\\Users\\ulgri>");
    }

    [Fact]
    public void CursorMovesWithNoPendingText_DoNotProduceBlankLines()
    {
        Feed("\x1B[H\x1B[2;1H\x1B[3;1Htext\n").Should().Equal("text");
    }

    [Fact]
    public void PrivateModeSequencesEndingInH_AreNotTreatedAsRowMoves()
    {
        // ESC[?1049h etc. end in lowercase h, but make sure nothing private-mode commits mid-line either.
        Feed("a\x1B[?1049hb\x1B[?25hc\n").Should().Equal("abc");
    }

    [Fact]
    public void OtherControlCharacters_AreStillDropped_ButTabsKept()
    {
        Feed("a\tb\u0008c\u0000d\n").Should().Equal("a\tbcd");
    }

    /// <summary>Each move used to clean everything since the last line again, so twice the output took four times as long (issue #770).</summary>
    [Fact]
    public void CursorMovesWithNoText_DoNotPileUp()
    {
        var buffer = new TerminalOutputBuffer();
        var moves = Encoding.UTF8.GetBytes(string.Concat(Enumerable.Repeat("\x1B[H", 20_000)));

        var before = GC.GetAllocatedBytesForCurrentThread();
        buffer.Append(moves);

        (GC.GetAllocatedBytesForCurrentThread() - before).Should().BeLessThan(32 * 1024 * 1024);
        buffer.PendingLine.Should().BeEmpty();
        buffer.TotalLinesWritten.Should().Be(0);
    }

    [Fact]
    public void ALineThatNeverEnds_IsSplit_AndNothingIsLost()
    {
        var buffer = new TerminalOutputBuffer();
        for (var i = 0; i < 3; i++) buffer.Append(Encoding.UTF8.GetBytes(new string('x', 50_000)));

        var lines = buffer.GetRecentLines(10);
        lines.Should().HaveCount(2).And.OnlyContain(line => line.Length == TerminalOutputBuffer.MaxLineLength);
        (lines.Sum(line => line.Length) + buffer.PendingLine.Length).Should().Be(150_000);
    }

    [Fact]
    public void AnEscapeStringTooLongForOneLine_IsStillStripped()
    {
        Feed("before\x1B]1337;", new string('x', TerminalOutputBuffer.MaxLineLength * 3), "\x07" + "after\n").Should().Equal("before", "after");
    }

    [Fact]
    public void TheOldestLinesGo_WhenThereIsTooMuchText()
    {
        var buffer = new TerminalOutputBuffer();
        var line = Encoding.UTF8.GetBytes(new string('x', 60_000) + "\n");
        for (var i = 0; i < 300; i++) buffer.Append(line);

        var kept = buffer.GetRecentLines(5000);
        kept.Sum(text => (long)text.Length).Should().BeInRange(TerminalOutputBuffer.MaxChars - 60_000, TerminalOutputBuffer.MaxChars);
        buffer.TotalLinesWritten.Should().Be(300);
        buffer.GetLinesSince(298).Should().HaveCount(2);
    }
}
