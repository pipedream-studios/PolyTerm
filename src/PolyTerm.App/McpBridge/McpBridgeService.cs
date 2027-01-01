using System.IO.Pipes;
using System.Text;
using System.Text.Json;
using Microsoft.Extensions.Logging;
using PolyTerm.App.McpBridge.Approval;
using PolyTerm.App.McpBridge.Tools;
using PolyTerm.Engine;

namespace PolyTerm.App.McpBridge;

/// <summary>
/// Named-pipe JSON-RPC server that lets PolyTerm.Mcp.exe control terminal sessions.
/// Each user has their own pipe, and only that user can connect to it: see <see cref="McpPipe"/> for the name and
/// the environment variables that override it.
/// </summary>
internal sealed class McpBridgeService : IDisposable, IAsyncDisposable
{
    /// <summary>
    /// How long the synchronous <see cref="Dispose"/> waits for the accept/serve loops to unwind. A
    /// backstop only: prefer <see cref="StopAsync"/>/<see cref="DisposeAsync"/>. Bounded because a loop
    /// can be mid-request inside <c>Dispatcher.UIThread.InvokeAsync</c>, and blocking the UI thread on
    /// it would otherwise never return.
    /// </summary>
    private static readonly TimeSpan SyncDisposeTimeout = TimeSpan.FromSeconds(2);

    /// <summary>
    /// How many clients can be connected to the pipe at once. Named pipes require each concurrent
    /// server instance to be created upfront with a matching <c>maxNumberOfServerInstances</c> — this
    /// spawns that many independent accept/serve loops (see <see cref="Start"/>/<see cref="RunPipeServerAsync"/>),
    /// each of which creates a fresh <see cref="NamedPipeServerStream"/> as soon as its previous client
    /// disconnects, so up to this many clients can be connected simultaneously rather than the pipe
    /// only ever accepting one connection at a time.
    /// </summary>
    private const int MaxConcurrentClients = 4;

    private readonly string _pipeName;
    private readonly McpSessionTracker _tracker;
    private readonly McpApprovalCheck _approvals;
    private readonly ILogger<McpBridgeService> _logger;
    private readonly McpAuditLogger _audit;

    private readonly McpTerminalTools _terminal;
    private readonly McpAttachTools _attach;
    private readonly McpSftpTools _sftp;
    private readonly McpFramebufferTools _framebuffer;
    private readonly McpWebTools _web;

    private readonly McpSessionQueue _sessionQueue = new();

    // Calls that may become tasks. They outlive the connection they came from, so the bridge waits for them itself.
    private readonly HashSet<Task> _taskCalls = [];
    private readonly object _taskCallsLock = new();

    private CancellationTokenSource? _cts;
    private Task _loops = Task.CompletedTask;
    private bool _disposed;

    // Shared by the accept loops, so that what's logged describes the bridge as a whole rather than each loop.
    private readonly object _pipeStateLock = new();
    private int _openPipes;
    private bool _listeningLogged;
    private bool _pipeFailureLogged;

    /// <summary>How long an accept loop waits after first failing to create its pipe. Doubles on each failure in a row.</summary>
    internal TimeSpan InitialPipeRetryDelay { get; init; } = TimeSpan.FromSeconds(1);

    /// <summary>The longest an accept loop waits between attempts to create its pipe.</summary>
    internal TimeSpan MaxPipeRetryDelay { get; init; } = TimeSpan.FromMinutes(1);

    /// <summary>How long a call that may become a task has to finish first, so that quick commands answer directly (issue #825).</summary>
    internal TimeSpan TaskGrace { get; init; } = TimeSpan.FromSeconds(5);

    /// <summary>
    /// The longest a <c>connection_open</c> is expected to take. Nothing enforces it, as for a direct call: a server has
    /// 30 seconds to answer (each jump host too) and KeePassXC 5 minutes, but a person can take as long as they like
    /// over an approval or a changed host key. A task's lifetime counts from its last check, so it doesn't end early.
    /// </summary>
    internal static readonly TimeSpan OpenTaskRunLimit = TimeSpan.FromMinutes(10);

    internal McpTaskStore Tasks { get; init; } = new(TimeProvider.System);

    /// <summary>Internal (not private) so that <c>PolyTerm.App.Tests</c> can call these tools directly without going through the named pipe.</summary>
    internal McpConnectionTools Connections { get; }

