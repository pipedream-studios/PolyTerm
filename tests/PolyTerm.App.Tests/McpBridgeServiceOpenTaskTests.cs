using System.Collections.Concurrent;
using System.Text.Json;
using AwesomeAssertions;
using Microsoft.Extensions.Logging.Abstractions;
using Moq;
using PolyTerm.App.McpBridge;
using PolyTerm.App.McpBridge.Approval;
using PolyTerm.Engine;
using Xunit;
using static PolyTerm.App.Tests.McpBridgeServiceTaskTests;

namespace PolyTerm.App.Tests;

/// <summary>
/// Covers issue #826 over a real named pipe: a <c>connection_open</c> that takes long turns into a task, says what
/// it's waiting for, and never leaves a session open that a client which cancelled it wasn't told about.
/// </summary>
[Collection("AppSettings")]
public sealed class McpBridgeServiceOpenTaskTests
{
    private const string Approval = "Waiting for approval in PolyTerm.";
    private const string Connecting = "Connecting.";
    private const string ClosedAgain = "Cancelled just as it connected, so the session was closed again.";

    private sealed class Harness : IAsyncDisposable
    {
        private static readonly HostKeyChangeInfo Changed =
            new("web.test", 22, "ssh-ed25519", "ssh-ed25519", "old", DateTimeOffset.UnixEpoch, "new");

        private readonly string _pipeName = $"pt-{Guid.NewGuid():N}"[..15]; // short, for macOS's socket path limit
        private readonly string _auditPath = Path.Combine(Path.GetTempPath(), $"polyterm-test-audit-{Guid.NewGuid():N}.log");
        private readonly TaskCompletionSource<IProtocolSession> _connect = new(TaskCreationOptions.RunContinuationsAsynchronously);
        private readonly Mock<IProtocolSession> _session = new();
        private int _opens;
        private int _inProgress;

        public Gate Gate { get; } = new();
        public McpBridgeService Service { get; }
        public Guid SessionId { get; } = Guid.NewGuid();
        public ConcurrentQueue<Guid> Closed { get; } = new();
        public ConcurrentQueue<string> Failures { get; } = new();
        public int Opens => Volatile.Read(ref _opens);
        public int InProgress => Volatile.Read(ref _inProgress);

        /// <summary>The connect finishes even if it's cancelled, as when that comes too late.</summary>
        public bool IgnoresCancel { get; set; }

        /// <summary>Set for the server's key to have changed: the user's answer. Its dialog is open while it's unanswered.</summary>
        public TaskCompletionSource<HostKeyChangeChoice>? HostKeyAnswer { get; set; }
        public bool HostKeyDialogOpen { get; private set; }

        public Harness(int graceMs = 150)
        {
            var profile = new ConnectionProfile { Name = "web", ProtocolId = "ssh" };
            var profiles = new Mock<IProfileStore>();
            profiles.Setup(p => p.GetAllAsync(It.IsAny<CancellationToken>())).ReturnsAsync([profile]);
            profiles.Setup(p => p.ResolveAsync(profile.Id, It.IsAny<CancellationToken>())).ReturnsAsync(profile);
            _session.SetupGet(s => s.SessionId).Returns(SessionId);
            _session.SetupGet(s => s.Profile).Returns(profile);
            _session.SetupGet(s => s.State).Returns(SessionState.Connected);

            var prompts = new ConnectPromptQueue();
            var hostKeyPrompt = new HostKeyChangePromptService(async (_, ct) =>
            {
                HostKeyDialogOpen = true;
                try { return await HostKeyAnswer!.Task.WaitAsync(ct); }
                finally { HostKeyDialogOpen = false; }
            }, prompts);

            var sessions = new Mock<ISessionManager>();
            sessions.Setup(s => s.OpenAsync(profile.Id, It.IsAny<CancellationToken>()))
                .Returns(async (Guid _, CancellationToken ct) =>
                {
                    Interlocked.Increment(ref _opens);
                    if (HostKeyAnswer is not null && await hostKeyPrompt.AskAsync(Changed, ct) == HostKeyChangeChoice.Disconnect)
                    {
                        ct.ThrowIfCancellationRequested();
                        throw new HostKeyRejectedException("web.test");
                    }
                    return await (IgnoresCancel ? _connect.Task : _connect.Task.WaitAsync(ct));
                });
            sessions.Setup(s => s.CloseAsync(It.IsAny<Guid>(), It.IsAny<CancellationToken>()))
                .Returns((Guid id, CancellationToken _) =>
                {
                    Closed.Enqueue(id);
                    return Task.CompletedTask;
                });

            var reporter = new McpConnectionReporter { BeginConnecting = _ => new InProgressMark(this) };
            reporter.ConnectionFailed += (_, message) => Failures.Enqueue(message);
            Service = new McpBridgeService(sessions.Object, profiles.Object, Gate, NullLogger<McpBridgeService>.Instance,
                _pipeName, _auditPath, reporter, connectPrompts: prompts)
            {
                TaskGrace = TimeSpan.FromMilliseconds(graceMs),
            };
            Service.Start();
        }

