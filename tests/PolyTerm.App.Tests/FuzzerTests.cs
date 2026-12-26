using System.Text;
using AwesomeAssertions;
using PolyTerm.Tests.Fuzzing;
using Xunit;

namespace PolyTerm.App.Tests;

/// <summary>The fuzzer the parser tests run on (issue #770) finds failures, and makes the same inputs every time.</summary>
public sealed class FuzzerTests(ITestOutputHelper output)
{
    private static readonly byte[][] s_samples = [Encoding.ASCII.GetBytes("width=10 height=20")];

    [Fact]
    public void AnException_IsReported_WithTheShortestInput()
    {
        var run = () => Fuzzer.Run("test", s_samples, 2000, bytes =>
        {
            if (bytes.AsSpan().IndexOf("99999999999"u8) >= 0) throw new OverflowException("too big");
            return true;
        }, output);

        run.Should().Throw<Exception>().Which.Message.Should().Contain("1 different failure(s)").And.Contain("OverflowException").And.Contain("11 bytes in Base64: OTk5OTk5OTk5OTk=");
    }

    [Fact]
    public void TooMuchMemory_IsReported()
    {
        var run = () => Fuzzer.Run("test", s_samples, 2000, bytes => new byte[bytes.Length > 100 ? 2_000_000 : 1].Length > 0, output, maxAllocated: 1_000_000);

        run.Should().Throw<Exception>().Which.Message.Should().Contain("too much memory");
    }

    [Fact]
    public void AParserThatRefusesEverything_IsReported()
    {
        var run = () => Fuzzer.Run("test", s_samples, 500, _ => false, output);

        run.Should().Throw<Exception>().Which.Message.Should().Contain("refused nearly everything");
    }

    [Fact]
    public void AHang_IsReported_WithTheInput()
    {
        using var finish = new ManualResetEventSlim();
        var run = () => Fuzzer.Run("test", s_samples, 500, _ =>
        {
            finish.Wait();
            return true;
        }, output, hangAfter: TimeSpan.FromMilliseconds(100));

        try { run.Should().Throw<Exception>().Which.Message.Should().Contain("hung on input 0 of seed").And.Contain("width=10 height=20"); }
        finally { finish.Set(); }
    }

    [Fact]
    public void TheSameSeed_MakesTheSameInputs()
    {
        byte[][] pieces = [[1, 2, 3], [(byte)' ', (byte)'a']];
        List<string> Inputs() => [.. Enumerable.Range(0, 200).Select(i => Convert.ToHexString(Fuzzer.Damaged(s_samples, pieces, 4096, new Random(i))))];

        Inputs().Should().Equal(Inputs()).And.Subject.Distinct().Should().HaveCountGreaterThan(150);
    }
}
