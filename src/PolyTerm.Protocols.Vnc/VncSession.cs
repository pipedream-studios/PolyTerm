using System.ComponentModel;
using System.Text;
using MarcusW.VncClient;
using MarcusW.VncClient.Protocol;
using MarcusW.VncClient.Protocol.Implementation.Services.Transports;
using Microsoft.Extensions.Logging;
using PolyTerm.Engine;

namespace PolyTerm.Protocols.Vnc;

/// <summary>A VNC (RFB) session — connects via <see cref="MarcusW.VncClient"/> and exposes the desktop through <see cref="VncFramebufferChannel"/>.</summary>
public sealed class VncSession : IProtocolSession
{
    private readonly SessionContext _ctx;
    private readonly ILoggerFactory _loggerFactory;
    private readonly ILogger<VncSession> _logger;
    private VncFramebufferChannel? _channel;
    private RfbConnection? _connection;
    private SessionState _state = SessionState.Created;
    private readonly Lock _stateLock = new();

    public Guid SessionId => _ctx.SessionId;
    public ConnectionProfile Profile => _ctx.Profile;
    public SessionState State => _state;

    public event EventHandler<SessionStateChangedEventArgs>? StateChanged;
    public event EventHandler<SessionErrorEventArgs>? ErrorOccurred;

    public ITerminalChannel? Terminal => null;
    public IFileTransferChannel? FileTransfer => null;
    public IFramebufferChannel? Framebuffer => _channel;
    public ITunnelManager? Tunnels => null;
    public INativeHostChannel? NativeHost => null;
    public IWebChannel? Web => null;

    public VncSession(SessionContext ctx, ILoggerFactory loggerFactory)
    {
        _ctx            = ctx;
        _loggerFactory  = loggerFactory;
        _logger         = loggerFactory.CreateLogger<VncSession>();
    }

    public async Task ConnectAsync(CancellationToken ct = default)
    {
        SetState(SessionState.Connecting);
        PasswordAuthenticationHandler? authHandler = null;
        VncFramebufferChannel? channel = null;
        try
        {
            var host     = _ctx.Profile.Host ?? throw new InvalidOperationException("No host configured.");
            var port     = _ctx.Profile.Port is > 0 ? _ctx.Profile.Port.Value : 5900;
            var password = _ctx.Credential?.Secret is { Length: > 0 } secret ? Encoding.UTF8.GetString(secret) : null;
            authHandler  = new PasswordAuthenticationHandler(password);

            var shareClipboard = _ctx.Profile.Settings.SharesClipboard();
            channel = new VncFramebufferChannel(shareClipboard, _loggerFactory.CreateLogger<VncFramebufferChannel>());
            var client  = new VncClient(_loggerFactory, new VncProtocolImplementation());

            var parameters = new ConnectParameters
            {
                TransportParameters   = new TcpTransportParameters { Host = host, Port = port },
                AuthenticationHandler = authHandler,
                InitialRenderTarget   = channel,
                InitialOutputHandler  = shareClipboard ? channel : null,
                AllowSharedConnection = true,
                // MarcusW.VncClient defaults to Q100 with 4:4:4 subsampling (None), which balloons
                // anti-aliased text 5.8x-7.8x vs ZRLE under Tight encoding while only halving photo
                // bandwidth. Q75 with 4:2:0 subsampling (ChrominanceSubsampling4X) matches ZRLE
                // responsiveness on text and cuts photo/video bandwidth up to ~15x (issue #371).
                JpegQualityLevel      = 75,
                JpegSubsamplingLevel  = JpegSubsamplingLevel.ChrominanceSubsampling4X,
                // The library reconnects by itself. OnConnectionStateChanged shows it (issue #900).
                ReconnectDelay        = ReconnectDelay,
                MaxReconnectAttempts  = ConnectParameters.InfiniteReconnects,
            };

            var connection = await client.ConnectAsync(parameters, ct).ConfigureAwait(false);
            channel.Connection = connection;

            _channel    = channel;
            _connection = connection;
            SetState(SessionState.Connected);

            connection.PropertyChanged += OnConnectionPropertyChanged;
            // It may have dropped before anything was listening.
            OnConnectionStateChanged(connection);
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested)
        {
            _logger.LogInformation("VNC connect cancelled for {Host}.", _ctx.Profile.Host);
            channel?.Dispose();
            SetState(SessionState.Closed);
            throw;
        }
        catch (Exception ex)
        {
            _logger.LogError(ex, "VNC connect failed for {Host}.", _ctx.Profile.Host);
            channel?.Dispose();
            SetState(SessionState.Faulted);
            var reported = DescribeConnectFailure(ex, authHandler?.PasswordRequested == true);
            ErrorOccurred?.Invoke(this, new SessionErrorEventArgs { Exception = reported, IsFatal = true });
            throw reported;
        }
    }

