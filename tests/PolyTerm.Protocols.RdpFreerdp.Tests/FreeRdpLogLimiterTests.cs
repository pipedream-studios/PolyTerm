using AwesomeAssertions;
using Xunit;

namespace PolyTerm.Protocols.RdpFreerdp.Tests;

/// <summary>Collapsing repeats in FreeRDP's log (issue #355).</summary>
public sealed class FreeRdpLogLimiterTests
{
    private static readonly TimeSpan Window = FreeRdpLogLimiter.Window;

    private readonly FreeRdpLogLimiter _limiter = new();

    [Theory]
    [InlineData(FreeRdpLogLevels.Error, FreeRdpLogLimiter.Burst)]
    [InlineData(FreeRdpLogLevels.Info, FreeRdpLogLimiter.Burst)]
    [InlineData(FreeRdpLogLevels.Debug, FreeRdpLogLimiter.VerboseBurst)]
    [InlineData(FreeRdpLogLevels.Trace, FreeRdpLogLimiter.VerboseBurst)]
    public void ALine_GetsABurstThrough_AndTheRestAreCounted(int level, int burst)
    {
        var admitted = Send(burst + 25, level, at: TimeSpan.Zero);

        admitted.Should().Be(burst);
        var summary = _limiter.EndWindows(Window).Should().ContainSingle().Which;
        summary.Held.Should().Be(25);
        summary.Over.Should().Be(Window);
        summary.Last.Text.Should().Be($"message {burst + 24}", "the report shows the latest one");
    }

    [Fact]
    public void ALineWithinItsBurst_IsNotReported()
    {
        Send(FreeRdpLogLimiter.Burst, FreeRdpLogLevels.Error, TimeSpan.Zero);

        _limiter.EndWindows(Window).Should().BeEmpty();
    }

    [Fact]
    public void LinesAreCountedApart_ByTagLineAndLevel()
    {
        Send(FreeRdpLogLimiter.Burst + 1, FreeRdpLogLevels.Error, TimeSpan.Zero, "one.tag", line: 1);

        Send(1, FreeRdpLogLevels.Error, TimeSpan.Zero, "one.tag", line: 2).Should().Be(1);
        Send(1, FreeRdpLogLevels.Error, TimeSpan.Zero, "other.tag", line: 1).Should().Be(1);
        Send(1, FreeRdpLogLevels.Warn, TimeSpan.Zero, "one.tag", line: 1).Should().Be(1);
        Send(1, FreeRdpLogLevels.Error, TimeSpan.Zero, "one.tag", line: 1).Should().Be(0);
    }

    [Fact]
    public void AWindowIsNotEndedEarly()
    {
        Send(FreeRdpLogLimiter.Burst + 1, FreeRdpLogLevels.Error, TimeSpan.Zero);

        _limiter.EndWindows(Window - TimeSpan.FromMilliseconds(1)).Should().BeEmpty();
        Send(1, FreeRdpLogLevels.Error, Window - TimeSpan.FromMilliseconds(1)).Should().Be(0);
    }

    [Fact]
    public void AFloodThatCarriesOn_IsOneReportPerWindow()
    {
        Send(500, FreeRdpLogLevels.Error, TimeSpan.Zero);
        _limiter.EndWindows(Window).Should().ContainSingle();

        for (var window = 1; window <= 3; window++)
        {
            Send(500, FreeRdpLogLevels.Error, Window * window).Should().Be(0);
            _limiter.EndWindows(Window * (window + 1)).Should().ContainSingle().Which.Held.Should().Be(500);
        }
    }

    [Fact]
    public void ALineThatCalmsDown_IsLoggedAgain()
    {
        Send(500, FreeRdpLogLevels.Error, TimeSpan.Zero);
        _limiter.EndWindows(Window);

        // Still held back in the window after the flood, but within the burst, so the next one is normal.
        Send(2, FreeRdpLogLevels.Error, Window).Should().Be(0);
        _limiter.EndWindows(Window * 2).Should().ContainSingle().Which.Held.Should().Be(2);
        Send(2, FreeRdpLogLevels.Error, Window * 2).Should().Be(2);
    }

    [Fact]
    public void ALineThatStops_IsForgotten()
    {
        Send(500, FreeRdpLogLevels.Error, TimeSpan.Zero);
        _limiter.EndWindows(Window);

        _limiter.EndWindows(Window * 2).Should().BeEmpty();

        Send(1, FreeRdpLogLevels.Error, Window * 2).Should().Be(1);
    }

    [Fact]
    public void AMessageAfterTheWindow_BringsTheReportWithIt()
    {
        Send(FreeRdpLogLimiter.Burst + 3, FreeRdpLogLevels.Error, TimeSpan.Zero);

        var message = new FreeRdpLogMessage(FreeRdpLogLevels.Error, "a.tag", "f", 1, "later");
        var admitted = _limiter.Admit(message, Window * 3, out var ended);

        admitted.Should().BeFalse("the line went over in its last window");
        ended.Should().NotBeNull();
        ended!.Value.Held.Should().Be(3);
    }

    [Fact]
    public void EndingEveryWindow_ReportsWhatIsHeldRightAway()
    {
        Send(FreeRdpLogLimiter.Burst + 4, FreeRdpLogLevels.Error, TimeSpan.Zero);

        _limiter.EndWindows(TimeSpan.FromSeconds(1), all: true).Should().ContainSingle().Which.Held.Should().Be(4);
    }

    private int Send(int count, int level, TimeSpan at, string tag = "a.tag", int line = 1)
    {
        var admitted = 0;
        for (var i = 0; i < count; i++)
        {
            if (_limiter.Admit(new FreeRdpLogMessage(level, tag, "f", line, $"message {i}"), at, out _))
                admitted++;
        }

        return admitted;
    }
}
