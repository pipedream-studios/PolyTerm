using System.Collections.Concurrent;
using System.IO.Pipes;
using System.Text;
using System.Text.Json;
using AwesomeAssertions;
using Microsoft.Extensions.Logging;
using Moq;
using PolyTerm.App.McpBridge;
using PolyTerm.App.McpBridge.Approval;
using PolyTerm.Engine;
using Xunit;

namespace PolyTerm.App.Tests;

/// <summary>
/// How the bridge treats the clients of its pipe, over a real one: how many it serves, what it answers to lines that
/// aren't requests, what it logs, and how stopping ends it all (issue #908).
/// </summary>
[Collection("AppSettings")]
public sealed class McpBridgeServiceClientTests
{
    private static readonly TimeSpan Soon = TimeSpan.FromSeconds(10);

    /// <summary>Long enough for something that wrongly didn't wait to have happened.</summary>
    private static readonly TimeSpan Settle = TimeSpan.FromMilliseconds(300);

    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    /// <summary>Input that starts with "slow" doesn't finish sending until <see cref="Release"/>, not even when it's cancelled.</summary>
    private sealed class SlowTerminal : ITerminalChannel
    {
        private readonly TaskCompletionSource _started = new(TaskCreationOptions.RunContinuationsAsynchronously);
        private readonly TaskCompletionSource _release = new(TaskCreationOptions.RunContinuationsAsynchronously);

        public Task Started => _started.Task.WaitAsync(Soon, Ct);

        public void Release() => _release.TrySetResult();

        public async ValueTask SendInputAsync(ReadOnlyMemory<byte> data, CancellationToken ct = default)
        {
            if (!Encoding.UTF8.GetString(data.Span).StartsWith("slow", StringComparison.Ordinal)) return;
            _started.TrySetResult();
            await _release.Task;
        }

#pragma warning disable CS0067
        public event EventHandler<ReadOnlyMemory<byte>>? OutputReceived;
#pragma warning restore CS0067
        public string TerminalType => "xterm-256color";
        public ValueTask ResizeAsync(int cols, int rows, CancellationToken ct = default) => ValueTask.CompletedTask;
        public void RegisterOutputSink(Action<ReadOnlyMemory<byte>> sink) { }
    }

    private sealed record Entry(LogLevel Level, string Message);

    private sealed class RecordingLogger : ILogger<McpBridgeService>
    {
        private readonly ConcurrentQueue<Entry> _entries = new();

        public IReadOnlyCollection<Entry> Entries => [.. _entries];

        public IDisposable? BeginScope<TState>(TState state) where TState : notnull => null;
        public bool IsEnabled(LogLevel logLevel) => true;
        public void Log<TState>(LogLevel logLevel, EventId eventId, TState state, Exception? exception, Func<TState, Exception?, string> formatter) =>
            _entries.Enqueue(new Entry(logLevel, formatter(state, exception)));

        public async Task SaidAsync(LogLevel level, string start, int times = 1)
        {
            var deadline = DateTime.UtcNow + Soon;
            while (Entries.Count(e => e.Level == level && e.Message.StartsWith(start, StringComparison.Ordinal)) < times)
            {
                DateTime.UtcNow.Should().BeBefore(deadline, $"the log should say '{start}' {times} time(s)");
                await Task.Delay(10, Ct);
            }
        }
    }

    private sealed class Client : IAsyncDisposable
    {
        private readonly NamedPipeClientStream _pipe;
        private readonly StreamReader _reader;
        private readonly StreamWriter _writer;

        private Client(NamedPipeClientStream pipe)
        {
            _pipe   = pipe;
            _reader = new StreamReader(pipe, new UTF8Encoding(false), leaveOpen: true);
            _writer = new StreamWriter(pipe, new UTF8Encoding(false), leaveOpen: true) { AutoFlush = true };
        }

        public Stream Pipe => _pipe;

        public static async Task<Client> ConnectAsync(string pipeName)
        {
            var pipe = new NamedPipeClientStream(".", pipeName, PipeDirection.InOut, PipeOptions.Asynchronous);
            await pipe.ConnectAsync(Ct).WaitAsync(Soon, Ct);
            return new Client(pipe);
        }

