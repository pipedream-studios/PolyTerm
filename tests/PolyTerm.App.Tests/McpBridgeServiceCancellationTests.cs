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
using PolyTerm.Engine;
using Xunit;

namespace PolyTerm.App.Tests;

/// <summary>
/// Covers issue #423 over a real named pipe: cancelling a single MCP call via a bridge <c>cancel</c> notification
/// drops queued calls, cancels an in-progress <c>connection_open</c>, cancels a waiting or open approval prompt,
/// stops waiting on <c>terminal_execute</c> without sending Ctrl+C, frees the session queue, bypasses rate
/// limiting, isolates request IDs per client connection, and lets an already-started SFTP upload finish.
/// </summary>
[Collection("AppSettings")]
public sealed class McpBridgeServiceCancellationTests
{
    private static readonly TimeSpan Soon = TimeSpan.FromSeconds(10);

    private sealed class GatedTerminal : ITerminalChannel
    {
        private readonly ConcurrentDictionary<string, TaskCompletionSource> _gates = new();
        private Action<ReadOnlyMemory<byte>>? _sink;

        public ConcurrentQueue<string> Sent { get; } = new();

        public Func<string, string?>? OnInput { get; set; }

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
            if (OnInput?.Invoke(text) is { } reply)
                Emit(reply);
        }

        public void Emit(string output) => _sink?.Invoke(Encoding.UTF8.GetBytes(output));

