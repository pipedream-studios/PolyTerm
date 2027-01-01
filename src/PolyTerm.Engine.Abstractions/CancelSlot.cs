namespace PolyTerm.Engine;

/// <summary>
/// Coordinates cancelling one call in progress with disposing its <see cref="CancellationTokenSource"/> when the
/// call finishes, so that doing both at once never throws <see cref="ObjectDisposedException"/>. Used at both ends
/// of the MCP pipe.
/// </summary>
public sealed class CancelSlot : IDisposable
{
    private readonly CancellationTokenSource _cts = new();
    private int _state; // 0 = open, 1 = cancelling, 2 = cancelled, 3 = disposed
    private volatile bool _cancelled;

    public CancellationToken Token => _cts.Token;
    public bool IsCancelled => _cancelled;

    public void Cancel()
    {
        if (Interlocked.CompareExchange(ref _state, 1, 0) != 0) return;
        _cancelled = true;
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