        private sealed class InProgressMark : IDisposable
        {
            private readonly Harness _harness;

            public InProgressMark(Harness harness)
            {
                _harness = harness;
                Interlocked.Increment(ref harness._inProgress);
            }

            public void Dispose() => Interlocked.Decrement(ref _harness._inProgress);
        }

        public void Connect() => _connect.TrySetResult(_session.Object);
        public void Fail(string error) => _connect.TrySetException(new InvalidOperationException(error));
        public string Audit => File.Exists(_auditPath) ? File.ReadAllText(_auditPath) : "";

        public Task<Client> ClientAsync() => Client.ConnectAsync(_pipeName);

        /// <summary>Opens the connection as a call that has become a task, and returns that task's ID.</summary>
        public static async Task<string> StartAsync(Client client, string message = Connecting)
        {
            var response = await client.CallAsync("connection_open", new { name = "web" }, allowTask: true);
            var task = response.GetProperty("result").GetProperty("task");
            Status(task).Should().Be("working");
            Message(task).Should().Be(message);
            return task.GetProperty("task_id").GetString()!;
        }

        public async ValueTask DisposeAsync()
        {
            await Service.DisposeAsync();
            File.Delete(_auditPath);
        }
    }

    private static Task<JsonElement> CancelAsync(Client client, string id) => client.CallAsync("task_cancel", new { task_id = id });

    [Fact]
    public async Task AQuickConnect_AnswersDirectly_AndLeavesNoTask()
    {
        await using var h = new Harness(graceMs: 8000);
        await using var client = await h.ClientAsync();
        h.Connect();

        var result = (await client.CallAsync("connection_open", new { name = "web" }, allowTask: true)).GetProperty("result");

        result.GetProperty("session_id").GetString().Should().Be(h.SessionId.ToString());
        h.Service.Tasks.Count.Should().Be(0);
    }

    [Fact]
    public async Task ASlowConnect_BecomesATask_AndItsResultIsWhatADirectCallAnswers()
    {
        await using var h = new Harness();
        await using var client = await h.ClientAsync();

        var id = await Harness.StartAsync(client);
        h.InProgress.Should().Be(1, "the status bar shows it as for a direct call");
        (await client.TaskAsync(id)).GetProperty("ttl_ms").GetInt64().Should().BeInRange(
            (long)TimeSpan.FromMinutes(70).TotalMilliseconds, (long)TimeSpan.FromMinutes(71).TotalMilliseconds);

        h.Connect();
        var ended = await client.EndedTaskAsync(id);
        var direct = (await client.CallAsync("connection_open", new { name = "web" })).GetProperty("result");

        Status(ended).Should().Be("completed");
        ended.GetProperty("result").GetRawText().Should().Be(direct.GetRawText()).And.Contain(h.SessionId.ToString());
        direct.EnumerateObject().Select(p => p.Name).Should().Equal("session_id", "name", "protocol", "state", "approval");
        h.InProgress.Should().Be(0);
        h.Closed.Should().BeEmpty();
    }

    [Fact]
    public async Task WithoutAllowTask_OrWithItAmongTheArguments_TheCallBlocksAsBefore()
    {
        await using var h = new Harness(graceMs: 1);
        await using var client = await h.ClientAsync();

        await client.SendAsync("connection_open", new { name = "web", allow_task = true });
        var answer = client.ReceiveAsync();
        await UntilAsync(() => h.Opens == 1, "it should be connecting");
        await Task.Delay(200, TestContext.Current.CancellationToken);
        answer.IsCompleted.Should().BeFalse();
        h.Connect();

        (await answer).GetProperty("result").GetProperty("session_id").GetString().Should().Be(h.SessionId.ToString());
    }

    [Fact]
    public async Task TheTask_SaysWhetherItWaitsForApprovalOrTheServer()
    {
        await using var h = new Harness();
        await using var client = await h.ClientAsync();
        var prompt = h.Gate.Prompt(McpAction.ConnectionOpen);

        var id = await Harness.StartAsync(client, Approval);
        h.Opens.Should().Be(0);
        prompt.SetResult(ApprovalDecision.ByUser(true));

        await client.TaskUntilAsync(id, t => Message(t) == Connecting);
        h.Connect();
        (await client.EndedTaskAsync(id)).GetProperty("result").GetProperty("approval").GetProperty("decided_by").GetString().Should().Be("user");
    }

