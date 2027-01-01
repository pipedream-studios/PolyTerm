using System.Collections.Concurrent;
using System.IO.Pipes;
using System.Text;
using System.Text.Json;
using System.Text.RegularExpressions;
using AwesomeAssertions;
using Microsoft.Extensions.Logging.Abstractions;
using Moq;
using PolyTerm.App.McpBridge;
using PolyTerm.App.McpBridge.Approval;
using PolyTerm.App.Surfaces.Terminal;
using PolyTerm.Engine;
using PolyTerm.Mcp;
using Xunit;

namespace PolyTerm.App.Tests;

/// <summary>
/// Covers issue #825 over a real named pipe: a <c>terminal_execute</c> that takes long turns into a task that
/// outlives its request and its connection, with the same approvals and order as a direct call.
/// </summary>
[Collection("AppSettings")]
public sealed class McpBridgeServiceTaskTests
{
    private static readonly TimeSpan Soon = TimeSpan.FromSeconds(10);
    private const string CtrlC = "\u0003";

    /// <summary>A bash-like terminal whose commands finish when the test says so.</summary>
    private sealed class Terminal : ITerminalChannel
    {
        private Action<ReadOnlyMemory<byte>>? _sink;
        public ConcurrentQueue<string> Sent { get; } = new();

        /// <summary>Answers this command straight away.</summary>
        public string? Quick { get; set; }

        public ValueTask SendInputAsync(ReadOnlyMemory<byte> data, CancellationToken ct = default)
        {
            var text = Encoding.UTF8.GetString(data.Span);
            Sent.Enqueue(text);
            if (Quick is not null && text.StartsWith(Quick, StringComparison.Ordinal)) Finish(Quick, "quick", 0);
            return ValueTask.CompletedTask;
        }

        public void Emit(string output) => _sink?.Invoke(Encoding.UTF8.GetBytes(output));

        public void Finish(string command, string output, int exitCode)
        {
            var line = Sent.Last(s => s.StartsWith(command, StringComparison.Ordinal));
            Emit($"{output}\r\n__PT_{Regex.Match(line, @"__PT_(\w+)_\$\?__").Groups[1].Value}_{exitCode}__\r\n$ ");
        }

        public Task ReceivedAsync(string start) =>
            UntilAsync(() => Sent.Any(s => s.StartsWith(start, StringComparison.Ordinal)), $"'{start}' should reach the terminal");

#pragma warning disable CS0067
        public event EventHandler<ReadOnlyMemory<byte>>? OutputReceived;
#pragma warning restore CS0067
        public string TerminalType => "xterm-256color";
        public ValueTask ResizeAsync(int cols, int rows, CancellationToken ct = default) => ValueTask.CompletedTask;
        public void RegisterOutputSink(Action<ReadOnlyMemory<byte>> sink) => _sink = sink;
    }

    /// <summary>Allows everything, except actions the test answers itself.</summary>
    internal sealed class Gate : IApprovalGate
    {
        public ConcurrentQueue<(McpAction Action, string Detail, CancellationToken Token)> Asked { get; } = new();
        public ConcurrentDictionary<McpAction, TaskCompletionSource<ApprovalDecision>> Prompts { get; } = new();

        public TaskCompletionSource<ApprovalDecision> Prompt(McpAction action) =>
            Prompts[action] = new(TaskCreationOptions.RunContinuationsAsynchronously);

        public Task<ApprovalDecision> CheckAsync(McpAction action, ConnectionProfile profile, string detail, CancellationToken ct = default)
        {
            Asked.Enqueue((action, detail, ct));
            return Prompts.TryGetValue(action, out var prompt)
                ? prompt.Task.WaitAsync(ct)
                : Task.FromResult(ApprovalDecision.ByPolicy("Allow"));
        }

        /// <summary>How the user answers the New Connection dialog.</summary>
        public Func<NewConnectionDraft, CancellationToken, Task<(ApprovalDecision, ConnectionProfile?)>> Create { get; set; } =
            (_, _) => Task.FromResult((ApprovalDecision.ByUser(false), (ConnectionProfile?)null));

