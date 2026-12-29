using System.IO.Pipes;
using System.Text;
using System.Text.Json;
using PolyTerm.Engine;

namespace PolyTerm.Mcp;

/// <summary>
/// Named-pipe JSON-RPC client that talks to the McpBridgeService inside PolyTerm.App.
/// Any number of calls can be in flight on the one pipe: requests are written one at a time, in the order the
/// calls were made, and each response is matched to its call by ID, in whatever order they come back (issue #414).
/// </summary>
/// <remarks>
/// Connects lazily on the first call rather than at startup, so an MCP host (Claude Desktop, Claude
/// Code) can launch <c>polyterm-mcp</c> before PolyTerm itself is running — the handshake and
/// <c>tools/list</c> never touch the pipe, and a tool call made while PolyTerm is down fails with a
/// clear error instead of the whole server exiting. If PolyTerm restarts, the next call reconnects.
/// <para/>
/// Something is always reading the pipe while it's open. If neither end read while both were writing, both would
/// block for good (seen in <c>polyterm attach</c>, issue #321).
/// </remarks>
internal sealed class PolyTermClient : IPolyTermClient, IDisposable
{
    private readonly string _pipeName;
    private readonly int _connectTimeoutMs;
    private readonly IAppStarter? _starter;
    private readonly int _startTimeoutMs;
    private readonly object _sendOrderLock = new();
    private Task _lastSend = Task.CompletedTask;
    private volatile Connection? _connection;
    private int _nextId;

    /// <param name="starter">Starts PolyTerm if a call finds it isn't running and the user allows it. Null to never do that.</param>
    /// <param name="startTimeoutMs">How long PolyTerm has to answer once it's being started. It normally takes a second or two.</param>
    public PolyTermClient(string pipeName, int connectTimeoutMs = 5_000, IAppStarter? starter = null, int startTimeoutMs = 30_000)
    {
        _starter = starter;
        _startTimeoutMs = startTimeoutMs;
        _pipeName = pipeName;
        _connectTimeoutMs = connectTimeoutMs;
    }

    /// <summary>
    /// Sends a JSON-RPC request and returns the <c>result</c> element, connecting first if needed.
    /// Throws if PolyTerm isn't reachable or the bridge returns an error. Requests are sent in the order this
    /// is called in. Cancelling <paramref name="ct"/> stops waiting; if the request was already written to the
    /// pipe, it also sends a bridge <c>cancel</c> notification so PolyTerm can drop or stop it (issue #423).
    /// </summary>
    public Task<JsonElement> CallAsync(string method, object? args = null, CancellationToken ct = default) =>
        CallAsync(id => JsonSerializer.Serialize(new { id, method, @params = args ?? new { } }), method, ct);

    /// <inheritdoc/>
    public Task<JsonElement> CallAllowingTaskAsync(string method, object? args = null, CancellationToken ct = default) =>
        CallAsync(id => JsonSerializer.Serialize(new { id, method, @params = args ?? new { }, allow_task = true }), method, ct);

    private async Task<JsonElement> CallAsync(Func<int, string> request, string method, CancellationToken ct)
    {
        var id  = Interlocked.Increment(ref _nextId);
        var req = request(id);

        var sent = await SendInTurnAsync(id, method, req, ct).ConfigureAwait(false);
        var sentCancel = new Lazy<Task>(
            () => SendCancelAsync(sent.Connection, id),
            LazyThreadSafetyMode.ExecutionAndPublication);
        try
        {
            var response = sent.Response.WaitAsync(ct);
            // Registered after WaitAsync so LIFO cancellation runs this first, claiming the pipe write turn
            // ahead of any later request queued on the same caller thread.
            await using (ct.Register(() => _ = sentCancel.Value))
            {
                return await response.ConfigureAwait(false);
            }
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested)
        {
            // Ensure the cancel notification is queued even if WaitAsync unwound before the callback ran,
            // without awaiting the pipe write itself: on Windows a zero-buffer named pipe blocks WriteAsync
            // until the server reads, which must not hang a cancelled caller (issue #423).
            _ = sentCancel.Value;
            throw;
        }
        finally
        {
            sent.Connection.Forget(id);
        }
    }

    /// <summary>
    /// Best-effort bridge <c>cancel</c> notification on the same connection that carried <paramref name="targetId"/>.
    /// Never reconnects (if that pipe already closed, the bridge saw the disconnect) and waits its turn on
    /// <see cref="_sendOrderLock"/> so it never interleaves with another write.
    /// </summary>
    private async Task SendCancelAsync(Connection target, int targetId)
    {
        if (!target.IsOpen) return;

        var done = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        Task ahead;
        lock (_sendOrderLock)
        {
            ahead = _lastSend;
            _lastSend = done.Task;
        }

        try
        {
            await ahead.ConfigureAwait(false);
            if (!target.IsOpen) return;

            var msg = JsonSerializer.Serialize(new { method = "cancel", @params = new { id = targetId } });
            await target.WriteAsync(msg).ConfigureAwait(false);
        }
        catch (Exception ex) when (ex is IOException or ObjectDisposedException)
        {
            // Pipe already went away; nothing left on the bridge for this connection to cancel.
        }
        finally
        {
            done.SetResult();
        }
    }

