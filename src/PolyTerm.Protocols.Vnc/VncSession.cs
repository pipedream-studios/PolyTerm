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
    private readonly CancellationTokenSource _closing = new();
    private volatile CredentialFailureException? _passwordRefused;
    private Task _stopReconnecting = Task.CompletedTask;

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
            authHandler  = new PasswordAuthenticationHandler(PasswordOf(_ctx.Credential));

            var shareClipboard = _ctx.Profile.Settings.SharesClipboard();
            channel = new VncFramebufferChannel(shareClipboard, _loggerFactory.CreateLogger<VncFramebufferChannel>());
            var handler = authHandler;
            var client  = new VncClient(_loggerFactory, new VncProtocolImplementation
            {
                HandshakeFailed = ex => _passwordRefused = DescribeConnectFailure(ex, handler.PasswordRequested) as CredentialFailureException,
            });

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
            if (_ctx.RefreshCredentialsAsync is { } refresh)
                authHandler.CurrentPasswordAsync = () => CurrentPasswordAsync(refresh);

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
    /// closed or the server refuses the password (issue #916). Without this the session stayed Connected over a
    /// picture that had stopped (issue #900). Called on the library's threads. It reads the
    /// state as it is now, so events that overlap still end on the latest one.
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

            if (connection.ConnectionState == ConnectionState.ReconnectFailed && _state == SessionState.Reconnecting
                && _passwordRefused is { } refused)
            {
                FaultAfterRefusal(connection, refused);
            }
        }
    }

    /// <summary>
    /// Ends the session when the server refuses the password during a reconnect. Trying again would only send the
    /// same wrong password every few seconds, which some servers answer by blocking the client (issue #916).
    /// </summary>
    private void FaultAfterRefusal(RfbConnection connection, CredentialFailureException refused)
    {
        _logger.LogWarning("VNC reconnect to {Host} stopped: {Reason}", _ctx.Profile.Host, refused.Message);
        var message = refused.Failure == CredentialFailure.Missing
            ? "The connection was lost, and the server now needs a password."
            : "The connection was lost, and the server rejected the password when reconnecting.";
        var error = new CredentialFailureException(refused.Failure, refused, passwordOnly: true, message);

        // Not awaited here: closing waits for the library's reconnect loop, which is what called this.
        _stopReconnecting = Task.Run(async () =>
        {
            try { await connection.CloseAsync().ConfigureAwait(false); }
            catch (Exception ex) { _logger.LogDebug(ex, "Error closing the VNC connection after the password was refused."); }
        });

        ErrorOccurred?.Invoke(this, new SessionErrorEventArgs { Exception = error, IsFatal = true });
        SetState(SessionState.Faulted);
    }

    /// <summary>
    /// The password saved for this connection now, or null if there is none or it can't be read, for example
    /// because the vault is locked. Closing the session stops the wait, as the library's own close waits for this.
    /// </summary>
    private async Task<string?> CurrentPasswordAsync(Func<CancellationToken, Task<ReconnectCredentials>> refresh)
    {
        try
        {
            return await ReadAsync().WaitAsync(_closing.Token).ConfigureAwait(false);
        }
        catch (Exception ex) when (!_closing.IsCancellationRequested)
        {
            _logger.LogWarning(ex, "Couldn't look up the VNC password for {Host}; reconnecting with the last one.", _ctx.Profile.Host);
            return null;
        }

        async Task<string?> ReadAsync()
        {
            var fresh = await refresh(_closing.Token).ConfigureAwait(false);
            try
            {
                return PasswordOf(fresh.Credential);
            }
            finally
            {
                fresh.Credential?.Dispose();
                foreach (var hop in fresh.JumpChain)
                    hop.Credential?.Dispose();
            }
        }
    }

    private static string? PasswordOf(CredentialMaterial? credential) =>
        credential?.Secret is { Length: > 0 } secret ? Encoding.UTF8.GetString(secret) : null;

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
        await _closing.CancelAsync().ConfigureAwait(false);
        if (_connection is not null)
            await _connection.CloseAsync().ConfigureAwait(false);
        SetState(SessionState.Closed);
    }

    public async ValueTask DisposeAsync()
    {
        if (_state is not (SessionState.Closed or SessionState.Faulted))
            await DisconnectAsync().ConfigureAwait(false);
        await _stopReconnecting.ConfigureAwait(false);
        _connection?.Dispose();
        _channel?.Dispose();
        _closing.Dispose();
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