        public Task SendAsync(string line) => _writer.WriteLineAsync(line).WaitAsync(Soon, Ct);

        public Task SendAsync(int id, string method, object? args = null) =>
            SendAsync(JsonSerializer.Serialize(new { id, method, @params = args }));

        /// <summary>The next line from the bridge, or null if it has closed the pipe.</summary>
        public Task<string?> ReadLineAsync() => _reader.ReadLineAsync(Ct).AsTask().WaitAsync(Soon, Ct);

        public async Task<(int Id, string? Error)> ReceiveAsync()
        {
            using var doc = JsonDocument.Parse(await ReadLineAsync() ?? throw new EndOfStreamException());
            return (doc.RootElement.GetProperty("id").GetInt32(),
                doc.RootElement.TryGetProperty("error", out var error) ? error.GetString() : null);
        }

        /// <summary>Asks something that nothing can hold up, and checks that it's the next thing answered.</summary>
        public async Task PingAsync(int id)
        {
            await SendAsync(id, "session_list");
            (await ReceiveAsync()).Should().Be((id, null));
        }

        public async ValueTask DisposeAsync() => await _pipe.DisposeAsync();
    }

    private sealed class Harness : IAsyncDisposable
    {
        private readonly string _auditPath = Path.Combine(Path.GetTempPath(), $"polyterm-test-audit-{Guid.NewGuid():N}.log");
        private readonly string _sessionId = Guid.NewGuid().ToString();

        public McpBridgeService Service { get; }
        public string PipeName { get; }
        public RecordingLogger Logger { get; } = new();
        public SlowTerminal Terminal { get; } = new();

        public Harness(string? pipeName = null)
        {
            PipeName = pipeName ?? TestPipe.NewName();
            var gate = new Mock<IApprovalGate>();
            gate.Setup(g => g.CheckAsync(It.IsAny<McpAction>(), It.IsAny<ConnectionProfile>(), It.IsAny<string>(), It.IsAny<CancellationToken>()))
                .ReturnsAsync(ApprovalDecision.ByPolicy("Allow"));
            var sessions = new Mock<ISessionManager>();
            Service = new McpBridgeService(sessions.Object, Mock.Of<IProfileStore>(), gate.Object, Logger, PipeName, _auditPath);

            var session = new Mock<IProtocolSession>();
            session.SetupGet(s => s.SessionId).Returns(Guid.Parse(_sessionId));
            session.SetupGet(s => s.Profile).Returns(new ConnectionProfile { Name = "box", ProtocolId = "ssh" });
            session.SetupGet(s => s.Terminal).Returns(Terminal);
            sessions.Raise(s => s.SessionOpened += null, sessions.Object, new SessionEventArgs { Session = session.Object });
            Service.Start();
        }

        public string SocketPath => McpPipeServer.DescribePipeEndpoint(PipeName);

        public Task<Client> ConnectAsync() => Client.ConnectAsync(PipeName);

        public object Keys(string keys) => new { session_id = _sessionId, keys };

        public object Typed(string data) => new { session_id = _sessionId, data };

        public JsonElement[] Audit() => [.. File.ReadAllLines(_auditPath).Select(line => JsonSerializer.Deserialize<JsonElement>(line))];

        public async ValueTask DisposeAsync()
        {
            Terminal.Release();
            await Service.DisposeAsync();
            File.Delete(_auditPath);
        }
    }

    [Theory]
    [InlineData("not json")]
    [InlineData("[]")]
    [InlineData("""{"id":"one","method":"session_list"}""")]
    [InlineData("""{"id":7}""")]
    [InlineData("""{"method":"cancel","params":{"id":"one"}}""")]
    public async Task ALineThatCantBeRead_IsAnsweredWithAnErrorForIdZero_AndTheNextRequestWorks(string line)
    {
        await using var h = new Harness();
        await using var client = await h.ConnectAsync();

        await client.SendAsync(line);

        var (id, error) = await client.ReceiveAsync();
        id.Should().Be(0);
        error.Should().NotBeNullOrEmpty();
        await client.PingAsync(1);
    }