        public Task<(ApprovalDecision Decision, ConnectionProfile? Saved)> AskForConnectionAsync(NewConnectionDraft draft, CancellationToken ct = default) =>
            Create(draft, ct);
    }

    internal sealed class Client(NamedPipeClientStream pipe) : IAsyncDisposable
    {
        private readonly StreamReader _reader = new(pipe, new UTF8Encoding(false), leaveOpen: true);
        private int _lastId;

        public static async Task<Client> ConnectAsync(string pipeName)
        {
            var pipe = new NamedPipeClientStream(".", pipeName, PipeDirection.InOut, PipeOptions.Asynchronous);
            using var cts = new CancellationTokenSource(Soon);
            await pipe.ConnectAsync(cts.Token);
            return new Client(pipe);
        }

        private async Task WriteAsync(object message)
        {
            using var cts = new CancellationTokenSource(Soon);
            await pipe.WriteAsync(Encoding.UTF8.GetBytes(JsonSerializer.Serialize(message) + "\n"), cts.Token);
        }

        public async Task<int> SendAsync(string method, object args, bool allowTask = false)
        {
            var id = ++_lastId;
            await WriteAsync(allowTask ? new { id, method, @params = args, allow_task = true } : new { id, method, @params = args });
            return id;
        }

        public Task CancelAsync(int id) => WriteAsync(new { method = "cancel", @params = new { id } });

        public async Task<JsonElement> ReceiveAsync()
        {
            using var cts = new CancellationTokenSource(Soon);
            var line = await _reader.ReadLineAsync(cts.Token) ?? throw new EndOfStreamException();
            using var doc = JsonDocument.Parse(line);
            return doc.RootElement.Clone();
        }

        /// <summary>Sends a call while no other is waiting for its answer, and returns that.</summary>
        public async Task<JsonElement> CallAsync(string method, object args, bool allowTask = false)
        {
            var id = await SendAsync(method, args, allowTask);
            var response = await ReceiveAsync();
            response.GetProperty("id").GetInt32().Should().Be(id);
            return response;
        }

        public async Task<JsonElement> TaskAsync(string id) =>
            (await CallAsync("task_get", new { task_id = id })).GetProperty("result").GetProperty("task");

        public async Task<JsonElement> TaskUntilAsync(string id, Func<JsonElement, bool> condition)
        {
            var deadline = DateTime.UtcNow + Soon;
            while (true)
            {
                var task = await TaskAsync(id);
                if (condition(task)) return task;
                DateTime.UtcNow.Should().BeBefore(deadline, $"the task should get further than {task}");
                await Task.Delay(20, TestContext.Current.CancellationToken);
            }
        }

        public Task<JsonElement> EndedTaskAsync(string id) =>
            TaskUntilAsync(id, t => t.GetProperty("status").GetString() != "working");

        public async ValueTask DisposeAsync() => await pipe.DisposeAsync();
    }

    private sealed class Harness : IAsyncDisposable
    {
        private readonly Mock<ISessionManager> _sessions = new();
        private readonly Mock<IProtocolSession> _session = new();
        private readonly string _pipeName = TestPipe.NewName();
        private readonly Guid _id = Guid.NewGuid();
        public JsonElement[] Audit() => [.. File.ReadAllLines(AuditPath).Select(line => JsonSerializer.Deserialize<JsonElement>(line))];

        public string AuditPath { get; } = Path.Combine(Path.GetTempPath(), $"polyterm-test-audit-{Guid.NewGuid():N}.log");
        public Terminal Terminal { get; } = new();
        public Gate Gate { get; } = new();
        public McpBridgeService Service { get; }
        public string SessionId => _id.ToString();

