using System.Collections.Concurrent;
using System.IO.Pipes;
using System.Text;
using System.Text.Json;
using AwesomeAssertions;
using Microsoft.Extensions.Logging.Abstractions;
using Moq;
using PolyTerm.App.McpBridge;
using PolyTerm.App.McpBridge.Approval;
using PolyTerm.Engine;
using Xunit;

namespace PolyTerm.App.Tests;

/// <summary>
/// Covers issue #414 over a real named pipe: a slow call holds up only the later calls on its own session, which
/// still run one at a time and in order. "Slow" is a terminal whose send doesn't finish until the test releases
/// it, or a connect that never completes, so nothing here depends on how long anything takes.
/// </summary>
[Collection("AppSettings")]
public sealed class McpBridgeServiceConcurrencyTests
{
    private static readonly TimeSpan Soon = TimeSpan.FromSeconds(10);

    /// <summary>Long enough for a call that wrongly didn't wait to have reached the terminal.</summary>
    private static readonly TimeSpan Settle = TimeSpan.FromMilliseconds(300);

    private sealed class GatedTerminal : ITerminalChannel
    {
        private readonly ConcurrentDictionary<string, TaskCompletionSource> _gates = new();

        /// <summary>Everything sent to the terminal, in the order the sends started.</summary>
        public ConcurrentQueue<string> Sent { get; } = new();

        /// <summary>Input that starts with this doesn't finish sending until <see cref="Release"/>.</summary>
        public const string Slow = "slow";

        private TaskCompletionSource Gate(string input) =>
            _gates.GetOrAdd(input, _ => new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously));

        public void Release(string input) => Gate(input).TrySetResult();

        public async ValueTask SendInputAsync(ReadOnlyMemory<byte> data, CancellationToken ct = default)
        {
            var text = Encoding.UTF8.GetString(data.Span);
            Sent.Enqueue(text);
            if (text.StartsWith(Slow, StringComparison.Ordinal))
                await Gate(text).Task.WaitAsync(ct);
        }