    /// <summary>A request that has been written, and the task its response will complete.</summary>
    private readonly record struct Sent(Connection Connection, Task<JsonElement> Response);

    /// <summary>
    /// Waits for earlier calls to finish writing, then sends this one. The place in that order is taken before
    /// the first await, so it's the order <see cref="CallAsync"/> was called in. The bridge runs a session's
    /// calls in the order it receives them.
    /// </summary>
    private async Task<Sent> SendInTurnAsync(int id, string method, string request, CancellationToken ct)
    {
        var done = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        Task ahead;
        lock (_sendOrderLock)
        {
            ahead = _lastSend;
            _lastSend = done.Task;
        }

        try
        {
            // Not cancellable: leaving early would let the next call write while an earlier one still is.
            await ahead.ConfigureAwait(false);
            ct.ThrowIfCancellationRequested();
            return await SendAsync(id, method, request, ct).ConfigureAwait(false);
        }
        finally
        {
            done.SetResult();
        }
    }

    /// <summary>
    /// Writes one request line, connecting first if needed. A write that fails on a stale pipe (PolyTerm
    /// restarted since the last call) never reached PolyTerm, so it's safe to reconnect and retry once.
    /// A request that was written isn't retried: it may have been a state-changing tool that ran before
    /// PolyTerm went away.
    /// </summary>
    private async Task<Sent> SendAsync(int id, string method, string request, CancellationToken ct)
    {
        var (connection, reused) = await GetConnectionAsync(ct).ConfigureAwait(false);
        try
        {
            return await WriteAsync(connection, id, method, request).ConfigureAwait(false);
        }
        catch (Exception ex) when (reused && ex is IOException or ObjectDisposedException)
        {
            connection.Close(ex);
            (connection, _) = await GetConnectionAsync(ct).ConfigureAwait(false);
            return await WriteAsync(connection, id, method, request).ConfigureAwait(false);
        }

        static async Task<Sent> WriteAsync(Connection connection, int id, string method, string request)
        {
            var response = connection.Expect(id, method);
            try
            {
                await connection.WriteAsync(request).ConfigureAwait(false);
            }
            catch
            {
                connection.Forget(id);
                throw;
            }

            return new Sent(connection, response);
        }
    }

    // Only ever called by the call whose turn it is to send, so no two connects run at once.
    private async Task<(Connection Connection, bool Reused)> GetConnectionAsync(CancellationToken ct)
    {
        if (_connection is { IsOpen: true } open) return (open, true);
        _connection?.Close(new IOException("The pipe is no longer connected."));
        _connection = null;

        var pipe = _starter is { IsEnabled: true } starter
            ? await ConnectOrStartAsync(starter, ct).ConfigureAwait(false)
            : await TryConnectAsync(_connectTimeoutMs, ct).ConfigureAwait(false);
        if (pipe is null)
            throw new InvalidOperationException(
                $"PolyTerm isn't running (no response on pipe '{_pipeName}'). Start PolyTerm and try again.");

        var connection = new Connection(pipe);
        _connection = connection;
        return (connection, false);
    }

    /// <summary>Connects to the pipe, or gives null if nothing answers on it in time.</summary>
    private async Task<NamedPipeClientStream?> TryConnectAsync(int timeoutMs, CancellationToken ct)
    {
        // A NamedPipeClientStream can't be reconnected once broken — always start from a fresh one.
        var pipe = McpPipe.CreateClient(_pipeName);
        try
        {
            await pipe.ConnectAsync(timeoutMs, ct).ConfigureAwait(false);
            McpPipe.EnsureServerIsCurrentUser(pipe);
            return pipe;
        }
        catch (TimeoutException)
        {
            pipe.Dispose();
            return null;
        }
        catch
        {
            pipe.Dispose();
            throw;
        }
    }

    /// <summary>Connects to the pipe, first starting PolyTerm if it isn't running (issue #195).</summary>
    private async Task<NamedPipeClientStream> ConnectOrStartAsync(IAppStarter starter, CancellationToken ct)
    {
        if (await TryConnectAsync(StartedCheckMs, ct).ConfigureAwait(false) is { } running) return running;

        using var limit = CancellationTokenSource.CreateLinkedTokenSource(ct);
        limit.CancelAfter(_startTimeoutMs);
        try
        {
            // Held until PolyTerm answers, so that two agents don't start one each.
            using var turn = await starter.TakeTurnAsync(limit.Token).ConfigureAwait(false);
            // Another agent may have started it while this one waited.
            if (await TryConnectAsync(StartedCheckMs, limit.Token).ConfigureAwait(false) is { } started) return started;

            // One that is running but doesn't answer may be starting up, because the user has just opened it.
            if (!starter.IsRunning())
            {
                starter.Start();
                await Console.Error.WriteLineAsync("[polyterm-mcp] PolyTerm wasn't running, so it is being started").ConfigureAwait(false);
            }
            if (await TryConnectAsync(_startTimeoutMs, limit.Token).ConfigureAwait(false) is { } pipe) return pipe;
        }
        catch (OperationCanceledException) when (!ct.IsCancellationRequested) { }

        throw new InvalidOperationException(
            $"PolyTerm was started or is already open, but it isn't answering on pipe '{_pipeName}'. Ask the user to check its window.");
    }