    /// <summary>
    /// <paramref name="pipeName"/> defaults to <see cref="McpPipe.DefaultName"/> (the real app's pipe) — overridable
    /// so <c>PolyTerm.App.Tests</c> can run a real instance on a private pipe name without conflicting
    /// with a live app. <paramref name="auditLogPath"/> similarly defaults to the real
    /// <c>mcp-audit.log</c> in the app's config directory but can be overridden so tests don't write
    /// to it. <paramref name="reporter"/> is how <c>connection_open</c> shows its progress and failures in the window,
    /// and <paramref name="connectPrompts"/> how its task knows that the user is being asked something.
    /// <paramref name="protocols"/> are those <c>connection_create</c> offers.
    /// </summary>
    public McpBridgeService(ISessionManager sessions, IProfileStore profiles, IApprovalGate gate, ILogger<McpBridgeService> logger, string? pipeName = null, string? auditLogPath = null, McpConnectionReporter? reporter = null, LinuxFreeRdpVersionCheck? freeRdpVersionCheck = null, ConnectPromptQueue? connectPrompts = null, IProtocolRegistry? protocols = null)
    {
        _logger   = logger;
        _pipeName = pipeName ?? McpPipe.DefaultName();
        _audit    = new McpAuditLogger(auditLogPath);
        _approvals = new McpApprovalCheck(gate, profiles);

        // With this logger, so that their messages stay in the bridge's category.
        _tracker     = new McpSessionTracker(sessions, logger);
        Connections  = new McpConnectionTools(sessions, profiles, protocols, _tracker, _approvals, _audit, reporter, freeRdpVersionCheck, connectPrompts, logger);

        _terminal    = new McpTerminalTools(_tracker, _approvals, _audit);
        _attach      = new McpAttachTools(_tracker);
        _sftp        = new McpSftpTools(_tracker, _approvals);
        _framebuffer = new McpFramebufferTools(_tracker, _approvals);
        _web         = new McpWebTools(_tracker, _approvals);
    }

    /// <summary>Starts accepting pipe connections on <see cref="MaxConcurrentClients"/> background tasks, so that many clients can be connected at once.</summary>
    public void Start()
    {
        ObjectDisposedException.ThrowIf(_disposed, this);
        if (_cts is not null) throw new InvalidOperationException("The MCP bridge is already started.");

        _cts = new CancellationTokenSource();
        var token = _cts.Token;
        var loops = new Task[MaxConcurrentClients];
        for (var i = 0; i < MaxConcurrentClients; i++)
            loops[i] = Task.Run(() => RunPipeServerAsync(token));
        _loops = Task.WhenAll(loops);
    }

    /// <summary>
    /// Where a client actually finds the pipe, for logging. On Windows it's a real named pipe; elsewhere
    /// .NET backs <see cref="NamedPipeServerStream"/> with a Unix domain socket: the name itself if it's a
    /// full path (the Linux default), otherwise <c>CoreFxPipe_&lt;name&gt;</c> in the temp directory.
    /// </summary>
    internal static string DescribePipeEndpoint(string pipeName)
    {
        if (OperatingSystem.IsWindows()) return $@"\\.\pipe\{pipeName}";
        return Path.IsPathRooted(pipeName) ? pipeName : Path.Combine(Path.GetTempPath(), "CoreFxPipe_" + pipeName);
    }

    /// <summary>
    /// Stops accepting/serving connections and waits until every accept/serve loop has exited, i.e.
    /// until each loop's <see cref="NamedPipeServerStream"/> has been disposed. The wait matters on
    /// macOS/Linux, where the pipe is a socket file (see <see cref="DescribePipeEndpoint"/>) that is
    /// only deleted on dispose: a process that exits first leaves it behind (issue #226).
    /// </summary>
    public async Task StopAsync()
    {
        _cts?.Cancel();
        try { await _loops.ConfigureAwait(false); }
        catch (OperationCanceledException) { }
        catch (Exception ex) { _logger.LogWarning(ex, "MCP bridge: pipe server loop faulted during shutdown"); }
        await TaskCallsEnded().ConfigureAwait(false);
    }

    public async ValueTask DisposeAsync()
    {
        if (_disposed) return;
        await StopAsync().ConfigureAwait(false);
        DisposeCore();
    }

    /// <summary>
    /// Synchronous fallback for <see cref="DisposeAsync"/>: cancels the loops and waits up to
    /// <see cref="SyncDisposeTimeout"/> for them to dispose their pipes.
    /// </summary>
    public void Dispose()
    {
        if (_disposed) return;
        _cts?.Cancel();
        try
        {
            // The loops first: they can still start a call until they end.
            if (!_loops.ContinueWith(_ => TaskCallsEnded(), TaskScheduler.Default).Unwrap().Wait(SyncDisposeTimeout))
                _logger.LogWarning("MCP bridge: pipe server loops did not exit within {Timeout}", SyncDisposeTimeout);
        }
        catch (AggregateException) { /* cancelled or faulted loops have still exited */ }
        DisposeCore();
    }

