using Microsoft.Extensions.Logging;
using PolyTerm.Engine;

namespace PolyTerm.Protocols.RdpFreerdp;

/// <summary>
/// An RDP session, connecting via the native FreeRDP shim (<c>native/PolyTerm-rdp-shim</c>) on every
/// platform — the Windows-only MSTSC ActiveX implementation this replaced (<c>RdpSession</c> in the
/// now-deleted <c>PolyTerm.Protocols.Rdp</c>) is gone as of issue #84. Exposes the desktop through
/// <see cref="IFramebufferChannel"/> (<see cref="SurfaceKind.Framebuffer"/>), the same rendering model
/// VNC already uses.
/// </summary>
internal sealed class RdpFreerdpSession : IProtocolSession
{
    internal const int DefaultWidth = 1024;
    internal const int DefaultHeight = 768;

    internal delegate Task ConnectChannelAsync(
        RdpFreerdpFramebufferChannel channel, string host, int port, string username, string password,
        string? domain, int width, int height, IReadOnlyList<RdpDriveShare> driveShares,
        bool shareClipboard, IHostKeyPolicy hostKeyPolicy, CancellationToken ct);

    private readonly SessionContext _ctx;
    private readonly ILoggerFactory _loggerFactory;
    private readonly ILogger<RdpFreerdpSession> _logger;
    private readonly ConnectChannelAsync _connectChannel;
    private readonly bool _installLog;
    private readonly object _stateLock = new();
    private RdpFreerdpFramebufferChannel? _channel;
    private RdpDisconnectedEventArgs? _pendingDisconnect;
    private SessionState _state = SessionState.Created;

    public Guid SessionId => _ctx.SessionId;
    public ConnectionProfile Profile => _ctx.Profile;
    public SessionState State
    {
        get { lock (_stateLock) return _state; }
    }
    public string? LoginUsername { get; private set; }

    public event EventHandler<SessionStateChangedEventArgs>? StateChanged;
    public event EventHandler<SessionErrorEventArgs>? ErrorOccurred;

    public ITerminalChannel? Terminal => null;
    public IFileTransferChannel? FileTransfer => null;
    public IFramebufferChannel? Framebuffer => _channel;
    public ITunnelManager? Tunnels => null;
    public INativeHostChannel? NativeHost => null;
    public IWebChannel? Web => null;

    public RdpFreerdpSession(SessionContext ctx, ILoggerFactory loggerFactory)
        : this(ctx, loggerFactory,
            static (channel, host, port, username, password, domain, width, height, driveShares, shareClipboard, hostKeyPolicy, ct) =>
                channel.ConnectAsync(host, port, username, password, domain, width, height, driveShares, shareClipboard, hostKeyPolicy, ct),
            installLog: true)
    {
    }

    internal RdpFreerdpSession(SessionContext ctx, ILoggerFactory loggerFactory, ConnectChannelAsync connectChannel,
        bool installLog = false)
    {
        _ctx = ctx;
        _loggerFactory = loggerFactory;
        _logger = loggerFactory.CreateLogger<RdpFreerdpSession>();
        _connectChannel = connectChannel;
        _installLog = installLog;
    }

    public async Task ConnectAsync(CancellationToken ct = default)
    {
        SetState(SessionState.Connecting);
        RdpFreerdpFramebufferChannel? channel = null;
        try
        {
            var host = _ctx.Profile.Host ?? throw new InvalidOperationException("No host configured.");
            var port = _ctx.Profile.Port is > 0 ? _ctx.Profile.Port.Value : 3389;
            // Blank rather than the OS user when there's none: that's unlikely to be right on an RDP
            // server, and xrdp answers a blank one with its own login screen.
            LoginUsername = UsernameResolver.Resolve(_ctx.Profile.Settings, _ctx.Credential);
            var username = LoginUsername ?? "";
            var password = _ctx.Credential?.Secret is { Length: > 0 } secret
                ? System.Text.Encoding.UTF8.GetString(secret)
                : "";
            var domain = _ctx.Profile.Settings.TryGetValue("domain", out var domainEl) ? domainEl.GetString() : null;

            var driveShares = RdpDriveShares.FromSettings(_ctx.Profile.Settings);
            if (driveShares.Count > 0)
                _logger.LogInformation("RDP: redirecting {Count} local folder(s): {Shares}.", driveShares.Count,
                    string.Join(", ", driveShares.Select(d => $"{d.Name}={d.Path}")));

            // Before anything in FreeRDP runs, so nothing it logs goes straight to stdout (issue #355).
            if (_installLog)
                FreeRdpLog.Install(_loggerFactory);
            var keyboardMode = RdpKeyboardMode.FromSettings(_ctx.Profile.Settings);
            channel = new RdpFreerdpFramebufferChannel(_logger, keyboardMode: keyboardMode,
                keyboardLayout: RdpKeyboardLayout.FromSettings(_ctx.Profile.Settings));
            // Subscribed before connecting so a server disconnect arriving right after state=1 isn't missed.
            channel.Disconnected += OnChannelDisconnected;
            await _connectChannel(channel, host, port, username, password, domain, DefaultWidth, DefaultHeight,
                    driveShares, RdpClipboard.IsShared(_ctx.Profile.Settings), _ctx.HostKeyPolicy, ct)
                .ConfigureAwait(false);

            RdpDisconnectedEventArgs? droppedDuringConnect;
            SessionState previousState;
            lock (_stateLock)
            {
                droppedDuringConnect = _pendingDisconnect;
                _pendingDisconnect = null;
                previousState = _state;
                if (droppedDuringConnect is null)
                {
                    _channel = channel;
                    _state = SessionState.Connected;
                }
            }

            if (droppedDuringConnect is not null)
            {
                channel.Disconnected -= OnChannelDisconnected;
                var deadChannel = channel;
                _ = Task.Run(deadChannel.Dispose, CancellationToken.None);
                throw RdpDisconnectError.ToException(
                    droppedDuringConnect.Message, droppedDuringConnect.ErrorCode, droppedDuringConnect.HadDesktopFrame);
            }

            if (previousState != SessionState.Connected)
                StateChanged?.Invoke(this, new SessionStateChangedEventArgs { Previous = previousState, Current = SessionState.Connected });
        }
        catch (Exception ex)
        {
            if (channel is not null)
                channel.Disconnected -= OnChannelDisconnected;
            _logger.LogError(ex, "RDP (FreeRDP) connect failed for {Host}.", _ctx.Profile.Host);
            SetState(SessionState.Faulted);
            ErrorOccurred?.Invoke(this, new SessionErrorEventArgs { Exception = ex, IsFatal = true });
            throw;
        }
    }

