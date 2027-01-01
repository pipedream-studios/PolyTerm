using System.Collections.Concurrent;
using System.Net.Sockets;
using AwesomeAssertions;
using PolyTerm.Engine;
using Xunit;

namespace PolyTerm.Protocols.Vnc.Tests;

/// <summary>
/// The library reconnects by itself when the server drops the connection, and the session has to say so
/// (issue #900). It used to stay Connected over a picture that had stopped.
/// </summary>
public sealed class VncReconnectTests
{
    private static readonly TimeSpan Timeout = TimeSpan.FromSeconds(20);

    [Fact]
    public async Task ADroppedConnection_ShowsAsReconnecting_ThenConnectedWithANewPicture()
    {
        var drop = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var served = 0;
        await using var server = new FakeRfbServer(4, 4, (1, 2, 3))
        {
            Connections = 2,
            AfterUpdate = async (stream, _, ct) =>
            {
                if (++served == 1)
                {
                    await drop.Task.WaitAsync(ct);
                    stream.Socket.Shutdown(SocketShutdown.Send);
                }
                await VncSessionCloseTests.DrainUntilClosedAsync(stream, ct);
            },
        };
        using var serverCts = new CancellationTokenSource(TimeSpan.FromSeconds(60));
        server.Start(serverCts.Token);

        await using var session = await VncSessionCloseTests.ConnectAndReceiveAFrameAsync(server, TimeSpan.FromMilliseconds(100));
        var channel = session.Framebuffer!;
        var states = new ConcurrentQueue<SessionState>();
        var reconnected = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var newPicture = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        channel.RegionUpdated += (_, _) => newPicture.TrySetResult();
        session.StateChanged += (_, e) =>
        {
            states.Enqueue(e.Current);
            if (e.Current == SessionState.Connected) reconnected.TrySetResult();
        };

        drop.SetResult();
        await reconnected.Task.WaitAsync(Timeout, TestContext.Current.CancellationToken);
        await newPicture.Task.WaitAsync(Timeout, TestContext.Current.CancellationToken);

        states.Should().Equal(SessionState.Reconnecting, SessionState.Connected);
        session.Framebuffer.Should().BeSameAs(channel);
    }

    [Fact]
    public async Task ClosingWhileReconnecting_EndsClosed_AndStopsTrying()
    {
        var drop = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var server = new FakeRfbServer(4, 4, (1, 2, 3)) { AfterUpdate = (_, _, ct) => drop.Task.WaitAsync(ct) };
        using var serverCts = new CancellationTokenSource(TimeSpan.FromSeconds(60));
        server.Start(serverCts.Token);

        await using var session = await VncSessionCloseTests.ConnectAndReceiveAFrameAsync(server, TimeSpan.FromMilliseconds(50));
        var states = new ConcurrentQueue<SessionState>();
        var reconnecting = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        session.StateChanged += (_, e) =>
        {
            states.Enqueue(e.Current);
            if (e.Current == SessionState.Reconnecting) reconnecting.TrySetResult();
        };

        drop.SetResult();
        await server.DisposeAsync(); // nothing listens any more, so every attempt fails
        await reconnecting.Task.WaitAsync(Timeout, TestContext.Current.CancellationToken);
        // Long enough for several failed attempts on most systems. They mustn't show as anything else.
        await Task.Delay(500, TestContext.Current.CancellationToken);

        await session.DisconnectAsync(TestContext.Current.CancellationToken).WaitAsync(Timeout, TestContext.Current.CancellationToken);
        await Task.Delay(200, TestContext.Current.CancellationToken);

        states.Should().Equal(SessionState.Reconnecting, SessionState.Closing, SessionState.Closed);
    }
}