        /// <param name="graceMs">Short, so that tests don't wait for a task. Long for tests of what happens before that.</param>
        public Harness(int graceMs = 150)
        {
            var profiles = new Mock<IProfileStore>();
            Service = new McpBridgeService(_sessions.Object, profiles.Object, Gate, NullLogger<McpBridgeService>.Instance, _pipeName, AuditPath)
            {
                TaskGrace = TimeSpan.FromMilliseconds(graceMs),
            };
            _session.SetupGet(s => s.SessionId).Returns(_id);
            _session.SetupGet(s => s.Profile).Returns(new ConnectionProfile { Name = "box", ProtocolId = "ssh" });
            _session.SetupGet(s => s.Terminal).Returns(Terminal);
            _sessions.Raise(s => s.SessionOpened += null, _sessions.Object, new SessionEventArgs { Session = _session.Object });
            Service.Start();
        }

        public string PipeName => _pipeName;

        public Task<Client> ConnectAsync() => Client.ConnectAsync(_pipeName);

        public object Command(string command, int? timeout = null) => timeout is { } t
            ? new { session_id = SessionId, command, shell = "posix", timeout_seconds = t }
            : new { session_id = SessionId, command, shell = "posix" };

        public object Keys(string keys) => new { session_id = SessionId, keys };

        /// <summary>Starts a command that becomes a task, and returns the task's ID once the command has been typed.</summary>
        public async Task<string> StartTaskAsync(Client client, string command, int? timeout = null)
        {
            var response = await client.CallAsync("terminal_execute", Command(command, timeout), allowTask: true);
            var id = response.GetProperty("result").GetProperty("task").GetProperty("task_id").GetString()!;
            await Terminal.ReceivedAsync(command);
            return id;
        }

        public void CloseSession() =>
            _sessions.Raise(s => s.SessionClosed += null, _sessions.Object, new SessionEventArgs { Session = _session.Object });

        public void LoseConnection() =>
            _session.Raise(s => s.StateChanged += null, _session.Object,
                new SessionStateChangedEventArgs { Previous = SessionState.Connected, Current = SessionState.Reconnecting });

        public async ValueTask DisposeAsync()
        {
            await Service.DisposeAsync();
            File.Delete(AuditPath);
        }
    }

    internal static async Task UntilAsync(Func<bool> condition, string because)
    {
        var deadline = DateTime.UtcNow + Soon;
        while (!condition())
        {
            DateTime.UtcNow.Should().BeBefore(deadline, because);
            await Task.Delay(10, TestContext.Current.CancellationToken);
        }
    }

    internal static string? Status(JsonElement task) => task.GetProperty("status").GetString();
    internal static string? Message(JsonElement task) => task.TryGetProperty("status_message", out var m) ? m.GetString() : null;

    [Fact]
    public async Task AQuickCommand_AnswersDirectly_AndLeavesNoTask()
    {
        await using var h = new Harness(graceMs: 8000);
        await using var client = await h.ConnectAsync();
        h.Terminal.Quick = "ls";

        var result = (await client.CallAsync("terminal_execute", h.Command("ls"), allowTask: true)).GetProperty("result");

        result.GetProperty("text").GetString().Should().Be("quick");
        result.EnumerateObject().Select(p => p.Name).Should().Equal("text", "exit_code", "timed_out", "shell", "approval");
        h.Service.Tasks.Count.Should().Be(0);
    }

    [Fact]
    public async Task ALongCommand_BecomesATask_AndItsResultIsWhatADirectCallAnswers()
    {
        await using var h = new Harness();
        await using var client = await h.ConnectAsync();

        var id = await h.StartTaskAsync(client, "make");
        var working = await client.TaskAsync(id);
        Status(working).Should().Be("working");
        Message(working).Should().Be("Running.");
        working.GetProperty("ttl_ms").GetInt64().Should().BeGreaterThanOrEqualTo((long)TimeSpan.FromHours(2).TotalMilliseconds,
            "without timeout_seconds it's followed for an hour, and then kept for one");

        h.Terminal.Finish("make", "built", 2);
        var ended = await client.EndedTaskAsync(id);
        Status(ended).Should().Be("completed");
        var result = ended.GetProperty("result");
        result.GetProperty("text").GetString().Should().Be("built");
        result.GetProperty("exit_code").GetInt32().Should().Be(2);
        result.GetProperty("approval").GetProperty("policy").GetString().Should().Be("Allow");

        var log = h.Audit();
        log.Select(e => (e.GetProperty("tool").GetString(), e.GetProperty("event").GetString()))
            .Should().Equal([("terminal_execute", "start"), ("terminal_execute", "end")], "it's logged like a direct call, and asking after it isn't");
        log[1].GetProperty("exit_code").GetInt32().Should().Be(2);
    }