    /// <summary>
    /// Handles a server-initiated or transport disconnect after connecting (issue #380). Safe alongside
    /// <see cref="DisconnectAsync"/>: only the first transition out of <see cref="SessionState.Connected"/>
    /// takes effect. Native cleanup is dispatched off-thread because this runs on the shim's own thread,
    /// which <see cref="RdpFreerdpFramebufferChannel.Dispose"/> waits for.
    /// </summary>
    private void OnChannelDisconnected(object? sender, RdpDisconnectedEventArgs e)
    {
        RdpFreerdpFramebufferChannel? channelToDispose;
        SessionState previousState;
        SessionState targetState;
        Exception? faultError = null;

        lock (_stateLock)
        {
            if (_state == SessionState.Connecting)
            {
                _pendingDisconnect = e;
                return;
            }
            if (_state != SessionState.Connected)
                return;

            if (RdpDisconnectError.IsCleanClose(e.ErrorCode, e.HadDesktopFrame))
            {
                targetState = SessionState.Closed;
            }
            else
            {
                targetState = SessionState.Faulted;
                faultError = RdpDisconnectError.ToException(e.Message, e.ErrorCode, e.HadDesktopFrame);
            }

            previousState = _state;
            _state = targetState;
            channelToDispose = _channel;
        }

        if (channelToDispose is not null)
        {
            channelToDispose.Disconnected -= OnChannelDisconnected;
            _ = Task.Run(channelToDispose.Dispose, CancellationToken.None);
        }

        if (faultError is not null)
        {
            _logger.LogWarning("RDP session for {Host} ended unexpectedly: {Reason}",
                _ctx.Profile.Host, faultError.Message);
            // Raise ErrorOccurred before StateChanged so listeners that tear down the tab on
            // SessionClosed (MainViewModel) still receive the reason before unsubscribing.
            ErrorOccurred?.Invoke(this, new SessionErrorEventArgs { Exception = faultError, IsFatal = true });
        }
        else
        {
            _logger.LogInformation("RDP session for {Host} closed by server ({Reason}).",
                _ctx.Profile.Host, e.Message ?? "no error");
        }

        StateChanged?.Invoke(this, new SessionStateChangedEventArgs { Previous = previousState, Current = targetState });
    }

    public Task DisconnectAsync(CancellationToken ct = default)
    {
        RdpFreerdpFramebufferChannel? channelToDispose;
        SessionState previousState;

        lock (_stateLock)
        {
            if (_state is SessionState.Closing or SessionState.Closed or SessionState.Faulted)
                return Task.CompletedTask;

            previousState = _state;
            _state = SessionState.Closing;
            channelToDispose = _channel;
        }

        StateChanged?.Invoke(this, new SessionStateChangedEventArgs { Previous = previousState, Current = SessionState.Closing });

        if (channelToDispose is not null)
        {
            channelToDispose.Disconnected -= OnChannelDisconnected;
            channelToDispose.Dispose();
        }

        SetState(SessionState.Closed);
        return Task.CompletedTask;
    }

    public async ValueTask DisposeAsync()
    {
        if (State is not (SessionState.Closed or SessionState.Faulted))
            await DisconnectAsync().ConfigureAwait(false);
    }

    private void SetState(SessionState next)
    {
        SessionState prev;
        lock (_stateLock)
        {
            prev = _state;
            if (prev == next) return;
            _state = next;
        }

        StateChanged?.Invoke(this, new SessionStateChangedEventArgs { Previous = prev, Current = next });
    }
}
