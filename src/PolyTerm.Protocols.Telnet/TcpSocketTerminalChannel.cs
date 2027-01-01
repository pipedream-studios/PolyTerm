using System.Net.Sockets;
using PolyTerm.Engine;

namespace PolyTerm.Protocols.Telnet;

/// <summary>
/// Byte-stream terminal channel over a connected TCP socket — shared by Telnet, raw, and rlogin,
/// which differ only in what (if anything) they do to bytes before they're written or after they're
/// read. Default behavior is pure passthrough (what "raw" needs exactly); <see cref="TelnetTerminalChannel"/>
/// overrides <see cref="ProcessIncoming"/> to strip/interpret IAC sequences. Lazy read loop on first
/// <see cref="OutputReceived"/> subscription, mirroring <c>LocalShellTerminalChannel</c>/SSH's own
/// channel so no bytes (including the initial login banner) are lost while the surface wires up.
/// </summary>
internal class TcpSocketTerminalChannel : ITerminalChannel, IDisposable
{
    private readonly Socket _socket;
    protected readonly NetworkStream Stream;
    private readonly CancellationTokenSource _cts = new();
    private volatile bool _disposed;

    private Action<ReadOnlyMemory<byte>>? _sinks;
    private EventHandler<ReadOnlyMemory<byte>>? _outputReceived;
    private Task? _readTask;

    public string TerminalType { get; }

    public bool PastesTextUnchanged { get; init; }

    public event EventHandler<ReadOnlyMemory<byte>>? OutputReceived
    {
        add    { _outputReceived += value; _readTask ??= Task.Run(ReadLoop); }
        remove => _outputReceived -= value;
    }

    public void RegisterOutputSink(Action<ReadOnlyMemory<byte>> sink) => _sinks += sink;

    /// <summary>
    /// Raised once, on the read loop's thread and after the last output, when the connection ends for a
    /// reason other than this channel being disposed (issue #738): null if the server closed it, or the
    /// error if it was lost.
    /// </summary>
    public event EventHandler<Exception?>? RemoteEnded;

    /// <summary>Cancelled by <see cref="Dispose"/>. Taken from <see cref="_cts"/> up front, as the source is disposed with the channel.</summary>
    private readonly CancellationToken _closing;

    public TcpSocketTerminalChannel(Socket socket, string terminalType)
    {
        _socket = socket;
        Stream = new NetworkStream(socket, ownsSocket: true);
        TerminalType = terminalType;
        _closing = _cts.Token;
    }

    public virtual ValueTask SendInputAsync(ReadOnlyMemory<byte> data, CancellationToken ct = default) =>
        WriteAsync(data, ct);

    /// <summary>
    /// Writes to the socket. The server can end the session at any moment, so a write made after the
    /// channel closed, or cut short by it, returns quietly.
    /// </summary>
    protected async ValueTask WriteAsync(ReadOnlyMemory<byte> data, CancellationToken ct)
    {
        if (_disposed) return;
        try
        {
            await Stream.WriteAsync(data, ct).ConfigureAwait(false);
        }
        catch (Exception) when (_disposed)
        {
            // Closed under us: there is nowhere left to send it.
        }
    }

    /// <summary>No terminal-dimension concept over a plain socket by default — Telnet overrides this to send NAWS.</summary>
    public virtual ValueTask ResizeAsync(int cols, int rows, CancellationToken ct = default) => ValueTask.CompletedTask;

    /// <summary>Hook for subclasses to strip/interpret protocol framing before data reaches subscribers. Default: unchanged.</summary>
    protected virtual ReadOnlyMemory<byte> ProcessIncoming(ReadOnlyMemory<byte> data) => data;

    private async Task ReadLoop()
    {
        var buf = new byte[4096];
        Exception? error = null;
        try
        {
            while (true)
            {
                var read = await Stream.ReadAsync(buf, _closing).ConfigureAwait(false);
                if (read == 0) break; // remote closed
                var chunk = ProcessIncoming(new ReadOnlyMemory<byte>(buf, 0, read));
                if (chunk.IsEmpty) continue;
                _outputReceived?.Invoke(this, chunk);
                _sinks?.Invoke(chunk);
            }
        }
        catch (Exception) when (_disposed)
        {
            // Our own Dispose cancelled the read or closed the socket: an expected end, not a failure.
        }
        catch (Exception ex)
        {
            error = ex;
        }
        if (!_disposed) RemoteEnded?.Invoke(this, error);
    }

    public void Dispose()
    {
        if (_disposed) return;
        _disposed = true;
        _cts.Cancel();
        _cts.Dispose();
        Stream.Dispose();
        _socket.Dispose();
    }
}
