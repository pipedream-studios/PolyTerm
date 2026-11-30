using System.Diagnostics;
using AwesomeAssertions;
using Microsoft.Extensions.Logging;
using Xunit;

namespace PolyTerm.Protocols.RdpFreerdp.Tests;

/// <summary>What FreeRDP's log looks like once it's in PolyTerm's (issue #355).</summary>
public sealed class FreeRdpLogForwarderTests
{
    private static readonly TimeSpan Timeout = TimeSpan.FromSeconds(10);

    [Fact]
    public void LogsUnderTheTag_WithTheFunction()
    {
        var factory = new RecordingLoggerFactory();
        using var forwarder = Frozen(factory);

        forwarder.Receive(new(FreeRdpLogLevels.Warn, "com.freerdp.crypto", "tls_verify_certificate", 7, "[DANGER] {0} %s"));
        forwarder.Flush(Timeout).Should().BeTrue();

        factory.Entries.Should().ContainSingle().Which.Should().Be(
            ("FreeRDP.com.freerdp.crypto", LogLevel.Warning, "tls_verify_certificate: [DANGER] {0} %s"));
    }

    [Theory]
    [InlineData(FreeRdpLogLevels.Trace, LogLevel.Trace)]
    [InlineData(FreeRdpLogLevels.Debug, LogLevel.Debug)]
    [InlineData(FreeRdpLogLevels.Info, LogLevel.Information)]
    [InlineData(FreeRdpLogLevels.Warn, LogLevel.Warning)]
    [InlineData(FreeRdpLogLevels.Error, LogLevel.Error)]
    [InlineData(FreeRdpLogLevels.Fatal, LogLevel.Error)]
    public void MapsEachLevel(int wlogLevel, LogLevel expected)
    {
        var factory = new RecordingLoggerFactory();
        using var forwarder = Frozen(factory);

        forwarder.Receive(new(wlogLevel, "a.tag", "f", 1, "text"));
        forwarder.Flush(Timeout).Should().BeTrue();

        factory.Entries.Should().ContainSingle().Which.Level.Should().Be(expected);
    }

    // The wording of FreeRDP 3's own two debug messages that print the secret.
    [Theory]
    [InlineData(FreeRdpLogLevels.Debug, "ServerAutoReconnectCookie: Version: 1 LogonId: 2 SecurityVerifier: 0A0B")]
    [InlineData(FreeRdpLogLevels.Debug, "ClientAutoReconnectCookie: Version: 1 LogonId: 2 ArcRandomBits: 0A0B")]
    [InlineData(FreeRdpLogLevels.Trace, "ServerAutoReconnectCookie: Version: 1 LogonId: 2 SecurityVerifier: 0A0B")]
    public void NeverLogsTheReconnectSecret(int level, string text)
    {
        var factory = new RecordingLoggerFactory();
        using var forwarder = Frozen(factory);

        forwarder.Receive(new(level, "com.freerdp.core.info", "rdp_read_server_auto_reconnect_cookie", 201, text));
        forwarder.Receive(new(level, "com.freerdp.core.info", "rdp_recv_logon_info_v2", 1223, "LogonInfoV2: SessionId: 1"));
        forwarder.Flush(Timeout).Should().BeTrue();

        factory.Entries.Should().ContainSingle("the rest of that logger's output stays")
            .Which.Message.Should().Contain("LogonInfoV2");
    }

    [Fact]
    public void KeepsAnErrorAboutTheCookie()
    {
        var factory = new RecordingLoggerFactory();
        using var forwarder = Frozen(factory);

        forwarder.Receive(new(FreeRdpLogLevels.Error, "com.freerdp.core.info", "f", 193, "ServerAutoReconnectCookie.cbLen != 28"));
        forwarder.Flush(Timeout).Should().BeTrue();

        factory.Entries.Should().ContainSingle().Which.Message.Should().Contain("cbLen != 28");
    }

    [Fact]
    public void ReportsRepeatsWithACountAndTheLastOne()
    {
        var factory = new RecordingLoggerFactory();
        using var forwarder = Frozen(factory);

        for (var i = 0; i < 500; i++)
            forwarder.Receive(new(FreeRdpLogLevels.Error, "com.winpr.file", "map_posix_err", 1, $"Missing ERRNO mapping {i}"));
        forwarder.Flush(Timeout).Should().BeTrue();

        var entries = factory.Entries.ToArray();
        entries.Should().HaveCount(FreeRdpLogLimiter.Burst + 1);
        entries[^1].Should().Be(("FreeRDP.com.winpr.file", LogLevel.Error,
            "map_posix_err: 490 more from the same line in 0 s weren't logged. The last: Missing ERRNO mapping 499"));
    }

    [Fact]
    public async Task ReportsAFloodThatStopped_AfterWhatCameBeforeIt()
    {
        var factory = new RecordingLoggerFactory();
        // The logger is held up, so the window ends with the burst still waiting to be logged.
        factory.Gate.Reset();
        var now = TimeSpan.Zero;
        using var forwarder = new FreeRdpLogForwarder(factory, () => now);
        for (var i = 0; i < 50; i++)
            forwarder.Receive(new(FreeRdpLogLevels.Error, "a.tag", "f", 1, "text"));

        now = FreeRdpLogLimiter.Window + TimeSpan.FromSeconds(2);
        factory.Gate.Set();

        var waited = Stopwatch.StartNew();
        while (factory.Entries.Count <= FreeRdpLogLimiter.Burst && waited.Elapsed < Timeout)
            await Task.Delay(50, TestContext.Current.CancellationToken);
        var messages = factory.Entries.Select(e => e.Message).ToArray();
        messages.Should().HaveCount(FreeRdpLogLimiter.Burst + 1);
        messages[..^1].Should().AllBe("f: text");
        messages[^1].Should().StartWith("f: 40 more from the same line");
    }

    [Fact]
    public async Task NeverBlocks_WhenTheLoggerDoes_AndSaysWhatItDropped()
    {
        var ct = TestContext.Current.CancellationToken;
        var factory = new RecordingLoggerFactory();
        factory.Gate.Reset();
        var now = TimeSpan.Zero;
        using var forwarder = new FreeRdpLogForwarder(factory, () => now, capacity: 5);

        // A different line each time, so none of them is held back as a repeat.
        var received = Task.Run(() =>
        {
            for (var line = 0; line < 1000; line++)
                forwarder.Receive(new(FreeRdpLogLevels.Error, "a.tag", "f", line, "text"));
        }, ct);

        await received.WaitAsync(Timeout, ct);
        now = TimeSpan.FromSeconds(2);
        factory.Gate.Set();

        var waited = Stopwatch.StartNew();
        while (!factory.Entries.Any(e => e.Category == "FreeRDP") && waited.Elapsed < Timeout)
            await Task.Delay(50, ct);
        var report = factory.Entries.Single(e => e.Category == "FreeRDP");
        report.Level.Should().Be(LogLevel.Warning);
        report.Message.Should().MatchRegex(@"^99\d FreeRDP log messages were dropped");
    }

    [Fact]
    public void ReceivingAfterDispose_DoesNothing()
    {
        var forwarder = Frozen(new RecordingLoggerFactory());
        forwarder.Dispose();

        var act = () => forwarder.Receive(new(FreeRdpLogLevels.Error, "a.tag", "f", 1, "text"));

        act.Should().NotThrow();
    }

    /// <summary>A forwarder whose clock stands still, so only <c>Flush</c> ends a window.</summary>
    private static FreeRdpLogForwarder Frozen(ILoggerFactory factory) => new(factory, () => TimeSpan.Zero);
}
