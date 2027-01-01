using System.Text;
using System.Text.Json;
using AwesomeAssertions;
using Microsoft.Extensions.Logging.Abstractions;
using Moq;
using PolyTerm.App.McpBridge;
using PolyTerm.App.McpBridge.Approval;
using PolyTerm.App.Surfaces.Terminal;
using PolyTerm.Engine;
using Xunit;

namespace PolyTerm.App.Tests;

/// <summary>
/// What the bridge keeps of each open session as it reconnects, closes, and when the bridge itself goes away. Calls are
/// given to the bridge as it would have read them from its pipe.
/// </summary>
public sealed class McpBridgeServiceSessionTrackingTests
{
    /// <summary>Prints to the sink the bridge registers, as SSH does.</summary>
    private sealed class SinkTerminal : ITerminalChannel
    {
        private Action<ReadOnlyMemory<byte>>? _sink;
        public bool HasSink => _sink is not null;

        public event EventHandler<ReadOnlyMemory<byte>>? OutputReceived { add { } remove { } }
        public string TerminalType => "xterm-256color";
        public ValueTask SendInputAsync(ReadOnlyMemory<byte> data, CancellationToken ct = default) => ValueTask.CompletedTask;
        public ValueTask ResizeAsync(int cols, int rows, CancellationToken ct = default) => ValueTask.CompletedTask;
        public void RegisterOutputSink(Action<ReadOnlyMemory<byte>> sink) => _sink = sink;
        public void Emit(string text) => _sink?.Invoke(Encoding.UTF8.GetBytes(text));
    }

    private sealed class Harness : IAsyncDisposable
    {
        private readonly McpBridgeService _service;

        public Mock<ISessionManager> Sessions { get; } = new();
        public string AuditPath { get; } = Path.Combine(Path.GetTempPath(), $"polyterm-test-audit-{Guid.NewGuid():N}.log");

        public Harness() =>
            _service = new McpBridgeService(Sessions.Object, Mock.Of<IProfileStore>(), Mock.Of<IApprovalGate>(),
                NullLogger<McpBridgeService>.Instance, TestPipe.NewName(), AuditPath);

        public void Open(IProtocolSession session) =>
            Sessions.Raise(s => s.SessionOpened += null, Sessions.Object, new SessionEventArgs { Session = session });

        public void Close(IProtocolSession session) =>
            Sessions.Raise(s => s.SessionClosed += null, Sessions.Object, new SessionEventArgs { Session = session });

        /// <summary>The whole response: an ID, with a result or an error.</summary>
        public async Task<JsonElement> CallAsync(string method, object? args = null)
        {
            var call = _service.ReadCall(JsonSerializer.Serialize(new { id = 1, method, @params = args ?? new { } }));
            var response = await _service.RunCallAsync(call, turn: null, CancellationToken.None, TestContext.Current.CancellationToken);
            using var doc = JsonDocument.Parse(response);
            return doc.RootElement.Clone();
        }

        public async Task<string?> ReadAsync(IProtocolSession session) =>
            (await CallAsync("terminal_read", Id(session))).GetProperty("result").GetProperty("text").GetString();

        public async ValueTask DisposeAsync()
        {
            await _service.DisposeAsync();
            File.Delete(AuditPath);
        }
    }

    private static object Id(IProtocolSession session) => new { session_id = session.SessionId.ToString() };

    private static string? Error(JsonElement response) =>
        response.TryGetProperty("error", out var error) ? error.GetString() : null;

    [Fact]
    public async Task AfterAReconnect_OutputOfTheNewTerminal_FollowsWhatTheOldOneWrote()
    {
        await using var h = new Harness();
        var before = new SinkTerminal();
        var session = new FakeSession { Terminal = before };
        h.Open(session);
        before.Emit("before\n");

        session.ChangeState(SessionState.Reconnecting);
        var after = new SinkTerminal();
        session.Terminal = after;
        after.HasSink.Should().BeFalse("the session hasn't reconnected yet");
        session.ChangeState(SessionState.Connected);
        after.Emit("after\n");

        (await h.ReadAsync(session)).Should().Be("before\nafter");
    }

    [Fact]
    public async Task AReconnect_KeepsTheSessionAttached()
    {
        await using var h = new Harness();
        var session = new FakeSession { Terminal = new SinkTerminal() };
        h.Open(session);
        Error(await h.CallAsync("attach_start", Id(session))).Should().BeNull();

        session.ChangeState(SessionState.Reconnecting);
        session.ChangeState(SessionState.Connected);

        Error(await h.CallAsync("attach_start", Id(session)))
            .Should().Be($"Session '{session.SessionId}' is already attached from another client.");
    }

