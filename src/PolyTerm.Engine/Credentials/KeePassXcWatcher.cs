using Microsoft.Extensions.Logging;

namespace PolyTerm.Engine.Credentials;

/// <summary>
/// Keeps one connection to KeePassXC open, to hear when a database is locked or unlocked and when KeePassXC quits
/// (issue #656). Nothing says when KeePassXC starts: <see cref="WatchAsync"/> connects when its state is next checked.
/// </summary>
public sealed class KeePassXcWatcher : IAsyncDisposable
{
    private readonly KeePassXcEndpoint _endpoint;
    private readonly ILogger<KeePassXcClient> _logger;
    private readonly SemaphoreSlim _gate = new(1, 1);
    private KeePassXcClient? _client;
    private bool _disposed;

    public KeePassXcWatcher(KeePassXcEndpoint endpoint, ILogger<KeePassXcClient> logger)
    {
        _endpoint = endpoint;
        _logger = logger;
    }

    /// <summary>KeePassXC locked, unlocked or closed the connection. Raised on a background thread.</summary>
    public event Action? Changed;

    /// <summary>
    /// Connects, unless it's already connected. Never throws, except for cancellation: KeePassXC not running is
    /// for the caller's own check to report.
    /// </summary>
    public async Task WatchAsync(CancellationToken ct = default)
    {
        await _gate.WaitAsync(ct).ConfigureAwait(false);
        try
        {
            if (_disposed || _client is { IsConnected: true }) return;
            if (_client is not null) await _client.DisposeAsync().ConfigureAwait(false);
            _client = null;

            var client = await KeePassXcClient.ConnectAsync(_endpoint, _logger, ct).ConfigureAwait(false);
            client.LockChanged += _ => Changed?.Invoke();
            client.Disconnected += () => Changed?.Invoke();
            _client = client;
        }
        catch (Exception ex) when (ex is not OperationCanceledException || !ct.IsCancellationRequested)
        {
            _logger.LogDebug(ex, "Not watching KeePassXC.");
        }
        finally
        {
            _gate.Release();
        }
    }

    public async ValueTask DisposeAsync()
    {
        await _gate.WaitAsync().ConfigureAwait(false);
        try
        {
            _disposed = true;
            if (_client is not null) await _client.DisposeAsync().ConfigureAwait(false);
            _client = null;
        }
        finally
        {
            _gate.Release();
        }
    }
}