    /// <summary>Long enough for a PolyTerm that is running to answer, without holding up the start of one that isn't.</summary>
    private const int StartedCheckMs = 500;

    /// <summary>Closes the underlying named pipe, if connected. Calls still waiting for a response fail.</summary>
    public void Dispose() => _connection?.Dispose();

    /// <summary>One connection to the pipe: the calls waiting on it, and the loop that reads their responses.</summary>
    private sealed class Connection : IDisposable
    {
        private static readonly UTF8Encoding NoBomUtf8 = new(encoderShouldEmitUTF8Identifier: false);

        private readonly NamedPipeClientStream _pipe;
        private readonly object _lock = new();
        private readonly Dictionary<int, (string Method, TaskCompletionSource<JsonElement> Response)> _expected = [];
        private bool _closed;

        public Connection(NamedPipeClientStream pipe)
        {
            _pipe = pipe;

            var reader = new StreamReader(pipe, NoBomUtf8, leaveOpen: true);
            _ = Task.Run(() => ReadResponsesAsync(reader));
        }

        public bool IsOpen
        {
            get { lock (_lock) { return !_closed && _pipe.IsConnected; } }
        }

        /// <summary>
        /// Returns the task that the response to request <paramref name="id"/> will complete. Called before the
        /// request is written, because the response can arrive before the write returns.
        /// </summary>
        /// <exception cref="IOException">The connection has closed.</exception>
        public Task<JsonElement> Expect(int id, string method)
        {
            var response = new TaskCompletionSource<JsonElement>(TaskCreationOptions.RunContinuationsAsynchronously);
            lock (_lock)
            {
                if (_closed) throw new IOException("PolyTerm closed the pipe.");
                _expected[id] = (method, response);
            }

            return response.Task;
        }

        /// <summary>
        /// Writes one UTF-8 JSON-RPC line directly to the pipe without a BOM or a trailing <c>FlushAsync</c>.
        /// <see cref="StreamWriter"/> with <c>AutoFlush</c> follows <c>WriteAsync</c> with <c>PipeStream.FlushAsync</c>,
        /// which only checks whether the pipe is still open: if PolyTerm reads the line and closes the pipe before
        /// that flush runs, <see cref="ReadResponsesAsync"/> disposes the pipe first and <c>FlushAsync</c> throws
        /// <see cref="ObjectDisposedException"/>, making <see cref="SendAsync"/> retry a request that already arrived
        /// (issue #479).
        /// </summary>
        // No cancellation: a line cut off partway would corrupt every request after it.
        public ValueTask WriteAsync(string request)
        {
            var bytes = new byte[NoBomUtf8.GetByteCount(request) + 1];
            NoBomUtf8.GetBytes(request, bytes);
            bytes[^1] = (byte)'\n';
            return _pipe.WriteAsync(bytes, CancellationToken.None);
        }

        /// <summary>Stops expecting a response, for a call that has finished or given up.</summary>
        public void Forget(int id)
        {
            lock (_lock) { _expected.Remove(id); }
        }

        public void Dispose() => Close(new ObjectDisposedException(nameof(PolyTermClient)));

        /// <summary>Closes the pipe and fails every call still waiting on it.</summary>
        public void Close(Exception cause)
        {
            (string Method, TaskCompletionSource<JsonElement> Response)[] abandoned;
            lock (_lock)
            {
                if (_closed) return;
                _closed = true;
                abandoned = [.. _expected.Values];
                _expected.Clear();
            }

            _pipe.Dispose();

            foreach (var (method, response) in abandoned)
                response.TrySetException(new InvalidOperationException(
                    $"Lost connection to PolyTerm during '{method}': {cause.Message}", cause));
        }

        private async Task ReadResponsesAsync(StreamReader reader)
        {
            try
            {
                while (await reader.ReadLineAsync().ConfigureAwait(false) is { } line)
                    Complete(line);
                Close(new EndOfStreamException("PolyTerm closed the pipe."));
            }
            catch (Exception ex)
            {
                Close(ex);
            }
        }

        private void Complete(string line)
        {
            using var doc = JsonDocument.Parse(line);
            var root = doc.RootElement;

            if (!root.TryGetProperty("id", out var rid)) return;

            (string Method, TaskCompletionSource<JsonElement> Response) call;
            lock (_lock)
            {
                if (!_expected.Remove(rid.GetInt32(), out call)) return; // nobody is waiting for it any more
            }

            if (root.TryGetProperty("error", out var err))
                call.Response.TrySetException(new InvalidOperationException(err.GetString() ?? "Unknown bridge error."));
            else if (root.TryGetProperty("result", out var result))
                call.Response.TrySetResult(result.Clone()); // clone before the document is disposed
            else
                call.Response.TrySetException(new InvalidOperationException("PolyTerm sent a response with no result."));
        }
    }
}
