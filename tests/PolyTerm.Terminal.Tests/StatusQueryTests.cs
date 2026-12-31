using System.Text;
using AwesomeAssertions;
using Microsoft.Extensions.Logging.Abstractions;
using Xunit;

namespace PolyTerm.Terminal.Tests;

/// <summary>Answers to a program's queries about the terminal. PowerShell on macOS and Linux hangs without them (issue #859).</summary>
public sealed class StatusQueryTests
{
    private static (TerminalEmulator Emulator, List<string> Replies) Make()
    {
        var emulator = new TerminalEmulator(10, 5, 100, NullLogger<TerminalEmulator>.Instance);
        var replies = new List<string>();
        emulator.Reply += (_, reply) => replies.Add(Encoding.ASCII.GetString(reply));
        return (emulator, replies);
    }

    [Theory]
    [InlineData("\u001b[6n", "\u001b[1;1R")]
    [InlineData("ab\r\ncde\u001b[6n", "\u001b[2;4R")]
    [InlineData("\u001b[99;99H\u001b[6n", "\u001b[5;10R")]
    [InlineData("\u001b[2;4r\u001b[3;2H\u001b[6n", "\u001b[3;2R")]
    [InlineData("\u001b[2;4r\u001b[?6h\u001b[3;2H\u001b[6n", "\u001b[2;2R")] // origin mode: from the top of the region
    [InlineData("\u001b[5n", "\u001b[0n")]
    [InlineData("\u001b[c", "\u001b[?61;22c")]
    [InlineData("\u001b[0c", "\u001b[?61;22c")]
    [InlineData("\u001b[>c", "\u001b[>0;0;0c")]
    [InlineData("\u001b[>0c", "\u001b[>0;0;0c")]
    public void IsAnswered(string output, string reply)
    {
        var (emulator, replies) = Make();
        emulator.Feed(Encoding.UTF8.GetBytes(output));

        replies.Should().Equal(reply);
    }

    [Theory]
    [InlineData("\u001b[n")]
    [InlineData("\u001b[7n")]
    [InlineData("\u001b[>4n")]
    [InlineData("\u001b[?6n")]
    [InlineData("\u001b[>6n")]
    [InlineData("\u001b[1c")]
    [InlineData("\u001b[>1c")]
    [InlineData("\u001b[=c")]
    [InlineData("\u001b[ c")]
    [InlineData("\u001b[?61;22c")] // our own answers, sent back by a program that echoes
    [InlineData("\u001b[>0;0;0$c")]
    public void AnythingElse_IsNotAnswered(string output)
    {
        var (emulator, replies) = Make();
        emulator.Feed(Encoding.UTF8.GetBytes(output));

        replies.Should().BeEmpty();
    }

    [Fact]
    public void ReceivedInPieces_IsAnsweredOnce_WhereTheCursorWasThen()
    {
        var (emulator, replies) = Make();
        emulator.Feed("ab\u001b["u8);
        emulator.Feed("6"u8);
        emulator.Feed("ncd"u8);

        replies.Should().Equal("\u001b[1;3R");
    }

    [Fact]
    public void DifferentQuestions_AreAnsweredInOrder()
    {
        var (emulator, replies) = Make();
        emulator.Feed("\u001b]7501;?\u001b\\\u001b[c\u001b[6n\u001b[>c\u001b[c"u8);

        replies.Should().Equal("\u001b]7501;?\u001b\\", "\u001b[?61;22c", "\u001b[1;1R", "\u001b[>0;0;0c", "\u001b[?61;22c");
    }

    [Fact]
    public void AfterTheLastColumn_StaysOnTheLine_AndTheNextCharacterStillWraps()
    {
        var (emulator, replies) = Make();
        emulator.Feed("0123456789\u001b[6n\u001b[cx"u8);

        replies.Should().Equal("\u001b[1;10R", "\u001b[?61;22c");
        emulator.CursorRow.Should().Be(1);
        emulator.GetScreenSnapshot()[1, 0].Codepoint.Should().Be('x');
    }
}