    /// <summary>Completes when the calls that may be tasks have ended. They never throw.</summary>
    private Task TaskCallsEnded()
    {
        lock (_taskCallsLock) { return Task.WhenAll([.. _taskCalls]); }
    }

    private void DisposeCore()
    {
        _disposed = true;
        _cts?.Dispose();
        _tracker.Dispose();
    }

    // ── Pipe server loop ────────────────────────────────────────────────────

    /// <summary>
    /// One of <see cref="MaxConcurrentClients"/> concurrent accept/serve loops: creates a fresh pipe
    /// instance, waits for a client, serves it fully via <see cref="HandleConnectionAsync"/>, then
    /// loops back to accept the next one — while the other loops (each with their own pipe instance)
    /// keep serving whichever clients are already connected.
    /// </summary>
    private async Task RunPipeServerAsync(CancellationToken ct)
    {
        var retryDelay = InitialPipeRetryDelay;
        while (!ct.IsCancellationRequested)
        {
            NamedPipeServerStream pipe;
            try
            {
                // CurrentUserOnly: the bridge drives live sessions, so no other user may connect to it.
                pipe = new NamedPipeServerStream(_pipeName, PipeDirection.InOut,
                    maxNumberOfServerInstances: MaxConcurrentClients,
                    PipeTransmissionMode.Byte, PipeOptions.Asynchronous | PipeOptions.CurrentUserOnly);
            }
            catch (Exception ex)
            {
                OnPipeNotCreated(ex);
                await Task.Delay(retryDelay, ct).ConfigureAwait(false);
                retryDelay = TimeSpan.FromTicks(Math.Min(retryDelay.Ticks * 2, MaxPipeRetryDelay.Ticks));
                continue;
            }

            retryDelay = InitialPipeRetryDelay;
            OnPipeCreated();
            try
            {
                _logger.LogDebug("MCP bridge: pipe instance waiting for a client");
                await pipe.WaitForConnectionAsync(ct).ConfigureAwait(false);
                _logger.LogInformation("MCP bridge: client connected");

                await HandleConnectionAsync(pipe, ct).ConfigureAwait(false);
            }
            catch (OperationCanceledException) { break; }
            catch (Exception ex)
            {
                _logger.LogWarning(ex, "MCP bridge: connection error");
                await Task.Delay(1000, ct).ConfigureAwait(false);
            }
            finally
            {
                pipe.Dispose();
                lock (_pipeStateLock) { _openPipes--; }
            }
        }
    }

    /// <summary>Counts a new pipe instance, and logs that the bridge is listening if it wasn't already.</summary>
    private void OnPipeCreated()
    {
        lock (_pipeStateLock)
        {
            _openPipes++;
            if (_listeningLogged) return;
            _listeningLogged = true;
            _pipeFailureLogged = false;
        }

        _logger.LogInformation("MCP bridge: listening on {Endpoint} ({Slots} concurrent client slots)",
            DescribePipeEndpoint(_pipeName), MaxConcurrentClients);
    }

    /// <summary>
    /// Logs a failure to create a pipe instance. The first one that leaves the bridge with no pipe at all is a
    /// warning with the whole exception. Retries, and failures while other instances are still open, are only
    /// logged at Debug, without the stack trace (issue #378).
    /// </summary>
    private void OnPipeNotCreated(Exception ex)
    {
        bool warn;
        lock (_pipeStateLock)
        {
            warn = _openPipes == 0 && !_pipeFailureLogged;
            if (warn)
            {
                _pipeFailureLogged = true;
                _listeningLogged = false;
            }
        }

        if (warn)
        {
            _logger.LogWarning(ex,
                "MCP bridge: can't create the pipe {Endpoint}, so polyterm-mcp and 'polyterm attach' can't connect. "
                + "Another process may be using that name. Still retrying, up to {MaxDelaySeconds} seconds apart; "
                + "further failures are only logged at Debug. Cause: {Cause}",
                DescribePipeEndpoint(_pipeName), MaxPipeRetryDelay.TotalSeconds, ex.Message);
        }
        else
        {
            _logger.LogDebug("MCP bridge: couldn't create a pipe instance: {Cause}", ex.Message);
        }
    }

