using System.Collections.Concurrent;
using System.Diagnostics;
using System.Net;
using System.Net.Sockets;
using AwesomeAssertions;
using Xunit;
using static PolyTerm.Protocols.RdpFreerdp.Tests.RdpStandInServer;

namespace PolyTerm.Protocols.RdpFreerdp.Tests;

/// <summary>
/// A connect that fails, times out or is cancelled has to free its native connection, and every connect
/// has to end (issue #411). These drive the real shim against stand-in servers on loopback.
/// </summary>
public sealed class RdpConnectCleanupTests
{
    private static readonly TimeSpan Timeout = TimeSpan.FromSeconds(20);
    private static readonly TimeSpan ShortConnectTimeout = TimeSpan.FromSeconds(3);

    /// <summary>Where a server stops answering, having kept the connection open.</summary>
    public enum SilentFrom
    {
        TheStart,
        TheTlsHandshake,

        /// <summary>
        /// The first connection is dropped, and FreeRDP's own retry of it gets no answer.
        /// </summary>
        TheRetry,
    }

    /// <summary>FreeRDP has no timeout of its own for any of these.</summary>
    [Theory]
    [InlineData(SilentFrom.TheStart)]
    [InlineData(SilentFrom.TheTlsHandshake)]
    [InlineData(SilentFrom.TheRetry)]
    public async Task SilentServer_TimesOut_AndFreesTheConnection(SilentFrom stage)
    {
        SkipIfNoShim();
        var ct = TestContext.Current.CancellationToken;
        await using var server = new SilentServer(stage);
        using var channel = new RdpFreerdpFramebufferChannel(connectTimeout: ShortConnectTimeout);

        var connect = ConnectAsync(channel, server.Port, ct);
        await server.Silent.WaitAsync(Timeout, ct);
        var error = await Assert.ThrowsAnyAsync<Exception>(() => connect.WaitAsync(Timeout, ct));

        error.Should().BeOfType<TimeoutException>()
            .Which.Message.Should().Be($"The RDP connect to 127.0.0.1:{server.Port} didn't finish within 3 seconds.");
        await channel.Released.WaitAsync(Timeout, ct);
    }

    [Fact]
    public async Task FailedConnect_FreesTheConnection()
    {
        SkipIfNoShim();
        var ct = TestContext.Current.CancellationToken;
        int port;
        using (var listener = new TcpListener(IPAddress.Loopback, 0))
        {
            listener.Start();
            port = ((IPEndPoint)listener.LocalEndpoint).Port;
        }

        var channel = new RdpFreerdpFramebufferChannel(); // not disposed: the failed connect has to do it

        var error = await Assert.ThrowsAnyAsync<Exception>(() => ConnectAsync(channel, port, ct).WaitAsync(Timeout, ct));

        error.Should().BeOfType<InvalidOperationException>();
        await channel.Released.WaitAsync(Timeout, ct);
    }