    [Theory]
    [InlineData("{}")]
    [InlineData("""{"method":"session_list"}""")]
    [InlineData("""{"method":5}""")]
    [InlineData("""{"method":"cancel"}""")]
    [InlineData("""{"method":"cancel","params":{}}""")]
    public async Task AMessageWithoutAnId_GetsNoAnswer(string line)
    {
        await using var h = new Harness();
        await using var client = await h.ConnectAsync();

        await client.SendAsync(line);

        await client.PingAsync(1);
    }

    [Fact]
    public async Task Answers_HaveNoByteOrderMark()
    {
        await using var h = new Harness();
        await using var client = await h.ConnectAsync();

        await client.SendAsync(1, "session_list");

        var first = new byte[1];
        await client.Pipe.ReadExactlyAsync(first, Ct).AsTask().WaitAsync(Soon, Ct);
        first[0].Should().Be((byte)'{');
    }

    [Fact]
    public async Task TheRateLimit_IsEachConnectionsOwn_AndWhatItRefusesIsInTheAuditLog()
    {
        var originalLimit = App.Settings.McpMaxCallsPerMinute;
        App.Settings.McpMaxCallsPerMinute = 1;
        try
        {
            await using var h = new Harness();
            await using var busy = await h.ConnectAsync();
            await using var other = await h.ConnectAsync();
            const string limited = "Rate limit exceeded (1 calls/minute). Slow down and retry.";

            await busy.PingAsync(1);
            await busy.SendAsync(2, "terminal_send_keys", h.Keys("ls"));
            (await busy.ReceiveAsync()).Should().Be((2, limited));
            await other.PingAsync(1);

            var refused = h.Audit().Should().ContainSingle(e => e.GetProperty("event").GetString() == "end" && !e.GetProperty("success").GetBoolean()).Which;
            refused.GetProperty("tool").GetString().Should().Be("terminal_send_keys");
            refused.GetProperty("profile").GetString().Should().Be("box");
            refused.GetProperty("error").GetString().Should().Be(limited);
        }
        finally
        {
            App.Settings.McpMaxCallsPerMinute = originalLimit;
        }
    }

    /// <summary>
    /// Connects and asks, in one task: on macOS and Linux a client that there's no room for does connect, but isn't
    /// served, while on Windows it doesn't connect.
    /// </summary>
    private static async Task<Client> ConnectAndAskAsync(Harness h)
    {
        var client = await h.ConnectAsync();
        await client.PingAsync(1);
        return client;
    }

    [Fact]
    public async Task FourClientsAreServedAtOnce_AndAFifthOnceOneLeaves()
    {
        await using var h = new Harness();
        var clients = new List<Client>();
        for (var i = 0; i < 4; i++) clients.Add(await ConnectAndAskAsync(h));

        var fifth = ConnectAndAskAsync(h);
        await Task.Delay(Settle, Ct);
        fifth.IsCompleted.Should().BeFalse();
        foreach (var client in clients) await client.PingAsync(2);

        await clients[0].DisposeAsync();
        clients[0] = await fifth;

        foreach (var client in clients) await client.DisposeAsync();
    }

    [Fact]
    public async Task AClientThatLeaves_KeepsItsPlaceUntilItsRunningCallEnds()
    {
        await using var h = new Harness();
        var leaving = await h.ConnectAsync();
        await leaving.SendAsync(1, "terminal_send_keys", h.Keys("slow"));
        await h.Terminal.Started;
        var clients = new List<Client>();
        for (var i = 0; i < 3; i++) clients.Add(await ConnectAndAskAsync(h));

        await leaving.DisposeAsync();
        var next = ConnectAndAskAsync(h);
        await Task.Delay(Settle, Ct);
        next.IsCompleted.Should().BeFalse();

        h.Terminal.Release();
        clients.Add(await next);

        foreach (var client in clients) await client.DisposeAsync();
    }