    /// <summary>
    /// Reads newline-delimited JSON-RPC requests from the pipe and writes a response line for each, until the
    /// client disconnects or cancellation is requested. It keeps reading while calls run, so responses go out as
    /// calls finish, matched to requests by their ID (issue #414). Calls on one session still run one at a time,
    /// in the order they were read (<see cref="McpSessionQueue"/>). <c>attach_*</c> calls are the exception to
    /// both: a person is typing, so they never wait behind an agent's calls, and each one finishes before the next
    /// request on its connection is read.
    /// </summary>
    private async Task HandleConnectionAsync(PipeStream pipe, CancellationToken ct)
    {
        // No byte order mark, which Encoding.UTF8 has: StreamWriter would write it on its first flush, and over a
        // named pipe with nothing reading yet that blocks for good.
        var noBomUtf8 = new UTF8Encoding(encoderShouldEmitUTF8Identifier: false);
        using var reader = new StreamReader(pipe, noBomUtf8, leaveOpen: true);
        await using var writer = new StreamWriter(pipe, noBomUtf8, leaveOpen: true) { AutoFlush = true };

        // One rate limiter per connection — a busy client only ever throttles itself, never another
        // one connected to a different pipe instance at the same time.
        var rateLimiter = new McpRateLimiter();

        // Responses come from several tasks, and one line has to be written whole before the next starts.
        using var writeLock  = new SemaphoreSlim(1, 1);
        using var clientGone = new CancellationTokenSource();
        var activeLock  = new object();
        var activeCalls = new Dictionary<int, CancelSlot>();
        var answeredWithTask = new Dictionary<int, string>();
        var running     = new List<Task>();

        try
        {
            while (!ct.IsCancellationRequested)
            {
                string? line;
                try { line = await reader.ReadLineAsync(ct).ConfigureAwait(false); }
                catch (OperationCanceledException) { break; }

                if (line is null || ct.IsCancellationRequested) break; // client disconnected or bridge stopping

                PendingCall? call;
                int? cancelTargetId;
                try   { (call, cancelTargetId) = ReadMessage(line); }
                catch (Exception ex)
                {
                    await SendResponseAsync(writer, writeLock, BuildError(0, ex.Message), ct).ConfigureAwait(false);
                    continue;
                }

                // Bridge cancel notification: exempt from rate limiting, produces no response (issue #423).
                if (call is null)
                {
                    if (cancelTargetId is { } targetId)
                    {
                        CancelSlot? target;
                        lock (activeLock) { activeCalls.TryGetValue(targetId, out target); }
                        target?.Cancel();

                        // The request was cancelled just as its answer, a task, was on its way. Nobody will ask about
                        // that task, so it ends as the call would have. Looked up last: by the time cancelling the
                        // call has no effect, its task is in here.
                        string? taskId;
                        lock (activeLock) { answeredWithTask.TryGetValue(targetId, out taskId); }
                        if (taskId is not null) Tasks.Find(taskId)?.Drop();
                    }
                    continue;
                }

                if (!rateLimiter.TryAcquire(App.Settings.McpMaxCallsPerMinute))
                {
                    var limitError = $"Rate limit exceeded ({App.Settings.McpMaxCallsPerMinute} calls/minute). Slow down and retry.";
                    _audit.Log(call.Method, call.SessionId, call.Profile, call.Detail, success: false, error: limitError);
                    await SendResponseAsync(writer, writeLock, BuildError(call.Id, limitError), ct).ConfigureAwait(false);
                    continue;
                }

                if (call.Method.StartsWith("attach_", StringComparison.Ordinal))
                {
                    var response = await RunCallAsync(call, turn: null, clientGone.Token, ct).ConfigureAwait(false);
                    await SendResponseAsync(writer, writeLock, response, ct).ConfigureAwait(false);
                    continue;
                }

                // The call takes its place and registers for cancellation here, not in the task below, so that
                // ordering and cancel lookups follow the exact order lines were read from the pipe.
                var turn = NeedsSessionTurn(call.Method) && Guid.TryParse(call.SessionId, out var queueId)
                    ? _sessionQueue.Enter(queueId, mayRunBeside: call.Method != "terminal_execute")
                    : null;

                var cancelSlot = new CancelSlot();
                lock (activeLock)
                {
                    if (activeCalls.TryGetValue(call.Id, out var previous))
                        previous.Dispose();
                    activeCalls[call.Id] = cancelSlot;
                }

                running.RemoveAll(t => t.IsCompleted);
                running.Add(Task.Run(async () =>
                {
                    try
                    {
                        var response = call.AllowTask && Tasks.TryCreate(TaskRunLimit(call)) is { } task
                            ? await RunCallAsTaskAsync(call, task, turn, OnAnsweredWithTask, clientGone.Token, ct, cancelSlot.Token).ConfigureAwait(false)
                            : await RunCallAsync(call, turn, clientGone.Token, ct, cancelSlot.Token).ConfigureAwait(false);
                        await SendResponseAsync(writer, writeLock, response, ct).ConfigureAwait(false);
                    }
                    finally
                    {
                        lock (activeLock)
                        {
                            if (activeCalls.TryGetValue(call.Id, out var current) && ReferenceEquals(current, cancelSlot))
                                activeCalls.Remove(call.Id);
                        }
                        cancelSlot.Dispose();
                    }

                    void OnAnsweredWithTask(McpTask task)
                    {
                        lock (activeLock) { answeredWithTask[call.Id] = task.Id; }
                    }
                }, CancellationToken.None)); // not ct: a task that never started would never leave its session's queue
            }
        }
        finally
        {
            // Calls still waiting their turn are dropped. Ones already running finish, and the connection keeps
            // its pipe slot until they have.
            await clientGone.CancelAsync().ConfigureAwait(false);
            await Task.WhenAll(running).ConfigureAwait(false);
        }

        _logger.LogInformation("MCP bridge: client disconnected");
    }