        /// <summary>Waits until <paramref name="input"/> has been sent.</summary>
        public async Task ReceivedAsync(string input)
        {
            var deadline = DateTime.UtcNow + Soon;
            while (!Sent.Contains(input))
            {
                DateTime.UtcNow.Should().BeBefore(deadline, $"'{input}' should reach the terminal");
                await Task.Delay(10, TestContext.Current.CancellationToken);
            }
        }

#pragma warning disable CS0067
        public event EventHandler<ReadOnlyMemory<byte>>? OutputReceived;
#pragma warning restore CS0067
        public string TerminalType => "xterm-256color";
        public ValueTask ResizeAsync(int cols, int rows, CancellationToken ct = default) => ValueTask.CompletedTask;
        public void RegisterOutputSink(Action<ReadOnlyMemory<byte>> sink) { }
    }

    private sealed record FakeSession(string Id, GatedTerminal Terminal);

    private sealed class Client : IAsyncDisposable
    {
        private readonly NamedPipeClientStream _pipe;
        private readonly StreamReader _reader;
        private readonly StreamWriter _writer;

        private Client(NamedPipeClientStream pipe)
        {
            var utf8 = new UTF8Encoding(false);
            _pipe   = pipe;
            _reader = new StreamReader(pipe, utf8, leaveOpen: true);
            _writer = new StreamWriter(pipe, utf8, leaveOpen: true) { AutoFlush = true };
        }

        public static async Task<Client> ConnectAsync(string pipeName)
        {
            var pipe = new NamedPipeClientStream(".", pipeName, PipeDirection.InOut, PipeOptions.Asynchronous);
            using var cts = new CancellationTokenSource(Soon);
            await pipe.ConnectAsync(cts.Token);
            return new Client(pipe);
        }

        public async Task SendAsync(int id, string method, object? args = null)
        {
            using var cts = new CancellationTokenSource(Soon);
            await _writer.WriteLineAsync(JsonSerializer.Serialize(new { id, method, @params = args }).AsMemory(), cts.Token);
        }

        public async Task<JsonElement> ReceiveAsync()
        {
            using var cts = new CancellationTokenSource(Soon);
            var line = await _reader.ReadLineAsync(cts.Token) ?? throw new EndOfStreamException();
            using var doc = JsonDocument.Parse(line);
            return doc.RootElement.Clone();
        }

        /// <summary>The ID of the next response, which must not be an error.</summary>
        public async Task<int> NextAnsweredIdAsync()
        {
            var response = await ReceiveAsync();
            response.TryGetProperty("error", out var error).Should().BeFalse($"the call should succeed, not say '{error}'");
            return response.GetProperty("id").GetInt32();
        }

        public async ValueTask DisposeAsync() => await _pipe.DisposeAsync();
    }

    private sealed class Harness : IAsyncDisposable
    {
        public required McpBridgeService Service { get; init; }
        public required string PipeName { get; init; }
        public required string AuditPath { get; init; }
        public required FakeSession A { get; init; }
        public required FakeSession B { get; init; }
        public required ConnectionProfile SlowProfile { get; init; }
        public required Task SlowOpenStarted { get; init; }

        public Task<Client> ConnectAsync() => Client.ConnectAsync(PipeName);

        public async ValueTask DisposeAsync()
        {
            await Service.DisposeAsync();
            File.Delete(AuditPath);
        }
    }

    private static object Keys(FakeSession session, string keys) => new { session_id = session.Id, keys };

    private static async Task<Harness> StartAsync(IApprovalGate? gate = null)
    {
        var pipeName  = TestPipe.NewName();
        var auditPath = Path.Combine(Path.GetTempPath(), $"polyterm-test-audit-{Guid.NewGuid():N}.log");

        var slowProfile = new ConnectionProfile { Name = "slow", ProtocolId = "rdp" };
        var profiles = new Mock<IProfileStore>();
        profiles.Setup(p => p.GetAllAsync(It.IsAny<CancellationToken>())).ReturnsAsync([slowProfile]);
        profiles.Setup(p => p.ResolveAsync(slowProfile.Id, It.IsAny<CancellationToken>())).ReturnsAsync(slowProfile);

        // The connect to "slow" only ends when the bridge stops.
        var slowOpenStarted = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var sessions = new Mock<ISessionManager>();
        sessions.Setup(s => s.OpenAsync(slowProfile.Id, It.IsAny<CancellationToken>()))
            .Returns(async (Guid _, CancellationToken ct) =>
            {
                slowOpenStarted.TrySetResult();
                await Task.Delay(Timeout.Infinite, ct);
                return null!;
            });

        if (gate is null)
        {
            var allow = new Mock<IApprovalGate>();
            allow.Setup(g => g.CheckAsync(It.IsAny<McpAction>(), It.IsAny<ConnectionProfile>(), It.IsAny<string>(), It.IsAny<CancellationToken>()))
                .ReturnsAsync(ApprovalDecision.ByPolicy("Allow"));
            gate = allow.Object;
        }

        var service = new McpBridgeService(sessions.Object, profiles.Object, gate,
            NullLogger<McpBridgeService>.Instance, pipeName, auditPath);

        FakeSession Open(string name)
        {
            var terminal = new GatedTerminal();
            var session  = new Mock<IProtocolSession>();
            var id       = Guid.NewGuid();
            session.SetupGet(s => s.SessionId).Returns(id);
            session.SetupGet(s => s.Profile).Returns(new ConnectionProfile { Name = name, ProtocolId = "ssh" });
            session.SetupGet(s => s.Terminal).Returns(terminal);
            sessions.Raise(s => s.SessionOpened += null, sessions.Object, new SessionEventArgs { Session = session.Object });
            return new FakeSession(id.ToString(), terminal);
        }

        var harness = new Harness
        {
            Service = service, PipeName = pipeName, AuditPath = auditPath,
            A = Open("a"), B = Open("b"), SlowProfile = slowProfile, SlowOpenStarted = slowOpenStarted.Task,
        };

        service.Start();
        await Task.Delay(200, TestContext.Current.CancellationToken);
        return harness;
    }

    [Fact]
    public async Task WhileAConnectionOpenWaits_OtherCallsAreAnswered()
    {
        await using var h = await StartAsync();
        await using var client = await h.ConnectAsync();

        await client.SendAsync(1, "connection_open", new { name = "slow" });
        await client.SendAsync(2, "session_list");
        (await client.NextAnsweredIdAsync()).Should().Be(2);

        await client.SendAsync(3, "terminal_send_keys", Keys(h.A, "ls\r"));
        (await client.NextAnsweredIdAsync()).Should().Be(3);
    }

    [Fact]
    public async Task ASlowCallOnOneSession_DoesNotHoldUpAnother()
    {
        await using var h = await StartAsync();
        await using var client = await h.ConnectAsync();

        await client.SendAsync(1, "terminal_send_keys", Keys(h.A, "slow-1"));
        await h.A.Terminal.ReceivedAsync("slow-1");
        await client.SendAsync(2, "terminal_send_keys", Keys(h.B, "quick"));

        (await client.NextAnsweredIdAsync()).Should().Be(2);

        h.A.Terminal.Release("slow-1");
        (await client.NextAnsweredIdAsync()).Should().Be(1);
    }

    [Fact]
    public async Task CallsOnTheSameSession_RunOneAtATime_InTheOrderTheyWereSent()
    {
        await using var h = await StartAsync();
        await using var client = await h.ConnectAsync();

        for (var i = 1; i <= 8; i++)
            await client.SendAsync(i, "terminal_send_keys", Keys(h.A, $"slow-{i}"));

        for (var i = 1; i <= 8; i++)
        {
            await h.A.Terminal.ReceivedAsync($"slow-{i}");
            if (i == 1) await Task.Delay(Settle, TestContext.Current.CancellationToken);

            h.A.Terminal.Sent.Should().Equal(Enumerable.Range(1, i).Select(n => $"slow-{n}"),
                "nothing may start before the call ahead of it has finished");

            h.A.Terminal.Release($"slow-{i}");
            (await client.NextAnsweredIdAsync()).Should().Be(i);
        }
    }

    [Fact]
    public async Task CallsOnTheSameSession_FromTwoClients_StillWaitForEachOther()
    {
        await using var h = await StartAsync();
        await using var first  = await h.ConnectAsync();
        await using var second = await h.ConnectAsync();

        await first.SendAsync(1, "terminal_send_keys", Keys(h.A, "slow-first"));
        await h.A.Terminal.ReceivedAsync("slow-first");
        await second.SendAsync(1, "terminal_send_keys", Keys(h.A, "second"));
        await Task.Delay(Settle, TestContext.Current.CancellationToken);

        h.A.Terminal.Sent.Should().Equal("slow-first");

        h.A.Terminal.Release("slow-first");
        (await first.NextAnsweredIdAsync()).Should().Be(1);
        (await second.NextAnsweredIdAsync()).Should().Be(1);
        h.A.Terminal.Sent.Should().Equal("slow-first", "second");
    }

    [Fact]
    public async Task TerminalRead_AndAttach_DoNotWaitForTheSessionsTurn()
    {
        await using var h = await StartAsync();
        await using var client = await h.ConnectAsync();

        await client.SendAsync(1, "terminal_send_keys", Keys(h.A, "slow-1"));
        await h.A.Terminal.ReceivedAsync("slow-1");

        await client.SendAsync(2, "terminal_read", new { session_id = h.A.Id });
        (await client.NextAnsweredIdAsync()).Should().Be(2);

        await client.SendAsync(3, "attach_send_input", new { session_id = h.A.Id, data = "typed" });
        (await client.NextAnsweredIdAsync()).Should().Be(3);
        h.A.Terminal.Sent.Should().Equal("slow-1", "typed");

        h.A.Terminal.Release("slow-1");
        (await client.NextAnsweredIdAsync()).Should().Be(1);
    }

    [Theory]
    [InlineData("session_list", false)]
    [InlineData("connection_list", false)]
    [InlineData("connection_open", false)]
    [InlineData("terminal_read", false)]
    [InlineData("framebuffer_screenshot", false)]
    [InlineData("connection_close", true)]
    [InlineData("terminal_execute", true)]
    [InlineData("terminal_send_keys", true)]
    [InlineData("sftp_list", true)]
    [InlineData("sftp_read", true)]
    [InlineData("sftp_write", true)]
    [InlineData("framebuffer_click", true)]
    [InlineData("framebuffer_type", true)]
    [InlineData("framebuffer_key", true)]
    [InlineData("framebuffer_resize", true)]
    public void NeedsSessionTurn_IsOnlySkippedByTheTwoReadsAndCallsThatActOnNoSession(string method, bool expected) =>
        McpBridgeService.NeedsSessionTurn(method).Should().Be(expected);

    [Fact]
    public async Task WhenAClientLeaves_ItsWaitingCallsAreDropped_AndTheSessionStaysUsable()
    {
        await using var h = await StartAsync();
        await using var staying = await h.ConnectAsync();
        var leaving = await h.ConnectAsync();

        await leaving.SendAsync(1, "terminal_send_keys", Keys(h.A, "slow-running"));
        await h.A.Terminal.ReceivedAsync("slow-running");
        await leaving.SendAsync(2, "terminal_send_keys", Keys(h.A, "abandoned"));
        await Task.Delay(Settle, TestContext.Current.CancellationToken);
        await leaving.DisposeAsync();
        await Task.Delay(Settle, TestContext.Current.CancellationToken);

        await staying.SendAsync(3, "terminal_send_keys", Keys(h.A, "next"));
        await Task.Delay(Settle, TestContext.Current.CancellationToken);
        h.A.Terminal.Sent.Should().Equal(["slow-running"], "the call that was already running still holds the session");

        h.A.Terminal.Release("slow-running");
        (await staying.NextAnsweredIdAsync()).Should().Be(3);
        h.A.Terminal.Sent.Should().Equal("slow-running", "next");
    }

    [Fact]
    public async Task AGatedCall_GivesTheGateATokenThatIsCancelledWhenItsClientLeaves()
    {
        var gaveUp = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var asked  = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var gate = new Mock<IApprovalGate>();
        gate.Setup(g => g.CheckAsync(It.IsAny<McpAction>(), It.IsAny<ConnectionProfile>(), It.IsAny<string>(), It.IsAny<CancellationToken>()))
            .Returns(async (McpAction _, ConnectionProfile _, string _, CancellationToken ct) =>
            {
                asked.TrySetResult();
                try { await Task.Delay(Timeout.Infinite, ct); }
                catch (OperationCanceledException) { gaveUp.TrySetResult(); throw; }
                return ApprovalDecision.ByUser(true);
            });
        await using var h = await StartAsync(gate.Object);
        var client = await h.ConnectAsync();

        await client.SendAsync(1, "terminal_send_keys", Keys(h.A, "never"));
        await asked.Task.WaitAsync(Soon, TestContext.Current.CancellationToken);
        await client.DisposeAsync();

        await gaveUp.Task.WaitAsync(Soon, TestContext.Current.CancellationToken);
        h.A.Terminal.Sent.Should().BeEmpty();
    }

    /// <summary>Each call's prompt belongs to its own client, and stays open when another one leaves.</summary>
    [Fact]
    public async Task WhenOneOfTwoClientsLeaves_OnlyItsOwnPromptCloses()
    {
        var asked   = new ConcurrentDictionary<string, TaskCompletionSource>();
        var gaveUp  = new ConcurrentDictionary<string, TaskCompletionSource>();
        var approve = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        foreach (var name in new[] { "a", "b" })
        {
            asked[name]  = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            gaveUp[name] = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        }
        var gate = new Mock<IApprovalGate>();
        gate.Setup(g => g.CheckAsync(It.IsAny<McpAction>(), It.IsAny<ConnectionProfile>(), It.IsAny<string>(), It.IsAny<CancellationToken>()))
            .Returns(async (McpAction _, ConnectionProfile profile, string _, CancellationToken ct) =>
            {
                asked[profile.Name].TrySetResult();
                try { await approve.Task.WaitAsync(ct); }
                catch (OperationCanceledException) { gaveUp[profile.Name].TrySetResult(); throw; }
                return ApprovalDecision.ByUser(true);
            });
        await using var h = await StartAsync(gate.Object);
        await using var staying = await h.ConnectAsync();
        var leaving = await h.ConnectAsync();

        // The one that leaves asks first, so that the other's call comes after it in everything they share.
        await leaving.SendAsync(1, "terminal_send_keys", Keys(h.A, "never"));
        await asked["a"].Task.WaitAsync(Soon, TestContext.Current.CancellationToken);
        await staying.SendAsync(2, "terminal_send_keys", Keys(h.B, "approved"));
        await asked["b"].Task.WaitAsync(Soon, TestContext.Current.CancellationToken);
        await leaving.DisposeAsync();
        await gaveUp["a"].Task.WaitAsync(Soon, TestContext.Current.CancellationToken);

        gaveUp["b"].Task.IsCompleted.Should().BeFalse();
        approve.SetResult();
        (await staying.NextAnsweredIdAsync()).Should().Be(2);
        h.A.Terminal.Sent.Should().BeEmpty();
        h.B.Terminal.Sent.Should().Equal("approved");
    }

    /// <summary>
    /// Both ends writing more than the pipe can buffer, at once: if either stopped reading while it wrote, they'd
    /// block each other for good (as in issue #321). The client here reads and writes at the same time, as
    /// <c>polyterm-mcp</c> does.
    /// </summary>
    [Fact]
    public async Task ManyLargeCallsAtOnce_AreAllAnswered_WithWholeLines()
    {
        await using var h = await StartAsync();
        await using var client = await h.ConnectAsync();
        const int calls = 60;
        var large = new string('x', 200_000);

        var reading = Task.Run(async () =>
        {
            var ids = new List<int>();
            for (var i = 0; i < calls; i++)
                ids.Add((await client.ReceiveAsync()).GetProperty("id").GetInt32());
            return ids;
        }, TestContext.Current.CancellationToken);

        for (var i = 1; i <= calls; i++)
        {
            // Odd calls send a lot to the bridge; even ones name an unknown method that long, which it sends back.
            if (i % 2 == 1)
                await client.SendAsync(i, "terminal_send_keys", Keys(i % 4 == 1 ? h.A : h.B, large));
            else
                await client.SendAsync(i, large);
        }

        (await reading).Should().BeEquivalentTo(Enumerable.Range(1, calls));
    }

    [Fact]
    public async Task Stopping_WithCallsRunningAndWaiting_Finishes()
    {
        await using var h = await StartAsync();
        await using var client = await h.ConnectAsync();

        await client.SendAsync(1, "connection_open", new { name = "slow" });
        await client.SendAsync(2, "terminal_send_keys", Keys(h.A, "slow-1"));
        await client.SendAsync(3, "terminal_send_keys", Keys(h.A, "slow-2"));
        await client.SendAsync(4, "session_list");

        // Waiting for the session_list sent after slow-2 guarantees the bridge has read slow-2 and queued it
        // behind slow-1 before StopAsync runs; the other two waits guarantee both slow calls are already running.
        await h.SlowOpenStarted.WaitAsync(Soon, TestContext.Current.CancellationToken);
        await h.A.Terminal.ReceivedAsync("slow-1");
        (await client.NextAnsweredIdAsync()).Should().Be(4);

        await h.Service.StopAsync().WaitAsync(Soon, TestContext.Current.CancellationToken);

        h.A.Terminal.Sent.Should().Equal("slow-1");
    }

    [Theory]
    [InlineData(true,  false)] // bridge stopping, fresh ticket (HadToWait == false, e.g. predecessor left queue on stop)
    [InlineData(false, false)] // bridge stopping, no session turn (turn == null)
    [InlineData(true,  true)]  // client left, fresh ticket (HadToWait == false)
    [InlineData(false, true)]  // client left, no session turn (turn == null)
    public async Task RunCall_WhenAlreadyCancelled_DoesNotDispatchEvenWithoutWaitingForATurn(bool withTurn, bool clientLeft)
    {
        await using var h = await StartAsync();
        var queue = new McpSessionQueue();
        var turn  = withTurn ? queue.Enter(Guid.Parse(h.A.Id)) : null;
        if (turn is not null)
            turn.HadToWait.Should().BeFalse();

        using var cancelled = new CancellationTokenSource();
        await cancelled.CancelAsync();

        var request = JsonSerializer.Serialize(new { id = 1, method = "terminal_send_keys", @params = Keys(h.A, "never") });
        var call = h.Service.ReadCall(request);

        var responseJson = await h.Service.RunCallAsync(
            call,
            turn,
            clientGone: clientLeft ? cancelled.Token : CancellationToken.None,
            ct:         clientLeft ? CancellationToken.None : cancelled.Token);

        h.A.Terminal.Sent.Should().BeEmpty("a call must not be dispatched once the bridge is stopping or its client has left");
        queue.ActiveSessions.Should().Be(0, "the call must still release its session queue ticket");
        using var doc = JsonDocument.Parse(responseJson);
        doc.RootElement.TryGetProperty("error", out _).Should().BeTrue();
    }
}