    [Fact]
    public async Task ADenial_ReachesTheClient_AndNothingIsOpened()
    {
        await using var h = new Harness();
        await using var client = await h.ClientAsync();
        var prompt = h.Gate.Prompt(McpAction.ConnectionOpen);
        var id = await Harness.StartAsync(client, Approval);

        prompt.SetResult(ApprovalDecision.ByUser(false));

        var ended = await client.EndedTaskAsync(id);
        Status(ended).Should().Be("completed");
        ended.GetProperty("error").GetString().Should().Contain("the user rejected it at the approval prompt");
        h.Opens.Should().Be(0);
        h.Failures.Should().BeEmpty("no connection was tried");
    }

    [Fact]
    public async Task AFailure_ReachesTheClient_AndTheWindow()
    {
        await using var h = new Harness();
        await using var client = await h.ClientAsync();
        var id = await Harness.StartAsync(client);

        h.Fail("No route to host");

        var ended = await client.EndedTaskAsync(id);
        Status(ended).Should().Be("completed");
        ended.GetProperty("error").GetString().Should().Be("No route to host");
        h.Failures.Should().ContainSingle().Which.Should().Contain("No route to host");
        h.InProgress.Should().Be(0);
    }

    [Theory]
    [InlineData(HostKeyChangeChoice.TrustOnce)]
    [InlineData(HostKeyChangeChoice.Disconnect)]
    public async Task WhileAChangedHostKeyIsInQuestion_TheTaskSaysTheUserHasToAnswer(HostKeyChangeChoice choice)
    {
        await using var h = new Harness { HostKeyAnswer = new(TaskCreationOptions.RunContinuationsAsynchronously) };
        await using var client = await h.ClientAsync();
        var response = await client.CallAsync("connection_open", new { name = "web" }, allowTask: true);
        var task = response.GetProperty("result").GetProperty("task");
        Message(task).Should().StartWith("Waiting for the user:").And.Contain("host key");
        var id = task.GetProperty("task_id").GetString()!;

        h.HostKeyAnswer.SetResult(choice);

        if (choice == HostKeyChangeChoice.Disconnect)
        {
            (await client.EndedTaskAsync(id)).GetProperty("error").GetString().Should().Contain("Host key rejected");
            return;
        }
        await client.TaskUntilAsync(id, t => Message(t) == Connecting);
        h.Connect();
        Status(await client.EndedTaskAsync(id)).Should().Be("completed");
    }

    [Theory]
    [InlineData("approval")]
    [InlineData("connect")]
    [InlineData("host key")]
    public async Task Cancelling_AbortsTheAttempt_AndClosesItsPrompt(string stage)
    {
        await using var h = new Harness();
        await using var client = await h.ClientAsync();
        if (stage == "approval") h.Gate.Prompt(McpAction.ConnectionOpen);
        if (stage == "host key") h.HostKeyAnswer = new();
        var response = await client.CallAsync("connection_open", new { name = "web" }, allowTask: true);
        var id = response.GetProperty("result").GetProperty("task").GetProperty("task_id").GetString()!;
        h.HostKeyDialogOpen.Should().Be(stage == "host key");

        await CancelAsync(client, id);

        var ended = await client.EndedTaskAsync(id);
        Status(ended).Should().Be("cancelled");
        Message(ended).Should().Be("Cancelled before it connected.");
        h.Gate.Asked.Single().Token.IsCancellationRequested.Should().Be(stage == "approval");
        h.HostKeyDialogOpen.Should().BeFalse();
        h.Failures.Should().BeEmpty("the client gave it up, so there's nothing to tell the user");
        h.InProgress.Should().Be(0);
        h.Closed.Should().BeEmpty();
    }

    [Fact]
    public async Task ConnectingDespiteTheCancel_ClosesTheSession()
    {
        await using var h = new Harness { IgnoresCancel = true };
        await using var client = await h.ClientAsync();
        var id = await Harness.StartAsync(client);

        await CancelAsync(client, id);
        h.Connect();

        var ended = await client.EndedTaskAsync(id);
        Status(ended).Should().Be("cancelled");
        Message(ended).Should().Be(ClosedAgain);
        h.Closed.Should().Equal(h.SessionId);
        h.Audit.Should().Contain("connection_close").And.Contain("to cancel connection_open");
    }

