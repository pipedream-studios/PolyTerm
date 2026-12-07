using System.Net.Sockets;
using AwesomeAssertions;
using MarcusW.VncClient;
using MarcusW.VncClient.Protocol.Implementation.MessageTypes.Outgoing;
using Microsoft.Extensions.Logging.Abstractions;
using PolyTerm.Engine;
using Xunit;

namespace PolyTerm.Protocols.Vnc.Tests;

/// <summary>
/// Covers <see cref="VncFramebufferChannel.ResizeAsync"/> against <see cref="FakeRfbServer"/> over
/// real loopback RFB connections (issue #444): verifies that a resize request is only reported as
/// sent when the server has advertised <c>ExtendedDesktopSize</c> and reports a single-screen layout,
/// and that the wire <c>SetDesktopSize</c> message actually arrives with the requested dimensions.
/// </summary>
public sealed class VncResizeTests
{
    private static readonly TimeSpan TestTimeout = TimeSpan.FromSeconds(15);

    [Fact]
    public async Task ResizeAsync_WhenNotConnected_ReportsNotSent()
    {
        using var channel = new VncFramebufferChannel();

        var result = await channel.ResizeAsync(1024, 768, TestContext.Current.CancellationToken);

        result.Sent.Should().BeFalse();
        result.Reason.Should().Contain("not connected");
    }

    [Theory]
    [InlineData(0, 768)]
    [InlineData(1024, 0)]
    [InlineData(-1, 768)]
    [InlineData(70000, 768)]
    public async Task ResizeAsync_ForOutOfRangeDimensions_ReportsNotSent(int width, int height)
    {
        using var channel = new VncFramebufferChannel();

        var result = await channel.ResizeAsync(width, height, TestContext.Current.CancellationToken);

        result.Sent.Should().BeFalse();
        result.Reason.Should().Contain("Invalid desktop size");
    }

    [Fact]
    public async Task ResizeAsync_WhenServerDoesNotSupportExtendedDesktopSize_ReportsNotSent()
    {
        var done = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        await using var server = new FakeRfbServer(4, 4, (1, 2, 3))
        {
            AfterUpdate = async (_, _, ct) => await done.Task.WaitAsync(ct),
        };
        using var serverCts = new CancellationTokenSource(TimeSpan.FromSeconds(30));
        server.Start(serverCts.Token);

        await using var session = await ConnectAndReceiveAFrameAsync(server);
        try
        {
            var result = await session.Framebuffer!.ResizeAsync(1024, 768, TestContext.Current.CancellationToken);

            result.Sent.Should().BeFalse();
            result.Reason.Should().Contain("ExtendedDesktopSize");
        }
        finally
        {
            done.TrySetResult();
        }
    }

    [Fact]
    public async Task ResizeAsync_WhenServerSupportsExtendedDesktopSizeWithOneScreen_SendsSetDesktopSizeMessage()
    {
        var receivedSetDesktopSize = new TaskCompletionSource<(int Width, int Height, int ScreenCount)>(
            TaskCreationOptions.RunContinuationsAsynchronously);
        var done = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);

        await using var server = new FakeRfbServer(4, 4, (1, 2, 3))
        {
            AfterUpdate = async (stream, _, ct) =>
            {
                await stream.WriteAsync(BuildExtendedDesktopSizeUpdate(4, 4, [(1u, 0, 0, 4, 4)]), ct);
                await ReadUntilSetDesktopSizeAsync(stream, receivedSetDesktopSize, done.Task, ct);
            },
        };
        using var serverCts = new CancellationTokenSource(TimeSpan.FromSeconds(30));
        server.Start(serverCts.Token);