    [Fact]
    public async Task WithoutAllowTask_OrWithItAmongTheArguments_TheCallBlocksAsBefore()
    {
        await using var h = new Harness(graceMs: 1);
        await using var client = await h.ConnectAsync();

        await client.SendAsync("terminal_execute", new { session_id = h.SessionId, command = "make", shell = "posix", timeout_seconds = 1, allow_task = true });
        var result = (await client.ReceiveAsync()).GetProperty("result");

        result.TryGetProperty("task", out _).Should().BeFalse();
        result.GetProperty("timed_out").GetBoolean().Should().BeTrue();
    }

    [Fact]
    public async Task ATimeout_EndsTheTask_AndLeavesTheCommandRunning()
    {
        await using var h = new Harness();
        await using var client = await h.ConnectAsync();

        var id = await h.StartTaskAsync(client, "make", timeout: 1);
        h.Terminal.Emit("Password: ");

        var result = (await client.EndedTaskAsync(id)).GetProperty("result");
        result.GetProperty("timed_out").GetBoolean().Should().BeTrue();
        result.GetProperty("text").GetString().Should().Be("Password: ");

        await client.CallAsync("task_cancel", new { task_id = id });
        await Task.Delay(300, TestContext.Current.CancellationToken);
        h.Terminal.Sent.Should().NotContain(CtrlC, "the task is over, so whatever runs now isn't its command");
    }

    [Fact]
    public async Task ATask_SurvivesItsConnection()
    {
        await using var h = new Harness();
        string id;
        await using (var first = await h.ConnectAsync())
            id = await h.StartTaskAsync(first, "make");

        await using var second = await h.ConnectAsync();
        Status(await second.TaskAsync(id)).Should().Be("working");
        h.Terminal.Finish("make", "built", 0);
        (await second.EndedTaskAsync(id)).GetProperty("result").GetProperty("exit_code").GetInt32().Should().Be(0);
    }

    [Fact]
    public async Task AnUnknownTask_IsNull_NotAnError()
    {
        await using var h = new Harness();
        await using var client = await h.ConnectAsync();

        foreach (var method in new[] { "task_get", "task_cancel" })
        {
            (await client.CallAsync(method, new { task_id = "gone" })).GetProperty("result").GetProperty("task").ValueKind.Should().Be(JsonValueKind.Null);
            (await client.CallAsync(method, new { })).GetProperty("error").GetString().Should().Contain("task_id");
        }
    }

    [Fact]
    public async Task ADenial_AfterTheCallBecameATask_ReachesTheClient_AndNothingIsTyped()
    {
        await using var h = new Harness();
        await using var client = await h.ConnectAsync();
        var prompt = h.Gate.Prompt(McpAction.TerminalExecute);

        var response = await client.CallAsync("terminal_execute", h.Command("make"), allowTask: true);
        var task = response.GetProperty("result").GetProperty("task");
        Message(task).Should().Be("Waiting for approval in PolyTerm.");

        prompt.SetResult(ApprovalDecision.ByUser(false));
        var ended = await client.EndedTaskAsync(task.GetProperty("task_id").GetString()!);
        Status(ended).Should().Be("completed");
        ended.GetProperty("error").GetString().Should().Contain("the user rejected it at the approval prompt");
        h.Terminal.Sent.Should().BeEmpty();
    }

