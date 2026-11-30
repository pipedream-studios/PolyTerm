using AwesomeAssertions;
using Microsoft.Extensions.Logging;
using Xunit;

namespace PolyTerm.Protocols.RdpFreerdp.Tests;

/// <summary>How FreeRDP's levels line up with PolyTerm's (issue #355).</summary>
public sealed class FreeRdpLogLevelsTests
{
    [Theory]
    [InlineData("TRACE", LogLevel.Trace)]
    [InlineData("debug", LogLevel.Debug)]
    [InlineData("Info", LogLevel.Information)]
    [InlineData("WARN", LogLevel.Warning)]
    [InlineData("ERROR", LogLevel.Error)]
    [InlineData("FATAL", LogLevel.Error)]
    [InlineData("OFF", LogLevel.None)]
    public void ReadsWlogLevelAsFreeRdpDoes(string value, LogLevel expected) =>
        FreeRdpLogLevels.FromVariable(value).Should().Be(expected);

    [Theory]
    [InlineData(null)]
    [InlineData("")]
    [InlineData("Warning")] // PolyTerm's spelling, not FreeRDP's
    [InlineData(" DEBUG")]
    public void IgnoresWhatFreeRdpWouldIgnore(string? value) =>
        FreeRdpLogLevels.FromVariable(value).Should().BeNull();

    [Theory]
    [InlineData(LogLevel.Trace, FreeRdpLogLevels.Trace)]
    [InlineData(LogLevel.Debug, FreeRdpLogLevels.Debug)]
    [InlineData(LogLevel.Information, FreeRdpLogLevels.Info)]
    [InlineData(LogLevel.Warning, FreeRdpLogLevels.Warn)]
    [InlineData(LogLevel.Error, FreeRdpLogLevels.Error)]
    [InlineData(LogLevel.Critical, FreeRdpLogLevels.Off)] // nothing of FreeRDP's is logged as Critical
    [InlineData(LogLevel.None, FreeRdpLogLevels.Off)]
    public void AsksFreeRdpForNoMoreThanIsLogged(LogLevel minimum, int expected)
    {
        var logger = new RecordingLoggerFactory(minimum).CreateLogger(FreeRdpLogLevels.Category);

        FreeRdpLogLevels.LowestEnabled(logger).Should().Be(expected);
    }
}