    /// <summary>One request read from the pipe, with what the audit log needs, captured as it arrived.</summary>
    internal sealed record PendingCall(int Id, string Method, JsonElement Params, string? SessionId, string? Profile, string Detail)
    {
        /// <summary>
        /// Whether the call may be answered with a task (issue #825). It's beside <c>params</c> in the request, not in
        /// them, because an agent chooses those and only the MCP client can say that it understands tasks.
        /// </summary>
        public bool AllowTask { get; init; }
    }

    private (PendingCall? Call, int? CancelTargetId) ReadMessage(string requestJson)
    {
        using var doc = JsonDocument.Parse(requestJson);
        var root = doc.RootElement;

        if (!root.TryGetProperty("id", out _))
        {
            var method = root.TryGetProperty("method", out var m) && m.ValueKind == JsonValueKind.String
                ? m.GetString()
                : null;
            if (method == "cancel"
                && root.TryGetProperty("params", out var p) && p.ValueKind == JsonValueKind.Object
                && p.TryGetProperty("id", out var targetEl) && targetEl.TryGetInt32(out var targetId))
            {
                return (null, targetId);
            }
            return (null, null);
        }

        return (ReadCall(root), null);
    }

    internal PendingCall ReadCall(string requestJson)
    {
        using var doc = JsonDocument.Parse(requestJson);
        return ReadCall(doc.RootElement);
    }

    private PendingCall ReadCall(JsonElement root)
    {
        var id     = root.GetProperty("id").GetInt32();
        var method = root.GetProperty("method").GetString()!;
        var @params = root.TryGetProperty("params", out var p) ? p.Clone() : default;

        var sessionId = SessionIdParam.TryGet(@params);
        return new PendingCall(id, method, @params, sessionId, _tracker.TryGetProfileName(sessionId), RedactParamsForAudit(@params, method))
        {
            AllowTask = method is "terminal_execute" or "connection_open" or "connection_create"
                && root.TryGetProperty("allow_task", out var allow) && allow.ValueKind == JsonValueKind.True,
        };
    }

    /// <summary>
    /// Whether a call naming a session has to wait for that session's earlier calls. The two reads don't, so that
    /// a long <c>terminal_execute</c> can be watched while it runs. The rest of the list doesn't act on a session.
    /// </summary>
    internal static bool NeedsSessionTurn(string method) =>
        method is not ("session_list" or "connection_list" or "connection_open" or "connection_create" or "terminal_read" or "framebuffer_screenshot"
            or "task_get" or "task_cancel");

    private async Task SendResponseAsync(StreamWriter writer, SemaphoreSlim writeLock, string response, CancellationToken ct)
    {
        try
        {
            await writeLock.WaitAsync(ct).ConfigureAwait(false);
            try { await writer.WriteLineAsync(response.AsMemory(), ct).ConfigureAwait(false); }
            finally { writeLock.Release(); }
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested) { /* the bridge is stopping */ }
        catch (Exception ex) when (ex is IOException or ObjectDisposedException)
        {
            // The client left before its answer was ready. The read loop sees that too, and ends the connection.
            _logger.LogDebug("MCP bridge: couldn't send a response: {Cause}", ex.Message);
        }
    }