    [Fact]
    public async Task WhileAnAttachCallRuns_OnlyItsOwnConnectionWaits()
    {
        await using var h = new Harness();
        await using var attached = await h.ConnectAsync();
        await using var other = await h.ConnectAsync();

        await attached.SendAsync(1, "attach_send_input", h.Typed("slow"));
        await h.Terminal.Started;
        // Not awaited yet: on Windows a write only finishes once the other end reads it, and the bridge mustn't now.
        var sent = attached.SendAsync(2, "session_list");
        var answer = attached.ReceiveAsync();
        await other.PingAsync(1);
        await Task.Delay(Settle, Ct);
        answer.IsCompleted.Should().BeFalse();

        h.Terminal.Release();
        (await answer).Should().Be((1, null));
        await sent;
        (await attached.ReceiveAsync()).Should().Be((2, null));
    }

    [Fact]
    public async Task WhenAnIdIsUsedAgain_CancellingItReachesTheLaterCall()
    {
        await using var h = new Harness();
        await using var client = await h.ConnectAsync();

        await client.SendAsync(1, "terminal_send_keys", h.Keys("slow"));
        await h.Terminal.Started;
        await client.SendAsync(1, "terminal_send_keys", h.Keys("queued"));
        await client.SendAsync("""{"method":"cancel","params":{"id":1}}""");

        (await client.ReceiveAsync()).Should().Be((1, "Request cancelled."));
        h.Terminal.Release();
        (await client.ReceiveAsync()).Should().Be((1, null));
    }

    [Fact]
    public async Task ClientsComingAndGoing_AreLogged()
    {
        await using var h = new Harness();
        await h.Logger.SaidAsync(LogLevel.Information, $"MCP bridge: listening on {h.SocketPath} (4 concurrent client slots)");
        await h.Logger.SaidAsync(LogLevel.Debug, "MCP bridge: pipe instance waiting for a client", times: 4);

        var client = await h.ConnectAsync();
        await client.PingAsync(1);
        await h.Logger.SaidAsync(LogLevel.Information, "MCP bridge: client connected");
        await client.DisposeAsync();

        await h.Logger.SaidAsync(LogLevel.Information, "MCP bridge: client disconnected");
        await h.Logger.SaidAsync(LogLevel.Debug, "MCP bridge: pipe instance waiting for a client", times: 5);
        h.Logger.Entries.Should().NotContain(e => e.Level >= LogLevel.Warning);
    }

    /// <summary>A client leaving is normal: no warning, and its place is free again straight away (issue #926).</summary>
    [Theory]
    [InlineData("terminal_send_keys")] // runs while the bridge goes on reading
    [InlineData("attach_send_input")]  // the bridge reads on only once it has ended
    public async Task AnAnswerNobodyIsThereFor_IsDropped_AndLoggedAtDebug(string method)
    {
        await using var h = new Harness();
        await h.Logger.SaidAsync(LogLevel.Debug, "MCP bridge: pipe instance waiting for a client", times: 4);
        var client = await h.ConnectAsync();
        await client.SendAsync(1, method, method == "attach_send_input" ? h.Typed("slow") : h.Keys("slow"));
        await h.Terminal.Started;
        await client.DisposeAsync();
        await Task.Delay(Settle, Ct);

        h.Terminal.Release();

        await h.Logger.SaidAsync(LogLevel.Debug, "MCP bridge: couldn't send a response: ");
        await h.Logger.SaidAsync(LogLevel.Information, "MCP bridge: client disconnected");
        // A warning would come before this: the bridge logs it, waits, and only then makes the next pipe.
        await h.Logger.SaidAsync(LogLevel.Debug, "MCP bridge: pipe instance waiting for a client", times: 5);
        h.Logger.Entries.Should().NotContain(e => e.Level >= LogLevel.Warning);
    }

    /// <summary>On Linux the bridge's next read then fails, rather than finding the end (issue #926).</summary>
    [Fact]
    public async Task AClientThatLeavesWithItsAnswerUnread_HasJustDisconnected()
    {
        await using var h = new Harness();
        await h.Logger.SaidAsync(LogLevel.Debug, "MCP bridge: pipe instance waiting for a client", times: 4);
        var client = await h.ConnectAsync();
        await client.SendAsync(1, "session_list");
        await client.Pipe.ReadExactlyAsync(new byte[1], Ct).AsTask().WaitAsync(Soon, Ct); // the rest has arrived too

        await client.DisposeAsync();

        await h.Logger.SaidAsync(LogLevel.Information, "MCP bridge: client disconnected");
        await h.Logger.SaidAsync(LogLevel.Debug, "MCP bridge: pipe instance waiting for a client", times: 5);
        h.Logger.Entries.Should().NotContain(e => e.Level >= LogLevel.Warning);
    }

