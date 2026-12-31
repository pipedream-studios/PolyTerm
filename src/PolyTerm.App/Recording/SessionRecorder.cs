using PolyTerm.Engine;

namespace PolyTerm.App.Recording;

/// <summary>
/// Tails an <see cref="ITerminalChannel"/>'s output to a file, in the format the derived class writes. It can be
/// pointed at a fresh channel (e.g. after an SSH auto-reconnect swaps in a new one) and carries on in the same file.
/// </summary>
internal abstract class SessionRecorder(ITerminalChannel channel) : IDisposable
{
    private ITerminalChannel _channel = channel;
    private bool _disposed;
    private volatile bool _paused;

    /// <summary>True after <see cref="Pause"/> until the next <see cref="Resume"/>.</summary>
    public bool IsPaused => _paused;

    /// <summary>Appends <paramref name="data"/> to the file.</summary>
    protected abstract void Write(ReadOnlySpan<byte> data);

    protected abstract void CloseFile();

    /// <summary>Starts recording. For the derived class to call once its file is open.</summary>
    protected void Start() => _channel.OutputReceived += OnOutput;

    private void OnOutput(object? sender, ReadOnlyMemory<byte> data)
    {
        if (_disposed || _paused) return;
        try
        {
            Write(data.Span);
        }
        catch { /* stop silently on I/O error */ }
    }

    /// <summary>Unsubscribes from the current channel and subscribes to <paramref name="channel"/> instead. The output file continues rather than restarting.</summary>
    public void Rebind(ITerminalChannel channel)
    {
        if (_disposed) return;
        _channel.OutputReceived -= OnOutput;
        _channel = channel;
        _channel.OutputReceived += OnOutput;
    }

    /// <summary>Stops writing output to the file until <see cref="Resume"/>, e.g. before the user runs a sensitive command.</summary>
    public void Pause() => _paused = true;

    /// <summary>Resumes writing output to the file after <see cref="Pause"/>.</summary>
    public void Resume() => _paused = false;

    public void Dispose()
    {
        if (_disposed) return;
        _disposed = true;
        _channel.OutputReceived -= OnOutput;
        CloseFile();
    }
}
