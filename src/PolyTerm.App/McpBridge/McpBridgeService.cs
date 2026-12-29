using System.Globalization;
using System.IO.Pipes;
using System.Runtime.InteropServices;
using System.Text;
using System.Text.Json;
using Avalonia;
using Avalonia.Media.Imaging;
using Avalonia.Platform;
using Avalonia.Threading;
using Microsoft.Extensions.Logging;
using PolyTerm.App.McpBridge.Approval;
using PolyTerm.App.Surfaces.Terminal;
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
    private readonly ISessionManager _sessions;
    private readonly IProfileStore _profiles;
    private readonly IApprovalGate _gate;
    private readonly IProtocolRegistry? _protocols;
    private readonly ILogger<McpBridgeService> _logger;
    private readonly McpAuditLogger _audit;
    private readonly McpConnectionReporter? _reporter;
    private readonly LinuxFreeRdpVersionCheck? _freeRdpVersionCheck;
    private readonly ConnectPromptQueue? _connectPrompts;

    private readonly Dictionary<Guid, SessionEntry> _tracked = [];
    private readonly HashSet<Guid> _attached = [];
    private readonly object _lock = new();
    private readonly McpSessionQueue _sessionQueue = new();

    // Calls that may become tasks. They outlive the connection they came from, so the bridge waits for them itself.
    private readonly HashSet<Task> _taskCalls = [];

    // Set for each call to the token for its client disconnecting, so that GateCheckAsync can cancel an approval
    // prompt if the client leaves, without every tool method having to pass it along.
    private readonly AsyncLocal<CancellationToken> _clientGone = new();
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

    /// <summary>How long a call that may become a task follows its command, if the client gives no <c>timeout_seconds</c>.</summary>
    internal static readonly TimeSpan DefaultTaskRunLimit = TimeSpan.FromHours(1);

    /// <summary>
    /// The longest a <c>connection_open</c> is expected to take. Nothing enforces it, as for a direct call: a server has
    /// 30 seconds to answer (each jump host too) and KeePassXC 5 minutes, but a person can take as long as they like
    /// over an approval or a changed host key. A task's lifetime counts from its last check, so it doesn't end early.
    /// </summary>
    internal static readonly TimeSpan OpenTaskRunLimit = TimeSpan.FromMinutes(10);

    /// <summary>
    /// How long a cancelled command has to stop after Ctrl+C before the session's next call may start, and a session
    /// nobody wants any more to close before its call ends regardless.
    /// </summary>
    private static readonly TimeSpan StopTimeout = TimeSpan.FromSeconds(5);

    internal McpTaskStore Tasks { get; init; } = new(TimeProvider.System);

    private sealed record SessionEntry(IProtocolSession Session, TerminalOutputBuffer Buffer, FramebufferVersionTracker FramebufferVersion)
    {
        /// <summary>
        /// The delegate subscribed to <c>Session.Framebuffer.RegionUpdated</c> in <see cref="OnSessionOpened"/>,
        /// kept here so <see cref="OnSessionClosed"/> can unsubscribe the exact same instance. Null for
        /// sessions with no framebuffer capability.
        /// </summary>
        public EventHandler<FramebufferRegionUpdatedEventArgs>? FramebufferRegionHandler { get; init; }

        /// <summary><see cref="SessionEventArgs.IsSaved"/> from the event that announced the session.</summary>
        public required bool IsSaved { get; init; }

        /// <summary>
        /// The session's shell as identified by <c>terminal_execute</c>'s probe; null until probed, and reset when a
        /// command may have switched shells or a marker never arrived.
        /// </summary>
        public ShellKind? Shell { get; set; }

        private int _ctrlCs;

        /// <summary>How many times a client, or someone at the window, has sent Ctrl+C.</summary>
        public int CtrlCs => Volatile.Read(ref _ctrlCs);

        public void NoteKeys(string keys)
        {
            if (keys.Contains('\x03')) NoteCtrlC();
        }

        public void NoteCtrlC() => Interlocked.Increment(ref _ctrlCs);

        private TaskCompletionSource<string> _lost = new();

        /// <summary>Completes, saying why, when what's running in the session's shell now can't be followed any more.</summary>
        public Task<string> ShellLost => Volatile.Read(ref _lost).Task;

        /// <summary>The connection dropped, so the shell is gone. Reconnecting starts another.</summary>
        public void ShellReplaced() => Interlocked.Exchange(ref _lost, new()).TrySetResult("connection_lost");

        /// <summary>The session closed, for good.</summary>
        public void ShellClosed() => Volatile.Read(ref _lost).TrySetResult("session_closed");
    }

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
        _protocols = protocols;
        _reporter = reporter;
        _connectPrompts = connectPrompts;
        _freeRdpVersionCheck = freeRdpVersionCheck;
        _sessions = sessions;
        _profiles = profiles;
        _gate     = gate;
        _logger   = logger;
        _pipeName = pipeName ?? McpPipe.DefaultName();
        _audit    = new McpAuditLogger(auditLogPath);

        _sessions.SessionOpened += OnSessionOpened;
        _sessions.SessionClosed += OnSessionClosed;
        TerminalInput.CtrlCSent += OnCtrlCSentFromWindow;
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
        lock (_lock) { return Task.WhenAll([.. _taskCalls]); }
    }

    private void DisposeCore()
    {
        _disposed = true;
        _cts?.Dispose();
        _sessions.SessionOpened -= OnSessionOpened;
        _sessions.SessionClosed -= OnSessionClosed;
        TerminalInput.CtrlCSent -= OnCtrlCSentFromWindow;
    }

    // ── Session tracking ────────────────────────────────────────────────────

    /// <summary>
    /// Starts tracking a newly opened session: creates its output buffer, registers the buffer
    /// as an output sink on the session's terminal (if any), and subscribes to state changes so
    /// the sink can be re-registered across a reconnect (see <see cref="OnTrackedSessionStateChanged"/>).
    /// </summary>
    private void OnSessionOpened(object? sender, SessionEventArgs e)
    {
        var session   = e.Session;
        var buffer    = new TerminalOutputBuffer();
        var fbVersion = new FramebufferVersionTracker();

        // Only bumps a counter — no pixel data touched here. INativeHostChannel has no equivalent
        // change-notification event (unimplemented by any real protocol today — both VNC and RDP
        // implement IFramebufferChannel directly), so there's deliberately no native-host branch here.
        EventHandler<FramebufferRegionUpdatedEventArgs>? fbHandler = null;
        if (session.Framebuffer is { } fb)
        {
            fbHandler = (_, _) => fbVersion.Bump();
            fb.RegionUpdated += fbHandler;
        }

        var entry = new SessionEntry(session, buffer, fbVersion) { FramebufferRegionHandler = fbHandler, IsSaved = e.IsSaved };
        lock (_lock) { _tracked[session.SessionId] = entry; }

        if (session.Terminal is { } terminal)
            terminal.RegisterOutputSink(data => buffer.Append(data));

        session.StateChanged += OnTrackedSessionStateChanged;

        _logger.LogDebug("MCP bridge: tracking session {Id}", session.SessionId);
    }

    /// <summary>Stops tracking a closed session: unsubscribes from state changes and drops its buffer.</summary>
    private void OnSessionClosed(object? sender, SessionEventArgs e)
    {
        e.Session.StateChanged -= OnTrackedSessionStateChanged;

        SessionEntry? entry;
        lock (_lock)
        {
            _tracked.Remove(e.Session.SessionId, out entry);
            _attached.Remove(e.Session.SessionId);
        }

        entry?.ShellClosed();

        if (entry?.FramebufferRegionHandler is not null && e.Session.Framebuffer is { } fb)
            fb.RegionUpdated -= entry.FramebufferRegionHandler;

        _logger.LogDebug("MCP bridge: dropped session {Id}", e.Session.SessionId);
    }

    // Auto-reconnect swaps in a new ITerminalChannel instance; re-subscribe the buffer
    // to it so recording doesn't silently go stale after the session recovers.
    /// <summary>
    /// Re-registers the session's output buffer as a sink on the session's (new) terminal channel
    /// when a session transitions Reconnecting → Connected. This is necessary because SSH
    /// auto-reconnect replaces <see cref="IProtocolSession.Terminal"/> with a brand-new
    /// <c>SshTerminalChannel</c> instance — the buffer's original sink registration was on the old,
    /// now-discarded channel, so without this it would silently stop receiving output after a
    /// successful reconnect even though the session itself recovers normally.
    /// </summary>
    private void OnTrackedSessionStateChanged(object? sender, SessionStateChangedEventArgs e)
    {
        // No equivalent framebuffer branch here: unlike SSH's terminal channel, neither VncSession nor
        // RdpFreerdpSession currently declares ProtocolCapabilities.Reconnect, and each assigns its
        // IFramebufferChannel exactly once in ConnectAsync — so this Reconnecting→Connected transition
        // never fires for a framebuffer-capable session today. If a future protocol change gives
        // RDP/VNC reconnect-with-channel-swap semantics, this will need a branch that re-subscribes
        // RegionUpdated on the new channel, mirroring the terminal case below.
        var reconnected = e.Previous == SessionState.Reconnecting && e.Current == SessionState.Connected;
        if (!reconnected && e.Current != SessionState.Reconnecting) return;
        if (sender is not IProtocolSession session) return;

        SessionEntry? entry;
        lock (_lock) { _tracked.TryGetValue(session.SessionId, out entry); }

        // The shell the running command was in went with the old connection.
        if (!reconnected)
        {
            entry?.ShellReplaced();
            return;
        }

        if (entry is null || session.Terminal is not { } terminal) return;

        terminal.RegisterOutputSink(data => entry.Buffer.Append(data));
    }

    private void OnCtrlCSentFromWindow(ITerminalChannel channel)
    {
        SessionEntry? entry;
        lock (_lock) { entry = _tracked.Values.FirstOrDefault(e => ReferenceEquals(e.Session.Terminal, channel)); }
        entry?.NoteCtrlC();
    }

    /// <summary>Looks up a tracked session by its string session ID, or throws if it's not (or no longer) tracked.</summary>
    private SessionEntry GetEntry(string sessionId)
    {
        var id = Guid.Parse(sessionId);
        lock (_lock)
        {
            return _tracked.TryGetValue(id, out var entry)
                ? entry
                : throw new KeyNotFoundException(
                    $"Session '{sessionId}' not found. Use session_list to get current session IDs.");
        }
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
        // UTF8Encoding(false) — no BOM. Encoding.UTF8 (the shared singleton) has a 3-byte preamble
        // that StreamWriter writes on its first Flush; over a named pipe with nothing reading yet,
        // that write blocks indefinitely (confirmed: the exact hang this bridge had — see docs/todos.md).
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

        var sessionId = TryGetSessionId(@params);
        return new PendingCall(id, method, @params, sessionId, TryGetProfileName(sessionId), RedactParamsForAudit(@params, method))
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
        lock (_lock) { _taskCalls.Add(running); }
        _ = running.ContinueWith(_ => { lock (_lock) { _taskCalls.Remove(running); } }, TaskScheduler.Default);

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

    /// <summary>The longest a call that may become a task will take, for a command as in <see cref="TerminalExecuteAsync"/>.</summary>
    private static TimeSpan TaskRunLimit(PendingCall call) =>
        call.Method is "connection_open" or "connection_create" ? OpenTaskRunLimit
        : call.Params.ValueKind == JsonValueKind.Object && call.Params.TryGetProperty("timeout_seconds", out var t)
        && t.ValueKind == JsonValueKind.Number && t.TryGetInt32(out var seconds)
            ? TimeSpan.FromSeconds(Math.Max(0, seconds))
            : DefaultTaskRunLimit;

    private async Task<CallOutcome> RunCallCoreAsync(PendingCall call, McpSessionQueue.Ticket? turn, McpTask? task, CancellationToken clientGone, CancellationToken ct, CancellationToken callCancelled)
    {
        var (_, method, @params, sessionId, profile, detail) = call;
        _clientGone.Value = clientGone;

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
                "session_list"       => SessionList(),
                "connection_list"    => await ConnectionListAsync(callCt).ConfigureAwait(false),
                "connection_open"    => await ConnectionOpenAsync(@params, task, callCt).ConfigureAwait(false),
                "connection_create"  => await ConnectionCreateAsync(@params, task, callCt).ConfigureAwait(false),
                "connection_close"   => await ConnectionCloseAsync(@params, ct).ConfigureAwait(false),
                "terminal_read"      => TerminalRead(@params),
                "terminal_execute"   => await TerminalExecuteAsync(@params, task, callCt).ConfigureAwait(false),
                "terminal_send_keys" => await TerminalSendKeysAsync(@params, callCt).ConfigureAwait(false),
                "task_get"           => TaskGet(@params),
                "task_cancel"        => TaskCancel(@params),
                "attach_start"       => await AttachStartAsync(@params, ct).ConfigureAwait(false),
                "attach_stop"        => AttachStop(@params),
                "attach_read"        => AttachRead(@params),
                "attach_send_input"  => await AttachSendInputAsync(@params, ct).ConfigureAwait(false),
                "attach_framebuffer_read"         => await AttachFramebufferReadAsync(@params, ct).ConfigureAwait(false),
                "attach_framebuffer_send_pointer" => await AttachFramebufferSendPointerAsync(@params, ct).ConfigureAwait(false),
                "attach_framebuffer_send_key"     => await AttachFramebufferSendKeyAsync(@params, ct).ConfigureAwait(false),
                "attach_framebuffer_resize"       => await AttachFramebufferResizeAsync(@params, ct).ConfigureAwait(false),
                "sftp_list"          => await SftpListAsync(@params, callCt).ConfigureAwait(false),
                "sftp_read"          => await SftpReadAsync(@params, callCt).ConfigureAwait(false),
                "sftp_write"         => await SftpWriteAsync(@params, callCt, ct).ConfigureAwait(false),
                "sftp_delete"        => await SftpDeleteAsync(@params, callCt, ct).ConfigureAwait(false),
                "sftp_rename"        => await SftpRenameAsync(@params, callCt, ct).ConfigureAwait(false),
                "framebuffer_screenshot" => await FramebufferScreenshotAsync(@params, callCt).ConfigureAwait(false),
                "framebuffer_click"      => await FramebufferClickAsync(@params, callCt, ct).ConfigureAwait(false),
                "framebuffer_type"       => await FramebufferTypeAsync(@params, callCt, ct).ConfigureAwait(false),
                "framebuffer_key"        => await FramebufferKeyAsync(@params, callCt, ct).ConfigureAwait(false),
                "framebuffer_resize"     => await FramebufferResizeAsync(@params, callCt, ct).ConfigureAwait(false),
                "webview_navigate"       => await WebNavigateAsync(@params, callCt).ConfigureAwait(false),
                "webview_get_url"        => WebGetUrl(@params),
                "webview_screenshot"     => await WebScreenshotAsync(@params, callCt).ConfigureAwait(false),
                "webview_invoke_script"  => await WebInvokeScriptAsync(@params, callCt).ConfigureAwait(false),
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
                _                   => CancelledBeforeCommand,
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
    /// Extracts the session ID param if present, for audit-log correlation and profile lookup. Accepts
    /// "id" as an alias for "session_id": some MCP proxy layers strip a literal "session_id" argument
    /// before it reaches the server, and "id" matches what session_list returns.
    /// </summary>
    private static string? TryGetSessionId(JsonElement @params)
    {
        if (@params.ValueKind != JsonValueKind.Object) return null;
        foreach (var name in SessionIdParamNames)
        {
            if (@params.TryGetProperty(name, out var s) && s.ValueKind == JsonValueKind.String)
                return s.GetString();
        }
        return null;
    }

    private static readonly string[] SessionIdParamNames = ["session_id", "id"];

    /// <summary>Reads the required session ID param ("session_id", or its alias "id"), with a clear error if neither is present.</summary>
    private static string GetSessionId(JsonElement @params) =>
        TryGetSessionId(@params)
        ?? throw new InvalidOperationException("Missing required parameter 'session_id' (alias: 'id').");

    /// <summary>Resolves a tracked session's profile name for the audit log, or null if the session id is missing/unknown (e.g. connection_open, which has no session yet at call time).</summary>
    private string? TryGetProfileName(string? sessionId)
    {
        if (sessionId is null || !Guid.TryParse(sessionId, out var id)) return null;
        lock (_lock) { return _tracked.TryGetValue(id, out var entry) ? entry.Session.Profile.Name : null; }
    }

    /// <summary>
    /// Renders <paramref name="params"/> as a flat <c>key=value</c> summary for the audit log, with
    /// bulk content-bearing fields ("content", "text" — i.e. sftp_write's payload) replaced by their
    /// length rather than logged verbatim. This is a narrow, deterministic redaction of specific
    /// known-bulk fields, not an attempt to pattern-match secrets inside arbitrary values (that
    /// approach was already judged unreliable for the session-recording feature — see docs/todos.md's
    /// Security section — and the same reasoning applies here). What <c>connection_create</c> refuses to take is
    /// left out too, because it could be a password.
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

    // ── Tool implementations ─────────────────────────────────────────────────

    private object SessionList()
    {
        IProtocolSession[] sessions;
        lock (_lock) { sessions = [.. _tracked.Values.Select(e => e.Session)]; }

        return new
        {
            sessions = sessions.Select(s => new
            {
                id       = s.SessionId.ToString(),
                name     = s.Profile.Name,
                protocol = s.Profile.ProtocolId,
                state    = s.State.ToString(),
                has_sftp = s.FileTransfer is not null,
            }).ToArray(),
        };
    }

    /// <summary>
    /// Lists all saved non-folder connections with folder inheritance resolved so inherited
    /// <c>host</c> values appear instead of <c>null</c> (issue #591), and with the folder they're in, because
    /// names needn't be unique (issue #836). Internal (not private) so
    /// <c>PolyTerm.App.Tests</c> can call it directly without going through the named pipe.
    /// </summary>
    internal async Task<object> ConnectionListAsync(CancellationToken ct)
    {
        var all  = await _profiles.GetAllAsync(ct).ConfigureAwait(false);
        var byId = all.ToDictionary(p => p.Id);
        return new
        {
            connections = all.Where(p => !p.IsFolder).Select(p =>
            {
                var resolved = ProfileInheritance.Resolve(p, byId);
                return new
                {
                    id       = resolved.Id.ToString(),
                    name     = resolved.Name,
                    protocol = resolved.ProtocolId,
                    host     = resolved.Host,
                    folder   = FolderPath(p, byId),
                };
            }).ToArray(),
        };
    }

    /// <summary>The folders a connection is in, outermost first ("Production / Web"), or null if it isn't in one.</summary>
    private static string? FolderPath(ConnectionProfile profile, IReadOnlyDictionary<Guid, ConnectionProfile> byId)
    {
        var folders = ProfileInheritance.GetAncestors(profile.ParentId, byId, profile.Id);
        return folders.Count == 0 ? null : string.Join(" / ", folders.Reverse().Select(f => f.Name));
    }

    /// <summary>Host and port as shown to people, or null for a connection without a host, such as a local shell.</summary>
    private static string? Address(ConnectionProfile resolved) =>
        string.IsNullOrWhiteSpace(resolved.Host) ? null
        : resolved.Port is { } port ? $"{resolved.Host}, port {port}"
        : resolved.Host;

    /// <summary>
    /// Resolves the target profile by exact <c>profile_id</c> if given, else by <c>name</c>
    /// (case-insensitive: exact matches win over substring ones, and either is only accepted if
    /// it's the only one), gate-checks opening it, and opens it via
    /// <see cref="ISessionManager.OpenAsync"/>. Newly opened sessions are picked up automatically by
    /// <see cref="OnSessionOpened"/> — the same handler used for GUI-opened ones — so no separate
    /// tracking step is needed here, and the session shows up as a real tab in the running app too.
    /// A failed connect gets no tab, so it's reported to the window through <see cref="McpConnectionReporter"/>
    /// as well as being returned to the client. If the call is cancelled as it connects, the session is closed again,
    /// because the client doesn't know of it. For a call that may be a task (<paramref name="task"/>, issue #826) that
    /// holds until the client has asked for the result. Internal (not private) so <c>PolyTerm.App.Tests</c> can call it directly.
    /// </summary>
    internal async Task<object> ConnectionOpenAsync(JsonElement @params, McpTask? task, CancellationToken ct)
    {
        var profile = await ResolveProfileForOpenAsync(@params, ct).ConfigureAwait(false);

        task?.Report("Waiting for approval in PolyTerm.");
        var detail   = await DescribeOpenAsync(profile, ct).ConfigureAwait(false);
        var approval = await GateCheckAsync(McpAction.ConnectionOpen, profile, detail, ct).ConfigureAwait(false);

        var session = await OpenAndReportAsync(profile, task, ct).ConfigureAwait(false);

        const string closedAgain = "Cancelled just as it connected, so the session was closed again.";
        if (ct.IsCancellationRequested
            || task?.TryCommitUntilCollected(closedAgain, () => _ = CloseUnwantedAsync(session)) == false)
        {
            await CloseUnwantedAsync(session).ConfigureAwait(false);
            throw new CallCancelledException(closedAgain);
        }

        return new
        {
            session_id = session.SessionId.ToString(),
            name       = session.Profile.Name,
            protocol   = session.Profile.ProtocolId,
            state      = session.State.ToString(),
            approval   = approval.ToResponse(),
        };
    }

    /// <summary>
    /// Shows the user the New Connection dialog filled in with the agent's suggestion (issue #196), and returns what they
    /// saved, which may differ from it. Opening it is a separate call, with its own approval.
    /// </summary>
    private async Task<object> ConnectionCreateAsync(JsonElement @params, McpTask? task, CancellationToken ct)
    {
        if (_protocols is null) throw new InvalidOperationException("connection_create isn't available.");
        var draft = NewConnectionDraft.Read(@params, await _profiles.GetAllAsync(ct).ConfigureAwait(false), _protocols);

        task?.Report("Waiting for the user to check and save the connection in PolyTerm.");
        using var waiting = CancellationTokenSource.CreateLinkedTokenSource(ct, _clientGone.Value);
        var (decision, saved) = await _gate.AskForConnectionAsync(draft, waiting.Token).ConfigureAwait(false);
        if (saved is null)
            throw new UnauthorizedAccessException(decision.Prompted
                ? "The user closed the New Connection dialog without saving. No connection was created."
                : $"Denied by MCP approval policy: {decision.DenialReason}. No connection was created.");

        var byId = (await _profiles.GetAllAsync(CancellationToken.None).ConfigureAwait(false)).ToDictionary(p => p.Id);
        var resolved = ProfileInheritance.Resolve(saved, byId);
        return new
        {
            profile_id = saved.Id.ToString(),
            name       = saved.Name,
            protocol   = saved.ProtocolId,
            host       = resolved.Host,
            port       = resolved.Port,
            username   = ProfileInheritance.TryGetNonEmptyUsername(saved.Settings, out var username) ? username : null,
            folder     = FolderPath(saved, byId),
            approval   = decision.ToResponse(),
        };
    }

    /// <summary>Opens a session for <paramref name="profile"/>, showing it in the window as in progress, and as an error if it fails.</summary>
    private async Task<IProtocolSession> OpenAndReportAsync(ConnectionProfile profile, McpTask? task, CancellationToken ct)
    {
        const string connectingMessage = "Connecting.";
        _freeRdpVersionCheck?.LogIfOldForMcp(profile.ProtocolId, profile.Name);
        using var connecting = _reporter?.Connecting(profile.Name);
        if (task is not null)
        {
            task.Report(connectingMessage);
            // The only question a connect from MCP asks. A login or an unlocked vault it does without, and fails.
            _connectPrompts?.Watch(asking => task.Report(asking
                ? "Waiting for the user: PolyTerm is asking them whether to trust the server's changed host key or certificate."
                : connectingMessage));
        }

        try
        {
            return await _sessions.OpenAsync(profile.Id, ct).ConfigureAwait(false);
        }
        // Not a failure to show when the bridge is stopping or the call was cancelled. A timeout inside the
        // connect also surfaces as a cancellation, with our token not cancelled, and that one is reported.
        catch (Exception ex) when (!(ex is OperationCanceledException && ct.IsCancellationRequested))
        {
            _reporter?.Failed(profile.Name, ex.Message);
            throw;
        }
    }

    /// <summary>Closes a session that opened for a call its client has cancelled. Never throws.</summary>
    private async Task CloseUnwantedAsync(IProtocolSession session)
    {
        string? error = null;
        try
        {
            await _sessions.CloseAsync(session.SessionId, CancellationToken.None).WaitAsync(StopTimeout).ConfigureAwait(false);
        }
        catch (Exception ex)
        {
            error = ex.Message;
            _logger.LogWarning(ex, "MCP bridge: couldn't close the session of a cancelled connection_open");
        }
        _audit.Log("connection_close", session.SessionId.ToString(), session.Profile.Name, "{to cancel connection_open}", success: error is null, error);
    }

    /// <summary>
    /// What the approval prompt says is about to happen. The prompt gives the connection's name, and this says
    /// where it goes, because another connection can have the same name (issue #836).
    /// </summary>
    private async Task<string> DescribeOpenAsync(ConnectionProfile profile, CancellationToken ct)
    {
        var detail = $"open a new {profile.ProtocolId} session";
        if (Address(profile) is { } address)
            detail += $" to {address}";
        if (profile.ParentId is not null)
        {
            var byId = (await _profiles.GetAllAsync(ct).ConfigureAwait(false)).ToDictionary(p => p.Id);
            if (FolderPath(profile, byId) is { } folder)
                detail += $"\nFolder: {folder}";
        }
        return detail;
    }

    /// <summary>Internal (not private) so <c>PolyTerm.App.Tests</c> can exercise the name-resolution logic directly without going through the named pipe.</summary>
    internal async Task<ConnectionProfile> ResolveProfileForOpenAsync(JsonElement @params, CancellationToken ct)
    {
        if (@params.TryGetProperty("profile_id", out var idEl) && idEl.ValueKind == JsonValueKind.String
            && Guid.TryParse(idEl.GetString(), out var id))
        {
            return await _profiles.ResolveAsync(id, ct).ConfigureAwait(false);
        }

        var name = @params.TryGetProperty("name", out var nameEl) ? nameEl.GetString() : null;
        if (string.IsNullOrWhiteSpace(name))
            throw new InvalidOperationException("connection_open requires either 'name' or 'profile_id'.");

        var all = await _profiles.GetAllAsync(ct).ConfigureAwait(false);
        var candidates = all.Where(p => !p.IsFolder).ToList();

        // Names needn't be unique, so there can be several exact matches too (issue #836).
        var matches = candidates.Where(p => string.Equals(p.Name, name, StringComparison.OrdinalIgnoreCase)).ToList();
        if (matches.Count == 0)
            matches = candidates.Where(p => p.Name.Contains(name, StringComparison.OrdinalIgnoreCase)).ToList();
        if (matches.Count == 1)
            return await _profiles.ResolveAsync(matches[0].Id, ct).ConfigureAwait(false);
        if (matches.Count > 1)
        {
            var byId = all.ToDictionary(p => p.Id);
            throw new InvalidOperationException(
                $"'{name}' matches multiple connections: " +
                string.Join("; ", matches.Select(p => Describe(p, byId))) +
                " — use profile_id to disambiguate.");
        }

        throw new InvalidOperationException($"No connection found matching '{name}'. Use connection_list to see what's available.");
    }

    /// <summary>One of several matches, with what tells it from the others: <c>"web" (ssh, 10.0.0.1, folder Production, profile_id ...)</c>.</summary>
    private static string Describe(ConnectionProfile profile, IReadOnlyDictionary<Guid, ConnectionProfile> byId)
    {
        var resolved = ProfileInheritance.Resolve(profile, byId);
        string?[] details =
        [
            resolved.ProtocolId,
            Address(resolved),
            FolderPath(profile, byId) is { } folder ? $"folder {folder}" : null,
            $"profile_id {profile.Id}",
        ];
        return $"\"{profile.Name}\" ({string.Join(", ", details.Where(d => !string.IsNullOrEmpty(d)))})";
    }

    private async Task<object> ConnectionCloseAsync(JsonElement @params, CancellationToken ct)
    {
        var sessionId = GetSessionId(@params);
        await _sessions.CloseAsync(Guid.Parse(sessionId), ct).ConfigureAwait(false);
        return new { ok = true };
    }

    /// <summary>
    /// Returns the last <c>lines</c> lines of the session's output, counting the current unfinished line
    /// (<see cref="TerminalOutputBuffer.PendingLine"/>) as the last one when it isn't blank - that's usually a
    /// prompt with no newline after it (a network device's <c>switch&gt;</c>, <c>Password: </c>, a pager's
    /// <c>--More--</c>), and leaving it out hid exactly what an agent needed to see (#229). Only <c>text</c> reaches
    /// MCP clients (PolyTerm.Mcp forwards nothing else), so the prompt is part of it rather than a separate field.
    /// </summary>
    private object TerminalRead(JsonElement @params)
    {
        var sessionId = GetSessionId(@params);
        var lines     = @params.TryGetProperty("lines", out var l) ? l.GetInt32() : 50;

        var buffer  = GetEntry(sessionId).Buffer;
        var pending = buffer.VisiblePendingLine;
        if (pending is null)
            return new { text = string.Join('\n', buffer.GetRecentLines(lines)) };

        var committed = lines > 1 ? buffer.GetRecentLines(lines - 1) : [];
        return new { text = string.Join('\n', lines > 0 ? committed.Append(pending) : committed) };
    }

    /// <summary>
    /// Sends a command and waits for it to finish, then returns everything written since it was sent, its exit
    /// code and the shell kind used. Completion comes from a marker appended to the command
    /// (<see cref="ShellSentinel"/>), with the session's shell identified by a one-off probe the first time. For
    /// an unrecognised shell, <c>shell: "none"</c>, or a command that starts or leaves a shell
    /// (<see cref="ShellSentinel.SwitchesShell"/>) it falls back to waiting for output to settle - polling
    /// every 150 ms until 500 ms pass with no new lines - with no exit code. Either way it gives up after
    /// <c>timeout_seconds</c>, returning what has arrived so far plus the current unfinished line (a prompt for
    /// input, say) with <c>timed_out: true</c>. A call that may become a task (<paramref name="task"/>) and gives no
    /// <c>timeout_seconds</c> is followed for <see cref="DefaultTaskRunLimit"/> instead of 30 seconds, and also ends
    /// when its shell does.
    /// </summary>
    private async Task<TerminalExecuteResult> TerminalExecuteAsync(JsonElement @params, McpTask? task, CancellationToken ct)
    {
        var sessionId = GetSessionId(@params);
        var command   = @params.GetProperty("command").GetString()!;
        var timeout   = @params.TryGetProperty("timeout_seconds", out var t) ? t.GetInt32()
                      : task is null ? 30 : (int)DefaultTaskRunLimit.TotalSeconds;
        var shellArg  = @params.TryGetProperty("shell", out var sh) ? sh.GetString() : null;

        var entry = GetEntry(sessionId);
        if (entry.Session.Terminal is null)
            throw new InvalidOperationException("Session has no terminal.");

        task?.Report("Waiting for approval in PolyTerm.");
        var approval = await GateCheckAsync(McpAction.TerminalExecute, entry, command, ct).ConfigureAwait(false);
        task?.Report("Preparing the session's shell.");

        var deadline = DateTime.UtcNow.AddSeconds(timeout);
        var switches = ShellSentinel.SwitchesShell(command);
        var shell    = switches ? ShellKind.Unknown
                     : ParseShellArg(shellArg) ?? entry.Shell ?? await ProbeShellAsync(entry, ct).ConfigureAwait(false);
        var token    = ShellSentinel.NewToken();
        var wrapped  = ShellSentinel.Wrap(command, shell, token);

        var startLine = entry.Buffer.TotalLinesWritten;
        var shellLost = entry.ShellLost;

        if (task is not null && shellLost.IsCompleted)
            throw new InvalidOperationException("The session closed before the command was sent.");

        // From here a cancelled task has to stop a command, not just drop a call.
        if (task is not null && !task.TryCommit())
            throw new CallCancelledException(CancelledBeforeCommand);
        await SendLineAsync(entry, wrapped.Text, ct).ConfigureAwait(false);
        task?.Report("Running.");
        task?.MarkUnderWay();

        if (switches)
            entry.Shell = null;

        // With no marker, output going quiet is the only sign that the command has finished.
        var isDone = shell == ShellKind.Unknown ? QuietFor(entry, TimeSpan.FromMilliseconds(500)) : MarkerArrived(entry, startLine, token);
        FollowEnd end;
        try
        {
            end = await FollowCommandAsync(entry, command, isDone, deadline, shellLost, task, ct).ConfigureAwait(false);
        }
        catch (OperationCanceledException)
        {
            // The command may have entered a different shell or REPL (e.g. python3 -q); probe again next time
            // just as when it times out below (issue #423).
            entry.Shell = null;
            throw;
        }

        if (end == FollowEnd.Done && shell != ShellKind.Unknown)
        {
            var lines = entry.Buffer.GetLinesSince(startLine);
            if (ShellSentinel.TryFindMarker(lines, token, out var exitCode, out var markerLine, out var before))
            {
                return Result(ShellSentinel.CleanOutput(lines, markerLine, before, wrapped.Suffix, token)) with { ExitCode = exitCode };
            }
        }

        // Still running, waiting for input, or the marker was rejected by a shell other than the one probed -
        // probe again next time rather than trusting the cached kind.
        if (shell != ShellKind.Unknown)
            entry.Shell = null;

        // The prompt left after the command shows that it finished, or that it's waiting for input instead (#233).
        var sofar = entry.Buffer.GetLinesSince(startLine).Select(l => ShellSentinel.StripSuffix(l, wrapped.Suffix, token)).ToList();
        if (entry.Buffer.VisiblePendingLine is { } pending)
            sofar.Add(pending);
        return Result(sofar) with
        {
            TimedOut    = end == FollowEnd.TimedOut,
            Interrupted = end switch
            {
                FollowEnd.ShellLost => await shellLost.ConfigureAwait(false),
                FollowEnd.CtrlC     => "ctrl_c",
                _                   => null,
            },
        };

        TerminalExecuteResult Result(IEnumerable<string> output) =>
            new() { Text = string.Join('\n', output), Shell = ShellName(shell), Approval = approval.ToResponse() };
    }

    private enum FollowEnd { Done, TimedOut, ShellLost, CtrlC }

    private const string CancelledBeforeCommand = "Cancelled before the command was sent to the terminal.";

    /// <summary>
    /// The client cancelled the call, and whatever that takes has been done, such as sending Ctrl+C. The message says
    /// what, for the client.
    /// </summary>
    private sealed class CallCancelledException(string message) : OperationCanceledException(message);

    /// <summary>
    /// Waits until <paramref name="isDone"/> or the deadline. For a task it also ends when the session's shell goes
    /// away, and carries out <c>task_cancel</c>: Ctrl+C, if that is approved, and then
    /// <see cref="CallCancelledException"/>. The call still has its turn on the session then, so the Ctrl+C can't
    /// reach a later call's command. A Ctrl+C sent beside the task ends it too, once the output has stopped: a shell
    /// drops the rest of the line then, and the marker with it, so there would be nothing left to wait for.
    /// </summary>
    private async Task<FollowEnd> FollowCommandAsync(SessionEntry entry, string command, Func<bool> isDone, DateTime deadline, Task<string> shellLost, McpTask? task, CancellationToken ct)
    {
        using var ended = CancellationTokenSource.CreateLinkedTokenSource(ct);
        Task<ApprovalDecision>? asking = null;
        var ctrlCs = entry.CtrlCs;
        Func<bool>? quietAfterCtrlC = null;
        try
        {
            while (DateTime.UtcNow < deadline)
            {
                await Task.Delay(100, ct).ConfigureAwait(false);

                // Read before the checks, so that none of them is older than the approval when Ctrl+C is sent.
                var answered = asking is { IsCompleted: true };
                if (isDone()) return FollowEnd.Done;
                if (task is null) continue;
                if (shellLost.IsCompleted) return FollowEnd.ShellLost;

                if (entry.CtrlCs != ctrlCs)
                {
                    ctrlCs = entry.CtrlCs;
                    quietAfterCtrlC = QuietFor(entry, TimeSpan.FromSeconds(1));
                }
                if (quietAfterCtrlC?.Invoke() == true) return FollowEnd.CtrlC;

                if (!task.CancelRequested) continue;

                if (asking is null)
                {
                    task.Report("Waiting for approval in PolyTerm to send Ctrl+C.");
                    asking = GateCheckAsync(McpAction.TerminalSendKeys, entry, $"Ctrl+C, to stop: {command}", ended.Token);
                }
                else if (answered)
                {
                    try
                    {
                        await asking.ConfigureAwait(false);
                        await entry.Session.Terminal!.SendInputAsync(new byte[] { 0x03 }, ct).ConfigureAwait(false);
                        AuditCtrlC(null);
                    }
                    catch (Exception ex) when (!ct.IsCancellationRequested)
                    {
                        AuditCtrlC(ex.Message);
                        task.CancelRefused($"Still running. It couldn't be cancelled: {ex.Message}");
                        asking = null;
                        continue;
                    }

                    // Whether a command heeds Ctrl+C can't be seen, only that its output has stopped.
                    task.Report("Ctrl+C was sent.");
                    var quiet = QuietFor(entry, TimeSpan.FromMilliseconds(500));
                    var until = DateTime.UtcNow + StopTimeout;
                    while (DateTime.UtcNow < until && !isDone() && !quiet() && !shellLost.IsCompleted)
                        await Task.Delay(100, ct).ConfigureAwait(false);
                    throw new CallCancelledException("Cancelled: Ctrl+C was sent to the terminal. Use terminal_read to see what the command had written.");
                }
            }
            return FollowEnd.TimedOut;
        }
        finally
        {
            // Closes a prompt that's still open. Its answer doesn't matter any more.
            await ended.CancelAsync().ConfigureAwait(false);
            _ = asking?.ContinueWith(t => _ = t.Exception, TaskScheduler.Default);
        }

        void AuditCtrlC(string? error) =>
            _audit.Log("terminal_send_keys", entry.Session.SessionId.ToString(), entry.Session.Profile.Name,
                "{keys=\\x03, to cancel a task}", success: error is null, error);
    }

    /// <summary>
    /// A check for the command's marker that only searches lines it hasn't searched before, as a task's command can
    /// write a lot for a long time.
    /// </summary>
    private static Func<bool> MarkerArrived(SessionEntry entry, long startLine, string token)
    {
        var searched = startLine;
        return () =>
        {
            var written = entry.Buffer.TotalLinesWritten; // before the lines, so none are missed between the two
            if (written == searched) return false;
            if (ShellSentinel.TryFindMarker(entry.Buffer.GetLinesSince(searched), token, out _, out _, out _)) return true;
            searched = written;
            return false;
        };
    }

    /// <summary>
    /// Identifies the session's shell with <see cref="ShellSentinel.ProbeCommand"/> and caches it on the entry.
    /// <see cref="ShellKind.Unknown"/> if nothing recognisable comes back within 3 seconds.
    /// </summary>
    private static async Task<ShellKind> ProbeShellAsync(SessionEntry entry, CancellationToken ct)
    {
        var token     = ShellSentinel.NewToken();
        var startLine = entry.Buffer.TotalLinesWritten;
        await SendLineAsync(entry, ShellSentinel.ProbeCommand(token), ct).ConfigureAwait(false);

        var deadline = DateTime.UtcNow.AddSeconds(3);
        ShellKind? kind = null;
        while (kind is null && DateTime.UtcNow < deadline)
        {
            await Task.Delay(50, ct).ConfigureAwait(false);
            kind = ShellSentinel.ParseProbe(entry.Buffer.GetLinesSince(startLine), token);
        }

        // Let the next prompt arrive before the command is sent, so it doesn't land mid-redraw.
        if (kind is not null)
        {
            var isQuiet = QuietFor(entry, TimeSpan.FromMilliseconds(150));
            var until   = DateTime.UtcNow.AddSeconds(1);
            while (!isQuiet() && DateTime.UtcNow < until)
                await Task.Delay(50, ct).ConfigureAwait(false);
        }

        entry.Shell = kind ?? ShellKind.Unknown;
        return entry.Shell.Value;
    }

    // "\r", not "\n" - it's what the Enter key sends (TerminalSurface's own key encoding). Unix ptys
    // translate it to a newline (ICRNL) so nothing changes there, but a Windows ConPTY treats "\n"
    // as Ctrl+J: the command text was typed at the prompt and never run.
    private static ValueTask SendLineAsync(SessionEntry entry, string line, CancellationToken ct) =>
        entry.Session.Terminal!.SendInputAsync(Encoding.UTF8.GetBytes(line + "\r"), ct);

    /// <summary>
    /// A check for whether no output has arrived for <paramref name="quiet"/>, counted from no earlier than now (so
    /// output from before a command was sent can't make it look finished already).
    /// </summary>
    private static Func<bool> QuietFor(SessionEntry entry, TimeSpan quiet)
    {
        var since = DateTimeOffset.UtcNow;
        return () => DateTimeOffset.UtcNow - (entry.Buffer.LastOutputAt > since ? entry.Buffer.LastOutputAt : since) >= quiet;
    }

    private static ShellKind? ParseShellArg(string? value) => value?.ToLowerInvariant() switch
    {
        null or "" or "auto"         => null,
        "none"                       => ShellKind.Unknown,
        "posix" or "bash" or "zsh" or "sh" => ShellKind.Posix,
        "fish"                       => ShellKind.Fish,
        "powershell" or "pwsh"       => ShellKind.PowerShell,
        "cmd"                        => ShellKind.Cmd,
        _ => throw new ArgumentException($"Unknown shell '{value}'. Use auto, posix, fish, powershell, cmd or none."),
    };

    private static string ShellName(ShellKind kind) => kind.ToString().ToLowerInvariant();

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
    /// after that <see cref="FollowCommandAsync"/> sends Ctrl+C. A finished task stays as it is, except for a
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

    private async Task<object> TerminalSendKeysAsync(JsonElement @params, CancellationToken ct)
    {
        var sessionId = GetSessionId(@params);
        var keys      = @params.GetProperty("keys").GetString()!;

        var entry = GetEntry(sessionId);
        if (entry.Session.Terminal is null)
            throw new InvalidOperationException("Session has no terminal.");

        var approval = await GateCheckAsync(McpAction.TerminalSendKeys, entry, EscapeForDisplay(keys), ct).ConfigureAwait(false);

        await entry.Session.Terminal
            .SendInputAsync(Encoding.UTF8.GetBytes(keys), ct)
            .ConfigureAwait(false);
        entry.NoteKeys(keys);

        return new { ok = true, approval = approval.ToResponse() };
    }

    // ── Attach (issue #77/#93/#114/#115/#116 — PolyTerm.Cli's `polyterm attach`) ────────────────────
    // A human directly driving their own already-open session over the pipe, not an AI agent acting
    // through it — the same trust level as typing/clicking into the session's tab in the desktop app
    // itself (never gated), so unlike TerminalSendKeysAsync/FramebufferClickAsync above,
    // AttachSendInputAsync/the attach_framebuffer_* methods do not call GateCheckAsync. session_list
    // (already existing) doubles as the attach-candidate list for both terminal and framebuffer
    // sessions: sessions stay tracked here from SessionOpened to SessionClosed regardless of whether
    // MainViewModel still has a tab open for them, so a detached-but-live session already shows up
    // there with no changes. attach_start/attach_stop are shared across both capabilities (one
    // exclusivity concept per session — a session is Terminal- or Framebuffer-capable, never both);
    // attach_read/attach_send_input are terminal-specific, attach_framebuffer_read/send_pointer/
    // send_key/resize are the framebuffer-specific counterparts added for #115.

    /// <summary>
    /// Claims exclusive attach on a session — a second <c>attach_start</c> for the same session fails
    /// until the first caller releases it via <see cref="AttachStop"/> or its session closes. Recommended-
    /// exclusive per #114/#116: attach is a live single-reader/writer takeover, not a read-only
    /// observation like <c>terminal_read</c> — simultaneous writers would race on stdin/input. One
    /// exclusivity concept regardless of capability (issue #115): a session is Terminal-capable or
    /// Framebuffer-capable, never both, so the response shape below simply branches on which. Terminal
    /// sessions get the last <c>backlog</c> lines plus the buffer's current line count (unchanged from
    /// #114/#116), so the caller can render context immediately and then poll <see cref="AttachRead"/>
    /// for only what arrives afterward; framebuffer sessions get an initial frame via the same encode
    /// path <see cref="AttachFramebufferReadAsync"/> polls afterward.
    /// </summary>
    private async Task<object> AttachStartAsync(JsonElement @params, CancellationToken ct)
    {
        var sessionId = GetSessionId(@params);
        var id    = Guid.Parse(sessionId);
        var entry = GetEntry(sessionId);

        lock (_lock)
        {
            if (!_attached.Add(id))
                throw new InvalidOperationException($"Session '{sessionId}' is already attached from another client.");
        }

        try
        {
            if (entry.Session.Terminal is not null)
            {
                var backlog = @params.TryGetProperty("backlog", out var b) ? b.GetInt32() : 100;
                return new
                {
                    kind        = "terminal",
                    text        = string.Join('\n', entry.Buffer.GetRecentLines(backlog)),
                    total_lines = entry.Buffer.TotalLinesWritten,
                };
            }

            if (entry.Session.Framebuffer is not null || entry.Session.NativeHost is not null)
                return await EncodeFramebufferOrThrowAsync(entry, ct).ConfigureAwait(false);

            throw new InvalidOperationException("Session has neither a terminal nor a graphical desktop to attach to.");
        }
        catch
        {
            // Roll back the claim above — otherwise a session with no attachable capability would be
            // permanently unattachable after one failed attach_start call.
            lock (_lock) { _attached.Remove(id); }
            throw;
        }
    }

    /// <summary>Releases the exclusive attach claimed by <see cref="AttachStart"/>. A no-op (not an error) if the session was never attached, so a best-effort cleanup call can't itself fail.</summary>
    private object AttachStop(JsonElement @params)
    {
        var id = Guid.Parse(GetSessionId(@params));
        lock (_lock) { _attached.Remove(id); }
        return new { ok = true };
    }

    /// <summary>
    /// Returns only the lines committed since <c>since</c> (a <c>total_lines</c> cursor from a prior
    /// <see cref="AttachStart"/>/<see cref="AttachRead"/> response) — the incremental-tail counterpart
    /// to <see cref="TerminalRead"/>'s fixed "last N lines" window, needed so an attach loop can poll
    /// without re-printing lines it already showed.
    /// </summary>
    private object AttachRead(JsonElement @params)
    {
        var sessionId = GetSessionId(@params);
        var since     = @params.GetProperty("since").GetInt64();

        var buffer = GetEntry(sessionId).Buffer;
        return new
        {
            text        = string.Join('\n', buffer.GetLinesSince(since)),
            total_lines = buffer.TotalLinesWritten,
        };
    }

    /// <summary>Sends raw input to an attached session's terminal — see this section's header comment for why this bypasses <see cref="GateCheckAsync"/>, unlike <see cref="TerminalSendKeysAsync"/>.</summary>
    private async Task<object> AttachSendInputAsync(JsonElement @params, CancellationToken ct)
    {
        var sessionId = GetSessionId(@params);
        var data      = @params.GetProperty("data").GetString()!;

        var entry = GetEntry(sessionId);
        if (entry.Session.Terminal is null)
            throw new InvalidOperationException("Session has no terminal.");

        await entry.Session.Terminal.SendInputAsync(Encoding.UTF8.GetBytes(data), ct).ConfigureAwait(false);
        entry.NoteKeys(data);
        return new { ok = true };
    }

    private async Task<object> SftpListAsync(JsonElement @params, CancellationToken ct)
    {
        var sessionId = GetSessionId(@params);
        var path      = @params.TryGetProperty("path", out var p) ? p.GetString()! : "/";

        var entry = GetEntry(sessionId);
        if (entry.Session.FileTransfer is null)
            throw new InvalidOperationException("Session has no SFTP channel.");

        var entries = await entry.Session.FileTransfer.ListAsync(path, ct).ConfigureAwait(false);
        return new
        {
            path,
            entries = entries.Select(e => new
            {
                name     = e.Name,
                path     = e.FullPath,
                is_dir   = e.IsDirectory,
                size     = e.Size,
                modified = e.LastModified.ToString("o", System.Globalization.CultureInfo.InvariantCulture),
            }).ToArray(),
        };
    }

    private async Task<object> SftpReadAsync(JsonElement @params, CancellationToken ct)
    {
        var sessionId = GetSessionId(@params);
        var path      = @params.GetProperty("path").GetString()!;

        var entry = GetEntry(sessionId);
        if (entry.Session.FileTransfer is null)
            throw new InvalidOperationException("Session has no SFTP channel.");

        using var ms = new MemoryStream();
        await entry.Session.FileTransfer.DownloadAsync(path, ms, null, ct).ConfigureAwait(false);

        if (ms.Length > 200_000)
            throw new InvalidOperationException(
                $"File is {ms.Length:N0} bytes — too large for sftp_read (max 200 KB). Download it instead.");

        string text;
        try   { text = new UTF8Encoding(false, throwOnInvalidBytes: true).GetString(ms.ToArray()); }
        catch { throw new InvalidOperationException($"'{path}' contains non-UTF-8 bytes — it is likely a binary file."); }

        return new { path, text, size = ms.Length };
    }

    private async Task<object> SftpWriteAsync(JsonElement @params, CancellationToken callCt, CancellationToken shutdownCt)
    {
        var sessionId = GetSessionId(@params);
        var path      = @params.GetProperty("path").GetString()!;
        var content   = @params.GetProperty("content").GetString()!;

        var entry = GetEntry(sessionId);
        if (entry.Session.FileTransfer is null)
            throw new InvalidOperationException("Session has no SFTP channel.");

        var approval = await GateCheckAsync(McpAction.SftpWrite, entry, $"write {path}", callCt).ConfigureAwait(false);
        callCt.ThrowIfCancellationRequested();

        // Once the upload starts, let it finish rather than risking a partial remote file (issue #423).
        var bytes = new UTF8Encoding(false).GetBytes(content);
        using var ms = new MemoryStream(bytes);
        await entry.Session.FileTransfer.UploadAsync(ms, path, null, shutdownCt).ConfigureAwait(false);

        return new { path, bytes_written = bytes.Length, approval = approval.ToResponse() };
    }

    private async Task<object> SftpDeleteAsync(JsonElement @params, CancellationToken callCt, CancellationToken shutdownCt)
    {
        var sessionId = GetSessionId(@params);
        var path      = @params.GetProperty("path").GetString()!;

        var entry = GetEntry(sessionId);
        if (entry.Session.FileTransfer is null)
            throw new InvalidOperationException("Session has no SFTP channel.");

        var approval = await GateCheckAsync(McpAction.SftpDelete, entry, $"delete {path}", callCt).ConfigureAwait(false);
        callCt.ThrowIfCancellationRequested();

        await entry.Session.FileTransfer.DeleteAsync(path, shutdownCt).ConfigureAwait(false);

        return new { ok = true, path, approval = approval.ToResponse() };
    }

    private async Task<object> SftpRenameAsync(JsonElement @params, CancellationToken callCt, CancellationToken shutdownCt)
    {
        var sessionId   = GetSessionId(@params);
        var source      = @params.GetProperty("source").GetString()!;
        var destination = @params.GetProperty("destination").GetString()!;

        var entry = GetEntry(sessionId);
        if (entry.Session.FileTransfer is null)
            throw new InvalidOperationException("Session has no SFTP channel.");

        var approval = await GateCheckAsync(McpAction.SftpRename, entry, $"rename {source} -> {destination}", callCt).ConfigureAwait(false);
        callCt.ThrowIfCancellationRequested();

        await entry.Session.FileTransfer.RenameAsync(source, destination, shutdownCt).ConfigureAwait(false);

        return new { ok = true, source, destination, approval = approval.ToResponse() };
    }

    // ── FramebufferTools (RDP/VNC via MCP — spec §4.7's Tools/FramebufferTools.cs) ──────────────────
    // Capability-scoped, not protocol-scoped (design rule 2): every method below checks
    // Session.Framebuffer (VNC) then Session.NativeHost (RDP) and works the same way regardless of
    // which one a session actually has — a new graphical-desktop protocol gets these for free the
    // same way TerminalTools already works for any Terminal-capable session.

    /// <summary>
    /// One-shot MCP tool: captures and returns a framebuffer session's current frame right now. Delegates
    /// to <see cref="EncodeFramebufferOrThrowAsync"/> (shared with the attach polling path below, issue
    /// #115) — the response now also carries <c>kind</c>/<c>format</c>/<c>version</c> fields that only
    /// the attach callers use, harmless additions alongside the original <c>image_base64</c>/<c>width</c>/
    /// <c>height</c> this tool has always returned.
    /// </summary>
    private async Task<object> FramebufferScreenshotAsync(JsonElement @params, CancellationToken ct)
    {
        var sessionId = GetSessionId(@params);
        return await EncodeFramebufferOrThrowAsync(GetEntry(sessionId), ct).ConfigureAwait(false);
    }

    /// <summary>
    /// Captures and PNG-encodes a framebuffer session's current frame — shared by the one-shot MCP
    /// <c>framebuffer_screenshot</c> tool and the polling <c>attach_start</c>/<c>attach_framebuffer_read</c>
    /// pair (issue #115), so this encode path (reusing <see cref="IFramebufferChannel.CaptureSnapshot"/> +
    /// <see cref="EncodePngBase64Async"/>) exists in exactly one place. Tags the result <c>kind:
    /// "framebuffer"</c> and includes the session's current <see cref="FramebufferVersionTracker"/> value,
    /// both only meaningful to the attach callers.
    /// </summary>
    private static async Task<object> EncodeFramebufferOrThrowAsync(SessionEntry entry, CancellationToken ct)
    {
        if (entry.Session.Framebuffer is { } vnc)
        {
            var pixels = vnc.CaptureSnapshot()
                ?? throw new InvalidOperationException("No framebuffer data received from the server yet.");
            var bgra = vnc.Format switch
            {
                FramebufferFormat.Rgba32 => false,
                FramebufferFormat.Bgra32 => true,
                _ => throw new InvalidOperationException($"Screenshot not supported for framebuffer format {vnc.Format}."),
            };
            var base64 = await EncodePngBase64Async(pixels, vnc.Width, vnc.Height, bgra).ConfigureAwait(false);
            return new { kind = "framebuffer", image_base64 = base64, width = vnc.Width, height = vnc.Height, format = vnc.Format.ToString(), version = entry.FramebufferVersion.Value };
        }

        if (entry.Session.NativeHost is { } native)
        {
            var snapshot = native.CaptureSnapshot()
                ?? throw new InvalidOperationException("Native window isn't ready yet, or capture failed.");
            var base64 = await EncodePngBase64Async(snapshot.Data, snapshot.Width, snapshot.Height, bgra: true).ConfigureAwait(false);
            // Always 0: nothing bumps FramebufferVersion for a NativeHost-only session (no
            // RegionUpdated-equivalent event exists on that interface) — unimplemented by any real
            // protocol today, so attach_framebuffer_read would report changed:true on every poll
            // against a hypothetical future native-host session. Not a bug, just not yet meaningful.
            return new { kind = "framebuffer", image_base64 = base64, width = snapshot.Width, height = snapshot.Height, format = "Bgra32", version = entry.FramebufferVersion.Value };
        }

        throw new InvalidOperationException("Session has no graphical desktop (framebuffer or native host).");
    }

    /// <summary>
    /// Returns only-on-change framebuffer polling for <c>polyterm attach</c>-style clients (issue #115):
    /// <c>{ changed: false, version }</c> with no encode cost at all when nothing changed since the
    /// caller's <c>since_version</c> cursor, otherwise a fresh frame via <see cref="EncodeFramebufferOrThrowAsync"/>.
    /// <c>since_version &lt;= 0</c> always encodes (treated as "I have nothing yet", mirroring
    /// <c>attach_start</c> having just handed out a real version to a genuine first-time caller).
    /// </summary>
    private async Task<object> AttachFramebufferReadAsync(JsonElement @params, CancellationToken ct)
    {
        var sessionId    = GetSessionId(@params);
        var sinceVersion = @params.TryGetProperty("since_version", out var s) ? s.GetInt64() : 0;

        var entry          = GetEntry(sessionId);
        var currentVersion = entry.FramebufferVersion.Value;

        if (sinceVersion > 0 && sinceVersion >= currentVersion)
            return new { changed = false, version = currentVersion };

        return await EncodeFramebufferOrThrowAsync(entry, ct).ConfigureAwait(false);
    }

    /// <summary>
    /// Sends one raw pointer event to an attached framebuffer session — see the "Attach" section header
    /// comment above for why this bypasses <see cref="GateCheckAsync"/>, unlike the gated
    /// <see cref="FramebufferClickAsync"/>. Deliberately does NOT send an implicit press+release pair
    /// like the gated click tool does: a human dragging or holding a button needs the two edges
    /// independently timed by their own input loop, not collapsed into one call.
    /// </summary>
    private async Task<object> AttachFramebufferSendPointerAsync(JsonElement @params, CancellationToken ct)
    {
        var sessionId = GetSessionId(@params);
        var x      = @params.GetProperty("x").GetInt32();
        var y      = @params.GetProperty("y").GetInt32();
        var button = @params.TryGetProperty("button", out var b) ? b.GetString() ?? "left" : "left";
        var kind   = @params.GetProperty("kind").GetString()!; // "press" | "release" | "move"

        var entry = GetEntry(sessionId);
        var pointerButton = button.ToLowerInvariant() switch
        {
            "left"   => PointerButton.Left,
            "right"  => PointerButton.Right,
            "middle" => PointerButton.Middle,
            "none"   => PointerButton.None,
            _ => throw new InvalidOperationException($"Unknown button '{button}' — expected left, right, middle, or none."),
        };
        var eventKind = kind.ToLowerInvariant() switch
        {
            "press"   => PointerEventKind.Press,
            "release" => PointerEventKind.Release,
            "move"    => PointerEventKind.Move,
            _ => throw new InvalidOperationException($"Unknown pointer event kind '{kind}' — expected press, release, or move."),
        };

        await SendPointerToSessionAsync(entry, x, y, pointerButton, eventKind, ct).ConfigureAwait(false);
        return new { ok = true };
    }

    /// <summary>Sends one raw key event to an attached framebuffer session — same bypass-the-gate rationale as <see cref="AttachFramebufferSendPointerAsync"/>, one event per call rather than the gated <see cref="FramebufferKeyAsync"/>'s implicit press+release pair.</summary>
    private async Task<object> AttachFramebufferSendKeyAsync(JsonElement @params, CancellationToken ct)
    {
        var sessionId = GetSessionId(@params);
        var keySymbol = @params.GetProperty("keysym").GetString()!;
        var kind      = @params.GetProperty("kind").GetString()!; // "press" | "release"

        var entry = GetEntry(sessionId);
        var eventKind = kind.ToLowerInvariant() switch
        {
            "press"   => KeyEventKind.Press,
            "release" => KeyEventKind.Release,
            _ => throw new InvalidOperationException($"Unknown key event kind '{kind}' — expected press or release."),
        };

        await SendKeyToSessionAsync(entry, keySymbol, eventKind, ct).ConfigureAwait(false);
        return new { ok = true };
    }

    /// <summary>Resizes an attached framebuffer session's remote desktop — same bypass-the-gate rationale as the other attach_framebuffer_* methods; identical dispatch to the gated <see cref="FramebufferResizeAsync"/> via the shared <see cref="ResizeSessionAsync"/> helper.</summary>
    private async Task<object> AttachFramebufferResizeAsync(JsonElement @params, CancellationToken ct)
    {
        var sessionId = GetSessionId(@params);
        var width     = @params.GetProperty("width").GetInt32();
        var height    = @params.GetProperty("height").GetInt32();

        await ResizeSessionAsync(GetEntry(sessionId), width, height, ct).ConfigureAwait(false);
        return new { ok = true, sent = true, width, height };
    }

    private async Task<object> FramebufferClickAsync(JsonElement @params, CancellationToken callCt, CancellationToken shutdownCt)
    {
        var sessionId = GetSessionId(@params);
        var x      = @params.GetProperty("x").GetInt32();
        var y      = @params.GetProperty("y").GetInt32();
        var button = @params.TryGetProperty("button", out var b) ? b.GetString() ?? "left" : "left";

        var entry = GetEntry(sessionId);
        var approval = await GateCheckAsync(McpAction.FramebufferClick, entry, $"click ({button}) at ({x}, {y})", callCt).ConfigureAwait(false);
        callCt.ThrowIfCancellationRequested();

        var pointerButton = button.ToLowerInvariant() switch
        {
            "left"   => PointerButton.Left,
            "right"  => PointerButton.Right,
            "middle" => PointerButton.Middle,
            _ => throw new InvalidOperationException($"Unknown button '{button}' — expected left, right, or middle."),
        };

        // Keep Press+Release paired under shutdownCt so cancellation never leaves a button held down.
        await SendPointerToSessionAsync(entry, x, y, pointerButton, PointerEventKind.Press, shutdownCt).ConfigureAwait(false);
        await SendPointerToSessionAsync(entry, x, y, pointerButton, PointerEventKind.Release, shutdownCt).ConfigureAwait(false);

        return new { ok = true, approval = approval.ToResponse() };
    }

    private async Task<object> FramebufferTypeAsync(JsonElement @params, CancellationToken callCt, CancellationToken shutdownCt)
    {
        var sessionId = GetSessionId(@params);
        var text      = @params.GetProperty("text").GetString()!;

        var entry = GetEntry(sessionId);
        var approval = await GateCheckAsync(McpAction.FramebufferType, entry, $"type {text.Length} character(s)", callCt).ConfigureAwait(false);

        foreach (var c in text)
        {
            callCt.ThrowIfCancellationRequested();

            if (entry.Session.Framebuffer is { } vnc)
            {
                // Latin-1 range maps directly to the character's code point; beyond that the X11
                // Unicode keysym convention is 0x01000000 + code point (X11 keysymdef.h spec) — same
                // conversion PolyTerm.App.Surfaces/Framebuffer/FramebufferSurface.cs uses for real
                // keyboard input, so an agent's typed text behaves identically to a human typing it.
                var symbol = ((int)(c <= 0xFF ? c : 0x01000000 + c)).ToString(CultureInfo.InvariantCulture);
                await vnc.SendKeyAsync(new KeyEvent { KeySymbol = symbol, Kind = KeyEventKind.Press }, shutdownCt).ConfigureAwait(false);
                await vnc.SendKeyAsync(new KeyEvent { KeySymbol = symbol, Kind = KeyEventKind.Release }, shutdownCt).ConfigureAwait(false);
            }
            else if (entry.Session.NativeHost is { } native)
            {
                // RdpNativeHostChannel treats a length-1 KeySymbol as a literal Unicode character
                // (WM_CHAR) — no separate release event needed for that path.
                await native.SendKeyAsync(new KeyEvent { KeySymbol = c.ToString(), Kind = KeyEventKind.Press }, shutdownCt).ConfigureAwait(false);
            }
            else
            {
                throw new InvalidOperationException("Session has no graphical desktop (framebuffer or native host).");
            }
        }

        return new { ok = true, chars_sent = text.Length, approval = approval.ToResponse() };
    }

    private async Task<object> FramebufferKeyAsync(JsonElement @params, CancellationToken callCt, CancellationToken shutdownCt)
    {
        var sessionId = GetSessionId(@params);
        var key       = @params.GetProperty("key").GetString()!;

        var entry = GetEntry(sessionId);
        var approval = await GateCheckAsync(McpAction.FramebufferKey, entry, $"press {key}", callCt).ConfigureAwait(false);
        callCt.ThrowIfCancellationRequested();

        // Keep Press+Release paired under shutdownCt so cancellation never leaves a key stuck down.
        await SendKeyToSessionAsync(entry, key, KeyEventKind.Press, shutdownCt).ConfigureAwait(false);
        await SendKeyToSessionAsync(entry, key, KeyEventKind.Release, shutdownCt).ConfigureAwait(false);

        return new { ok = true, approval = approval.ToResponse() };
    }

    private async Task<object> FramebufferResizeAsync(JsonElement @params, CancellationToken callCt, CancellationToken shutdownCt)
    {
        var sessionId = GetSessionId(@params);
        var width     = @params.GetProperty("width").GetInt32();
        var height    = @params.GetProperty("height").GetInt32();

        var entry = GetEntry(sessionId);
        var approval = await GateCheckAsync(McpAction.FramebufferResize, entry, $"resize to {width}x{height}", callCt).ConfigureAwait(false);
        callCt.ThrowIfCancellationRequested();

        await ResizeSessionAsync(entry, width, height, shutdownCt).ConfigureAwait(false);
        return new { ok = true, sent = true, width, height, approval = approval.ToResponse() };
    }

    /// <summary>Shared resize dispatch for the gated <see cref="FramebufferResizeAsync"/> MCP tool and the ungated <see cref="AttachFramebufferResizeAsync"/> attach method (issue #115) — one place for the Framebuffer/NativeHost capability branch.</summary>
    private static async Task ResizeSessionAsync(SessionEntry entry, int width, int height, CancellationToken ct)
    {
        if (width < 1 || height < 1)
            throw new InvalidOperationException($"Invalid desktop size {width}x{height} — width and height must be positive integers.");

        if (entry.Session.Framebuffer is { } framebuffer)
        {
            var result = await framebuffer.ResizeAsync(width, height, ct).ConfigureAwait(false);
            if (!result.Sent)
                throw new InvalidOperationException(result.Reason ?? "The session could not be resized.");
        }
        else if (entry.Session.NativeHost is { } native)
        {
            await native.ResizeAsync(width, height, ct).ConfigureAwait(false);
            if (native.SupportsLiveResize == false)
                throw new InvalidOperationException("The remote session does not support dynamic desktop resizing.");
        }
        else
        {
            throw new InvalidOperationException("Session has no graphical desktop (framebuffer or native host).");
        }
    }

    // ── WebTools (embedded HTTP/S sessions via MCP) ─────────────────────────
    // A dedicated tool set rather than reusing FramebufferTools: framebuffer_click/type are
    // pixel-coordinate and X11-keysym based, calibrated against IFramebufferChannel.Width/Height —
    // neither concept applies to a DOM, and force-fitting them would either misinterpret coordinates
    // against page reflow/zoom or grow a hidden DOM-vs-pixel branch into that capability-scoped code.

    private async Task<object> WebNavigateAsync(JsonElement @params, CancellationToken ct)
    {
        var sessionId = GetSessionId(@params);
        var url       = @params.GetProperty("url").GetString()!;

        var entry = GetEntry(sessionId);
        if (entry.Session.Web is not { } web)
            throw new InvalidOperationException("Session has no embedded web view.");

        // A file: or javascript: address would reach past the web page the connection is for.
        if (!Uri.TryCreate(url, UriKind.Absolute, out var uri) || (uri.Scheme != Uri.UriSchemeHttp && uri.Scheme != Uri.UriSchemeHttps))
            throw new InvalidOperationException("The url has to be a full http:// or https:// address.");

        var approval = await GateCheckAsync(McpAction.WebNavigate, entry, $"navigate to {url}", ct).ConfigureAwait(false);
        await web.NavigateAsync(uri, ct).ConfigureAwait(false);
        return new { ok = true, approval = approval.ToResponse() };
    }

    private object WebGetUrl(JsonElement @params)
    {
        var sessionId = GetSessionId(@params);
        var entry = GetEntry(sessionId);
        if (entry.Session.Web is not { } web)
            throw new InvalidOperationException("Session has no embedded web view.");

        return new { url = web.CurrentUri.ToString() };
    }

    private async Task<object> WebScreenshotAsync(JsonElement @params, CancellationToken ct)
    {
        var sessionId = GetSessionId(@params);
        var entry = GetEntry(sessionId);
        if (entry.Session.Web is not { } web)
            throw new InvalidOperationException("Session has no embedded web view.");

        // CaptureScreenshotAsync already returns PNG-encoded bytes (WebView2's CapturePreviewAsync,
        // where implemented) — unlike FramebufferScreenshotAsync's raw pixels, this must NOT be
        // routed through EncodePngBase64Async, which would try to reinterpret already-compressed
        // PNG bytes as a raw row-major pixel buffer.
        var png = await web.CaptureScreenshotAsync(ct).ConfigureAwait(false)
            ?? throw new InvalidOperationException("Screenshot capture isn't available for this session.");
        return new { image_base64 = Convert.ToBase64String(png) };
    }

    private async Task<object> WebInvokeScriptAsync(JsonElement @params, CancellationToken ct)
    {
        var sessionId = GetSessionId(@params);
        var script    = @params.GetProperty("script").GetString()!;

        var entry = GetEntry(sessionId);
        if (entry.Session.Web is not { } web)
            throw new InvalidOperationException("Session has no embedded web view.");

        var approval = await GateCheckAsync(McpAction.WebInvokeScript, entry, $"run script: {script}", ct).ConfigureAwait(false);
        var result = await WebScript.RunAsync(web, script, ct).ConfigureAwait(false);
        return new { result, approval = approval.ToResponse() };
    }

    private static ValueTask SendPointerToSessionAsync(SessionEntry entry, int x, int y, PointerButton button, PointerEventKind kind, CancellationToken ct)
    {
        var e = new PointerEvent { X = x, Y = y, Button = button, Kind = kind };
        if (entry.Session.Framebuffer is { } vnc) return vnc.SendPointerAsync(e, ct);
        if (entry.Session.NativeHost is { } native) return native.SendPointerAsync(e, ct);
        throw new InvalidOperationException("Session has no graphical desktop (framebuffer or native host).");
    }

    private static ValueTask SendKeyToSessionAsync(SessionEntry entry, string keySymbol, KeyEventKind kind, CancellationToken ct)
    {
        var e = new KeyEvent { KeySymbol = keySymbol, Kind = kind };
        if (entry.Session.Framebuffer is { } vnc) return vnc.SendKeyAsync(e, ct);
        if (entry.Session.NativeHost is { } native) return native.SendKeyAsync(e, ct);
        throw new InvalidOperationException("Session has no graphical desktop (framebuffer or native host).");
    }

    /// <summary>
    /// Encodes raw row-major pixel bytes as a base64 PNG via Avalonia's own <see cref="WriteableBitmap"/>
    /// (backed by Skia, already a dependency — no separate imaging package needed). Runs on the
    /// Avalonia UI thread defensively: <see cref="McpBridgeService"/>'s request handling runs on a
    /// background task, and while WriteableBitmap construction/Save aren't documented as UI-thread-only,
    /// every other Avalonia bitmap/rendering call in this codebase is marshalled there, so this matches
    /// that same discipline rather than assuming otherwise.
    /// </summary>
    private static async Task<string> EncodePngBase64Async(byte[] pixels, int width, int height, bool bgra) =>
        await Dispatcher.UIThread.InvokeAsync(() =>
        {
            using var bitmap = new WriteableBitmap(new PixelSize(width, height), new Vector(96, 96),
                bgra ? PixelFormat.Bgra8888 : PixelFormat.Rgba8888, AlphaFormat.Unpremul);

            using (var fb = bitmap.Lock())
            {
                var stride = width * 4;
                for (var row = 0; row < height; row++)
                    Marshal.Copy(pixels, row * stride, fb.Address + row * fb.RowBytes, stride);
            }

            using var ms = new MemoryStream();
            bitmap.Save(ms, PngBitmapEncoderOptions.Default);
            return Convert.ToBase64String(ms.ToArray());
        });

    // ── Helpers ──────────────────────────────────────────────────────────────

    /// <summary>
    /// Gate-checks an action on an open session, against the approval policy that applies to it now rather than the
    /// one it had when it opened (issue #369).
    /// </summary>
    private async Task<ApprovalDecision> GateCheckAsync(McpAction action, SessionEntry entry, string detail, CancellationToken ct)
    {
        var profile = await CurrentProfileForApprovalAsync(entry, ct).ConfigureAwait(false);
        return await GateCheckAsync(action, profile, detail, ct).ConfigureAwait(false);
    }

    /// <summary>
    /// The session's own profile, which dates from when it opened, with the approval policy brought up to date:
    /// <list type="bullet">
    /// <item>a saved connection uses the policy saved now, including none (the app-wide default);</item>
    /// <item>a session that was never saved keeps its own;</item>
    /// <item>a connection deleted since the session opened is denied if the session's own settings resolve to Deny,
    /// and prompts otherwise, so deleting it can't leave an Allow behind.</item>
    /// </list>
    /// Only the policy is replaced, so that the prompt names the connection as the rest of the app shows the session.
    /// If the store can't be read this throws, and the action doesn't run. <c>GetByIdAsync</c> is enough because
    /// folders don't pass <c>mcpPolicy</c> down.
    /// </summary>
    private async Task<ConnectionProfile> CurrentProfileForApprovalAsync(SessionEntry entry, CancellationToken ct)
    {
        var opened = entry.Session.Profile;
        if (!entry.IsSaved) return opened;

        var settings = new Dictionary<string, JsonElement>(opened.Settings);
        if (await _profiles.GetByIdAsync(opened.Id, ct).ConfigureAwait(false) is not { } saved)
            settings["mcpPolicy"] = JsonSerializer.SerializeToElement(ApprovalGateService.ResolvePolicy(opened) == "Deny" ? "Deny" : "Prompt");
        else if (saved.Settings.TryGetValue("mcpPolicy", out var policy))
            settings["mcpPolicy"] = policy;
        else
            settings.Remove("mcpPolicy");

        return new ConnectionProfile { Id = opened.Id, Name = opened.Name, ProtocolId = opened.ProtocolId, Settings = settings };
    }

    /// <summary>
    /// Returns the gate's decision, which every gated tool reports in its response as <c>approval</c> (#228), so
    /// an agent can tell a person approving it at a prompt from policy allowing it. Throws
    /// <see cref="UnauthorizedAccessException"/> (surfaced to the agent as a normal tool error, not a crash) giving
    /// the reason if the gate denies the action.
    /// </summary>
    private async Task<ApprovalDecision> GateCheckAsync(McpAction action, ConnectionProfile profile, string detail, CancellationToken ct)
    {
        // Cancels waiting for another approval dialog and closes this call's dialog if it's already open (#423).
        using var waiting = CancellationTokenSource.CreateLinkedTokenSource(ct, _clientGone.Value);
        var decision = await _gate.CheckAsync(action, profile, detail, waiting.Token).ConfigureAwait(false);
        if (!decision.Allowed)
            throw new UnauthorizedAccessException($"Denied by MCP approval policy for '{profile.Name}': {decision.DenialReason}.");
        return decision;
    }

    /// <summary>Renders control characters (e.g. the \x03 in a Ctrl+C send_keys call) as visible escapes for the approval prompt, instead of raw bytes.</summary>
    private static string EscapeForDisplay(string s) =>
        string.Concat(s.Select(c => c < 0x20 || c == 0x7F ? $"\\x{(int)c:x2}" : c.ToString()));

    private static string BuildError(int id, string message) =>
        JsonSerializer.Serialize(new { id, error = message });

    /// <summary>
    /// Coordinates cancelling one in-flight bridge call with disposing its <see cref="CancellationTokenSource"/>
    /// when the call finishes, so concurrent cancellation and completion never throw <see cref="ObjectDisposedException"/>.
    /// </summary>
    private sealed class CancelSlot : IDisposable
    {
        private readonly CancellationTokenSource _cts = new();
        private int _state; // 0 = open, 1 = cancelling, 2 = cancelled, 3 = disposed

        public CancellationToken Token => _cts.Token;

        public void Cancel()
        {
            if (Interlocked.CompareExchange(ref _state, 1, 0) != 0) return;
            try { _cts.Cancel(); }
            finally
            {
                if (Interlocked.CompareExchange(ref _state, 2, 1) != 1)
                    _cts.Dispose();
            }
        }

        public void Dispose()
        {
            var prev = Interlocked.Exchange(ref _state, 3);
            if (prev is 0 or 2)
                _cts.Dispose();
        }
    }
}