    /// <summary>
    /// Waits for the call's turn on its session if it has one, dispatches it by method name, serializes the
    /// result (or an error response on failure), and records a redacted audit entry either way (spec §4.7 rule 5).
    /// Never throws. Rate limiting (rule 4) is done as each request is read, before this.
    /// </summary>
    internal async Task<string> RunCallAsync(PendingCall call, McpSessionQueue.Ticket? turn, CancellationToken clientGone, CancellationToken ct, CancellationToken callCancelled = default) =>
        Respond(call.Id, await RunCallCoreAsync(call, turn, task: null, clientGone, ct, callCancelled).ConfigureAwait(false));

    /// <summary>How a call ended: with a result, an error, or cancelled (and then <see cref="Error"/> says at what point).</summary>
    private readonly record struct CallOutcome(object? Result, string? Error, bool Cancelled = false);

    private static string Respond(int id, CallOutcome outcome) =>
        outcome.Cancelled ? BuildError(id, "Request cancelled.")
        : outcome.Error is { } error ? BuildError(id, error)
        : JsonSerializer.Serialize(new { id, result = outcome.Result });

    /// <summary>
    /// Runs a call as <see cref="RunCallAsync"/> does, but if it hasn't finished within <see cref="TaskGrace"/>
    /// answers with <paramref name="task"/> and leaves the call running. Until then it belongs to its request, and
    /// ends with it like any other. After that only <c>task_cancel</c>, the session or the app ending stops it.
    /// </summary>
    private async Task<string> RunCallAsTaskAsync(PendingCall call, McpTask task, McpSessionQueue.Ticket? turn, Action<McpTask> onAnsweredWithTask, CancellationToken clientGone, CancellationToken ct, CancellationToken callCancelled)
    {
        // Not disposed here, because the call may outlive this method. It has no timer or linked token to release.
        var gone     = new CancellationTokenSource();
        var goneLink = clientGone.Register(gone.Cancel);
        var dropLink = callCancelled.Register(task.Drop);

        if (turn is not null)
            task.RunningInBackground = turn.LetOthersRunBeside;

        var running = Task.Run(RunToEndAsync, CancellationToken.None);
        lock (_taskCallsLock) { _taskCalls.Add(running); }
        _ = running.ContinueWith(_ => { lock (_taskCallsLock) { _taskCalls.Remove(running); } }, TaskScheduler.Default);

        using (var finished = CancellationTokenSource.CreateLinkedTokenSource(ct))
        {
            await Task.WhenAny(running, Task.Delay(TaskGrace, finished.Token)).ConfigureAwait(false);
            await finished.CancelAsync().ConfigureAwait(false);
        }

        // Before the links go, so that at no moment is a cancelled request missed.
        onAnsweredWithTask(task);

        // Disposing waits for a callback that has begun, so after this the request can't affect the call any more.
        await goneLink.DisposeAsync().ConfigureAwait(false);
        await dropLink.DisposeAsync().ConfigureAwait(false);

        if (running.IsCompleted || task.Dropped.IsCancellationRequested || ct.IsCancellationRequested)
        {
            Tasks.Remove(task);
            return Respond(call.Id, await running.ConfigureAwait(false));
        }

        task.Publish();
        return JsonSerializer.Serialize(new { id = call.Id, result = new { task = task.Snapshot() } });

        async Task<CallOutcome> RunToEndAsync()
        {
            var outcome = await RunCallCoreAsync(call, turn, task, gone.Token, ct, task.Dropped).ConfigureAwait(false);
            if (outcome.Cancelled)
                task.MarkCancelled(outcome.Error ?? "Cancelled.");
            else if (outcome.Error is { } error)
                task.Fail(error);
            else
                task.Complete(outcome.Result is TerminalExecuteResult executed ? executed.ForKeeping() : outcome.Result!);
            return outcome;
        }
    }

    /// <summary>The longest a call that may become a task will take, for a command as in <see cref="McpTerminalTools.TerminalExecuteAsync"/>.</summary>
    private static TimeSpan TaskRunLimit(PendingCall call) =>
        call.Method is "connection_open" or "connection_create" ? OpenTaskRunLimit
        : call.Params.ValueKind == JsonValueKind.Object && call.Params.TryGetProperty("timeout_seconds", out var t)
        && t.ValueKind == JsonValueKind.Number && t.TryGetInt32(out var seconds)
            ? TimeSpan.FromSeconds(Math.Max(0, seconds))
            : McpTerminalTools.DefaultTaskRunLimit;

