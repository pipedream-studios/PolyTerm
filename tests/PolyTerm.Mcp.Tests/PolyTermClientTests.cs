using System.IO.Pipes;
using System.Text;
using System.Text.Json;
using AwesomeAssertions;
using Xunit;

namespace PolyTerm.Mcp.Tests;

/// <summary>
/// Covers <see cref="PolyTermClient"/>'s lazy connect/reconnect over a real named pipe, standing in for
/// PolyTerm.App's McpBridgeService with a minimal echo server. This is what lets an MCP host (Claude
/// Desktop) start <c>polyterm-mcp</c> before PolyTerm is running, and survive PolyTerm restarting.
/// </summary>
public sealed class PolyTermClientTests
{
    // Kept short on purpose: on macOS/Linux a named pipe is a Unix domain socket at $TMPDIR/CoreFxPipe_<name>,
    // and macOS rejects paths over ~104 chars — a full GUID plus the runner's long $TMPDIR overflows that.
    private static string NewPipeName() => $"pt-{Guid.NewGuid():N}"[..11];

    /// <summary>
    /// Accepts one client and answers each request line with <c>{"id":..,"result":{"method":..}}</c>
    /// until the client disconnects or <paramref name="maxRequests"/> is reached, then closes the pipe.
    /// </summary>
    private static async Task ServeAsync(string pipeName, int maxRequests, CancellationToken ct, int instances = 1)
    {
        await using var server = new NamedPipeServerStream(pipeName, PipeDirection.InOut, instances,
            PipeTransmissionMode.Byte, PipeOptions.Asynchronous);
        await server.WaitForConnectionAsync(ct);

        var utf8 = new UTF8Encoding(false);
        using var reader = new StreamReader(server, utf8, leaveOpen: true);
        await using var writer = new StreamWriter(server, utf8, leaveOpen: true) { AutoFlush = true };

        for (var i = 0; i < maxRequests; i++)
        {
            var line = await reader.ReadLineAsync(ct);
            if (line is null) return;
            using var doc = JsonDocument.Parse(line);
            var id = doc.RootElement.GetProperty("id").GetInt32();
            var method = doc.RootElement.GetProperty("method").GetString();
            await writer.WriteLineAsync(JsonSerializer.Serialize(new { id, result = new { method } }));
        }
    }

    /// <summary>A bridge end the test drives by hand: reads requests and answers them in whatever order it likes.</summary>
    private sealed class ManualServer : IAsyncDisposable
    {
        private readonly NamedPipeServerStream _pipe;
        private readonly StreamReader _reader;
        private readonly StreamWriter _writer;
        private readonly Task _connected;

        public ManualServer(string pipeName, CancellationToken ct)
        {
            _pipe = new NamedPipeServerStream(pipeName, PipeDirection.InOut, 1,
                PipeTransmissionMode.Byte, PipeOptions.Asynchronous);
            var utf8 = new UTF8Encoding(false);
            _reader = new StreamReader(_pipe, utf8, leaveOpen: true);
            _writer = new StreamWriter(_pipe, utf8, leaveOpen: true);
            _connected = _pipe.WaitForConnectionAsync(ct);
        }

        public async Task<(int Id, string Method, JsonElement Params)> ReadAsync(CancellationToken ct)
        {
            await _connected;
            var line = await _reader.ReadLineAsync(ct) ?? throw new EndOfStreamException();
            using var doc = JsonDocument.Parse(line);
            var root = doc.RootElement;
            return (root.GetProperty("id").GetInt32(), root.GetProperty("method").GetString()!, root.GetProperty("params").Clone());
        }

        public async Task<(string Method, JsonElement Params)> ReadNotificationAsync(CancellationToken ct)
        {
            await _connected;
            var line = await _reader.ReadLineAsync(ct) ?? throw new EndOfStreamException();
            using var doc = JsonDocument.Parse(line);
            var root = doc.RootElement;
            root.TryGetProperty("id", out _).Should().BeFalse("notifications must not carry a top-level id");
            return (root.GetProperty("method").GetString()!, root.GetProperty("params").Clone());
        }