    [Fact]
    public async Task CancellingBeforeApproval_ClosesThePrompt_AndTypesNothing()
    {
        await using var h = new Harness();
        await using var client = await h.ConnectAsync();
        h.Gate.Prompt(McpAction.TerminalExecute);
        var response = await client.CallAsync("terminal_execute", h.Command("make"), allowTask: true);
        var id = response.GetProperty("result").GetProperty("task").GetProperty("task_id").GetString()!;

        await client.CallAsync("task_cancel", new { task_id = id });

        var ended = await client.EndedTaskAsync(id);
        Status(ended).Should().Be("cancelled");
        Message(ended).Should().Contain("before the command was sent");
        h.Gate.Asked.Single().Token.IsCancellationRequested.Should().BeTrue();
        h.Terminal.Sent.Should().BeEmpty();
    }

    [Fact]
    public async Task AnUnansweredPrompt_StaysOpen_WhenTheClientOfATaskLeaves()
    {
        await using var h = new Harness();
        var prompt = h.Gate.Prompt(McpAction.TerminalExecute);
        await using (var first = await h.ConnectAsync())
            await first.CallAsync("terminal_execute", h.Command("make"), allowTask: true);
        await Task.Delay(300, TestContext.Current.CancellationToken);

        h.Gate.Asked.Single().Token.IsCancellationRequested.Should().BeFalse();
        prompt.SetResult(ApprovalDecision.ByUser(true));
        await h.Terminal.ReceivedAsync("make");
    }

    [Fact]
    public async Task CancellingARunningTask_SendsCtrlC_BeforeTheNextCommandStarts()
    {
        await using var h = new Harness();
        await using var client = await h.ConnectAsync();
        await using var other  = await h.ConnectAsync();
        var id = await h.StartTaskAsync(client, "make");
        await other.SendAsync("terminal_execute", h.Command("next", timeout: 1));

        await client.CallAsync("task_cancel", new { task_id = id });

        var ended = await client.EndedTaskAsync(id);
        Status(ended).Should().Be("cancelled");
        Message(ended).Should().Contain("Ctrl+C was sent");
        await h.Terminal.ReceivedAsync("next");
        h.Terminal.Sent.Select(s => s.Split(';')[0]).Should().Equal("make", CtrlC, "next");
        h.Gate.Asked.ElementAt(1).Should().Match<(McpAction Action, string Detail, CancellationToken)>(
            a => a.Action == McpAction.TerminalSendKeys && a.Detail == "Ctrl+C, to stop: make");
    }

    [Fact]
    public async Task TheCtrlCOfACancelledTask_IsInTheAuditLog()
    {
        await using var h = new Harness();
        await using var client = await h.ConnectAsync();
        var id = await h.StartTaskAsync(client, "make");

        await client.CallAsync("task_cancel", new { task_id = id });
        await client.EndedTaskAsync(id);

        await UntilAsync(() => h.Audit().Length == 6, "the command, the cancelling and the Ctrl+C each have two entries");
        var log = h.Audit();
        var command = log[0].GetProperty("call").GetString();
        var keys = log.Where(e => e.GetProperty("tool").GetString() == "terminal_send_keys").ToList();
        keys.Should().OnlyContain(e => e.GetProperty("session_id").GetString() == h.SessionId && e.GetProperty("profile").GetString() == "box");
        keys[0].GetProperty("detail").GetString().Should().Be($@"{{keys=\x03, to cancel a task, call {command}}}");
        keys[1].GetProperty("success").GetBoolean().Should().BeTrue();
        keys[1].GetProperty("approval").GetProperty("policy").GetString().Should().Be("Allow");
        log.First(e => e.GetProperty("tool").GetString() == "task_cancel").GetProperty("detail").GetString()
            .Should().Be($"{{task_id={id[..8]}...}}", "a whole ID would be enough to fetch the result");
    }