        await using var session = await ConnectAndReceiveAFrameAsync(server);
        var connection = ((VncFramebufferChannel)session.Framebuffer!).Connection!;
        try
        {
            await WaitForAsync(() => connection.DesktopIsResizable && connection.RemoteFramebufferLayout.Count == 1);

            var result = await session.Framebuffer!.ResizeAsync(1280, 720, TestContext.Current.CancellationToken);

            result.Sent.Should().BeTrue(result.Reason ?? "");
            var sent = await receivedSetDesktopSize.Task.WaitAsync(TestTimeout, TestContext.Current.CancellationToken);
            sent.Should().Be((1280, 720, 1));
        }
        finally
        {
            done.TrySetResult();
        }
    }

    [Fact]
    public async Task ResizeAsync_WhenDesktopHasMultipleScreens_ReportsNotSent_AndSendsNothing()
    {
        var receivedSetDesktopSize = new TaskCompletionSource<(int Width, int Height, int ScreenCount)>(
            TaskCreationOptions.RunContinuationsAsynchronously);
        var done = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);

        await using var server = new FakeRfbServer(8, 4, (1, 2, 3))
        {
            AfterUpdate = async (stream, _, ct) =>
            {
                await stream.WriteAsync(BuildExtendedDesktopSizeUpdate(8, 4, [(1u, 0, 0, 4, 4), (2u, 4, 0, 4, 4)]), ct);
                await ReadUntilSetDesktopSizeAsync(stream, receivedSetDesktopSize, done.Task, ct);
            },
        };
        using var serverCts = new CancellationTokenSource(TimeSpan.FromSeconds(30));
        server.Start(serverCts.Token);

        await using var session = await ConnectAndReceiveAFrameAsync(server, width: 8, height: 4);
        var connection = ((VncFramebufferChannel)session.Framebuffer!).Connection!;
        try
        {
            await WaitForAsync(() => connection.DesktopIsResizable && connection.RemoteFramebufferLayout.Count == 2);

            var result = await session.Framebuffer!.ResizeAsync(1280, 720, TestContext.Current.CancellationToken);

            result.Sent.Should().BeFalse();
            result.Reason.Should().Contain("single-screen").And.Contain("2 screens");

            await Task.Delay(150, TestContext.Current.CancellationToken);
            receivedSetDesktopSize.Task.IsCompleted.Should().BeFalse("no SetDesktopSize message should be sent for a multi-screen layout");
        }
        finally
        {
            done.TrySetResult();
        }
    }

    private static async Task<VncSession> ConnectAndReceiveAFrameAsync(FakeRfbServer server, int width = 4, int height = 4)
    {
        var profile = new ConnectionProfile { Name = "fake-vnc", ProtocolId = "vnc", Host = "127.0.0.1", Port = server.Port };
        var session = new VncSession(
            new SessionContext { SessionId = Guid.NewGuid(), Profile = profile, HostKeyPolicy = new AlwaysTrustHostKeyPolicy() },
            NullLoggerFactory.Instance);

        await session.ConnectAsync(TestContext.Current.CancellationToken);

        var received = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        session.Framebuffer!.RegionUpdated += (_, _) => received.TrySetResult();

        ((VncFramebufferChannel)session.Framebuffer!).Connection!.EnqueueMessage(
            new FramebufferUpdateRequestMessage(incremental: false, new Rectangle(Position.Origin, new Size(width, height))),
            TestContext.Current.CancellationToken);

        await received.Task.WaitAsync(TestTimeout, TestContext.Current.CancellationToken);
        return session;
    }

    private static async Task WaitForAsync(Func<bool> condition)
    {
        var deadline = DateTime.UtcNow + TestTimeout;
        while (!condition())
        {
            if (DateTime.UtcNow > deadline)
                throw new TimeoutException("Timed out waiting for VNC connection state to update.");
            await Task.Delay(15, TestContext.Current.CancellationToken);
        }
    }

    /// <summary>Builds a FramebufferUpdate carrying one ExtendedDesktopSize (-308) pseudo-encoding rectangle.</summary>
    private static byte[] BuildExtendedDesktopSizeUpdate(
        int width, int height, (uint Id, int X, int Y, int W, int H)[] screens)
    {
        var bytes = new List<byte>
        {
            0, 0, // FramebufferUpdate, padding
            0, 1, // number-of-rectangles = 1
            0, 0, // x = reason (0 = server-initiated)
            0, 0, // y = status (0 = no error)
            (byte)(width >> 8), (byte)width,
            (byte)(height >> 8), (byte)height,
            0xFF, 0xFF, 0xFE, 0xCC, // encoding = ExtendedDesktopSize (-308)
            (byte)screens.Length, 0, 0, 0, // number-of-screens + 3 padding bytes
        };

        foreach (var (id, x, y, w, h) in screens)
        {
            bytes.AddRange([(byte)(id >> 24), (byte)(id >> 16), (byte)(id >> 8), (byte)id]);
            bytes.AddRange([(byte)(x >> 8), (byte)x]);
            bytes.AddRange([(byte)(y >> 8), (byte)y]);
            bytes.AddRange([(byte)(w >> 8), (byte)w]);
            bytes.AddRange([(byte)(h >> 8), (byte)h]);
            bytes.AddRange([0, 0, 0, 0]); // flags
        }

        return bytes.ToArray();
    }

    /// <summary>Reads incoming RFB client messages until <c>SetDesktopSize</c> (251) arrives or <paramref name="stop"/> completes.</summary>
    private static async Task ReadUntilSetDesktopSizeAsync(
        NetworkStream stream,
        TaskCompletionSource<(int Width, int Height, int ScreenCount)> received,
        Task stop,
        CancellationToken ct)
    {
        using var linked = CancellationTokenSource.CreateLinkedTokenSource(ct);
        _ = stop.ContinueWith(_ => linked.Cancel(), TaskScheduler.Default);
        var readCt = linked.Token;

        var buf = new byte[4096];
        var streamBytes = new List<byte>();
        try
        {
            while (!readCt.IsCancellationRequested)
            {
                var n = await stream.ReadAsync(buf, readCt).ConfigureAwait(false);
                if (n == 0) break;
                for (var i = 0; i < n; i++) streamBytes.Add(buf[i]);

                if (TryExtractSetDesktopSize(streamBytes, out var parsed))
                {
                    received.TrySetResult(parsed);
                    break;
                }
            }
        }
        catch (OperationCanceledException) { }
        catch (IOException) { }
    }

    private static bool TryExtractSetDesktopSize(List<byte> bytes, out (int Width, int Height, int ScreenCount) parsed)
    {
        var i = 0;
        while (i < bytes.Count)
        {
            switch (bytes[i])
            {
                case 0: // SetPixelFormat: 20 bytes
                    if (i + 20 > bytes.Count) { parsed = default; return false; }
                    i += 20;
                    break;
                case 2: // SetEncodings: 4 + 4*count bytes
                    if (i + 4 > bytes.Count) { parsed = default; return false; }
                    var count = (bytes[i + 2] << 8) | bytes[i + 3];
                    var encLen = 4 + count * 4;
                    if (i + encLen > bytes.Count) { parsed = default; return false; }
                    i += encLen;
                    break;
                case 3: // FramebufferUpdateRequest: 10 bytes
                    if (i + 10 > bytes.Count) { parsed = default; return false; }
                    i += 10;
                    break;
                case 251: // SetDesktopSize: 8 + 16*screens bytes
                    if (i + 8 > bytes.Count) { parsed = default; return false; }
                    var width = (bytes[i + 2] << 8) | bytes[i + 3];
                    var height = (bytes[i + 4] << 8) | bytes[i + 5];
                    var screenCount = bytes[i + 6];
                    if (i + 8 + screenCount * 16 > bytes.Count) { parsed = default; return false; }
                    parsed = (width, height, screenCount);
                    return true;
                default:
                    parsed = default;
                    return false;
            }
        }
        parsed = default;
        return false;
    }

    private sealed class AlwaysTrustHostKeyPolicy : IHostKeyPolicy
    {
        public Task<HostKeyDecision> EvaluateAsync(HostKeyInfo key, CancellationToken ct = default) =>
            Task.FromResult(HostKeyDecision.Trust);
    }
}