        public async Task AnswerAsync(int id, object result, CancellationToken ct)
        {
            await _writer.WriteLineAsync(JsonSerializer.Serialize(new { id, result }).AsMemory(), ct);
            await _writer.FlushAsync(ct);
        }

        public ValueTask DisposeAsync() => _pipe.DisposeAsync();
    }

    [Fact]
    public async Task CallAsync_ConcurrentCalls_EachGetTheirOwnResponse_InAnyOrder()
    {
        var pipeName = NewPipeName();
        using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(10));
        await using var server = new ManualServer(pipeName, cts.Token);
        using var client = new PolyTermClient(pipeName, connectTimeoutMs: 2_000);

        var first  = client.CallAsync("first", ct: cts.Token);
        var second = client.CallAsync("second", ct: cts.Token);
        var a = await server.ReadAsync(cts.Token);
        var b = await server.ReadAsync(cts.Token);

        await server.AnswerAsync(b.Id, new { method = b.Method }, cts.Token);
        (await second).GetProperty("method").GetString().Should().Be("second");
        first.IsCompleted.Should().BeFalse();

        await server.AnswerAsync(a.Id, new { method = a.Method }, cts.Token);
        (await first).GetProperty("method").GetString().Should().Be("first");
    }

    [Fact]
    public async Task CallAsync_SendsRequests_InTheOrderTheCallsWereMade()
    {
        var pipeName = NewPipeName();
        using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(10));
        await using var server = new ManualServer(pipeName, cts.Token);
        using var client = new PolyTermClient(pipeName, connectTimeoutMs: 2_000);
        var names = Enumerable.Range(1, 50).Select(i => $"call_{i}").ToArray();

        // Made back to back, before the first has even connected.
        var calls = names.Select(name => client.CallAsync(name, ct: cts.Token)).ToArray();

        var received = new List<(int Id, string Method, JsonElement Params)>();
        foreach (var _ in names)
            received.Add(await server.ReadAsync(cts.Token));
        received.Select(r => r.Method).Should().Equal(names);

        foreach (var request in received)
            await server.AnswerAsync(request.Id, new { }, cts.Token);
        await Task.WhenAll(calls);
    }

    [Fact]
    public async Task CallAsync_WhenPolyTermGoesAway_EveryWaitingCallFails_NamingIt()
    {
        var pipeName = NewPipeName();
        using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(10));
        var server = new ManualServer(pipeName, cts.Token);
        using var client = new PolyTermClient(pipeName, connectTimeoutMs: 2_000);

        var first  = client.CallAsync("terminal_execute", ct: cts.Token);
        var second = client.CallAsync("sftp_read", ct: cts.Token);
        await server.ReadAsync(cts.Token);
        await server.ReadAsync(cts.Token);
        await server.DisposeAsync();

        (await FluentActions.Awaiting(() => first).Should().ThrowAsync<InvalidOperationException>())
            .WithMessage("Lost connection to PolyTerm during 'terminal_execute'*");
        (await FluentActions.Awaiting(() => second).Should().ThrowAsync<InvalidOperationException>())
            .WithMessage("Lost connection to PolyTerm during 'sftp_read'*");
    }

    [Fact]
    public async Task CallAsync_WhenPolyTermGoesAwayAfterReadingRequest_DoesNotRetryOnRestartedInstance()
    {
        var pipeName = NewPipeName();
        using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(10));
        var firstServer = new ManualServer(pipeName, cts.Token);
        using var client = new PolyTermClient(pipeName, connectTimeoutMs: 2_000);

        var first  = client.CallAsync("terminal_execute", ct: cts.Token);
        var second = client.CallAsync("sftp_delete", ct: cts.Token);
        await firstServer.ReadAsync(cts.Token);
        await firstServer.ReadAsync(cts.Token);
        await firstServer.DisposeAsync();

        await using var secondServer = new ManualServer(pipeName, cts.Token);

        (await FluentActions.Awaiting(() => first).Should().ThrowAsync<InvalidOperationException>())
            .WithMessage("Lost connection to PolyTerm during 'terminal_execute'*");
        (await FluentActions.Awaiting(() => second).Should().ThrowAsync<InvalidOperationException>())
            .WithMessage("Lost connection to PolyTerm during 'sftp_delete'*");

        var third = client.CallAsync("session_list", ct: cts.Token);
        var received = await secondServer.ReadAsync(cts.Token);
        received.Method.Should().Be("session_list");
        await secondServer.AnswerAsync(received.Id, new { method = received.Method }, cts.Token);
        (await third).GetProperty("method").GetString().Should().Be("session_list");
    }

    [Fact]
    public async Task CallAsync_Cancelled_SendsCancelNotification_StopsWaiting_AndLeavesTheConnectionUsable()
    {
        var pipeName = NewPipeName();
        using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(10));
        await using var server = new ManualServer(pipeName, cts.Token);
        using var client = new PolyTermClient(pipeName, connectTimeoutMs: 2_000);

        using var giveUp = new CancellationTokenSource();
        var abandoned = client.CallAsync("slow", ct: giveUp.Token);
        var slow = await server.ReadAsync(cts.Token);
        await giveUp.CancelAsync();
        await FluentActions.Awaiting(() => abandoned.WaitAsync(cts.Token)).Should().ThrowAsync<OperationCanceledException>();
        cts.IsCancellationRequested.Should().BeFalse("cancelling a call must return promptly without waiting for the server to read the cancel notification");

        var cancel = await server.ReadNotificationAsync(cts.Token);
        cancel.Method.Should().Be("cancel");
        cancel.Params.GetProperty("id").GetInt32().Should().Be(slow.Id);

        var next = client.CallAsync("next", ct: cts.Token);
        var request = await server.ReadAsync(cts.Token);
        await server.AnswerAsync(slow.Id, new { method = "slow" }, cts.Token); // late, and ignored
        await server.AnswerAsync(request.Id, new { method = request.Method }, cts.Token);

        (await next).GetProperty("method").GetString().Should().Be("next");
    }

    [Fact]
    public async Task CallAsync_CancelledBeforeSending_DoesNotWriteRequestOrCancel()
    {
        var pipeName = NewPipeName();
        using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(10));
        await using var server = new ManualServer(pipeName, cts.Token);
        using var client = new PolyTermClient(pipeName, connectTimeoutMs: 2_000);

        // Establish the connection first with a normal call.
        var first = client.CallAsync("first", ct: cts.Token);
        var req1 = await server.ReadAsync(cts.Token);
        await server.AnswerAsync(req1.Id, new { method = "first" }, cts.Token);
        await first;

        using var preCancelled = new CancellationTokenSource();
        await preCancelled.CancelAsync();
        await FluentActions.Awaiting(() => client.CallAsync("never_sent", ct: preCancelled.Token))
            .Should().ThrowAsync<OperationCanceledException>();

        // The next message the server reads must be the subsequent real request, not never_sent or a cancel.
        var second = client.CallAsync("second", ct: cts.Token);
        var req2 = await server.ReadAsync(cts.Token);
        req2.Method.Should().Be("second");
        await server.AnswerAsync(req2.Id, new { method = "second" }, cts.Token);
        await second;
    }

    /// <summary>
    /// More than the pipe can buffer going both ways at once. The client has to keep reading while it writes
    /// (the deadlock seen in issue #321), and write each request whole.
    /// </summary>
    [Fact]
    public async Task CallAsync_LargeRequestsAndResponsesAtOnce_DoNotDeadlock()
    {
        var pipeName = NewPipeName();
        using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(30));
        await using var server = new ManualServer(pipeName, cts.Token);
        using var client = new PolyTermClient(pipeName, connectTimeoutMs: 2_000);
        const int count = 40;
        var large = new string('x', 200_000);

        var calls = Enumerable.Range(0, count)
            .Select(i => client.CallAsync($"call_{i}", new { content = large }, cts.Token))
            .ToArray();

        // The server answers each request before reading the next, as the bridge did before issue #414.
        for (var i = 0; i < count; i++)
        {
            var request = await server.ReadAsync(cts.Token);
            request.Params.GetProperty("content").GetString().Should().HaveLength(large.Length);
            await server.AnswerAsync(request.Id, new { method = request.Method, text = large }, cts.Token);
        }

        var results = await Task.WhenAll(calls);
        results.Select(r => r.GetProperty("method").GetString())
            .Should().Equal(Enumerable.Range(0, count).Select(i => $"call_{i}"));
    }

    [Fact]
    public async Task CallAsync_WhenPolyTermNotRunning_ThrowsClearError()
    {
        var pipeName = NewPipeName();
        using var client = new PolyTermClient(pipeName, connectTimeoutMs: 200);

        var act = () => client.CallAsync("session_list");

        (await act.Should().ThrowAsync<InvalidOperationException>())
            .WithMessage("*PolyTerm isn't running*");
    }

    [Fact]
    public async Task CallAsync_ConnectsLazily_OncePolyTermStarts()
    {
        var pipeName = NewPipeName();
        using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(10));
        using var client = new PolyTermClient(pipeName, connectTimeoutMs: 200);

        // First call before the "app" is up fails but doesn't poison the client.
        await FluentActions.Awaiting(() => client.CallAsync("session_list", ct: cts.Token))
            .Should().ThrowAsync<InvalidOperationException>();

        var serve = ServeAsync(pipeName, maxRequests: 1, cts.Token);
        var result = await client.CallAsync("session_list", ct: cts.Token);

        result.GetProperty("method").GetString().Should().Be("session_list");
        await serve;
    }

    [Fact]
    public async Task CallAsync_AfterPolyTermRestarts_Reconnects()
    {
        var pipeName = NewPipeName();
        using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(10));
        using var client = new PolyTermClient(pipeName, connectTimeoutMs: 2_000);

        // First "PolyTerm" instance answers one request, then exits (closes the pipe).
        var first = ServeAsync(pipeName, maxRequests: 1, cts.Token);
        (await client.CallAsync("session_list", ct: cts.Token)).GetProperty("method").GetString().Should().Be("session_list");
        await first;

        // A restarted instance on the same pipe name; the client's old pipe is now broken.
        var second = ServeAsync(pipeName, maxRequests: 1, cts.Token);
        var result = await client.CallAsync("connection_list", ct: cts.Token);

        result.GetProperty("method").GetString().Should().Be("connection_list");
        await second;
    }

    /// <summary>Stands in for the program: "starting" it runs what the test gives.</summary>
    private sealed class FakeStarter(Action? start = null) : IAppStarter, IDisposable
    {
        private readonly SemaphoreSlim _turn = new(1, 1);
        public int Starts;
        public bool IsEnabled { get; set; } = true;
        public bool Running { get; set; }

        public async Task<IDisposable> TakeTurnAsync(CancellationToken ct)
        {
            await _turn.WaitAsync(ct);
            return new Turn(_turn);
        }

        public void Dispose() => _turn.Dispose();

        public bool IsRunning() => Running;

        public void Start()
        {
            Interlocked.Increment(ref Starts);
            start?.Invoke();
        }

        private sealed class Turn(SemaphoreSlim turn) : IDisposable
        {
            public void Dispose() => turn.Release();
        }
    }

    [Fact]
    public async Task CallAsync_WhenPolyTermIsNotRunning_StartsIt_AndCarriesOnWithTheCall()
    {
        var pipeName = NewPipeName();
        using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(10));
        var serve = Task.CompletedTask;
        using var starter = new FakeStarter(() => serve = ServeAsync(pipeName, maxRequests: 1, cts.Token));
        using var client = new PolyTermClient(pipeName, starter: starter);

        var result = await client.CallAsync("session_list", ct: cts.Token);

        result.GetProperty("method").GetString().Should().Be("session_list");
        starter.Starts.Should().Be(1);
        await serve;
    }

    [Fact]
    public async Task CallAsync_WhenTheSettingIsOff_DoesNotStartPolyTerm()
    {
        using var starter = new FakeStarter { IsEnabled = false };
        using var client = new PolyTermClient(NewPipeName(), connectTimeoutMs: 100, starter);

        await FluentActions.Awaiting(() => client.CallAsync("session_list", ct: TestContext.Current.CancellationToken))
            .Should().ThrowAsync<InvalidOperationException>().WithMessage("PolyTerm isn't running*");

        starter.Starts.Should().Be(0);
    }

    [Fact]
    public async Task CallAsync_WhenPolyTermIsAnswering_DoesNotStartAnother()
    {
        var pipeName = NewPipeName();
        using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(10));
        using var starter = new FakeStarter();
        using var client = new PolyTermClient(pipeName, starter: starter);
        var serve = ServeAsync(pipeName, maxRequests: 1, cts.Token);

        await client.CallAsync("session_list", ct: cts.Token);

        starter.Starts.Should().Be(0);
        await serve;
    }

    [Fact]
    public async Task CallAsync_WhenPolyTermIsStillOpening_WaitsForIt_AndDoesNotStartAnother()
    {
        var pipeName = NewPipeName();
        using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(10));
        using var starter = new FakeStarter { Running = true };
        using var client = new PolyTermClient(pipeName, starter: starter);

        var call = client.CallAsync("session_list", ct: cts.Token);
        await Task.Delay(1_500, cts.Token);
        var serve = ServeAsync(pipeName, maxRequests: 1, cts.Token);

        (await call).GetProperty("method").GetString().Should().Be("session_list");
        starter.Starts.Should().Be(0);
        await serve;
    }

    [Fact]
    public async Task CallAsync_FromTwoAgentsAtOnce_StartsPolyTermOnce()
    {
        var pipeName = NewPipeName();
        using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(10));
        var serve = Task.CompletedTask;
        // Both listening before either agent connects, as in PolyTerm. With one after the other, an agent that connects
        // as the first one closes is cut off.
        using var starter = new FakeStarter(() => serve = Task.WhenAll(
            ServeAsync(pipeName, maxRequests: 1, cts.Token, instances: 2),
            ServeAsync(pipeName, maxRequests: 1, cts.Token, instances: 2)));

        async Task<string?> CallAsync()
        {
            using var client = new PolyTermClient(pipeName, starter: starter);
            return (await client.CallAsync("session_list", ct: cts.Token)).GetProperty("method").GetString();
        }

        (await Task.WhenAll(CallAsync(), CallAsync())).Should().Equal("session_list", "session_list");
        starter.Starts.Should().Be(1);
        await serve;
    }

    [Fact]
    public async Task CallAsync_WhenPolyTermIsStartedButNeverAnswers_SaysSo()
    {
        using var starter = new FakeStarter();
        using var client = new PolyTermClient(NewPipeName(), starter: starter, startTimeoutMs: 1_000);

        await FluentActions.Awaiting(() => client.CallAsync("session_list", ct: TestContext.Current.CancellationToken))
            .Should().ThrowAsync<InvalidOperationException>().WithMessage("*isn't answering*");

        starter.Starts.Should().Be(1);
    }

    [Fact]
    public async Task CallAsync_CancelledWhileStarting_IsCancelled()
    {
        using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(1));
        using var starter = new FakeStarter();
        using var client = new PolyTermClient(NewPipeName(), starter: starter);

        await FluentActions.Awaiting(() => client.CallAsync("session_list", ct: cts.Token))
            .Should().ThrowAsync<OperationCanceledException>();
    }
}
