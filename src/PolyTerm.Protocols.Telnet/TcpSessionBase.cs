using Microsoft.Extensions.Logging;
using PolyTerm.Engine;

namespace PolyTerm.Protocols.Telnet;

/// <summary>
/// Shared <see cref="IProtocolSession"/> shape for Telnet/raw/rlogin — they differ only in how the
/// socket is connected (and, for rlogin, a pre-handshake) via <see cref="ConnectChannelAsync"/>.
/// </summary>
internal abstract class TcpSessionBase : IProtocolSession
{
    protected readonly SessionContext Ctx;
    private readonly ILogger _logger;
    private TcpSocketTerminalChannel? _channel;
    private SessionState _state = SessionState.Created;
    private readonly Lock _stateLock = new();

    public Guid SessionId => Ctx.SessionId;
    public ConnectionProfile Profile => Ctx.Profile;
    public SessionState State => _state;

    /// <summary>Only rlogin has a username; Telnet and raw leave this null.</summary>
    public string? LoginUsername { get; protected set; }

    public event EventHandler<SessionStateChangedEventArgs>? StateChanged;
    public event EventHandler<SessionErrorEventArgs>? ErrorOccurred;

    public ITerminalChannel? Terminal => _channel;
    public IFileTransferChannel? FileTransfer => null;
    public IFramebufferChannel? Framebuffer => null;
    public ITunnelManager? Tunnels => null;
    public INativeHostChannel? NativeHost => null;
    public IWebChannel? Web => null;

    protected TcpSessionBase(SessionContext ctx, ILogger logger)
    {
        Ctx     = ctx;
        _logger = logger;
    }

    public async Task ConnectAsync(CancellationToken ct = default)
    {
        SetState(SessionState.Connecting);
        try
        {
            _channel = await ConnectChannelAsync(ct).ConfigureAwait(false);
            _channel.RemoteEnded += OnRemoteEnded;
            SetState(SessionState.Connected);
        }
        catch (Exception ex)
        {
            _logger.LogError(ex, "Connect failed for {Host}.", Ctx.Profile.Host);
            SetState(SessionState.Faulted);
            ErrorOccurred?.Invoke(this, new SessionErrorEventArgs { Exception = ex, IsFatal = true });
            throw;
        }
    }

    /// <summary>Connects the socket (and any protocol-specific pre-handshake) and returns the ready-to-use terminal channel.</summary>
    protected abstract Task<TcpSocketTerminalChannel> ConnectChannelAsync(CancellationToken ct);

    /// <summary>
    /// Closes the connection. Safe to call more than once and alongside <see cref="OnRemoteEnded"/> (the
    /// user closing the tab as the server hangs up): teardown runs once, and a session that already
    /// faulted stays <see cref="SessionState.Faulted"/>.
    /// </summary>
    public Task DisconnectAsync(CancellationToken ct = default)
    {
        lock (_stateLock)
        {
            if (_state is SessionState.Closed or SessionState.Faulted) return Task.CompletedTask;
            SetState(SessionState.Closing);
            _channel?.Dispose();
            SetState(SessionState.Closed);
        }
        return Task.CompletedTask;
    }

    /// <summary>
    /// The connection ended under a live session. Without this the session stayed Connected over a dead
    /// socket and the tab never showed it (issue #738). A server that hung up closes the session, the
    /// same as a shell that exits; a connection that was lost faults it, with the reason.
    /// </summary>
    private void OnRemoteEnded(object? sender, Exception? error)
    {
        lock (_stateLock)
        {
            if (_state != SessionState.Connected) return;

            if (error is null)
            {
                _logger.LogInformation("{Host} closed the connection; closing the session.", Ctx.Profile.Host);
                SetState(SessionState.Closing);
                _channel?.Dispose();
                SetState(SessionState.Closed);
                return;
            }

            _logger.LogWarning(error, "Connection to {Host} was lost; closing the session.", Ctx.Profile.Host);
            _channel?.Dispose();
            // Before the state change, because the app stops listening for errors once the session has ended.
            ErrorOccurred?.Invoke(this, new SessionErrorEventArgs
            {
                Exception = new IOException(
                    $"Lost connection to {Ctx.Profile.Host}: {error.GetBaseException().Message}", error),
                IsFatal = true,
            });
            SetState(SessionState.Faulted);
        }
    }

    public async ValueTask DisposeAsync()
    {
        if (_state is not (SessionState.Closed or SessionState.Faulted))
            await DisconnectAsync().ConfigureAwait(false);
    }

    private void SetState(SessionState next)
    {
        var prev = _state;
        _state = next;
        if (prev != next)
            StateChanged?.Invoke(this, new SessionStateChangedEventArgs { Previous = prev, Current = next });
    }
}
