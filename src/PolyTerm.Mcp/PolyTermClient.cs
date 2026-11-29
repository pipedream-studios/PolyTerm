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
    private readonly object _sendOrderLock = new();
    private Task _lastSend = Task.CompletedTask;
    private volatile Connection? _connection;
    private int _nextId;

    public PolyTermClient(string pipeName, int connectTimeoutMs = 5_000)
    {
        _pipeName = pipeName;
        _connectTimeoutMs = connectTimeoutMs;
    }

    /// <summary>
    /// Sends a JSON-RPC request and returns the <c>result</c> element, connecting first if needed.
    /// Throws if PolyTerm isn't reachable or the bridge returns an error. Requests are sent in the order this
    /// is called in. Cancelling <paramref name="ct"/> stops waiting; it doesn't stop a call already sent.
    /// </summary>
    public async Task<JsonElement> CallAsync(string method, object? args = null, CancellationToken ct = default)
    {
        var id  = Interlocked.Increment(ref _nextId);
        var req = JsonSerializer.Serialize(new { id, method, @params = args ?? new { } });

        var sent = await SendInTurnAsync(id, method, req, ct).ConfigureAwait(false);
        try
        {
            return await sent.Response.WaitAsync(ct).ConfigureAwait(false);
        }
        finally
        {
            sent.Connection.Forget(id);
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
        var wasConnected = _connection is { IsOpen: true };
        var connection = await EnsureConnectedAsync(ct).ConfigureAwait(false);
        try
        {
            return await WriteAsync(connection, id, method, request).ConfigureAwait(false);
        }
        catch (Exception ex) when (wasConnected && ex is IOException or ObjectDisposedException)
        {
            connection.Close(ex);
            connection = await EnsureConnectedAsync(ct).ConfigureAwait(false);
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
    private async Task<Connection> EnsureConnectedAsync(CancellationToken ct)
    {
        if (_connection is { IsOpen: true } open) return open;
        _connection?.Close(new IOException("The pipe is no longer connected."));
        _connection = null;

        // A NamedPipeClientStream can't be reconnected once broken — always start from a fresh one.
        var pipe = McpPipe.CreateClient(_pipeName);
        try
        {
            await pipe.ConnectAsync(_connectTimeoutMs, ct).ConfigureAwait(false);
            McpPipe.EnsureServerIsCurrentUser(pipe);
        }
        catch (TimeoutException)
        {
            pipe.Dispose();
            throw new InvalidOperationException(
                $"PolyTerm isn't running (no response on pipe '{_pipeName}'). Start PolyTerm and try again.");
        }
        catch
        {
            pipe.Dispose();
            throw;
        }

        return _connection = new Connection(pipe);
    }

    /// <summary>Closes the underlying named pipe, if connected. Calls still waiting for a response fail.</summary>
    public void Dispose() => _connection?.Dispose();

    /// <summary>One connection to the pipe: the calls waiting on it, and the loop that reads their responses.</summary>
    private sealed class Connection : IDisposable
    {
        private readonly NamedPipeClientStream _pipe;
        private readonly StreamWriter _writer;
        private readonly object _lock = new();
        private readonly Dictionary<int, (string Method, TaskCompletionSource<JsonElement> Response)> _expected = [];
        private bool _closed;

        public Connection(NamedPipeClientStream pipe)
        {
            // UTF8Encoding(false) — no BOM. Encoding.UTF8 (the shared singleton) has a 3-byte preamble
            // that StreamWriter writes on its first Flush; over a named pipe with nothing reading yet,
            // that write blocks indefinitely (confirmed: the exact hang this client had — see docs/todos.md).
            var noBomUtf8 = new UTF8Encoding(encoderShouldEmitUTF8Identifier: false);
            _pipe   = pipe;
            _writer = new StreamWriter(pipe, noBomUtf8, leaveOpen: true) { AutoFlush = true };

            var reader = new StreamReader(pipe, noBomUtf8, leaveOpen: true);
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

        // No cancellation: a line cut off partway would corrupt every request after it.
        public Task WriteAsync(string request) => _writer.WriteLineAsync(request.AsMemory(), CancellationToken.None);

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

            // Not the writer: its Dispose flushes, which throws on a broken pipe, and there's nothing to save.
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