    private async Task<CallOutcome> RunCallCoreAsync(PendingCall call, McpSessionQueue.Ticket? turn, McpTask? task, CancellationToken clientGone, CancellationToken ct, CancellationToken callCancelled)
    {
        var (_, method, @params, sessionId, profile, detail) = call;
        _approvals.SetClientGone(clientGone);

        try
        {
            if (turn is { HadToWait: true })
            {
                task?.Report("Waiting for earlier calls on this session.");
                using (var waiting = CancellationTokenSource.CreateLinkedTokenSource(ct, clientGone, callCancelled))
                    await turn.WaitAsync(waiting.Token).ConfigureAwait(false);
            }

            // Don't start a call once the bridge is stopping, its client has left, or the call itself was cancelled —
            // whether it waited for a turn (whose predecessor may have left because of the same cancellation), or never
            // waited at all (cancellation arrived while the call was being read or queued to run).
            ct.ThrowIfCancellationRequested();
            clientGone.ThrowIfCancellationRequested();
            callCancelled.ThrowIfCancellationRequested();

            using var callCts = CancellationTokenSource.CreateLinkedTokenSource(ct, callCancelled);
            var callCt = callCts.Token;

            var result = method switch
            {
                "session_list"       => Connections.SessionList(),
                "connection_list"    => await Connections.ConnectionListAsync(callCt).ConfigureAwait(false),
                "connection_open"    => await Connections.ConnectionOpenAsync(@params, task, callCt).ConfigureAwait(false),
                "connection_create"  => await Connections.ConnectionCreateAsync(@params, task, callCt).ConfigureAwait(false),
                "connection_close"   => await Connections.ConnectionCloseAsync(@params, ct).ConfigureAwait(false),
                "terminal_read"      => _terminal.TerminalRead(@params),
                "terminal_execute"   => await _terminal.TerminalExecuteAsync(@params, task, callCt).ConfigureAwait(false),
                "terminal_send_keys" => await _terminal.TerminalSendKeysAsync(@params, callCt).ConfigureAwait(false),
                "task_get"           => TaskGet(@params),
                "task_cancel"        => TaskCancel(@params),
                "attach_start"       => await _attach.AttachStartAsync(@params).ConfigureAwait(false),
                "attach_stop"        => _attach.AttachStop(@params),
                "attach_read"        => _attach.AttachRead(@params),
                "attach_send_input"  => await _attach.AttachSendInputAsync(@params, ct).ConfigureAwait(false),
                "attach_framebuffer_read"         => await _attach.AttachFramebufferReadAsync(@params).ConfigureAwait(false),
                "attach_framebuffer_send_pointer" => await _attach.AttachFramebufferSendPointerAsync(@params, ct).ConfigureAwait(false),
                "attach_framebuffer_send_key"     => await _attach.AttachFramebufferSendKeyAsync(@params, ct).ConfigureAwait(false),
                "attach_framebuffer_resize"       => await _attach.AttachFramebufferResizeAsync(@params, ct).ConfigureAwait(false),
                "sftp_list"          => await _sftp.SftpListAsync(@params, callCt).ConfigureAwait(false),
                "sftp_read"          => await _sftp.SftpReadAsync(@params, callCt).ConfigureAwait(false),
                "sftp_write"         => await _sftp.SftpWriteAsync(@params, callCt, ct).ConfigureAwait(false),
                "sftp_delete"        => await _sftp.SftpDeleteAsync(@params, callCt, ct).ConfigureAwait(false),
                "sftp_rename"        => await _sftp.SftpRenameAsync(@params, callCt, ct).ConfigureAwait(false),
                "framebuffer_screenshot" => await _framebuffer.FramebufferScreenshotAsync(@params).ConfigureAwait(false),
                "framebuffer_click"      => await _framebuffer.FramebufferClickAsync(@params, callCt, ct).ConfigureAwait(false),
                "framebuffer_type"       => await _framebuffer.FramebufferTypeAsync(@params, callCt, ct).ConfigureAwait(false),
                "framebuffer_key"        => await _framebuffer.FramebufferKeyAsync(@params, callCt, ct).ConfigureAwait(false),
                "framebuffer_resize"     => await _framebuffer.FramebufferResizeAsync(@params, callCt, ct).ConfigureAwait(false),
                "webview_navigate"       => await _web.WebNavigateAsync(@params, callCt).ConfigureAwait(false),
                "webview_get_url"        => _web.WebGetUrl(@params),
                "webview_screenshot"     => await _web.WebScreenshotAsync(@params, callCt).ConfigureAwait(false),
                "webview_invoke_script"  => await _web.WebInvokeScriptAsync(@params, callCt).ConfigureAwait(false),
                _ => throw new InvalidOperationException($"Unknown method '{method}'."),
            };
            _audit.Log(method, sessionId, profile, detail, success: true);
            return new CallOutcome(result, null);
        }
        catch (CallCancelledException ex)
        {
            _audit.Log(method, sessionId, profile, detail, success: false, error: "Cancelled by client.");
            return new CallOutcome(null, ex.Message, Cancelled: true);
        }
        catch (OperationCanceledException) when (callCancelled.IsCancellationRequested)
        {
            _audit.Log(method, sessionId, profile, detail, success: false, error: "Cancelled by client.");
            return new CallOutcome(null, method switch
            {
                "connection_open"   => "Cancelled before it connected.",
                "connection_create" => "Cancelled. No connection was saved.",
                _                   => McpTerminalTools.CancelledBeforeCommand,
            }, Cancelled: true);
        }
        catch (Exception ex)
        {
            _audit.Log(method, sessionId, profile, detail, success: false, error: ex.Message);
            return new CallOutcome(null, ex.Message);
        }
        finally
        {
            turn?.Dispose();
        }
    }