    [Fact]
    public async Task AClosedSession_IsForgotten_WithItsOutputAndItsAttach()
    {
        await using var h = new Harness();
        var terminal = new SinkTerminal();
        var session = new FakeSession { Terminal = terminal };
        h.Open(session);
        terminal.Emit("old\n");
        await h.CallAsync("attach_start", Id(session));

        h.Close(session);

        Error(await h.CallAsync("terminal_read", Id(session)))
            .Should().Be($"Session '{session.SessionId}' not found. Use session_list to get current session IDs.");
        (await h.CallAsync("session_list")).GetProperty("result").GetProperty("sessions").GetArrayLength().Should().Be(0);

        h.Open(session);
        (await h.ReadAsync(session)).Should().BeEmpty();
        Error(await h.CallAsync("attach_start", Id(session))).Should().BeNull();
    }

    [Fact]
    public async Task ClosingASession_StopsListeningToIt()
    {
        await using var h = new Harness();
        var framebuffer = new Mock<IFramebufferChannel>();
        var session = new Mock<IProtocolSession>();
        session.SetupGet(s => s.SessionId).Returns(Guid.NewGuid());
        session.SetupGet(s => s.Framebuffer).Returns(framebuffer.Object);

        EventHandler<FramebufferRegionUpdatedEventArgs>? added = null, removed = null;
        framebuffer.SetupAdd(f => f.RegionUpdated += It.IsAny<EventHandler<FramebufferRegionUpdatedEventArgs>>())
            .Callback((EventHandler<FramebufferRegionUpdatedEventArgs> handler) => added = handler);
        framebuffer.SetupRemove(f => f.RegionUpdated -= It.IsAny<EventHandler<FramebufferRegionUpdatedEventArgs>>())
            .Callback((EventHandler<FramebufferRegionUpdatedEventArgs> handler) => removed = handler);

        h.Open(session.Object);
        added.Should().NotBeNull();
        h.Close(session.Object);

        removed.Should().BeSameAs(added);
        session.VerifyRemove(s => s.StateChanged -= It.IsAny<EventHandler<SessionStateChangedEventArgs>>(), Times.Once);
    }

    [Fact]
    public async Task TheAuditLog_NamesTheConnectionOfAnOpenSession_AndOfNoOther()
    {
        await using var h = new Harness();
        var session = new FakeSession { Profile = new() { Name = "web server", ProtocolId = "ssh" }, Terminal = new SinkTerminal() };
        h.Open(session);

        await h.CallAsync("terminal_read", Id(session));
        await h.CallAsync("terminal_read", new { session_id = Guid.NewGuid().ToString() });
        await h.CallAsync("terminal_read", new { session_id = "not an ID" });
        await h.CallAsync("session_list");

        (await File.ReadAllLinesAsync(h.AuditPath, TestContext.Current.CancellationToken))
            .Select(line => JsonSerializer.Deserialize<JsonElement>(line))
            .Where(e => e.GetProperty("event").GetString() == "start")
            .Select(e => e.GetProperty("profile").GetString())
            .Should().Equal("web server", null, null, null);
    }

    /// <summary>
    /// <see cref="TerminalInput.CtrlCSent"/> is static, so a bridge still subscribed to it would stay in memory, and go
    /// on looking through its sessions, for as long as the app runs.
    /// </summary>
    [Fact]
    public async Task ADisposedBridge_StopsListening()
    {
        var h = new Harness();
        var terminal = new SinkTerminal();
        var session = new Mock<IProtocolSession>();
        session.SetupGet(s => s.SessionId).Returns(Guid.NewGuid());
        session.SetupGet(s => s.Terminal).Returns(terminal);
        h.Open(session.Object);

        session.Invocations.Clear();
        TerminalInput.NoteSent(terminal, [0x03]);
        session.VerifyGet(s => s.Terminal, Times.AtLeastOnce);

        await h.DisposeAsync();

        session.Invocations.Clear();
        TerminalInput.NoteSent(terminal, [0x03]);
        session.VerifyGet(s => s.Terminal, Times.Never);
        h.Sessions.VerifyRemove(s => s.SessionOpened -= It.IsAny<EventHandler<SessionEventArgs>>(), Times.Once);
        h.Sessions.VerifyRemove(s => s.SessionClosed -= It.IsAny<EventHandler<SessionEventArgs>>(), Times.Once);
    }
}