    [Fact]
    public async Task ACtrlCThatTheUserRefuses_IsInTheAuditLog_AndLeavesTheCommandsOwnApproval()
    {
        await using var h = new Harness();
        await using var client = await h.ConnectAsync();
        var id = await h.StartTaskAsync(client, "make");
        var prompt = h.Gate.Prompt(McpAction.TerminalSendKeys);

        await client.CallAsync("task_cancel", new { task_id = id });
        await UntilAsync(() => h.Gate.Asked.Count == 2, "the user is asked about the Ctrl+C");
        prompt.SetResult(ApprovalDecision.ByUser(false));
        await UntilAsync(() => h.Audit().Length == 5, "the refusal is logged while the command runs on");
        h.Terminal.Finish("make", "built", 0);
        await client.EndedTaskAsync(id);

        var ends = h.Audit().Where(e => e.GetProperty("event").GetString() == "end").ToDictionary(e => e.GetProperty("tool").GetString()!);
        ends["terminal_send_keys"].GetProperty("success").GetBoolean().Should().BeFalse();
        ends["terminal_send_keys"].GetProperty("approval").GetRawText().Should().Be("""{"allowed":false,"policy":"Prompt","decided_by":"user"}""");
        ends["terminal_execute"].GetProperty("success").GetBoolean().Should().BeTrue();
        ends["terminal_execute"].GetProperty("approval").GetRawText().Should().Be("""{"allowed":true,"policy":"Allow","decided_by":"policy"}""");
    }

    [Fact]
    public async Task CancellingWhileTheShellIsIdentified_NeverTypesTheCommand()
    {
        await using var h = new Harness();
        await using var client = await h.ConnectAsync();
        var response = await client.CallAsync("terminal_execute", new { session_id = h.SessionId, command = "make" }, allowTask: true);
        var task = response.GetProperty("result").GetProperty("task");
        Message(task).Should().Be("Preparing the session's shell.");
        var id = task.GetProperty("task_id").GetString()!;

        await client.CallAsync("task_cancel", new { task_id = id });

        var ended = await client.EndedTaskAsync(id);
        Status(ended).Should().Be("cancelled");
        Message(ended).Should().Be("Cancelled before the command was sent to the terminal.");
        h.Terminal.Sent.Should().ContainSingle().Which.Should().Contain("__PT_SH_");
    }

    [Fact]
    public async Task ASessionThatClosesWhileApprovalIsAsked_EndsTheTask_AndNothingIsTyped()
    {
        await using var h = new Harness();
        await using var client = await h.ConnectAsync();
        var prompt = h.Gate.Prompt(McpAction.TerminalExecute);
        var response = await client.CallAsync("terminal_execute", h.Command("make"), allowTask: true);
        var id = response.GetProperty("result").GetProperty("task").GetProperty("task_id").GetString()!;

        h.CloseSession();
        prompt.SetResult(ApprovalDecision.ByUser(true));

        (await client.EndedTaskAsync(id)).GetProperty("error").GetString().Should().Be("The session closed before the command was sent.");
        h.Terminal.Sent.Should().BeEmpty();
    }

    [Fact]
    public async Task IfCtrlCIsDenied_TheTaskGoesOn()
    {
        await using var h = new Harness();
        await using var client = await h.ConnectAsync();
        var id = await h.StartTaskAsync(client, "make");
        h.Gate.Prompt(McpAction.TerminalSendKeys).SetResult(ApprovalDecision.ByUser(false));

        await client.CallAsync("task_cancel", new { task_id = id });

        var task = await client.TaskUntilAsync(id, t => Message(t)?.Contains("couldn't be cancelled") == true);
        Status(task).Should().Be("working");
        h.Terminal.Sent.Should().NotContain(CtrlC);
        h.Terminal.Finish("make", "built", 0);
        Status(await client.EndedTaskAsync(id)).Should().Be("completed");
    }

