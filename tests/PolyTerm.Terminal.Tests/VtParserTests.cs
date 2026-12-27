using AwesomeAssertions;
using PolyTerm.Terminal;
using PolyTerm.Terminal.Parser;
using Xunit;

namespace PolyTerm.Terminal.Tests;

public sealed class VtParserTests
{
    private readonly RecordingHandler _handler = new();
    private readonly VtParser _parser;

    public VtParserTests() => _parser = new VtParser(_handler);

    [Fact]
    public void PrintAscii_EmitsChars()
    {
        _parser.Feed("Hello"u8);
        _handler.Printed.Should().Equal('H', 'e', 'l', 'l', 'o');
    }

    [Fact]
    public void Lf_EmitsExecute()
    {
        _parser.Feed("\n"u8);
        _handler.Executed.Should().Contain(0x0A);
    }

    [Fact]
    public void CsiCursorUp_Dispatched()
    {
        _parser.Feed("\x1b[3A"u8); // CSI 3 A = cursor up 3
        _handler.CsiDispatches.Should().ContainSingle();
        var d = _handler.CsiDispatches[0];
        d.Final.Should().Be((byte)'A');
        d.Params.Should().Equal([3]);
    }

    [Fact]
    public void CsiSgr_Reset_Dispatched()
    {
        _parser.Feed("\x1b[0m"u8);
        _handler.CsiDispatches.Should().ContainSingle(d => d.Final == (byte)'m' && d.Params[0] == 0);
    }

    [Fact]
    public void EscSaveCursor_Dispatched()
    {
        _parser.Feed([0x1B, (byte)'7']); // "\x1b7" is greedy (parses U+01B7), must use bytes
        _handler.EscDispatches.Should().ContainSingle(d => d.Final == (byte)'7');
    }

    [Fact]
    public void Osc_TitleSet_Dispatched()
    {
        _parser.Feed("\x1b]2;My Title\x07"u8);
        _handler.OscDispatches.Should().ContainSingle(d => d.Code == 2 && d.Data == "My Title");
    }

    [Fact]
    public void Utf8_MultiByte_PrintsRune()
    {
        // U+00E9 = é = 0xC3 0xA9
        _parser.Feed([0xC3, 0xA9]);
        _handler.PrintedRunes.Should().Contain(0xE9);
    }

    [Fact]
    public void CsiWithMultipleParams()
    {
        _parser.Feed("\x1b[1;31m"u8); // SGR bold red
        var d = _handler.CsiDispatches.Should().ContainSingle().Subject;
        d.Final.Should().Be((byte)'m');
        d.Params.Should().Equal([1, 31]);
    }

    /// <summary>
    /// The '?' private-parameter-prefix byte used by every DEC private mode (DECCKM, DECOM, alt-screen
    /// 1047/1049, DECTCEM cursor visibility, bracketed paste 2004, ...) was previously discarded by
    /// AccumulateParam instead of being recorded as an intermediate, so TerminalEmulator.ApplyMode's
    /// "isPrivate" check (which reads intermediates[0] == '?') could never be true for any private mode
    /// - found while implementing issue #75's DECCKM. CsiEntry now special-cases the <=>? byte range.
    /// </summary>
    [Fact]
    public void CsiPrivateModePrefix_IsCapturedAsAnIntermediate()
    {
        _parser.Feed("\x1b[?25h"u8); // DECTCEM show cursor
        var d = _handler.CsiDispatches.Should().ContainSingle().Subject;
        d.Final.Should().Be((byte)'h');
        d.Params.Should().Equal([25]);
        d.Intermediates.Should().Equal((byte)'?');
    }

    [Fact]
    public void CsiWithoutPrivatePrefix_HasNoIntermediates()
    {
        _parser.Feed("\x1b[4h"u8); // IRM — no '?' prefix, a different mode namespace entirely
        var d = _handler.CsiDispatches.Should().ContainSingle().Subject;
        d.Intermediates.Should().BeEmpty();
    }

    [Theory]
    [InlineData(new byte[] { 0xED, 0xA0, 0x80 })]       // U+D800, the first surrogate
    [InlineData(new byte[] { 0xED, 0xBF, 0xBF })]       // U+DFFF, the last
    [InlineData(new byte[] { 0xF4, 0x90, 0x80, 0x80 })] // one past the end of Unicode
    [InlineData(new byte[] { 0xC0, 0x8A })]             // a newline written with one byte too many
    [InlineData(new byte[] { 0xE0, 0x80, 0x9B })]       // ESC with two too many
    [InlineData(new byte[] { 0xF0, 0x8F, 0xBF, 0xBF })] // U+FFFF with one too many
    public void InvalidUtf8_PrintsTheReplacementCharacter(byte[] bytes)
    {
        _parser.Feed(bytes);
        _handler.PrintedRunes.Should().Equal(0xFFFD);
    }

    [Theory]
    [InlineData("\u0080")]
    [InlineData("\u0800")]
    [InlineData("\uD7FF")]
    [InlineData("\uE000")]
    [InlineData("\U00010000")]
    [InlineData("\U0010FFFF")]
    public void ValidUtf8_AtTheEdges_IsPrintedAsItIs(string text)
    {
        _parser.Feed(System.Text.Encoding.UTF8.GetBytes(text));
        _handler.PrintedRunes.Should().Equal(char.ConvertToUtf32(text, 0));
    }

    [Fact]
    public void CsiParameter_TooBigForAnInt_IsCappedAndNotNegative()
    {
        _parser.Feed("\x1b[99999999999999999999;7H"u8);
        _handler.CsiDispatches.Should().ContainSingle().Which.Params.Should().Equal([65535, 7]);
    }

    [Fact]
    public void OscThatNeverEnds_IsNotKept_AndTheNextOneWorks()
    {
        var chunk = new byte[1024 * 1024];
        Array.Fill(chunk, (byte)'x');
        _parser.Feed("\x1b]0;"u8);

        var before = GC.GetAllocatedBytesForCurrentThread();
        for (var i = 0; i < 8; i++) _parser.Feed(chunk);
        (GC.GetAllocatedBytesForCurrentThread() - before).Should().BeLessThan(1024 * 1024);

        _parser.Feed([0x07, .. "\x1b]0;short"u8, 0x07]);
        _handler.OscDispatches.Should().Equal((0, "short"));
    }
}

// ─── Test double ──────────────────────────────────────────────────────────────

internal sealed class RecordingHandler : IVtHandler
{
    public List<char> Printed { get; } = [];
    public List<int> PrintedRunes { get; } = [];
    public List<byte> Executed { get; } = [];
    public List<(byte Final, int[] Params, byte[] Intermediates)> CsiDispatches { get; } = [];
    public List<(byte Final, byte[] Intermediates)> EscDispatches { get; } = [];
    public List<(int Code, string Data)> OscDispatches { get; } = [];

    public void Print(char ch) => Printed.Add(ch);
    public void PrintRune(int codepoint) => PrintedRunes.Add(codepoint);
    public void Execute(byte b) => Executed.Add(b);

    public void CsiDispatch(ReadOnlySpan<int> parameters, ReadOnlySpan<byte> intermediates, byte finalByte) =>
        CsiDispatches.Add((finalByte, parameters.ToArray(), intermediates.ToArray()));

    public void EscDispatch(ReadOnlySpan<byte> intermediates, byte finalByte) =>
        EscDispatches.Add((finalByte, intermediates.ToArray()));

    public void OscDispatch(int code, string data) =>
        OscDispatches.Add((code, data));
}