    [Fact]
    public async Task CancelledConnect_FreesTheConnection()
    {
        SkipIfNoShim();
        var ct = TestContext.Current.CancellationToken;
        await using var server = new SilentServer(SilentFrom.TheStart);
        var channel = new RdpFreerdpFramebufferChannel(); // not disposed: the cancelled connect has to do it
        using var cancel = CancellationTokenSource.CreateLinkedTokenSource(ct);

        var connect = ConnectAsync(channel, server.Port, cancel.Token);
        await server.Silent.WaitAsync(Timeout, ct);
        await cancel.CancelAsync();

        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => connect.WaitAsync(Timeout, ct));
        await channel.Released.WaitAsync(Timeout, ct);
    }

    /// <summary>
    /// <c>freerdp_connect</c> resets the abort as it starts, so one sent just before is lost. Freeing then
    /// has to stop the connect all the same. When that happens depends on how fast the shim's thread gets
    /// going, hence a spread of delays.
    /// </summary>
    [Fact]
    public async Task AbortAsAConnectStarts_StillLetsItBeFreed()
    {
        SkipIfNoShim();
        var ct = TestContext.Current.CancellationToken;
        // Never accepted from: the OS completes the TCP connect, and then nothing answers.
        using var listener = new TcpListener(IPAddress.Loopback, 0);
        listener.Start(200);
        var port = ((IPEndPoint)listener.LocalEndpoint).Port;
        NativeMethods.FramebufferCallback onFramebuffer = (_, _, _, _, _, _, _, _, _) => { };
        NativeMethods.StateCallback onState = (_, _, _, _, _) => { };
        NativeMethods.ClipboardCallback onClipboard = (_, _, _) => { };
        NativeMethods.CertificateCallback onCertificate = (_, _, _, _, _) => 0;

        for (var delayMicroseconds = 0; delayMicroseconds <= 2500; delayMicroseconds += 25)
        {
            var delay = delayMicroseconds;
            var freed = Task.Factory.StartNew(() =>
            {
                var handle = NativeMethods.Connect("127.0.0.1", port, "someone", "not-a-real-password", "", 1024, 768,
                    [], [], 0, false, 0, onFramebuffer, onState, onClipboard, onCertificate, 0);
                // Spun, as a sleep can't be this short.
                var watch = Stopwatch.StartNew();
                while (watch.Elapsed.TotalMicroseconds < delay) { }
                NativeMethods.prdp_disconnect(handle);
                NativeMethods.prdp_free(handle);
            }, ct, TaskCreationOptions.LongRunning, TaskScheduler.Default);

            var act = () => freed.WaitAsync(Timeout, ct);
            await act.Should().NotThrowAsync($"the abort came {delay} microseconds after the connect started");
        }

        GC.KeepAlive(onFramebuffer);
        GC.KeepAlive(onState);
        GC.KeepAlive(onClipboard);
        GC.KeepAlive(onCertificate);
    }

    private static Task ConnectAsync(RdpFreerdpFramebufferChannel channel, int port, CancellationToken ct) =>
        channel.ConnectAsync("127.0.0.1", port, "someone", "not-a-real-password", domain: null, 1024, 768, [],
            shareClipboard: false, TrustAny, ct);

    /// <summary>Accepts every connection and, from the stage asked for, keeps it open without answering.</summary>
    private sealed class SilentServer : IAsyncDisposable
    {
        private readonly TcpListener _listener = new(IPAddress.Loopback, 0);
        private readonly CancellationTokenSource _stop = new();
        private readonly ConcurrentBag<TcpClient> _clients = [];
        private readonly TaskCompletionSource _silent = new(TaskCreationOptions.RunContinuationsAsynchronously);
        private readonly Task _serving;

        public SilentServer(SilentFrom stage)
        {
            _listener.Start();
            _serving = ServeAsync(stage, _stop.Token);
        }

        public int Port => ((IPEndPoint)_listener.LocalEndpoint).Port;

        /// <summary>Completes once the server has gone silent on a client that's waiting for an answer.</summary>
        public Task Silent => _silent.Task;

        private async Task ServeAsync(SilentFrom stage, CancellationToken ct)
        {
            var first = await AcceptAsync(ct);
            await ReadConnectionRequestAsync(first.GetStream(), ct);
            if (stage == SilentFrom.TheTlsHandshake)
                await ConfirmAsync(first.GetStream(), SecurityProtocol.Tls, ct);
            if (stage == SilentFrom.TheRetry)
            {
                first.Dispose();
                var retry = await AcceptAsync(ct);
                await ReadConnectionRequestAsync(retry.GetStream(), ct);
            }

            _silent.SetResult();
        }

        private async Task<TcpClient> AcceptAsync(CancellationToken ct)
        {
            var client = await _listener.AcceptTcpClientAsync(ct);
            _clients.Add(client);
            return client;
        }

        public async ValueTask DisposeAsync()
        {
            await _stop.CancelAsync();
            try
            {
                await _serving;
            }
            catch (OperationCanceledException)
            {
                // The test ended before the server reached its stage.
            }

            foreach (var client in _clients)
                client.Dispose();
            _listener.Dispose();
            _stop.Dispose();
        }
    }
}