    /// <summary>
    /// Renders <paramref name="params"/> as a flat <c>key=value</c> summary for the audit log, with
    /// bulk content-bearing fields ("content", "text" — i.e. sftp_write's payload) replaced by their
    /// length rather than logged verbatim. Only those fields: looking for secrets inside other values
    /// wouldn't be reliable. What <c>connection_create</c> refuses to take is left out too, because it could
    /// be a password.
    /// </summary>
    internal static string RedactParamsForAudit(JsonElement @params, string? method = null)
    {
        if (@params.ValueKind != JsonValueKind.Object) return "{}";

        var parts = @params.EnumerateObject().Select(prop =>
        {
            if (method == "connection_create" && !NewConnectionDraft.Accepts(prop.Name))
                return $"{prop.Name}=<refused, not logged>";
            // "data" (attach_send_input's raw keystrokes) redacted the same way as "content"/"text" —
            // it can carry anything the attached human types, passwords included.
            if (prop.Name is "content" or "text" or "data" && prop.Value.ValueKind == JsonValueKind.String)
                return $"{prop.Name}=<{prop.Value.GetString()!.Length} chars redacted>";
            // Enough to follow one task through the log, but not to fetch its result.
            if (prop.Name is "task_id" && prop.Value.ValueKind == JsonValueKind.String && prop.Value.GetString() is { Length: > 8 } taskId)
                return $"{prop.Name}={taskId[..8]}...";
            return $"{prop.Name}={prop.Value}";
        });

        return "{" + string.Join(", ", parts) + "}";
    }

    // ── Tasks (issue #825) ───────────────────────────────────────────────────

    /// <summary>
    /// The task as it stands, or null if it isn't known (any more), which polyterm-mcp has to tell apart from other
    /// errors. With <c>peek</c> the client doesn't get to see it, so it doesn't count as having the result.
    /// </summary>
    private object TaskGet(JsonElement @params)
    {
        var task = FindTask(@params);
        var peek = @params.TryGetProperty("peek", out var p) && p.ValueKind == JsonValueKind.True;
        return new { task = peek ? task?.Snapshot() : task?.Collect() };
    }

    /// <summary>
    /// Asks a task to stop and answers without waiting for it. Before its command has been sent the call is dropped,
    /// after that <see cref="McpTerminalTools"/> sends Ctrl+C. A finished task stays as it is, except for a
    /// <c>connection_open</c> whose result nobody has asked for yet: that closes its session.
    /// </summary>
    private object TaskCancel(JsonElement @params)
    {
        var task = FindTask(@params);
        task?.RequestCancel();
        return new { task = task?.Snapshot() };
    }

    private McpTask? FindTask(JsonElement @params) =>
        @params.ValueKind == JsonValueKind.Object && @params.TryGetProperty("task_id", out var id) && id.ValueKind == JsonValueKind.String
            ? Tasks.Find(id.GetString()!)
            : throw new InvalidOperationException("Missing required parameter 'task_id'.");

    private static string BuildError(int id, string message) =>
        JsonSerializer.Serialize(new { id, error = message });
}