    [Fact]
    public async Task CancellingAConnectedTask_ClosesTheSession_IfTheClientHasNotHeardOfIt()
    {
        await using var h = new Harness();
        await using var client = await h.ClientAsync();
        var id = await Harness.StartAsync(client);
        h.Connect();
        await UntilAsync(() => h.Service.Tasks.Find(id)!.Snapshot().Status == "completed", "it has connected");
        await client.CallAsync("task_get", new { task_id = id, peek = true });

        var cancelled = (await CancelAsync(client, id)).GetProperty("result").GetProperty("task");

        Status(cancelled).Should().Be("cancelled");
        Message(cancelled).Should().Be(ClosedAgain);
        cancelled.TryGetProperty("result", out _).Should().BeFalse();
        h.Closed.Should().Equal(h.SessionId);
    }

    [Fact]
    public async Task CancellingAConnectedTask_LeavesASessionTheClientWasToldOf()
    {
        await using var h = new Harness();
        await using var client = await h.ClientAsync();
        var id = await Harness.StartAsync(client);
        h.Connect();
        await client.EndedTaskAsync(id);

        await CancelAsync(client, id);

        var task = await client.TaskAsync(id);
        Status(task).Should().Be("completed");
        task.GetProperty("result").GetProperty("session_id").GetString().Should().Be(h.SessionId.ToString());
        h.Closed.Should().BeEmpty();
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task CancellingTheRequest_JustAsItsTaskIsHandedOut_LeavesNothingOpen(bool connectedAlready)
    {
        await using var h = new Harness();
        await using var client = await h.ClientAsync();
        var id = await Harness.StartAsync(client); // request 1
        if (connectedAlready)
        {
            h.Connect();
            await UntilAsync(() => h.Service.Tasks.Find(id)!.Snapshot().Status == "completed", "it has connected");
        }

        await client.CancelAsync(1); // polyterm-mcp only sends this if it hasn't passed the answer on

        if (connectedAlready) await UntilAsync(() => !h.Closed.IsEmpty, "nobody would know of the session");
        Status(await client.EndedTaskAsync(id)).Should().Be("cancelled");
        h.Closed.Should().HaveCount(connectedAlready ? 1 : 0);
    }

    [Fact]
    public async Task ACancelledDirectCall_ThatConnectsAllTheSame_ClosesTheSession()
    {
        await using var h = new Harness { IgnoresCancel = true };
        await using var client = await h.ClientAsync();
        var request = await client.SendAsync("connection_open", new { name = "web" });
        await UntilAsync(() => h.Opens == 1, "it should be connecting");

        await client.CancelAsync(request);
        await client.CallAsync("session_list", new { }); // answered, so the cancel before it has been read
        h.Connect();

        (await client.ReceiveAsync()).GetProperty("error").GetString().Should().Be("Request cancelled.");
        h.Closed.Should().Equal(h.SessionId);
    }

    [Fact]
    public async Task ATask_SurvivesItsConnection_AtEveryStage()
    {
        await using var h = new Harness { HostKeyAnswer = new(TaskCreationOptions.RunContinuationsAsynchronously) };
        var prompt = h.Gate.Prompt(McpAction.ConnectionOpen);
        string id;
        await using (var first = await h.ClientAsync())
            id = await Harness.StartAsync(first, Approval);
        await Task.Delay(300, TestContext.Current.CancellationToken);

        h.Gate.Asked.Single().Token.IsCancellationRequested.Should().BeFalse("the prompt stays open");
        prompt.SetResult(ApprovalDecision.ByUser(true));
        await using (var second = await h.ClientAsync())
            await second.TaskUntilAsync(id, t => Message(t)!.StartsWith("Waiting for the user:", StringComparison.Ordinal));
        h.HostKeyAnswer.SetResult(HostKeyChangeChoice.TrustOnce);
        h.Connect();

        await using var third = await h.ClientAsync();
        (await third.EndedTaskAsync(id)).GetProperty("result").GetProperty("session_id").GetString().Should().Be(h.SessionId.ToString());
        h.Closed.Should().BeEmpty();
    }

    [Fact]
    public async Task StoppingTheBridge_EndsTheAttempt_WithoutShowingAnError()
    {
        await using var h = new Harness();
        await using var client = await h.ClientAsync();
        await Harness.StartAsync(client);

        await h.Service.DisposeAsync().AsTask().WaitAsync(TimeSpan.FromSeconds(10), TestContext.Current.CancellationToken);

        h.InProgress.Should().Be(0);
        h.Failures.Should().BeEmpty();
    }
}
