using System.IO.Pipes;
using System.Net.Sockets;
using System.Text;
using System.Text.Json;
using Microsoft.Extensions.Logging;
using PolyTerm.Engine;

namespace PolyTerm.App.McpBridge;

/// <summary>
/// The bridge's end of the named pipe: accepts clients, reads their requests and writes the answers. What a request
/// means and how it's carried out is up to the caller, <see cref="McpBridgeService"/>, which passes in
/// <paramref name="readCall"/> and <paramref name="runCall"/>.
/// </summary>
/// <param name="tasks">Where the tasks that calls were answered with are, to drop one whose request was cancelled meanwhile.</param>
/// <param name="audit">Where a call refused for the rate limit is recorded.</param>
/// <param name="readSecrets">What the audit log may say about such a call.</param>
/// <param name="logger">The bridge's, so that the messages stay in its category.</param>
internal sealed class McpPipeServer(
    string pipeName, Func<JsonElement, PendingCall> readCall, McpPipeServer.RunCall runCall, McpTaskStore tasks, McpAuditLogger audit,
    Func<PendingCall, McpCallSecrets> readSecrets, ILogger logger)
{
    /// <summary>
    /// Carries out a call and returns the line to answer it with. Mustn't throw, and has to dispose
    /// <paramref name="turn"/>. If the answer is a task, <paramref name="onAnsweredWithTask"/> is told before
    /// <paramref name="callCancelled"/> stops having an effect.
    /// </summary>
    internal delegate Task<string> RunCall(PendingCall call, McpSessionQueue.Ticket? turn, Action<McpTask> onAnsweredWithTask, CancellationToken clientGone, CancellationToken ct, CancellationToken callCancelled);

    /// <summary>
    /// How many clients can be connected to the pipe at once. Named pipes require each concurrent
    /// server instance to be created upfront with a matching <c>maxNumberOfServerInstances</c> — this
    /// spawns that many independent accept/serve loops (see <see cref="RunAsync"/>/<see cref="RunPipeServerAsync"/>),
    /// each of which creates a fresh <see cref="NamedPipeServerStream"/> as soon as its previous client
    /// disconnects, so up to this many clients can be connected simultaneously rather than the pipe
    /// only ever accepting one connection at a time.
    /// </summary>
    private const int MaxConcurrentClients = 4;

    private readonly McpSessionQueue _sessionQueue = new();

    // Shared by the accept loops, so that what's logged describes the bridge as a whole rather than each loop.
    private readonly object _pipeStateLock = new();
    private int _openPipes;
    private bool _listeningLogged;
    private bool _pipeFailureLogged;

    /// <summary>How long an accept loop waits after first failing to create its pipe. Doubles on each failure in a row.</summary>
    public required TimeSpan InitialPipeRetryDelay { get; init; }

    /// <summary>The longest an accept loop waits between attempts to create its pipe.</summary>
    public required TimeSpan MaxPipeRetryDelay { get; init; }

    /// <summary>
    /// Accepts pipe connections on <see cref="MaxConcurrentClients"/> background tasks, so that many clients can be
    /// connected at once. The task it returns completes once <paramref name="ct"/> is cancelled and every one of them
    /// has ended and disposed its pipe. To be called once.
    /// </summary>
    public Task RunAsync(CancellationToken ct)
    {
        var loops = new Task[MaxConcurrentClients];
        for (var i = 0; i < MaxConcurrentClients; i++)
            loops[i] = Task.Run(() => RunPipeServerAsync(ct), CancellationToken.None); // the loop itself sees to ct
        return Task.WhenAll(loops);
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
                pipe = new NamedPipeServerStream(pipeName, PipeDirection.InOut,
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
                logger.LogDebug("MCP bridge: pipe instance waiting for a client");
                await pipe.WaitForConnectionAsync(ct).ConfigureAwait(false);
                logger.LogInformation("MCP bridge: client connected");

                await HandleConnectionAsync(pipe, ct).ConfigureAwait(false);
            }
            catch (OperationCanceledException) { break; }
            catch (Exception ex)
            {
                logger.LogWarning(ex, "MCP bridge: connection error");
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

        logger.LogInformation("MCP bridge: listening on {Endpoint} ({Slots} concurrent client slots)",
            DescribePipeEndpoint(pipeName), MaxConcurrentClients);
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
            logger.LogWarning(ex,
                "MCP bridge: can't create the pipe {Endpoint}, so polyterm-mcp and 'polyterm attach' can't connect. "
                + "Another process may be using that name. Still retrying, up to {MaxDelaySeconds} seconds apart; "
                + "further failures are only logged at Debug. Cause: {Cause}",
                DescribePipeEndpoint(pipeName), MaxPipeRetryDelay.TotalSeconds, ex.Message);
        }
        else
        {
            logger.LogDebug("MCP bridge: couldn't create a pipe instance: {Cause}", ex.Message);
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
        // Not disposed: that flushes the pipe, which throws once sending an answer has found the client gone, and it
        // has nothing else to do. AutoFlush has sent every answer already, and the pipe is the caller's (issue #926).
        var writer = new StreamWriter(pipe, noBomUtf8, leaveOpen: true) { AutoFlush = true };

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
                catch (IOException ex) when (ex.InnerException is SocketException { SocketErrorCode: SocketError.ConnectionReset })
                {
                    // What Linux says, instead of the end of the stream, when a client leaves without reading all it was sent.
                    break;
                }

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
                        if (taskId is not null) tasks.Find(taskId)?.Drop();
                    }
                    continue;
                }

                if (!rateLimiter.TryAcquire(App.Settings.McpMaxCallsPerMinute))
                {
                    var limitError = $"Rate limit exceeded ({App.Settings.McpMaxCallsPerMinute} calls/minute). Slow down and retry.";
                    audit.Record(call, readSecrets(call), limitError);
                    await SendResponseAsync(writer, writeLock, BuildError(call.Id, limitError), ct).ConfigureAwait(false);
                    continue;
                }

                if (call.Method.StartsWith("attach_", StringComparison.Ordinal))
                {
                    // Never answered with a task, and not in activeCalls, so there's nothing to cancel it by.
                    var response = await runCall(call, turn: null, onAnsweredWithTask: _ => { }, clientGone.Token, ct, callCancelled: default).ConfigureAwait(false);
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
                        var response = await runCall(call, turn, OnAnsweredWithTask, clientGone.Token, ct, cancelSlot.Token).ConfigureAwait(false);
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

        logger.LogInformation("MCP bridge: client disconnected");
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

        return (readCall(root), null);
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
            logger.LogDebug("MCP bridge: couldn't send a response: {Cause}", ex.Message);
        }
    }

    /// <summary>The line that answers a request with an error.</summary>
    internal static string BuildError(int id, string message) =>
        JsonSerializer.Serialize(new { id, error = message });
}
