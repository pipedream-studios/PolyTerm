using System.Buffers.Binary;
using System.Collections.Concurrent;
using System.Net.Sockets;
using System.Text;
using System.Text.Json;
using AwesomeAssertions;
using MarcusW.VncClient;
using MarcusW.VncClient.Protocol;
using MarcusW.VncClient.Protocol.Implementation.MessageTypes.Outgoing;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Logging.Abstractions;
using PolyTerm.Engine;
using Xunit;

namespace PolyTerm.Protocols.Vnc.Tests;

/// <summary>
/// End-to-end RFB clipboard tests over real loopback connections against <see cref="FakeRfbServer"/>
/// (issue #393): covers <c>ServerCutText</c> (including oversized and invalid lengths),
/// <c>ClientCutText</c>, the per-connection <c>shareClipboard</c> option, and log privacy.
/// </summary>
public sealed class VncClipboardWireTests
{
    private static readonly TimeSpan TestTimeout = TimeSpan.FromSeconds(15);

    [Fact]
    public async Task ServerCutText_RaisesClipboardReceived_WithLocalLineEndings()
    {
        var done = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        await using var server = new FakeRfbServer(4, 4, (1, 2, 3))
        {
            AfterUpdate = async (stream, _, ct) =>
            {
                await stream.WriteAsync(BuildServerCutText("café\nline two"), ct);
                await done.Task.WaitAsync(ct);
            },
        };
        using var serverCts = new CancellationTokenSource(TimeSpan.FromSeconds(30));
        server.Start(serverCts.Token);

        var received = new TaskCompletionSource<ClipboardPayload>(TaskCreationOptions.RunContinuationsAsynchronously);
        await using var session = await ConnectAsync(server);
        try
        {
            session.Framebuffer!.SharesClipboard.Should().BeTrue();
            session.Framebuffer.ClipboardReceived += (_, payload) => received.TrySetResult(payload);

            RequestFrame(session);

            var payload = await received.Task.WaitAsync(TestTimeout, TestContext.Current.CancellationToken);
            payload.MimeType.Should().Be("text/plain");
            payload.Text.Should().Be($"café{Environment.NewLine}line two");
        }
        finally
        {
            done.TrySetResult();
        }
    }

    [Fact]
    public async Task SendClipboardAsync_SendsClientCutTextMessage_AndDropsEchoes()
    {
        var clientCutText = new TaskCompletionSource<string>(TaskCreationOptions.RunContinuationsAsynchronously);
        var echoSent = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var done = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);

        await using var server = new FakeRfbServer(4, 4, (1, 2, 3))
        {
            AfterUpdate = async (stream, _, ct) =>
            {
                var receivedText = await ReadUntilClientCutTextAsync(stream, done.Task, ct);
                if (receivedText is not null)
                {
                    clientCutText.TrySetResult(receivedText);
                    // Echo the text back as ServerCutText, then send a different string afterwards.
                    await stream.WriteAsync(BuildServerCutText(receivedText), ct);
                    await stream.WriteAsync(BuildServerCutText("from-remote"), ct);
                    echoSent.TrySetResult();
                }
                await done.Task.WaitAsync(ct);
            },
        };
        using var serverCts = new CancellationTokenSource(TimeSpan.FromSeconds(30));
        server.Start(serverCts.Token);