    [Fact]
    public async Task IfTheCommandFinishesWhileCtrlCAwaitsApproval_ThePromptCloses_AndItIsNotSent()
    {
        await using var h = new Harness();
        await using var client = await h.ConnectAsync();
        var id = await h.StartTaskAsync(client, "make");
        h.Gate.Prompt(McpAction.TerminalSendKeys);
        await client.CallAsync("task_cancel", new { task_id = id });
        await UntilAsync(() => h.Gate.Asked.Count == 2, "Ctrl+C needs approval");

        h.Terminal.Finish("make", "built", 0);

        Status(await client.EndedTaskAsync(id)).Should().Be("completed");
        await UntilAsync(() => h.Gate.Asked.Last().Token.IsCancellationRequested, "the prompt has no use any more");
        h.Terminal.Sent.Should().NotContain(CtrlC);
    }

    [Fact]
    public async Task WhileATaskRuns_KeysAndReadsGetThrough_AndAnotherCommandWaits()
    {
        await using var h = new Harness();
        await using var client = await h.ConnectAsync();
        var id = await h.StartTaskAsync(client, "make");

        var second = await client.CallAsync("terminal_execute", h.Command("next"), allowTask: true);
        Message(second.GetProperty("result").GetProperty("task")).Should().Be("Waiting for earlier calls on this session.");
        (await client.CallAsync("terminal_send_keys", h.Keys("y\r"))).TryGetProperty("result", out _).Should().BeTrue();
        (await client.CallAsync("terminal_read", new { session_id = h.SessionId })).TryGetProperty("result", out _).Should().BeTrue();
        h.Terminal.Sent.Select(s => s.Split(';')[0]).Should().Equal("make", "y\r");

        h.Terminal.Finish("make", "built", 0);
        await client.EndedTaskAsync(id);
        await h.Terminal.ReceivedAsync("next");
    }

    [Theory]
    [InlineData(false, "session_closed")]
    [InlineData(true, "connection_lost")]
    public async Task WhenTheShellGoesAway_TheTaskEnds_WithTheOutputSoFar(bool reconnecting, string why)
    {
        await using var h = new Harness();
        await using var client = await h.ConnectAsync();
        var id = await h.StartTaskAsync(client, "make");
        h.Terminal.Emit("halfway\r\n");

        if (reconnecting) h.LoseConnection(); else h.CloseSession();

        var result = (await client.EndedTaskAsync(id)).GetProperty("result");
        result.GetProperty("interrupted").GetString().Should().Be(why);
        result.GetProperty("text").GetString().Should().Be("halfway");
        result.GetProperty("timed_out").GetBoolean().Should().BeFalse();
        h.Terminal.Sent.Should().NotContain(CtrlC);
    }

    [Fact]
    public async Task CancellingTheRequest_JustAsItsTaskIsHandedOut_EndsTheTask()
    {
        await using var h = new Harness();
        await using var client = await h.ConnectAsync();
        var id = await h.StartTaskAsync(client, "make"); // request 1

        await client.CancelAsync(1); // polyterm-mcp only sends this if it hasn't passed the answer on

        Status(await client.EndedTaskAsync(id)).Should().Be("cancelled");
        h.Terminal.Sent.Should().NotContain(CtrlC, "that's for cancelling a task, and this cancels a request");
    }

