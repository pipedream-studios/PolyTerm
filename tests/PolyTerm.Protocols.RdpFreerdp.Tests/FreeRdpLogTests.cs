using System.Net;
using System.Net.Sockets;
using AwesomeAssertions;
using Microsoft.Extensions.Logging;
using Xunit;
using static PolyTerm.Protocols.RdpFreerdp.Tests.RdpStandInServer;

[assembly: AssemblyFixture(typeof(PolyTerm.Protocols.RdpFreerdp.Tests.FreeRdpLogCapture))]

namespace PolyTerm.Protocols.RdpFreerdp.Tests;

/// <summary>
/// Sets up the forwarding of FreeRDP's log for the whole test run. It belongs to the process, and can't
/// be set up while another test has FreeRDP running (see <see cref="FreeRdpLog.Install"/>), so it
/// happens before any of them.
/// </summary>
public sealed class FreeRdpLogCapture
{
    public FreeRdpLogCapture()
    {
        if (NativeMethods.TryLoadLibrary())
            FreeRdpLog.Install(Factory);
    }

    internal RecordingLoggerFactory Factory { get; } = new();
}

/// <summary>FreeRDP's log reaching PolyTerm's, through the real shim (issue #355).</summary>
public sealed class FreeRdpLogTests(FreeRdpLogCapture capture)
{
    private static readonly TimeSpan Timeout = TimeSpan.FromSeconds(20);

    [Fact]
    public async Task WhatFreeRdpLogs_ArrivesUnderItsOwnTags()
    {
        var entries = await ConnectAndFreeAgainstClosedPortAsync(TestContext.Current.CancellationToken);

        entries.Should().Contain(e => e.Category.StartsWith("FreeRDP.com.freerdp.", StringComparison.Ordinal)
            && e.Level == LogLevel.Error);
        entries.Should().Contain(e => e.Category.StartsWith("FreeRDP.com.", StringComparison.Ordinal)
            && e.Level == LogLevel.Debug, "the level asked of FreeRDP follows the logger's");
        entries.Should().NotContain(e => e.Message.Contains("not-a-real-password", StringComparison.Ordinal));
    }

    /// <summary>
    /// FreeRDP 3.32+ checks that the client context starts with <c>rdpClientContext</c> and logs
    /// <c>[APPLICATION BUG]</c> if <c>ContextSize</c> is smaller (issue #429). Older FreeRDP builds without
    /// that check still exercise the connect/free path cleanly.
    /// </summary>
    [Fact]
    public async Task ConnectAndFree_LogsNoApplicationBug()
    {
        var entries = await ConnectAndFreeAgainstClosedPortAsync(TestContext.Current.CancellationToken);

        entries.Should().NotContain(
            e => e.Message.Contains("APPLICATION BUG", StringComparison.Ordinal),
            "FreeRDP flags API misuse such as a context not based on rdpClientContext with this (issue #429)");
    }

    private async Task<(string Category, LogLevel Level, string Message)[]> ConnectAndFreeAgainstClosedPortAsync(
        CancellationToken ct)
    {
        SkipIfNoShim();
        Assert.SkipWhen(
            !string.IsNullOrEmpty(Environment.GetEnvironmentVariable(FreeRdpLogLevels.AppenderVariable)) ||
            !string.IsNullOrEmpty(Environment.GetEnvironmentVariable(FreeRdpLogLevels.LevelVariable)),
            "WLOG_APPENDER or WLOG_LEVEL is set, which changes what FreeRDP logs here.");
        int port;
        using (var listener = new TcpListener(IPAddress.Loopback, 0))
        {
            listener.Start();
            port = ((IPEndPoint)listener.LocalEndpoint).Port;
        }

        // Nothing is listening, which FreeRDP reports as an error; connecting also makes it log at Debug.
        var channel = new RdpFreerdpFramebufferChannel();
        await Assert.ThrowsAnyAsync<Exception>(() => channel
            .ConnectAsync("127.0.0.1", port, "someone", "not-a-real-password", domain: null, 1024, 768, [],
                shareClipboard: false, TrustAny, ct)
            .WaitAsync(Timeout, ct));
        await channel.Released.WaitAsync(Timeout, ct);

        FreeRdpLog.Forwarder.Should().NotBeNull();
        FreeRdpLog.Forwarder!.Flush(Timeout).Should().BeTrue();

        return capture.Factory.Entries.ToArray();
    }
}