    [Fact]
    public async Task AnUnexpectedError_IsAWarning_AndTheNextClientWaitsASecond()
    {
        var logger = new RecordingLogger();
        var pipeName = TestPipe.NewName();
        using var stop = new CancellationTokenSource();
        var server = new McpPipeServer(pipeName,
            _ => new PendingCall(1, "attach_list", default, null, null),
            (_, _, _, _, _, _) => throw new IOException("unexpected"),
            new McpTaskStore(TimeProvider.System), new McpAuditLogger(Path.Combine(Path.GetTempPath(), "never-written.log")),
            call => new McpCallSecrets(call.Method, call.Params, new KnownSecrets(), entry: null), logger)
        {
            InitialPipeRetryDelay = TimeSpan.FromSeconds(1),
            MaxPipeRetryDelay     = TimeSpan.FromSeconds(1),
        };
        var loops = server.RunAsync(stop.Token);
        await logger.SaidAsync(LogLevel.Debug, "MCP bridge: pipe instance waiting for a client", times: 4);
        await using var client = await Client.ConnectAsync(pipeName);

        var started = TimeProvider.System.GetTimestamp();
        await client.SendAsync(1, "attach_list");

        await logger.SaidAsync(LogLevel.Warning, "MCP bridge: connection error");
        await logger.SaidAsync(LogLevel.Debug, "MCP bridge: pipe instance waiting for a client", times: 5);
        TimeProvider.System.GetElapsedTime(started).Should().BeGreaterThan(TimeSpan.FromSeconds(0.9));
        await stop.CancelAsync();
        await loops.WaitAsync(Soon, Ct);
    }

    /// <summary>What closing PolyTerm does (issue #226).</summary>
    [Fact]
    public async Task Dispose_ClosesThePipe_WithAClientConnected_AndItsNameCanBeUsedAgain()
    {
        var h = new Harness();
        await using var client = await h.ConnectAsync();
        await client.PingAsync(1);
        if (!OperatingSystem.IsWindows()) File.Exists(h.SocketPath).Should().BeTrue();

        h.Service.Dispose();

        if (!OperatingSystem.IsWindows()) File.Exists(h.SocketPath).Should().BeFalse();
        (await client.ReadLineAsync()).Should().BeNull();
        h.Logger.Entries.Should().NotContain(e => e.Level >= LogLevel.Warning);

        await using var again = new Harness(h.PipeName);
        await using var next = await again.ConnectAsync();
        await next.PingAsync(1);
        await h.DisposeAsync();
    }

    [Fact]
    public async Task Dispose_GivesUpOnACallThatDoesNotEnd_AfterTwoSeconds()
    {
        await using var h = new Harness();
        await using var client = await h.ConnectAsync();
        await client.SendAsync(1, "terminal_send_keys", h.Keys("slow"));
        await h.Terminal.Started;

        var started = TimeProvider.System.GetTimestamp();
        await Task.Run(h.Service.Dispose, Ct).WaitAsync(Soon, Ct);

        TimeProvider.System.GetElapsedTime(started).Should().BeGreaterThan(TimeSpan.FromSeconds(1.9));
        h.Logger.Entries.Should().ContainSingle(e => e.Level == LogLevel.Warning)
            .Which.Message.Should().Be("MCP bridge: pipe server loops did not exit within 00:00:02");
    }

    [Fact]
    public async Task StopAsync_WaitsForACallThatDoesNotEnd()
    {
        await using var h = new Harness();
        await using var client = await h.ConnectAsync();
        await client.SendAsync(1, "terminal_send_keys", h.Keys("slow"));
        await h.Terminal.Started;

        var stopping = h.Service.StopAsync();
        await Task.Delay(Settle, Ct);
        stopping.IsCompleted.Should().BeFalse();

        h.Terminal.Release();
        await stopping.WaitAsync(Soon, Ct);
        if (!OperatingSystem.IsWindows()) File.Exists(h.SocketPath).Should().BeFalse();
    }
}