        var receivedFromServer = new ConcurrentQueue<string>();
        var secondArrived = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        await using var session = await ConnectAndReceiveFrameAsync(server);
        try
        {
            session.Framebuffer!.ClipboardReceived += (_, payload) =>
            {
                receivedFromServer.Enqueue(payload.Text);
                if (payload.Text == "from-remote")
                    secondArrived.TrySetResult();
            };

            await session.Framebuffer.SendClipboardAsync(
                new ClipboardPayload { Text = "héllo\r\nworld" },
                TestContext.Current.CancellationToken);

            var sent = await clientCutText.Task.WaitAsync(TestTimeout, TestContext.Current.CancellationToken);
            sent.Should().Be("héllo\nworld");

            await echoSent.Task.WaitAsync(TestTimeout, TestContext.Current.CancellationToken);
            await secondArrived.Task.WaitAsync(TestTimeout, TestContext.Current.CancellationToken);

            receivedFromServer.Should().Equal("from-remote");
        }
        finally
        {
            done.TrySetResult();
        }
    }

    [Fact]
    public async Task WhenShareClipboardIsFalse_NothingIsSharedEitherWay_AndConnectionStaysHealthy()
    {
        var clientCutText = new TaskCompletionSource<string>(TaskCreationOptions.RunContinuationsAsynchronously);
        var secondFrameSent = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var done = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);

        await using var server = new FakeRfbServer(4, 4, (1, 2, 3))
        {
            AfterUpdate = async (stream, updateBytes, ct) =>
            {
                // Send ServerCutText followed immediately by another FramebufferUpdate: skipping
                // the cut text must keep the stream aligned so the second frame still decodes.
                await stream.WriteAsync(BuildServerCutText("should-be-ignored"), ct);
                await stream.WriteAsync(updateBytes, ct);
                secondFrameSent.TrySetResult();

                var receivedText = await ReadUntilClientCutTextAsync(stream, done.Task, ct);
                if (receivedText is not null)
                    clientCutText.TrySetResult(receivedText);
            },
        };
        using var serverCts = new CancellationTokenSource(TimeSpan.FromSeconds(30));
        server.Start(serverCts.Token);

        var frames = 0;
        var twoFrames = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var clipboardFired = false;

        var settings = new Dictionary<string, JsonElement>
        {
            [ProfileSettings.ShareClipboardKey] = JsonSerializer.SerializeToElement(false),
        };
        await using var session = await ConnectAsync(server, settings);
        try
        {
            session.Framebuffer!.SharesClipboard.Should().BeFalse();
            session.Framebuffer.ClipboardReceived += (_, _) => clipboardFired = true;
            session.Framebuffer.RegionUpdated += (_, _) =>
            {
                if (Interlocked.Increment(ref frames) >= 2)
                    twoFrames.TrySetResult();
            };

            RequestFrame(session);

            await secondFrameSent.Task.WaitAsync(TestTimeout, TestContext.Current.CancellationToken);
            await twoFrames.Task.WaitAsync(TestTimeout, TestContext.Current.CancellationToken);

            await session.Framebuffer.SendClipboardAsync(
                new ClipboardPayload { Text = "must-not-be-sent" },
                TestContext.Current.CancellationToken);

            await Task.Delay(150, TestContext.Current.CancellationToken);
            clipboardFired.Should().BeFalse();
            clientCutText.Task.IsCompleted.Should().BeFalse();
        }
        finally
        {
            done.TrySetResult();
        }
    }

    [Fact]
    public async Task OversizedServerCutText_IsSkippedWithoutBreakingSubsequentMessages()
    {
        var done = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        await using var server = new FakeRfbServer(4, 4, (1, 2, 3))
        {
            AfterUpdate = async (stream, _, ct) =>
            {
                // Write a ServerCutText header for MaxRemoteBytes + 1 bytes, stream the payload in
                // chunks, then follow with a normal ServerCutText to prove framing stayed intact.
                var oversizedLength = VncClipboard.MaxRemoteBytes + 1;
                var header = new byte[8];
                header[0] = 3; // ServerCutText
                BinaryPrimitives.WriteUInt32BigEndian(header.AsSpan(4), (uint)oversizedLength);
                await stream.WriteAsync(header, ct);

                var chunk = new byte[64 * 1024];
                Array.Fill(chunk, (byte)'x');
                var remaining = oversizedLength;
                while (remaining > 0)
                {
                    var count = Math.Min(remaining, chunk.Length);
                    await stream.WriteAsync(chunk.AsMemory(0, count), ct);
                    remaining -= count;
                }

                await stream.WriteAsync(BuildServerCutText("after-oversized"), ct);
                await done.Task.WaitAsync(ct);
            },
        };
        using var serverCts = new CancellationTokenSource(TimeSpan.FromSeconds(60));
        server.Start(serverCts.Token);

        var received = new ConcurrentQueue<string>();
        var afterArrived = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        await using var session = await ConnectAsync(server);
        try
        {
            session.Framebuffer!.ClipboardReceived += (_, payload) =>
            {
                received.Enqueue(payload.Text);
                if (payload.Text == "after-oversized")
                    afterArrived.TrySetResult();
            };

            RequestFrame(session);

            await afterArrived.Task.WaitAsync(TimeSpan.FromSeconds(30), TestContext.Current.CancellationToken);
            received.Should().Equal("after-oversized");
        }
        finally
        {
            done.TrySetResult();
        }
    }

    [Fact]
    public async Task ServerCutText_WithLengthAboveIntMaxValue_InterruptsConnectionWithUnexpectedData()
    {
        var done = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        await using var server = new FakeRfbServer(4, 4, (1, 2, 3))
        {
            AfterUpdate = async (stream, _, ct) =>
            {
                var header = new byte[8];
                header[0] = 3; // ServerCutText
                BinaryPrimitives.WriteUInt32BigEndian(header.AsSpan(4), 0x8000_0001u);
                await stream.WriteAsync(header, ct);
                await done.Task.WaitAsync(ct);
            },
        };
        using var serverCts = new CancellationTokenSource(TimeSpan.FromSeconds(30));
        server.Start(serverCts.Token);

        var interrupted = new TaskCompletionSource<Exception>(TaskCreationOptions.RunContinuationsAsynchronously);
        await using var session = await ConnectAsync(server);
        var connection = ((VncFramebufferChannel)session.Framebuffer!).Connection!;
        connection.PropertyChanged += (_, e) =>
        {
            if (e.PropertyName == nameof(RfbConnection.InterruptionCause) && connection.InterruptionCause is { } cause)
                interrupted.TrySetResult(cause);
        };
        try
        {
            RequestFrame(session);

            var cause = await interrupted.Task.WaitAsync(TestTimeout, TestContext.Current.CancellationToken);
            cause.Should().BeOfType<UnexpectedDataException>();
        }
        finally
        {
            done.TrySetResult();
        }
    }

    [Fact]
    public async Task ClipboardText_IsNeverWrittenToLogs()
    {
        const string localSecret = "local-clipboard-secret-94821";
        const string remoteSecret = "remote-clipboard-secret-73154";

        var clientReceived = new TaskCompletionSource<string>(TaskCreationOptions.RunContinuationsAsynchronously);
        var done = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);

        await using var server = new FakeRfbServer(4, 4, (1, 2, 3))
        {
            AfterUpdate = async (stream, _, ct) =>
            {
                await stream.WriteAsync(BuildServerCutText(remoteSecret), ct);
                var sent = await ReadUntilClientCutTextAsync(stream, done.Task, ct);
                if (sent is not null)
                    clientReceived.TrySetResult(sent);
                await done.Task.WaitAsync(ct);
            },
        };
        using var serverCts = new CancellationTokenSource(TimeSpan.FromSeconds(30));
        server.Start(serverCts.Token);

        var logs = new CapturingLoggerFactory();
        var remoteArrived = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);

        await using var session = await ConnectAsync(server, loggerFactory: logs);
        try
        {
            session.Framebuffer!.ClipboardReceived += (_, payload) =>
            {
                if (payload.Text == remoteSecret)
                    remoteArrived.TrySetResult();
            };

            RequestFrame(session);
            await remoteArrived.Task.WaitAsync(TestTimeout, TestContext.Current.CancellationToken);

            await session.Framebuffer.SendClipboardAsync(
                new ClipboardPayload { Text = localSecret },
                TestContext.Current.CancellationToken);
            (await clientReceived.Task.WaitAsync(TestTimeout, TestContext.Current.CancellationToken))
                .Should().Be(localSecret);

            logs.Entries.Should().NotContain(e =>
                e.Message.Contains(localSecret, StringComparison.Ordinal) ||
                e.Message.Contains(remoteSecret, StringComparison.Ordinal));
        }
        finally
        {
            done.TrySetResult();
        }
    }

    private static async Task<VncSession> ConnectAsync(
        FakeRfbServer server,
        Dictionary<string, JsonElement>? settings = null,
        ILoggerFactory? loggerFactory = null)
    {
        var profile = new ConnectionProfile
        {
            Name = "fake-vnc",
            ProtocolId = "vnc",
            Host = "127.0.0.1",
            Port = server.Port,
            Settings = settings ?? [],
        };
        var session = new VncSession(
            new SessionContext { SessionId = Guid.NewGuid(), Profile = profile, HostKeyPolicy = new AlwaysTrustHostKeyPolicy() },
            loggerFactory ?? NullLoggerFactory.Instance);
        await session.ConnectAsync(TestContext.Current.CancellationToken);
        return session;
    }

    private static async Task<VncSession> ConnectAndReceiveFrameAsync(FakeRfbServer server)
    {
        var session = await ConnectAsync(server);
        var frameArrived = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        session.Framebuffer!.RegionUpdated += (_, _) => frameArrived.TrySetResult();
        RequestFrame(session);
        await frameArrived.Task.WaitAsync(TestTimeout, TestContext.Current.CancellationToken);
        return session;
    }

    private static void RequestFrame(VncSession session) =>
        ((VncFramebufferChannel)session.Framebuffer!).Connection!.EnqueueMessage(
            new FramebufferUpdateRequestMessage(incremental: false, new Rectangle(Position.Origin, new Size(4, 4))),
            TestContext.Current.CancellationToken);

    private static byte[] BuildServerCutText(string text)
    {
        var body = Encoding.Latin1.GetBytes(text);
        var message = new byte[8 + body.Length];
        message[0] = 3; // ServerCutText
        BinaryPrimitives.WriteUInt32BigEndian(message.AsSpan(4), (uint)body.Length);
        body.CopyTo(message, 8);
        return message;
    }

    /// <summary>Reads incoming RFB client messages until <c>ClientCutText</c> (6) arrives or <paramref name="stop"/> completes.</summary>
    private static async Task<string?> ReadUntilClientCutTextAsync(
        NetworkStream stream,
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

                if (TryExtractClientCutText(streamBytes, out var parsed))
                    return parsed;
            }
        }
        catch (OperationCanceledException) { }
        catch (IOException) { }
        return null;
    }

    private static bool TryExtractClientCutText(List<byte> bytes, out string text)
    {
        var i = 0;
        while (i < bytes.Count)
        {
            switch (bytes[i])
            {
                case 0: // SetPixelFormat: 20 bytes
                    if (i + 20 > bytes.Count) { text = ""; return false; }
                    i += 20;
                    break;
                case 2: // SetEncodings: 4 + 4*count bytes
                    if (i + 4 > bytes.Count) { text = ""; return false; }
                    var count = (bytes[i + 2] << 8) | bytes[i + 3];
                    var encLen = 4 + count * 4;
                    if (i + encLen > bytes.Count) { text = ""; return false; }
                    i += encLen;
                    break;
                case 3: // FramebufferUpdateRequest: 10 bytes
                    if (i + 10 > bytes.Count) { text = ""; return false; }
                    i += 10;
                    break;
                case 6: // ClientCutText: 8 + length bytes
                    if (i + 8 > bytes.Count) { text = ""; return false; }
                    var length = (bytes[i + 4] << 24) | (bytes[i + 5] << 16) | (bytes[i + 6] << 8) | bytes[i + 7];
                    if (i + 8 + length > bytes.Count) { text = ""; return false; }
                    text = Encoding.Latin1.GetString(bytes.GetRange(i + 8, length).ToArray());
                    return true;
                default:
                    text = "";
                    return false;
            }
        }
        text = "";
        return false;
    }

    private sealed class AlwaysTrustHostKeyPolicy : IHostKeyPolicy
    {
        public Task<HostKeyDecision> EvaluateAsync(HostKeyInfo key, CancellationToken ct = default) =>
            Task.FromResult(HostKeyDecision.Trust);
    }

    private sealed class CapturingLoggerFactory : ILoggerFactory
    {
        public ConcurrentQueue<(string Category, string Message)> Entries { get; } = new();

        public ILogger CreateLogger(string categoryName) => new CapturingLogger(categoryName, Entries);

        public void AddProvider(ILoggerProvider provider) { }

        public void Dispose() { }

        private sealed class CapturingLogger(string category, ConcurrentQueue<(string, string)> entries) : ILogger
        {
            public IDisposable? BeginScope<TState>(TState state) where TState : notnull => null;

            public bool IsEnabled(LogLevel logLevel) => true;

            public void Log<TState>(LogLevel logLevel, EventId eventId, TState state, Exception? exception, Func<TState, Exception?, string> formatter) =>
                entries.Enqueue((category, formatter(state, exception)));
        }
    }
}