    /// <summary>How long the library waits before each attempt to reconnect.</summary>
    internal TimeSpan ReconnectDelay { get; init; } = TimeSpan.FromSeconds(5);

    private void OnConnectionPropertyChanged(object? sender, PropertyChangedEventArgs e)
    {
        if (e.PropertyName == nameof(RfbConnection.ConnectionState) && sender is RfbConnection connection)
            OnConnectionStateChanged(connection);
    }

    /// <summary>
    /// Follows the library as it loses the connection and gets it back. It keeps trying until the session is
    /// closed, and without this the session stayed Connected over a picture that had stopped (issue #900).
    /// Called on the library's threads. It reads the state as it is now, so events that overlap still end on
    /// the latest one.
    /// </summary>
    private void OnConnectionStateChanged(RfbConnection connection)
    {
        lock (_stateLock)
        {
            var dropped = connection.ConnectionState is ConnectionState.Interrupted or ConnectionState.Reconnecting
                or ConnectionState.ReconnectFailed;
            if (dropped && _state == SessionState.Connected)
            {
                _logger.LogWarning("VNC connection to {Host} was lost; reconnecting.", _ctx.Profile.Host);
                SetState(SessionState.Reconnecting);
            }
            else if (connection.ConnectionState == ConnectionState.Connected && _state == SessionState.Reconnecting)
            {
                _logger.LogInformation("VNC reconnected to {Host}.", _ctx.Profile.Host);
                SetState(SessionState.Connected);
            }
        }
    }

    /// <summary>
    /// Maps VNC authentication failures to <see cref="CredentialFailureException"/> (password-only, issue #556)
    /// so the App can ask for the password and retry, while leaving every other connect error unchanged.
    /// </summary>
    private static Exception DescribeConnectFailure(Exception ex, bool passwordRequested)
    {
        if (FindCredentialFailure(ex) is { } credentialFailure)
            return credentialFailure;

        if (passwordRequested && ex is HandshakeFailedException
            && ex.Message.StartsWith("Authentication failed", StringComparison.OrdinalIgnoreCase))
        {
            return new CredentialFailureException(CredentialFailure.Rejected, ex, passwordOnly: true);
        }

        return ex;
    }

    private static CredentialFailureException? FindCredentialFailure(Exception ex)
    {
        if (ex is CredentialFailureException cfe) return cfe;
        if (ex is AggregateException agg)
        {
            foreach (var inner in agg.InnerExceptions)
                if (FindCredentialFailure(inner) is { } found)
                    return found;
        }
        return ex.InnerException is { } innerEx ? FindCredentialFailure(innerEx) : null;
    }

    public async Task DisconnectAsync(CancellationToken ct = default)
    {
        SetState(SessionState.Closing);
        if (_connection is not null)
            await _connection.CloseAsync().ConfigureAwait(false);
        SetState(SessionState.Closed);
    }

    public async ValueTask DisposeAsync()
    {
        if (_state is not (SessionState.Closed or SessionState.Faulted))
            await DisconnectAsync().ConfigureAwait(false);
        _connection?.Dispose();
        _channel?.Dispose();
    }

    private void SetState(SessionState next)
    {
        lock (_stateLock)
        {
            var prev = _state;
            _state = next;
            if (prev != next)
                StateChanged?.Invoke(this, new SessionStateChangedEventArgs { Previous = prev, Current = next });
        }
    }
}