    /// <summary>The whole way: a modern MCP client, polyterm-mcp's server and pipe client, and the bridge.</summary>
    [Fact]
    public async Task AnMcpClient_GetsATask_PollsIt_AndGetsTheResult()
    {
        await using var h = new Harness();
        using var toServer   = new AnonymousPipeServerStream(PipeDirection.Out);
        using var fromServer = new AnonymousPipeServerStream(PipeDirection.In);
        using var stdin  = new StreamReader(new AnonymousPipeClientStream(PipeDirection.In, toServer.ClientSafePipeHandle));
        await using var stdout = new StreamWriter(new AnonymousPipeClientStream(PipeDirection.Out, fromServer.ClientSafePipeHandle));
        using var bridge  = new PolyTermClient(h.PipeName);
        using var stop    = CancellationTokenSource.CreateLinkedTokenSource(TestContext.Current.CancellationToken);
        var server = new McpServer(bridge).RunAsync(stdin, stdout, stop.Token);
        using var answers = new StreamReader(fromServer);
        await using var requests = new StreamWriter(toServer) { AutoFlush = true };

        async Task<JsonElement> AskAsync(string method, Dictionary<string, object> parameters)
        {
            parameters["_meta"] = JsonDocument.Parse("""
                {"io.modelcontextprotocol/protocolVersion":"2026-07-28",
                 "io.modelcontextprotocol/clientCapabilities":{"extensions":{"io.modelcontextprotocol/tasks":{}}}}
                """).RootElement;
            await requests.WriteLineAsync(JsonSerializer.Serialize(new { jsonrpc = "2.0", id = 1, method, @params = parameters }));
            var line = await answers.ReadLineAsync(stop.Token).AsTask().WaitAsync(Soon, stop.Token);
            using var doc = JsonDocument.Parse(line!);
            return doc.RootElement.GetProperty("result").Clone();
        }

        var created = await AskAsync("tools/call", new() { ["name"] = "terminal_execute", ["arguments"] = h.Command("make") });
        created.GetProperty("resultType").GetString().Should().Be("task");
        var id = created.GetProperty("taskId").GetString()!;
        await h.Terminal.ReceivedAsync("make");

        Status(await AskAsync("tasks/get", new() { ["taskId"] = id })).Should().Be("working");
        h.Terminal.Finish("make", "built", 2);
        var task = await AskAsync("tasks/get", new() { ["taskId"] = id });
        for (var i = 0; i < 100 && Status(task) == "working"; i++)
        {
            await Task.Delay(50, stop.Token);
            task = await AskAsync("tasks/get", new() { ["taskId"] = id });
        }

        Status(task).Should().Be("completed");
        task.GetProperty("result").GetProperty("content")[0].GetProperty("text").GetString()
            .Should().Be("built\n[exit code 2]\n[approval: policy=Allow, decided_by=policy]");

        requests.Close();
        await server.WaitAsync(Soon, stop.Token);
    }

    [Fact]
    public async Task CtrlCTypedInTheWindow_EndsTheTask()
    {
        await using var h = new Harness();
        await using var client = await h.ConnectAsync();
        var id = await h.StartTaskAsync(client, "make");

        new TerminalInput([0x03]).SendTo(h.Terminal);

        (await client.EndedTaskAsync(id)).GetProperty("result").GetProperty("interrupted").GetString().Should().Be("ctrl_c");
    }

    [Fact]
    public async Task CtrlCSentAsKeys_EndsTheTask_BecauseNoMarkerWillCome()
    {
        await using var h = new Harness();
        await using var client = await h.ConnectAsync();
        var id = await h.StartTaskAsync(client, "make");

        await client.CallAsync("terminal_send_keys", h.Keys(CtrlC));
        h.Terminal.Emit("^C\r\n$ ");

        var result = (await client.EndedTaskAsync(id)).GetProperty("result");
        result.GetProperty("interrupted").GetString().Should().Be("ctrl_c");
        result.GetProperty("text").GetString().Should().Be("^C\n$ ");
    }

    [Fact]
    public async Task CancellingTheRequest_BeforeItBecomesATask_StopsWaitingWithoutCtrlC_AsForADirectCall()
    {
        await using var h = new Harness(graceMs: 8000);
        await using var client = await h.ConnectAsync();
        var request = await client.SendAsync("terminal_execute", h.Command("make"), allowTask: true);
        await h.Terminal.ReceivedAsync("make");

        await client.CancelAsync(request);

        (await client.ReceiveAsync()).GetProperty("error").GetString().Should().Be("Request cancelled.");
        h.Terminal.Sent.Should().NotContain(CtrlC);
        h.Service.Tasks.Count.Should().Be(0);
    }

    [Fact]
    public async Task StoppingTheBridge_EndsItsTasks_WithoutTypingAnything()
    {
        await using var h = new Harness();
        await using var client = await h.ConnectAsync();
        await h.StartTaskAsync(client, "make");

        await h.Service.DisposeAsync().AsTask().WaitAsync(Soon, TestContext.Current.CancellationToken);

        h.Terminal.Sent.Should().ContainSingle();
    }
}