        public async Task ReceivedAsync(Func<string, bool> predicate, string description)
        {
            var deadline = DateTime.UtcNow + Soon;
            while (!Sent.Any(predicate))
            {
                DateTime.UtcNow.Should().BeBefore(deadline, description);
                await Task.Delay(10, TestContext.Current.CancellationToken);
            }
        }

#pragma warning disable CS0067
        public event EventHandler<ReadOnlyMemory<byte>>? OutputReceived;
#pragma warning restore CS0067
        public string TerminalType => "xterm-256color";
        public ValueTask ResizeAsync(int cols, int rows, CancellationToken ct = default) => ValueTask.CompletedTask;
        public void RegisterOutputSink(Action<ReadOnlyMemory<byte>> sink) => _sink = sink;
    }

    private sealed class GatedFileTransfer : IFileTransferChannel
    {
        public TaskCompletionSource UploadStarted { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
        public TaskCompletionSource ReleaseUpload { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
        public bool UploadTokenWasCancelled { get; private set; }
        public bool UploadCompleted { get; private set; }

        public string InitialDirectory => "/";
        public Task<IReadOnlyList<RemoteFileInfo>> ListAsync(string path, CancellationToken ct = default) =>
            Task.FromResult<IReadOnlyList<RemoteFileInfo>>([]);
        public Task DownloadAsync(string remotePath, Stream local, IProgress<TransferProgress>? progress, CancellationToken ct = default) =>
            Task.CompletedTask;

        public async Task UploadAsync(Stream local, string remotePath, IProgress<TransferProgress>? progress, CancellationToken ct = default)
        {
            UploadStarted.TrySetResult();
            using var reg = ct.Register(() => UploadTokenWasCancelled = true);
            await ReleaseUpload.Task.WaitAsync(ct);
            UploadCompleted = true;
        }

        public Task DeleteAsync(string remotePath, CancellationToken ct = default) => Task.CompletedTask;
        public Task RenameAsync(string sourcePath, string destinationPath, CancellationToken ct = default) => Task.CompletedTask;
        public Task MkDirAsync(string path, CancellationToken ct = default) => Task.CompletedTask;
        public Task<RemoteFileInfo?> StatAsync(string path, CancellationToken ct = default) => Task.FromResult<RemoteFileInfo?>(null);
        public Task ChmodAsync(string path, string permissions, CancellationToken ct = default) => Task.CompletedTask;
    }

    private sealed record FakeSession(string Id, GatedTerminal Terminal, GatedFileTransfer Sftp);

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

        public async Task SendCancelAsync(int targetId)
        {
            using var cts = new CancellationTokenSource(Soon);
            await _writer.WriteLineAsync(
                JsonSerializer.Serialize(new { method = "cancel", @params = new { id = targetId } }).AsMemory(), cts.Token);
        }

        public async Task<JsonElement> ReceiveAsync()
        {
            using var cts = new CancellationTokenSource(Soon);
            var line = await _reader.ReadLineAsync(cts.Token) ?? throw new EndOfStreamException();
            using var doc = JsonDocument.Parse(line);
            return doc.RootElement.Clone();
        }

        public async ValueTask DisposeAsync() => await _pipe.DisposeAsync();
    }

    private sealed class Harness : IAsyncDisposable
    {
        public required McpBridgeService Service { get; init; }
        public required string PipeName { get; init; }
        public required string AuditPath { get; init; }
        public required FakeSession Session { get; init; }
        public required TaskCompletionSource OpenStarted { get; init; }
        public required TaskCompletionSource OpenCancelled { get; init; }
        public required List<string> ReportedFailures { get; init; }

        public Task<Client> ConnectAsync() => Client.ConnectAsync(PipeName);

        public async ValueTask DisposeAsync()
        {
            await Service.DisposeAsync();
            if (File.Exists(AuditPath)) File.Delete(AuditPath);
        }
    }

    private static async Task<Harness> StartAsync(IApprovalGate? gate = null)
    {
        var pipeName  = $"pt-{Guid.NewGuid():N}"[..15];
        var auditPath = Path.Combine(Path.GetTempPath(), $"polyterm-test-audit-{Guid.NewGuid():N}.log");

        var slowProfile = new ConnectionProfile { Name = "slow", ProtocolId = "rdp" };
        var profiles = new Mock<IProfileStore>();
        profiles.Setup(p => p.GetAllAsync(It.IsAny<CancellationToken>())).ReturnsAsync([slowProfile]);
        profiles.Setup(p => p.ResolveAsync(slowProfile.Id, It.IsAny<CancellationToken>())).ReturnsAsync(slowProfile);

        var openStarted   = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var openCancelled = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var sessions = new Mock<ISessionManager>();
        sessions.Setup(s => s.OpenAsync(slowProfile.Id, It.IsAny<CancellationToken>()))
            .Returns(async (Guid _, CancellationToken ct) =>
            {
                openStarted.TrySetResult();
                try { await Task.Delay(Timeout.Infinite, ct); }
                catch (OperationCanceledException) { openCancelled.TrySetResult(); throw; }
                return null!;
            });

        if (gate is null)
        {
            var allow = new Mock<IApprovalGate>();
            allow.Setup(g => g.CheckAsync(It.IsAny<McpAction>(), It.IsAny<ConnectionProfile>(), It.IsAny<string>(), It.IsAny<CancellationToken>()))
                .ReturnsAsync(ApprovalDecision.ByPolicy("Allow"));
            gate = allow.Object;
        }

        var reportedFailures = new List<string>();
        var reporter = new McpConnectionReporter();
        reporter.ConnectionFailed += (_, message) => reportedFailures.Add(message);

        var service = new McpBridgeService(sessions.Object, profiles.Object, gate,
            NullLogger<McpBridgeService>.Instance, pipeName, auditPath, reporter);

        var terminal = new GatedTerminal();
        var sftp     = new GatedFileTransfer();
        var session  = new Mock<IProtocolSession>();
        var id       = Guid.NewGuid();
        session.SetupGet(s => s.SessionId).Returns(id);
        session.SetupGet(s => s.Profile).Returns(new ConnectionProfile { Name = "box", ProtocolId = "ssh" });
        session.SetupGet(s => s.Terminal).Returns(terminal);
        session.SetupGet(s => s.FileTransfer).Returns(sftp);
        sessions.Raise(s => s.SessionOpened += null, sessions.Object, new SessionEventArgs { Session = session.Object });

        service.Start();
        await Task.Delay(200, TestContext.Current.CancellationToken);

        return new Harness
        {
            Service          = service,
            PipeName         = pipeName,
            AuditPath        = auditPath,
            Session          = new FakeSession(id.ToString(), terminal, sftp),
            OpenStarted      = openStarted,
            OpenCancelled    = openCancelled,
            ReportedFailures = reportedFailures,
        };
    }

    [Fact]
    public async Task Cancel_DropsAQueuedCall_WhileEarlierAndLaterCallsRunNormally()
    {
        await using var h = await StartAsync();
        await using var client = await h.ConnectAsync();

        await client.SendAsync(1, "terminal_send_keys", new { session_id = h.Session.Id, keys = "slow-1" });
        await h.Session.Terminal.ReceivedAsync(s => s == "slow-1", "first call should reach the terminal");
        await client.SendAsync(2, "terminal_send_keys", new { session_id = h.Session.Id, keys = "cancelled-2" });
        await client.SendAsync(3, "terminal_send_keys", new { session_id = h.Session.Id, keys = "runs-3" });

        await client.SendCancelAsync(2);
        var cancelledResp = await client.ReceiveAsync();
        cancelledResp.GetProperty("id").GetInt32().Should().Be(2);
        cancelledResp.GetProperty("error").GetString().Should().Be("Request cancelled.");

        h.Session.Terminal.Release("slow-1");
        var r1 = await client.ReceiveAsync();
        var r3 = await client.ReceiveAsync();
        new[] { r1.GetProperty("id").GetInt32(), r3.GetProperty("id").GetInt32() }.Should().BeEquivalentTo([1, 3]);
        h.Session.Terminal.Sent.Should().Equal("slow-1", "runs-3");
    }

    [Fact]
    public async Task Cancel_StopsInProgressConnectionOpen_WithoutReportingFailureBanner()
    {
        await using var h = await StartAsync();
        await using var client = await h.ConnectAsync();

        await client.SendAsync(1, "connection_open", new { name = "slow" });
        await h.OpenStarted.Task.WaitAsync(Soon, TestContext.Current.CancellationToken);

        await client.SendCancelAsync(1);
        await h.OpenCancelled.Task.WaitAsync(Soon, TestContext.Current.CancellationToken);

        var resp = await client.ReceiveAsync();
        resp.GetProperty("id").GetInt32().Should().Be(1);
        resp.GetProperty("error").GetString().Should().Be("Request cancelled.");
        h.ReportedFailures.Should().BeEmpty("a client-cancelled connect is not a connection error to show in the banner");
    }

    [Fact]
    public async Task Cancel_StopsTerminalExecuteWait_WithoutSendingCtrlC_AndFreesTheSessionQueue()
    {
        await using var h = await StartAsync();
        await using var client = await h.ConnectAsync();

        // Explicit shell="posix" skips the 3-second probe so the command is sent straight away and waits for a marker
        // that never arrives.
        await client.SendAsync(1, "terminal_execute", new
        {
            session_id      = h.Session.Id,
            command         = "sleep 60",
            timeout_seconds = 60,
            shell           = "posix",
        });
        await h.Session.Terminal.ReceivedAsync(s => s.Contains("sleep 60", StringComparison.Ordinal),
            "command should be written to the terminal");

        // Queue a follow-up call on the same session; it must be unblocked as soon as call 1 is cancelled.
        await client.SendAsync(2, "terminal_send_keys", new { session_id = h.Session.Id, keys = "after\r" });

        await client.SendCancelAsync(1);

        var responses = new[] { await client.ReceiveAsync(), await client.ReceiveAsync() }
            .ToDictionary(r => r.GetProperty("id").GetInt32());

        responses[1].GetProperty("error").GetString().Should().Be("Request cancelled.");
        responses[2].TryGetProperty("error", out _).Should().BeFalse();

        h.Session.Terminal.Sent.Should().NotContain(s => s.Contains('\u0003'), "cancelling terminal_execute only stops waiting and must not inject Ctrl+C");
        h.Session.Terminal.Sent.Should().Contain("after\r");
    }

    [Fact]
    public async Task Cancel_CancelsApprovalGatePrompt_AndPreventsActionFromRunning()
    {
        var asked     = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var cancelled = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var gate = new Mock<IApprovalGate>();
        gate.Setup(g => g.CheckAsync(It.IsAny<McpAction>(), It.IsAny<ConnectionProfile>(), It.IsAny<string>(), It.IsAny<CancellationToken>()))
            .Returns(async (McpAction _, ConnectionProfile _, string _, CancellationToken ct) =>
            {
                asked.TrySetResult();
                try { await Task.Delay(Timeout.Infinite, ct); }
                catch (OperationCanceledException) { cancelled.TrySetResult(); throw; }
                return ApprovalDecision.ByUser(true);
            });

        await using var h = await StartAsync(gate.Object);
        await using var client = await h.ConnectAsync();

        await client.SendAsync(1, "terminal_send_keys", new { session_id = h.Session.Id, keys = "never" });
        await asked.Task.WaitAsync(Soon, TestContext.Current.CancellationToken);

        await client.SendCancelAsync(1);
        await cancelled.Task.WaitAsync(Soon, TestContext.Current.CancellationToken);

        var resp = await client.ReceiveAsync();
        resp.GetProperty("id").GetInt32().Should().Be(1);
        resp.GetProperty("error").GetString().Should().Be("Request cancelled.");
        h.Session.Terminal.Sent.Should().BeEmpty();
    }

    [Fact]
    public async Task Cancel_IsExemptFromRateLimiting()
    {
        var originalLimit = App.Settings.McpMaxCallsPerMinute;
        App.Settings.McpMaxCallsPerMinute = 1;
        try
        {
            await using var h = await StartAsync();
            await using var client = await h.ConnectAsync();

            await client.SendAsync(1, "connection_open", new { name = "slow" });
            await h.OpenStarted.Task.WaitAsync(Soon, TestContext.Current.CancellationToken);

            // Second normal request hits the 1 call/min rate limit.
            await client.SendAsync(2, "session_list");
            var rateLimited = await client.ReceiveAsync();
            rateLimited.GetProperty("id").GetInt32().Should().Be(2);
            rateLimited.GetProperty("error").GetString().Should().Contain("Rate limit exceeded");

            // Cancel notification must still get through even though the rate limit is exhausted.
            await client.SendCancelAsync(1);
            await h.OpenCancelled.Task.WaitAsync(Soon, TestContext.Current.CancellationToken);

            var resp = await client.ReceiveAsync();
            resp.GetProperty("id").GetInt32().Should().Be(1);
            resp.GetProperty("error").GetString().Should().Be("Request cancelled.");
        }
        finally
        {
            App.Settings.McpMaxCallsPerMinute = originalLimit;
        }
    }

    [Fact]
    public async Task Cancel_OnlyCancelsCallsOnTheSameConnection()
    {
        await using var h = await StartAsync();
        await using var first  = await h.ConnectAsync();
        await using var second = await h.ConnectAsync();

        // Both clients use request id 1 simultaneously.
        await first.SendAsync(1, "terminal_send_keys", new { session_id = h.Session.Id, keys = "slow-first" });
        await h.Session.Terminal.ReceivedAsync(s => s == "slow-first", "first client's call should start");
        await second.SendAsync(1, "terminal_send_keys", new { session_id = h.Session.Id, keys = "second-runs" });

        // First client cancels its id 1; second client's id 1 must NOT be cancelled and must now run.
        await first.SendCancelAsync(1);
        var firstResp = await first.ReceiveAsync();
        firstResp.GetProperty("id").GetInt32().Should().Be(1);
        firstResp.GetProperty("error").GetString().Should().Be("Request cancelled.");

        var secondResp = await second.ReceiveAsync();
        secondResp.GetProperty("id").GetInt32().Should().Be(1);
        secondResp.TryGetProperty("error", out _).Should().BeFalse();
        h.Session.Terminal.Sent.Should().Contain("second-runs");
    }

    [Fact]
    public async Task Cancel_DoesNotAbortAnSftpWriteOnceUploadHasStarted()
    {
        await using var h = await StartAsync();
        await using var client = await h.ConnectAsync();

        await client.SendAsync(1, "sftp_write", new { session_id = h.Session.Id, path = "/tmp/test.txt", content = "hello" });
        await h.Session.Sftp.UploadStarted.Task.WaitAsync(Soon, TestContext.Current.CancellationToken);

        await client.SendCancelAsync(1);
        // Send an unrelated call to confirm the bridge read and processed the cancel notification before checking.
        await client.SendAsync(2, "session_list");
        (await client.ReceiveAsync()).GetProperty("id").GetInt32().Should().Be(2);

        h.Session.Sftp.UploadTokenWasCancelled.Should().BeFalse("an already-started SFTP upload must finish rather than leave a partial file");

        h.Session.Sftp.ReleaseUpload.SetResult();
        var writeResp = await client.ReceiveAsync();
        writeResp.GetProperty("id").GetInt32().Should().Be(1);
        writeResp.TryGetProperty("error", out _).Should().BeFalse();
        h.Session.Sftp.UploadCompleted.Should().BeTrue();
    }

    [Fact]
    public async Task Cancel_ForUnknownRequestId_IsIgnoredSilently()
    {
        await using var h = await StartAsync();
        await using var client = await h.ConnectAsync();

        await client.SendCancelAsync(999);
        await client.SendAsync(1, "session_list");

        var resp = await client.ReceiveAsync();
        resp.GetProperty("id").GetInt32().Should().Be(1);
        resp.TryGetProperty("error", out _).Should().BeFalse();
    }

    [Fact]
    public async Task Cancel_ClearsCachedShell_SoNextTerminalExecuteReProbes()
    {
        await using var h = await StartAsync();
        await using var client = await h.ConnectAsync();

        var inRepl = false;
        var probeCount = 0;
        var probeRe  = new Regex(@"__PT_SH_([0-9a-f]+)_", RegexOptions.CultureInvariant);
        var markerRe = new Regex(@"__PT_([0-9a-f]+)_", RegexOptions.CultureInvariant);

        h.Session.Terminal.OnInput = raw =>
        {
            var line = raw.TrimEnd('\r');
            if (probeRe.Match(line) is { Success: true } pm)
            {
                probeCount++;
                // Before entering the REPL, answer as POSIX; once in the REPL, ignore the probe.
                return inRepl ? "SyntaxError\r\n>>> " : $"{line}\r\n__PT_SH_{pm.Groups[1].Value}_/\r\n$ ";
            }
            if (line.StartsWith("echo first", StringComparison.Ordinal) && markerRe.Match(line) is { Success: true } mm)
                return $"{line}\r\nfirst\r\n__PT_{mm.Groups[1].Value}_0__\r\n$ ";
            if (line.StartsWith("python3 -q", StringComparison.Ordinal))
            {
                inRepl = true;
                return $"{line}\r\n>>> ";
            }
            if (line == "print(6*7)")
                return "print(6*7)\r\n42\r\n>>> ";
            return null;
        };

        // 1. First command probes and caches ShellKind.Posix.
        await client.SendAsync(1, "terminal_execute", new { session_id = h.Session.Id, command = "echo first", timeout_seconds = 10 });
        var r1 = await client.ReceiveAsync();
        r1.GetProperty("id").GetInt32().Should().Be(1);
        r1.GetProperty("result").GetProperty("shell").GetString().Should().Be("posix");
        probeCount.Should().Be(1);

        // 2. Second command starts a REPL without finishing and is cancelled.
        await client.SendAsync(2, "terminal_execute", new { session_id = h.Session.Id, command = "python3 -q", timeout_seconds = 60 });
        await h.Session.Terminal.ReceivedAsync(s => s.Contains("python3 -q", StringComparison.Ordinal), "REPL command should be sent");
        await client.SendCancelAsync(2);
        var r2 = await client.ReceiveAsync();
        r2.GetProperty("id").GetInt32().Should().Be(2);
        r2.GetProperty("error").GetString().Should().Be("Request cancelled.");

        // 3. Third command must re-probe (clearing the cached posix shell), fall back to unknown, and run unwrapped.
        await client.SendAsync(3, "terminal_execute", new { session_id = h.Session.Id, command = "print(6*7)", timeout_seconds = 10 });
        var r3 = await client.ReceiveAsync();
        r3.GetProperty("id").GetInt32().Should().Be(3);
        r3.TryGetProperty("error", out _).Should().BeFalse();
        probeCount.Should().Be(2, "cancelling terminal_execute must clear the cached shell so the next call probes again");
        r3.GetProperty("result").GetProperty("shell").GetString().Should().Be("unknown");
        r3.GetProperty("result").GetProperty("text").GetString().Should().Contain("42");
    }
}
