using System.Text;
using AwesomeAssertions;
using Microsoft.Extensions.Logging.Abstractions;
using PolyTerm.Tests.Fuzzing;
using Xunit;

namespace PolyTerm.Terminal.Tests;

/// <summary>
/// Whatever a server, or a file shown in a terminal, sends (issue #770), the emulator takes it: no exception, the cursor
/// stays on the screen and every cell holds a character that can be drawn.
/// </summary>
public sealed class TerminalFuzzTests(ITestOutputHelper output)
{
    [Fact]
    public void Output()
    {
        byte[][] samples =
        [
            "\u001b[1;32muser@host\u001b[0m:\u001b[34m~\u001b[0m$ ls -la\r\ntotal 12\r\n\u001b]0;title\u0007\u001b[?2004h"u8.ToArray(),
            "\u001b[?1049h\u001b[2J\u001b[1;24r\u001b[H\u001b[38;5;208mvim\u001b[48;2;10;20;30m \u001b[24;1H-- INSERT --\u001b[K\u001b[?25l\u001b[?1049l"u8.ToArray(),
            "\u001b7\u001b[5;10r\u001b[?6h\u001b[3L\u001b[2M\u001b[4P\u001b[4@\u001b[5X\u001b[2S\u001b[2T\u001bM\u001bD\u001bE\u001b8\u001bc"u8.ToArray(),
            Encoding.UTF8.GetBytes("日本語 👍 é\r\n\u001b[4h日\u001b[4l\u001b[20h\n\u001b[20l"),
            "\u001bP1$r0m\u001b\\\u001b]52;c;aGk=\u001b\\\u001b(B\u001b[>c\u001b[!p"u8.ToArray(),
        ];
        Fuzzer.Run("terminal output", samples, 40_000, bytes =>
        {
            var emulator = new TerminalEmulator(20, 6, 50, NullLogger<TerminalEmulator>.Instance);
            emulator.Feed(bytes.AsSpan(0, bytes.Length / 2));
            emulator.Resize(9, 4);
            emulator.Feed(bytes.AsSpan(bytes.Length / 2));
            emulator.CursorCol.Should().BeInRange(0, emulator.Cols - 1);
            emulator.CursorRow.Should().BeInRange(0, emulator.Rows - 1);
            foreach (var cell in emulator.GetScreenSnapshot()) _ = char.ConvertFromUtf32(cell.Codepoint);
            for (var i = 0; i < emulator.ScrollbackLineCount; i++)
                foreach (var cell in emulator.GetScrollbackLine(i)) _ = char.ConvertFromUtf32(cell.Codepoint);
            return true;
        }, output,
        [
            "\u001b[", "\u001b", "\u001b]", "\u001bP", "\u001b[?", ";", "\u001b[?6h", "\u001b[?7l", "\u001b[4h", "\u001b[20h", "\u001b[?1049h", "\u001b[?1049l", "\u001b[?47h", "\u001b7", "\u001b8", "\u001bc", "\u001bM", "\u001bD",
            "\u001b[3;5r", "\u001b[50;60r", "\u001b[5;2r", "\u001b[99X", "\u001b[99P", "\u001b[99@", "\u001b[99L", "\u001b[99M", "\u001b[99S", "\u001b[99T", "\u001b[99;99H", "\u001b[H", "\u001b[J", "\u001b[1J", "\u001b[K", "\u001b[1K",
            "\n", "\r", "\t", "\b", "日", "👍", "\u001b\\", "\a",
        ]);
    }
}
