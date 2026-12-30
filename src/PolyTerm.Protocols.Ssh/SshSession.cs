using System.Net.Sockets;
using System.Text;
using System.Text.Json;
using Microsoft.Extensions.Logging;
using Renci.SshNet;
using Renci.SshNet.Common;
using PolyTerm.Engine;
using PolyTerm.Protocols.Ssh.X11;

namespace PolyTerm.Protocols.Ssh;

/// <summary>
/// An SSH connection, including terminal shell, best-effort SFTP, port forwarding, and optional
/// jump-host chaining. Handles auth method selection, host-key verification, and automatic
/// reconnection with exponential backoff if the connection drops unexpectedly.
/// </summary>
public sealed class SshSession : IProtocolSession
{
    private readonly SessionContext _ctx;
    private readonly ILogger<SshSession> _logger;
    private readonly IBundledX11ServerProvider _bundledX11Server;

    private SshClient? _client;
    private SftpClient? _sftp;
    private ShellStream? _shell;
    private ITerminalChannel? _terminal;
    private X11Forwarder? _x11Forwarder;
    private SshFileTransferChannel? _transfer;
    private string? _fileTransferUnavailableReason;
    private SshTunnelManager? _tunnelManager;
    private readonly List<SshClient> _jumpClients = [];
    private readonly List<ForwardedPortLocal> _jumpForwards = [];
    private readonly object _internalsLock = new();
    private Task _inFlightDispose = Task.CompletedTask;
    private CancellationTokenSource? _connectCts;
    private Task? _connectTask;
    private bool _disconnectRequested;
    private CancellationTokenSource? _reconnectCts;
    private Task? _reconnectTask;
    private int _shellEndHandled;
    private TaskCompletionSource? _disconnectTcs;

    private SessionState _state = SessionState.Created;

    public Guid SessionId => _ctx.SessionId;
    public ConnectionProfile Profile => _ctx.Profile;
    public SessionState State => _state;

    /// <summary>Raised whenever <see cref="State"/> changes, including transitions into/out of <see cref="SessionState.Reconnecting"/>.</summary>
    public event EventHandler<SessionStateChangedEventArgs>? StateChanged;

    /// <summary>Raised on fatal connect failures. Reconnect attempt failures are logged, not raised here.</summary>
    public event EventHandler<SessionErrorEventArgs>? ErrorOccurred;

    /// <summary>The shell terminal channel, available once connected. Null before connect and while reconnecting.</summary>
    public ITerminalChannel? Terminal => _terminal;

    /// <summary>The SFTP file-transfer channel. Null if SFTP failed to connect (best-effort — does not abort the session).</summary>
    public IFileTransferChannel? FileTransfer => _transfer;

    /// <inheritdoc />
    public string? FileTransferUnavailableReason => _transfer is null ? _fileTransferUnavailableReason : null;

    /// <inheritdoc />
    public string? LoginUsername { get; private set; }

    internal const string SftpNotOfferedReason = "This host doesn't provide SFTP.";
    internal const string SftpFailedReason = "SFTP couldn't be started for this session. See the log for details.";
    internal const string SftpHostKeyMismatchReason =
        "SFTP was blocked: its connection presented a different host key from the shell's. " +
        "Someone may be intercepting it.";

    /// <summary>
    /// True when SSH.NET reports that the server refused to start the <c>sftp</c> subsystem, meaning
    /// the host simply doesn't offer SFTP. SSH.NET raises a plain <see cref="SshException"/> with no
    /// error code for this, so the message is the only signal.
    /// </summary>
    internal static bool IsSftpSubsystemUnavailable(Exception ex) =>
        ex.GetType() == typeof(SshException)
        && ex.Message.StartsWith("Subsystem 'sftp'", StringComparison.Ordinal)
        && ex.Message.Contains("could not be executed", StringComparison.Ordinal);

    /// <summary>
    /// How long SSH.NET gives each handshake before it gives up. Null keeps SSH.NET's own default (30 s).
    /// For tests: a real wait would take that long.
    /// </summary>
    internal TimeSpan? HandshakeTimeout { get; init; }

    /// <summary>The user's own keys, for a connection with no login set. Tests replace it, so they never use real ones.</summary>
    internal SshUserKeys UserKeys { get; init; } = SshUserKeys.ForCurrentUser();

    /// <summary>
    /// A host key answer that took at least this long is taken to have waited on a person, so a handshake
    /// that failed meanwhile is worth one more try with that key (issue #566). A quicker one is a policy
    /// looking the key up, and a failure after it is a real one.
    /// </summary>
    internal static readonly TimeSpan LateHostKeyAnswer = TimeSpan.FromSeconds(1);

    public IFramebufferChannel? Framebuffer => null;

    /// <summary>Manages local/remote/dynamic port forwards over this connection.</summary>
    public ITunnelManager? Tunnels => _tunnelManager;
    public INativeHostChannel? NativeHost => null;
    public IWebChannel? Web => null;

    public SshSession(SessionContext ctx, ILogger<SshSession> logger, IBundledX11ServerProvider bundledX11Server)
    {
        _ctx    = ctx;
        _logger = logger;
        _bundledX11Server = bundledX11Server;
    }

    /// <summary>
    /// Connects using the credential and jump chain supplied in the <see cref="SessionContext"/>.
    /// On failure, transitions to <see cref="SessionState.Faulted"/> and raises <see cref="ErrorOccurred"/> before rethrowing.
    /// </summary>
    public async Task ConnectAsync(CancellationToken ct = default)
    {
        CancellationTokenSource connectCts;
        var connectDone = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        lock (_internalsLock)
        {
            if (_disconnectRequested)
                throw new OperationCanceledException(ct);

            connectCts = CancellationTokenSource.CreateLinkedTokenSource(ct);
            _connectCts = connectCts;
            _connectTask = connectDone.Task;
        }

        var connectCt = connectCts.Token;
        SetState(SessionState.Connecting);
        try
        {
            await ConnectCoreAsync(_ctx.Credential, _ctx.JumpChain, connectCt).ConfigureAwait(false);

            SessionState previousState;
            lock (_internalsLock)
            {
                if (_disconnectRequested || connectCt.IsCancellationRequested)
                    throw new OperationCanceledException(connectCt);

                _connectCts = null;
                _connectTask = null;
                previousState = _state;
                _state = SessionState.Connected;
            }

            connectCts.Dispose();
            connectDone.TrySetResult();
            if (previousState != SessionState.Connected)
                StateChanged?.Invoke(this, new SessionStateChangedEventArgs { Previous = previousState, Current = SessionState.Connected });
        }
        catch (OperationCanceledException) when (connectCt.IsCancellationRequested)
        {
            _logger.LogInformation("SSH connect cancelled.");
            await DisposeConnectionInternalsAsync().ConfigureAwait(false);
            SetState(SessionState.Closed);
            throw;
        }
        catch (Exception ex) when (connectCt.IsCancellationRequested)
        {
            _logger.LogInformation(ex, "SSH connect cancelled.");
            await DisposeConnectionInternalsAsync().ConfigureAwait(false);
            SetState(SessionState.Closed);
            throw new OperationCanceledException(connectCt);
        }
        catch (Exception ex)
        {
            _logger.LogError(ex, "SSH connect failed.");
            await DisposeConnectionInternalsAsync().ConfigureAwait(false);
            SetState(SessionState.Faulted);
            var reported = DescribeConnectFailure(ex);
            ErrorOccurred?.Invoke(this, new SessionErrorEventArgs { Exception = reported, IsFatal = true });
            throw reported;
        }
        finally
        {
            lock (_internalsLock)
            {
                if (ReferenceEquals(_connectCts, connectCts))
                    _connectCts = null;
                if (ReferenceEquals(_connectTask, connectDone.Task))
                    _connectTask = null;
            }
            connectCts.Dispose();
            connectDone.TrySetResult();
        }
    }

    /// <summary>
    /// Translates common low-level connect failures (socket errors, SSH protocol/auth errors) into a
    /// short, user-facing message, wrapping the original as <see cref="Exception.InnerException"/> for
    /// diagnostics — the original is already logged in full by the caller. Anything not recognized is
    /// passed through unchanged so its message isn't silently lost.
    /// </summary>
    private static Exception DescribeConnectFailure(Exception ex)
    {
        var message = ex switch
        {
            SocketException { SocketErrorCode: SocketError.TimedOut } =>
                "Connection timed out — the host did not respond.",
            SocketException { SocketErrorCode: SocketError.ConnectionRefused } =>
                "Connection refused — is SSH running on that host and port?",
            SocketException { SocketErrorCode: SocketError.HostNotFound } =>
                "Host not found — check the hostname.",
            SocketException =>
                $"Network error: {ex.Message}",
            HostKeyRejectedException =>
                "Host key was rejected — the server's identity could not be verified.",
            SshAuthenticationException =>
                "Authentication failed — check the username, password, or key.",
            ProxyException =>
                $"Jump host connection failed: {ex.Message}",
            SshConnectionException =>
                $"SSH connection failed: {ex.Message}",
            _ => null,
        };

        return message is null ? ex : new SshConnectException(message, ex);
    }

    /// <summary>
    /// Establishes the jump-host chain (if any), then the primary connection, shell, best-effort SFTP,
    /// and auto-start tunnels. Used both by the initial <see cref="ConnectAsync"/> and by <see cref="ReconnectLoopAsync"/>,
    /// which is why credential/jump-chain material is passed in rather than read from <see cref="_ctx"/> directly —
    /// a reconnect attempt supplies freshly resolved material instead of the single-use initial values.
    /// </summary>
    private async Task ConnectCoreAsync(
        CredentialMaterial? credential, IReadOnlyList<JumpHopContext> jumpChain, CancellationToken ct)
    {
        var profile  = _ctx.Profile;
        var host     = profile.Host ?? throw new InvalidOperationException("No host configured.");
        var port     = profile.Port ?? 22;
        var explicitUsername = UsernameResolver.Resolve(profile.Settings, credential);
        var username = explicitUsername ?? Environment.UserName;
        LoginUsername = username;
        var termType = GetSetting(profile.Settings, "terminalType") ?? "xterm-256color";
        var keepAlive = GetIntSetting(profile.Settings, "keepAliveSeconds") ?? 30;

        CredentialFailureException LoginNeeded(string message, Exception? inner = null) =>
            new(CredentialFailure.Missing, inner, message: message)
            {
                Username       = explicitUsername,
                SupportsDomain = false,
            };

        SignIn signIn;
        try
        {
            signIn = await ChooseSignInAsync(username, credential, profile.Settings, _ctx.SavedCredentialAsync, ct).ConfigureAwait(false);
        }
        catch (FileNotFoundException ex)
        {
            throw LoginNeeded(ex.Message, ex);
        }
        if (signIn.Methods.Count == 0)
            throw LoginNeeded(signIn.NothingLeft);
        _logger.LogDebug("SSH auth methods: {Methods}",
            string.Join(", ", signIn.Methods.Select(m => m.GetType().Name)));

        // Jump-host chain: connect each hop in turn, forwarding a loopback port to the
        // next hop's (or, for the last hop, the real target's) host:port. SSH.NET has no
        // native ProxyJump support, so each leg is a real SshClient connected through the
        // previous leg's ForwardedPortLocal.
        (string Host, int Port)? tunnelEndpoint = null;
        for (var i = 0; i < jumpChain.Count; i++)
        {
            var hop = jumpChain[i];
            var hopHost = hop.Profile.Host ?? throw new InvalidOperationException("Jump host has no host configured.");
            var hopPort = hop.Profile.Port ?? 22;
            var hopUsername = UsernameResolver.Resolve(hop.Profile.Settings, hop.Credential) ?? Environment.UserName;
            var hopKeepAlive = GetIntSetting(hop.Profile.Settings, "keepAliveSeconds") ?? 30;

            var (connectHost, connectPort) = tunnelEndpoint ?? (hopHost, hopPort);
            SignIn hopSignIn;
            try
            {
                hopSignIn = await ChooseSignInAsync(hopUsername, hop.Credential, hop.Profile.Settings, savedCredential: null, ct).ConfigureAwait(false);
            }
            catch (FileNotFoundException ex)
            {
                throw new SshConnectException($"Jump host '{hopHost}': {ex.Message}", ex);
            }
            catch (KeyPassphraseNeededException ex)
            {
                throw new KeyPassphraseNeededException(ex.KeyPath, $"Jump host '{hopHost}': {ex.Reason}", ex);
            }
            // Not a CredentialFailureException: that has the app ask for a login, and it would use it for the target.
            if (hopSignIn.Methods.Count == 0)
                throw new SshConnectException($"Jump host '{hopHost}': {hopSignIn.NothingLeft} Set one on the jump host's own connection.");
            var hopConnInfo = new ConnectionInfo(connectHost, connectPort, hopUsername, [.. hopSignIn.Methods]);
            if (HandshakeTimeout is { } hopTimeout) hopConnInfo.Timeout = hopTimeout;

            await PreferTrustedHostKeysAsync(hopConnInfo, hopHost, hopPort, ct).ConfigureAwait(false);

            SshClient hopClient;
            try
            {
                hopClient = await ConnectVerifiedAsync(hopConnInfo, hopHost, hopPort,
                    prepare: c =>
                    {
                        lock (_internalsLock) { _jumpClients.Add(c); }
                        c.KeepAliveInterval = TimeSpan.FromSeconds(hopKeepAlive);
                    },
                    discard: c =>
                    {
                        lock (_internalsLock) { _jumpClients.Remove(c); }
                    },
                    accepted: null, ct).ConfigureAwait(false);
            }
            catch (Exception ex) when (!ct.IsCancellationRequested && LockedKeyLeft(ex, hopSignIn) is { } locked)
            {
                throw new KeyPassphraseNeededException(locked.KeyPath, $"Jump host '{hopHost}': {locked.Reason}", ex);
            }
            catch (Exception ex) when (!ct.IsCancellationRequested && KeysRefused(ex, hopSignIn) is { } refused)
            {
                throw new SshConnectException($"Jump host '{hopHost}': {refused}", ex);
            }

            var (nextRealHost, nextRealPort) = i + 1 < jumpChain.Count
                ? (jumpChain[i + 1].Profile.Host!, jumpChain[i + 1].Profile.Port ?? 22)
                : (host, port);

            var forward = new ForwardedPortLocal("127.0.0.1", 0, nextRealHost, (uint)nextRealPort);
            hopClient.AddForwardedPort(forward);
            forward.Start();
            lock (_internalsLock) { _jumpForwards.Add(forward); }
            tunnelEndpoint = ("127.0.0.1", (int)forward.BoundPort);

            _logger.LogInformation("Connected jump hop {Host}:{Port}, forwarding to {NextHost}:{NextPort}",
                hopHost, hopPort, nextRealHost, nextRealPort);
        }

        var (finalHost, finalPort) = tunnelEndpoint ?? (host, port);
        var connInfo = new ConnectionInfo(finalHost, finalPort, username, [.. signIn.Methods]);
        if (HandshakeTimeout is { } timeout) connInfo.Timeout = timeout;

        // Capture the SSH login banner (RFC 4252 §5.4) shown before authentication completes.
        string? loginBanner = null;
        connInfo.AuthenticationBanner += (_, e) => loginBanner = e.BannerMessage;

        // The SFTP connection below shares connInfo, so it asks for the same key.
        await PreferTrustedHostKeysAsync(connInfo, host, port, ct).ConfigureAwait(false);

        // Host key verification is always checked against the real target host:port,
        // even when the actual TCP connection goes to a loopback jump-chain endpoint.
        byte[]? acceptedHostKey = null;

        SshClient client;
        try
        {
            client = await ConnectVerifiedAsync(connInfo, host, port,
                prepare: c =>
                {
                    _client = c;
                    c.KeepAliveInterval = TimeSpan.FromSeconds(keepAlive);
                    c.ErrorOccurred += OnClientError;
                },
                discard: c =>
                {
                    c.ErrorOccurred -= OnClientError;
                    lock (_internalsLock)
                    {
                        if (ReferenceEquals(_client, c))
                            _client = null;
                    }
                },
                accepted => acceptedHostKey = accepted, ct).ConfigureAwait(false);
        }
        catch (Exception ex) when (!ct.IsCancellationRequested && LockedKeyLeft(ex, signIn) is { } locked)
        {
            throw new KeyPassphraseNeededException(locked.KeyPath, locked.Reason, ex);
        }
        catch (Exception ex) when (!ct.IsCancellationRequested && KeysRefused(ex, signIn) is { } refused)
        {
            throw LoginNeeded(refused, ex);
        }
        catch (SshAuthenticationException ex)
        {
            throw new CredentialFailureException(CredentialFailure.Rejected, ex)
            {
                Username       = username,
                SupportsDomain = false,
            };
        }

        ct.ThrowIfCancellationRequested();

        var termCols = 80u; var termRows = 24u;
        if (GetBoolSetting(profile.Settings, "x11Forwarding"))
        {
            // X11 forwarding needs "x11-req" sent before "shell" so the remote shell inherits
            // DISPLAY, which ShellStream's constructor has no hook for — see SshX11ShellChannel's
            // doc comment and docs/todos.md's SSH X11 section for the full story (confirmed live
            // against a real sshd; not confirmed against a real X11 app — no Linux/macOS sshd or X
            // server available in this environment).
            var session = SshNetInternals.GetSession(client)
                ?? throw new InvalidOperationException("SSH session unavailable after connect.");
            var cookie = new byte[16];
            Random.Shared.NextBytes(cookie);
            var x11Params = new X11ForwardingParameters(
                SingleConnection: false,
                AuthenticationProtocol: "MIT-MAGIC-COOKIE-1",
                AuthenticationCookieHex: Encoding.ASCII.GetBytes(Convert.ToHexString(cookie).ToLowerInvariant()),
                ScreenNumber: 0u);
            var x11Terminal = new SshX11ShellChannel(session, termType, termCols, termRows, x11Params, loginBanner);
            x11Terminal.ShellEnded += OnShellEnded;
            _terminal = x11Terminal;

            var displayEndpoint = await ResolveX11DisplayEndpointAsync(ct).ConfigureAwait(false);
            _x11Forwarder = new X11Forwarder(session, _logger, displayEndpoint, cookie);
            _x11Forwarder.Start();
        }
        else
        {
            _shell    = client.CreateShellStream(termType, termCols, termRows, 0, 0, 4096);
            var shellTerminal = new SshTerminalChannel(_shell, termType, loginBanner);
            shellTerminal.ShellEnded += OnShellEnded;
            _terminal = shellTerminal;
        }

        // SFTP is best-effort: failure does not abort the session, but cancellation does
        _fileTransferUnavailableReason = null;
        var sftpHostKeyRefused = false;
        try
        {
            _sftp = new SftpClient(connInfo);
            RequireHostKey(_sftp,
                acceptedHostKey ?? throw new InvalidOperationException("The shell connection accepted no host key."),
                () => sftpHostKeyRefused = true);
            await _sftp.ConnectAsync(ct).ConfigureAwait(false);
            _transfer = new SshFileTransferChannel(_sftp);
        }
        catch (Exception) when (ct.IsCancellationRequested)
        {
            _sftp?.Dispose();
            _sftp = null;
            ct.ThrowIfCancellationRequested();
            throw;
        }
        catch (Exception ex) when (sftpHostKeyRefused)
        {
            _logger.LogWarning(ex,
                "The SFTP connection to {Host}:{Port} presented a different host key from the shell connection; " +
                "refused it before signing in.", host, port);
            _fileTransferUnavailableReason = SftpHostKeyMismatchReason;
            _sftp?.Dispose();
            _sftp = null;
        }
        catch (Exception ex) when (IsSftpSubsystemUnavailable(ex))
        {
            // Normal server configuration (network gear such as Brocade/Cisco/Juniper), not a fault.
            _logger.LogInformation("SFTP not offered by {Host}; file transfer disabled for this session.", host);
            _fileTransferUnavailableReason = SftpNotOfferedReason;
            _sftp?.Dispose();
            _sftp = null;
        }
        catch (Exception ex)
        {
            _logger.LogWarning(ex, "SFTP connection failed; file transfer unavailable for this session.");
            _fileTransferUnavailableReason = SftpFailedReason;
            _sftp?.Dispose();
            _sftp = null;
        }

        _tunnelManager = new SshTunnelManager(client, _logger);
        foreach (var def in profile.Settings.GetTunnels().Where(d => d.AutoStart))
        {
            try
            {
                await _tunnelManager.OpenAsync(def, ct).ConfigureAwait(false);
                _logger.LogInformation("Auto-started {Kind} tunnel {Name} on {Bind}:{Port}",
                    def.Kind, def.Name ?? "(unnamed)", def.BindAddress, def.BindPort);
            }
            catch (Exception ex)
            {
                _logger.LogWarning(ex, "Failed to auto-start tunnel {Name} ({Kind}); continuing without it.",
                    def.Name ?? "(unnamed)", def.Kind);
            }
        }

        _logger.LogInformation("SSH connected to {Host}:{Port}", host, port);
    }

    /// <summary>
    /// Runs while <see cref="State"/> is <see cref="SessionState.Reconnecting"/>: tears down the stale connection,
    /// then retries <see cref="ConnectCoreAsync"/> with exponential backoff (2s, 4s, 8s, ... capped at 30s) until
    /// it succeeds or <paramref name="ct"/> is cancelled (via <see cref="DisconnectAsync"/>). Each attempt calls
    /// <see cref="SessionContext.RefreshCredentialsAsync"/> for fresh, single-use credential material, since the
    /// original credential/jump-chain material was already consumed and disposed by the initial connect.
    /// </summary>
    private async Task ReconnectLoopAsync(CancellationToken ct)
    {
        await DisposeConnectionInternalsAsync().ConfigureAwait(false);

        for (var attempt = 0; !ct.IsCancellationRequested; attempt++)
        {
            var delay = TimeSpan.FromSeconds(Math.Min(2 * Math.Pow(2, attempt), 30));
            try { await Task.Delay(delay, ct).ConfigureAwait(false); }
            catch (OperationCanceledException) { return; }

            CredentialMaterial? credential = null;
            var jumpChain = new List<JumpHopContext>();
            try
            {
                _logger.LogInformation("Reconnect attempt {Attempt}…", attempt + 1);
                if (_ctx.RefreshCredentialsAsync is not null)
                {
                    var fresh = await _ctx.RefreshCredentialsAsync(ct).ConfigureAwait(false);
                    credential = fresh.Credential;
                    jumpChain  = [.. fresh.JumpChain];
                }

                await ConnectCoreAsync(credential, jumpChain, ct).ConfigureAwait(false);
                SetState(SessionState.Connected);
                _logger.LogInformation("Reconnected successfully after {Attempt} attempt(s).", attempt + 1);
                return;
            }
            catch (OperationCanceledException) { return; }
            catch (Exception ex)
            {
                _logger.LogWarning(ex, "Reconnect attempt {Attempt} failed; retrying in {Delay}s.",
                    attempt + 1, delay.TotalSeconds);
                await DisposeConnectionInternalsAsync().ConfigureAwait(false);
            }
            finally
            {
                credential?.Dispose();
                foreach (var hop in jumpChain)
                    hop.Credential?.Dispose();
            }
        }
    }

    /// <summary>
    /// Atomically claims and clears the terminal, shell, tunnels, SFTP, jump chain, and primary client,
    /// then tears them down so a subsequent <see cref="ConnectCoreAsync"/> call (from <see cref="ReconnectLoopAsync"/>)
    /// starts from a clean slate. Concurrent callers (for example <see cref="BeginFaultAfterDrop"/>'s background
    /// teardown racing with <see cref="DisposeAsync"/> or <see cref="DisconnectAsync"/>) await the in-flight
    /// teardown rather than disposing the same SSH.NET clients on two threads at once (issue #669).
    /// Does not touch <see cref="_state"/> or reconnect bookkeeping.
    /// </summary>
    private Task DisposeConnectionInternalsAsync()
    {
        ITerminalChannel? terminal;
        ShellStream? shell;
        X11Forwarder? x11Forwarder;
        SshTunnelManager? tunnelManager;
        SftpClient? sftp;
        SshClient? client;
        ForwardedPortLocal[] jumpForwards;
        SshClient[] jumpClients;
        Task previousDispose;
        TaskCompletionSource mine;

        lock (_internalsLock)
        {
            previousDispose = _inFlightDispose;

            terminal = _terminal;
            shell = _shell;
            x11Forwarder = _x11Forwarder;
            tunnelManager = _tunnelManager;
            sftp = _sftp;
            client = _client;
            jumpForwards = [.. _jumpForwards];
            jumpClients = [.. _jumpClients];

            _terminal = null;
            _shell = null;
            _x11Forwarder = null;
            _tunnelManager = null;
            _sftp = null;
            _transfer = null;
            _fileTransferUnavailableReason = null;
            _client = null;
            _jumpForwards.Clear();
            _jumpClients.Clear();

            var hasWork = terminal is not null || shell is not null || x11Forwarder is not null
                || tunnelManager is not null || sftp is not null || client is not null
                || jumpForwards.Length > 0 || jumpClients.Length > 0;

            if (!hasWork)
                return previousDispose;

            mine = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            _inFlightDispose = mine.Task;
        }

        return RunDisposeAsync();

        async Task RunDisposeAsync()
        {
            try
            {
                await previousDispose.ConfigureAwait(false);

                SafeDispose(terminal as IDisposable, "terminal");
                SafeDispose(shell, "shell");
                SafeDispose(x11Forwarder, "X11 forwarder");
                if (tunnelManager is not null)
                {
                    try { await tunnelManager.DisposeAsync().ConfigureAwait(false); }
                    catch (Exception ex) { _logger.LogDebug(ex, "Error disposing SSH tunnel manager."); }
                }

                if (sftp is not null || client is not null || jumpForwards.Length > 0 || jumpClients.Length > 0)
                {
                    await Task.Run(() =>
                    {
                        SafeDispose(sftp, "SFTP client");
                        SafeDispose(client, "client");
                        DisconnectJumpChain(jumpForwards, jumpClients);
                        DisposeJumpChain(jumpForwards, jumpClients);
                    }).ConfigureAwait(false);
                }
            }
            finally
            {
                mine.TrySetResult();
            }
        }
    }

    private void SafeDispose(IDisposable? resource, string name)
    {
        if (resource is null) return;
        try { resource.Dispose(); }
        catch (Exception ex) { _logger.LogDebug(ex, "Error disposing SSH {Resource}.", name); }
    }

    /// <summary>
    /// Cancels any in-flight reconnect loop and closes the connection (shell, SFTP, tunnels, jump chain,
    /// primary client). Safe to call regardless of current <see cref="State"/>, and from several callers
    /// at once (the user closing the tab while the remote shell exits, say): later callers wait for the
    /// first teardown instead of running a second one alongside it.
    /// </summary>
    public async Task DisconnectAsync(CancellationToken ct = default)
    {
        var mine = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        if (Interlocked.CompareExchange(ref _disconnectTcs, mine, null) is { } inFlight)
        {
            await inFlight.Task.WaitAsync(ct).ConfigureAwait(false);
            return;
        }

        try
        {
            await DisconnectCoreAsync().ConfigureAwait(false);
        }
        finally
        {
            mine.TrySetResult();
        }
    }

    private async Task DisconnectCoreAsync()
    {
        CancellationTokenSource? connectCts;
        Task? connectTask;
        lock (_internalsLock)
        {
            _disconnectRequested = true;
            connectCts = _connectCts;
            connectTask = _connectTask;
        }

        if (connectCts is not null)
        {
            try { connectCts.Cancel(); }
            catch (ObjectDisposedException) { }
        }
        if (connectTask is not null)
            await connectTask.ConfigureAwait(false);

        if (_state is SessionState.Closed or SessionState.Faulted)
        {
            await DisposeConnectionInternalsAsync().ConfigureAwait(false);
            return;
        }

        SetState(SessionState.Closing);
        if (_reconnectCts is not null)
        {
            _reconnectCts.Cancel();
            if (_reconnectTask is not null)
                try { await _reconnectTask.ConfigureAwait(false); } catch { /* already logged inside the loop */ }
            _reconnectCts.Dispose();
            _reconnectCts = null;
        }
        try
        {
            await DisposeConnectionInternalsAsync().ConfigureAwait(false);
        }
        finally
        {
            SetState(SessionState.Closed);
        }
    }

    /// <summary>Disconnects if not already closed/faulted, then awaits and disposes all owned resources.</summary>
    public async ValueTask DisposeAsync()
    {
        if (_state is not (SessionState.Closed or SessionState.Faulted))
            await DisconnectAsync().ConfigureAwait(false);

        await DisposeConnectionInternalsAsync().ConfigureAwait(false);
    }

    private void DisconnectJumpChain(IReadOnlyList<ForwardedPortLocal> jumpForwards, IReadOnlyList<SshClient> jumpClients)
    {
        for (var i = jumpForwards.Count - 1; i >= 0; i--)
        {
            try { jumpForwards[i].Stop(); }
            catch (Exception ex) { _logger.LogWarning(ex, "Error stopping jump hop forward."); }
        }
        for (var i = jumpClients.Count - 1; i >= 0; i--)
        {
            try
            {
                if (jumpClients[i].IsConnected)
                    jumpClients[i].Disconnect();
            }
            catch (Exception ex) { _logger.LogWarning(ex, "Error disconnecting jump hop."); }
        }
    }

    private void DisposeJumpChain(IReadOnlyList<ForwardedPortLocal> jumpForwards, IReadOnlyList<SshClient> jumpClients)
    {
        foreach (var forward in jumpForwards)
            SafeDispose(forward, "jump forward");
        foreach (var client in jumpClients)
            SafeDispose(client, "jump client");
    }

    /// <summary>What <see cref="OnClientError"/> does with a connection error from SSH.NET.</summary>
    internal enum ClientErrorAction
    {
        /// <summary>A disconnect, close or reconnect is already underway, so the error is expected.</summary>
        Ignore,
        /// <summary>The remote shell ended (<c>exit</c>, logout) and the server then hung up: close, don't reconnect.</summary>
        CloseShellEnded,
        /// <summary>The connection dropped while the shell was still open and credentials can be refreshed: reconnect.</summary>
        Reconnect,
        /// <summary>The connection dropped while the shell was still open, but no credential-refresh delegate exists (e.g. typed login): fault with a clear error instead of looping.</summary>
        FaultCannotReconnect,
    }

    /// <summary>
    /// Decides what a connection error means, given the session state when it arrived, whether the
    /// server had already closed the shell channel, and whether the session can refresh credentials
    /// for a reconnect. None of these cases is logged at Error: an expected teardown is Debug, a
    /// finished shell is Information, and a dropped connection is Warning. Errors are reserved for
    /// connect failures that end in <see cref="SessionState.Faulted"/>.
    /// </summary>
    internal static (ClientErrorAction Action, LogLevel Level) ClassifyClientError(
        SessionState state, bool shellEnded, bool canReconnect = true) =>
        state != SessionState.Connected ? (ClientErrorAction.Ignore, LogLevel.Debug)
        : shellEnded                    ? (ClientErrorAction.CloseShellEnded, LogLevel.Information)
        : canReconnect                  ? (ClientErrorAction.Reconnect, LogLevel.Warning)
        :                                 (ClientErrorAction.FaultCannotReconnect, LogLevel.Warning);

    /// <summary>
    /// SSH.NET's connection-error callback. Raised for a genuine drop, but also when the server hangs up
    /// after the shell exits and when tearing down a client ourselves; see <see cref="ClassifyClientError"/>.
    /// Only a drop while <see cref="SessionState.Connected"/> with the shell still open and a
    /// <see cref="SessionContext.RefreshCredentialsAsync"/> delegate starts the reconnect loop; sessions
    /// opened with a one-off typed login have no refresh delegate and fault cleanly instead.
    /// </summary>
    private void OnClientError(object? sender, Renci.SshNet.Common.ExceptionEventArgs e)
    {
        var shellEnded = _terminal is ISshShellChannel { HasShellEnded: true };
        var state = _state;
        var (action, level) = ClassifyClientError(state, shellEnded, canReconnect: _ctx.RefreshCredentialsAsync is not null);
        switch (action)
        {
            case ClientErrorAction.Ignore:
                _logger.Log(level, e.Exception, "SSH connection error while {State}; ignoring.", state);
                return;

            case ClientErrorAction.CloseShellEnded:
                _logger.Log(level, "Remote shell ended and the server closed the connection.");
                _logger.LogDebug(e.Exception, "Connection error after the shell ended.");
                BeginCloseAfterShellEnded();
                return;

            case ClientErrorAction.Reconnect:
                _logger.Log(level, e.Exception, "SSH connection lost; reconnecting.");
                _reconnectCts = new CancellationTokenSource();
                SetState(SessionState.Reconnecting);
                _reconnectTask = Task.Run(() => ReconnectLoopAsync(_reconnectCts.Token));
                return;

            case ClientErrorAction.FaultCannotReconnect:
                _logger.Log(level, e.Exception, "SSH connection lost; cannot reconnect without stored credentials.");
                BeginFaultAfterDrop(e.Exception);
                return;
        }
    }

    /// <summary>
    /// Ends a connected session whose credentials can't be refreshed (for example one signed in through
    /// the login dialog): raises <see cref="ErrorOccurred"/> before moving to <see cref="SessionState.Faulted"/>
    /// so UI listeners show the banner before closing the tab, then disposes internals off SSH.NET's listener thread.
    /// </summary>
    private void BeginFaultAfterDrop(Exception inner)
    {
        if (_state != SessionState.Connected) return;
        if (Interlocked.Exchange(ref _shellEndHandled, 1) == 1) return;

        var error = new SshConnectException("The connection was lost. Connect again to sign in.", inner);
        ErrorOccurred?.Invoke(this, new SessionErrorEventArgs { Exception = error, IsFatal = true });
        SetState(SessionState.Faulted);
        _ = Task.Run(async () =>
        {
            try { await DisposeConnectionInternalsAsync().ConfigureAwait(false); }
            catch (Exception ex) { _logger.LogDebug(ex, "Error tearing down the SSH session after connection loss."); }
        });
    }

    private void OnShellEnded(object? sender, EventArgs e)
    {
        // A terminal from a connection already torn down for a reconnect is no longer ours to act on.
        if (!ReferenceEquals(sender, _terminal)) return;
        _logger.LogInformation("Remote shell ended; closing the SSH session.");
        BeginCloseAfterShellEnded();
    }

    /// <summary>
    /// Closes the session after the remote shell ended, at most once. Moves to
    /// <see cref="SessionState.Closing"/> straight away, so the server's disconnect that follows is
    /// ignored rather than treated as a drop, then runs the teardown off the caller's thread: this can be
    /// called on SSH.NET's message-listener thread, and disconnecting the client from there would wait on
    /// that same thread.
    /// </summary>
    private void BeginCloseAfterShellEnded()
    {
        if (_state != SessionState.Connected) return;
        if (Interlocked.Exchange(ref _shellEndHandled, 1) == 1) return;

        SetState(SessionState.Closing);
        _ = Task.Run(async () =>
        {
            try { await DisconnectAsync().ConfigureAwait(false); }
            catch (Exception ex) { _logger.LogDebug(ex, "Error tearing down the SSH session after the shell ended."); }
        });
    }

    private void SetState(SessionState next)
    {
        SessionState prev;
        lock (_internalsLock)
        {
            prev = _state;
            _state = next;
        }
        if (prev != next)
            StateChanged?.Invoke(this, new SessionStateChangedEventArgs { Previous = prev, Current = next });
    }

    /// <summary>Has <paramref name="info"/> ask first for the key types already trusted for the real host:port.</summary>
    private async Task PreferTrustedHostKeysAsync(ConnectionInfo info, string realHost, int realPort, CancellationToken ct)
    {
        var trusted = await _ctx.HostKeyPolicy.GetTrustedAlgorithmsAsync(realHost, realPort, ct).ConfigureAwait(false);
        SshHostKeys.PreferTrusted(info.HostKeyAlgorithms, trusted);
    }

    /// <summary>
    /// Lets <paramref name="client"/>, a further connection to a server already verified, accept only the key
    /// that was accepted then (issue #433). SSH.NET accepts any key on a client where nothing handles this.
    /// The policy isn't asked again: after "Trust once" it would put the same question to the user twice.
    /// </summary>
    private static void RequireHostKey(BaseClient client, byte[] hostKey, Action refused)
    {
        client.HostKeyReceived += (_, e) =>
        {
            e.CanTrust = e.HostKey.AsSpan().SequenceEqual(hostKey);
            if (!e.CanTrust) refused();
        };
    }

    /// <summary>
    /// Wires <paramref name="client"/>'s host-key callback to <see cref="SessionContext.HostKeyPolicy"/>, evaluated
    /// against <paramref name="realHost"/>/<paramref name="realPort"/> — the actual hop or target address — rather
    /// than the TCP endpoint the client connects to, which for jump-chained hops is a local loopback forward.
    /// Using the real address ensures trust-on-first-use fingerprints are recorded against the right identity.
    /// </summary>
    private void WireHostKeyVerification(SshClient client, string realHost, int realPort, CancellationToken ct,
        Action<byte[]>? accepted = null, HostKeyAnswer? answer = null)
    {
        // Event fires synchronously during Connect(); GetAwaiter().GetResult() is intentional —
        // the callback must be synchronous. realHost/realPort are always the actual hop/target
        // address, never a jump-chain loopback endpoint, so TOFU keys correctly.
        client.HostKeyReceived += (_, e) =>
        {
            answer?.Begin();
            byte[]? trustedKey = null;
            try
            {
                var keyInfo = SshHostKeys.Describe(e, realHost, realPort);
                var decision = _ctx.HostKeyPolicy.EvaluateAsync(keyInfo, ct).WaitAsync(ct).GetAwaiter().GetResult();
                e.CanTrust = !ct.IsCancellationRequested && decision == HostKeyDecision.Trust;
                if (e.CanTrust)
                {
                    trustedKey = e.HostKey;
                    accepted?.Invoke(e.HostKey);
                }
                else if (!ct.IsCancellationRequested)
                {
                    _logger.LogWarning("Host key rejected for {Host}:{Port} — key changed or policy rejected.", realHost, realPort);
                    _rejectedHostKeys[client] = $"{realHost}:{realPort}";
                }
            }
            catch (OperationCanceledException) when (ct.IsCancellationRequested)
            {
                e.CanTrust = false;
            }
            finally
            {
                answer?.Complete(trustedKey);
            }
        };
    }

    /// <summary>
    /// What became of one connection's host key question, for <see cref="ConnectVerifiedAsync"/>: whether the
    /// handshake got as far as asking, how long the answer took, and which key (if any) was trusted.
    /// </summary>
    private sealed class HostKeyAnswer
    {
        private readonly TaskCompletionSource<byte[]?> _trusted = new(TaskCreationOptions.RunContinuationsAsynchronously);
        private long _askedAt;
        private long _waitedTicks;

        public bool Asked => Volatile.Read(ref _askedAt) != 0;

        public void Begin() => Volatile.Write(ref _askedAt, System.Diagnostics.Stopwatch.GetTimestamp());

        public void Complete(byte[]? trustedKey)
        {
            Volatile.Write(ref _waitedTicks, System.Diagnostics.Stopwatch.GetTimestamp() - Volatile.Read(ref _askedAt));
            _trusted.TrySetResult(trustedKey);
        }

        /// <summary>
        /// Waits, if the question was asked, for it to be answered (a handshake can fail while the dialog is
        /// still open). Returns the key that was trusted, or null if it wasn't, or if no question was asked.
        /// </summary>
        public async Task<(byte[]? Key, TimeSpan Waited)> WaitAsync(CancellationToken ct)
        {
            if (!Asked) return (null, TimeSpan.Zero);
            var key = await _trusted.Task.WaitAsync(ct).ConfigureAwait(false);
            return (key, System.Diagnostics.Stopwatch.GetElapsedTime(0, Volatile.Read(ref _waitedTicks)));
        }
    }

    /// <summary>
    /// Connects to <paramref name="realHost"/>:<paramref name="realPort"/> with a new client, judging its host key
    /// with <see cref="SessionContext.HostKeyPolicy"/>. SSH.NET counts the time the policy takes (a person comparing
    /// two fingerprints) towards its handshake timeout, and the server may drop the connection meanwhile
    /// (OpenSSH's <c>LoginGraceTime</c>), so a handshake that fails after a slow answer that trusted the key is tried
    /// once more with a new client that takes exactly that key, without asking again (issue #566). Credentials are
    /// resolved before the connection starts, so the retry doesn't ask for those again either; it does make a second
    /// login attempt if the first got that far.
    /// </summary>
    /// <param name="prepare">Called on each client made, before it connects, to register and configure it.</param>
    /// <param name="discard">Called on a client that's abandoned for the retry, to undo <paramref name="prepare"/>.</param>
    private async Task<SshClient> ConnectVerifiedAsync(ConnectionInfo info, string realHost, int realPort,
        Action<SshClient> prepare, Action<SshClient> discard, Action<byte[]>? accepted, CancellationToken ct)
    {
        var client = new SshClient(info);
        prepare(client);
        var answer = new HostKeyAnswer();
        WireHostKeyVerification(client, realHost, realPort, ct, accepted, answer);
        try
        {
            await ConnectClientAsync(client, ct).ConfigureAwait(false);
            return client;
        }
        catch (Exception ex) when (IsHandshakeFailure(ex) && !ct.IsCancellationRequested && answer.Asked)
        {
            // The handshake has failed, but its host key question may still be open. Wait for the answer: it ends
            // when the person answers, or when ct is cancelled (the policy gets the same token, so cancelling the
            // connect closes the dialog and completes the answer with no key).
            (byte[]? Key, TimeSpan Waited) answered;
            try
            {
                answered = await answer.WaitAsync(ct).ConfigureAwait(false);
            }
            catch (OperationCanceledException)
            {
                Abandon(client);
                throw;
            }
            var (trustedKey, waited) = answered;
            if (trustedKey is null)
            {
                // The key was declined, and the handshake gave up before it was: say why, as a declined key does.
                if (_rejectedHostKeys.TryRemove(client, out var hostPort))
                    throw NewHostKeyRejected(hostPort, ex);
                throw;
            }
            if (waited < LateHostKeyAnswer)
                throw;

            _logger.LogInformation(ex,
                "The handshake with {Host}:{Port} failed while the host key question was open for {Waited:F0} s; " +
                "connecting again with the key that was trusted.", realHost, realPort, waited.TotalSeconds);
            Abandon(client);

            var retry = new SshClient(info);
            prepare(retry);
            RequireHostKey(retry, trustedKey, () => _rejectedHostKeys[retry] = $"{realHost}:{realPort}");
            accepted?.Invoke(trustedKey);
            await ConnectClientAsync(retry, ct).ConfigureAwait(false);
            return retry;
        }

        void Abandon(SshClient abandoned)
        {
            discard(abandoned);
            abandoned.Dispose();
        }
    }

    /// <summary>
    /// Whether <paramref name="ex"/> is how a handshake that was held up by its host key question fails: SSH.NET's
    /// own timeout, or the connection going away. A server that drops the connection while the question is open
    /// (OpenSSH's <c>LoginGraceTime</c>) shows up as a broken pipe (<see cref="SocketException"/>) from the next
    /// write, not as an <see cref="SshConnectionException"/> - confirmed against OpenSSH 9.2 in a container.
    /// A failed login is an <see cref="SshAuthenticationException"/> and never matches.
    /// </summary>
    internal static bool IsHandshakeFailure(Exception ex) =>
        ex is SshOperationTimeoutException or SshConnectionException or SocketException or IOException;

    private static HostKeyRejectedException NewHostKeyRejected(string hostPort, Exception inner) =>
        new($"Host key for {hostPort} was not trusted - it differs from the recorded key (or was declined). " +
            $"If the change is legitimate, run 'polyterm hostkeys forget {hostPort.Split(':')[0]}' or accept the new key when prompted.", inner);

    // SSH.NET reports a declined host key as a bare "Host key could not be verified." - remember which
    // clients declined one so ConnectClientAsync can replace that with a message that says why.
    private readonly System.Collections.Concurrent.ConcurrentDictionary<SshClient, string> _rejectedHostKeys = new();

    private async Task ConnectClientAsync(SshClient client, CancellationToken ct)
    {
        try
        {
            await client.ConnectAsync(ct).ConfigureAwait(false);
        }
        catch (Exception) when (ct.IsCancellationRequested)
        {
            ct.ThrowIfCancellationRequested();
            throw;
        }
        catch (Renci.SshNet.Common.SshConnectionException ex) when (_rejectedHostKeys.TryRemove(client, out var hostPort))
        {
            throw NewHostKeyRejected(hostPort, ex);
        }
    }

    internal const string NothingToSignInWith = "There's no password, key file or SSH agent key to sign in with.";

    /// <summary>What one login offers the server, and what to say or ask if that isn't enough.</summary>
    internal sealed record SignIn(IReadOnlyList<AuthenticationMethod> Methods)
    {
        /// <summary>The user's own keys, when those are what's offered. Null if the connection has something set.</summary>
        public SshUserKeys.Offer? OwnKeys { get; init; }

        /// <summary>A key file that needs a passphrase the user hasn't been asked for yet. Null if there's none.</summary>
        public string? LockedKey { get; init; }

        /// <summary>The connection's key file, when it's offered without a password.</summary>
        public string? KeyFileAlone { get; init; }

        /// <summary>Why there are no <see cref="Methods"/>.</summary>
        public string NothingLeft { get; init; } = NothingToSignInWith;
    }

    /// <summary>
    /// What to sign in with: whatever the connection has set or, with nothing set, the user's own keys
    /// (<see cref="SshUserKeys"/>).
    /// </summary>
    /// <exception cref="FileNotFoundException">The key file doesn't exist, and nothing else is set.</exception>
    /// <exception cref="KeyPassphraseNeededException">All there is to try is a locked key file, or a typed passphrase was wrong.</exception>
    private async Task<SignIn> ChooseSignInAsync(
        string username, CredentialMaterial? cred, Dictionary<string, JsonElement> settings,
        Func<CancellationToken, Task<CredentialMaterial?>>? savedCredential, CancellationToken ct)
    {
        if (await ChooseWhatIsSetAsync(username, cred, settings, savedCredential, _ctx.KeyPassphrases, UserKeys, _logger, ct)
                .ConfigureAwait(false) is { } set)
            return set;

        // Off the caller's thread, which can be the UI's: this reads files.
        var keys = await Task.Run(() => UserKeys.FindAsync(_logger, ct, _ctx.KeyPassphrases), ct).ConfigureAwait(false);
        var locked = keys.LockedFiles.FirstOrDefault();
        if (keys.Sources.Count == 0)
        {
            if (locked is not null) throw new KeyPassphraseNeededException(locked, $"{locked} needs a passphrase.");
            return keys.SkippedFiles.Count == 0
                ? new SignIn([])
                : new SignIn([]) { NothingLeft = $"Without {string.Join(" and ", keys.SkippedFiles)}, there's no key or password to sign in with." };
        }

        _logger.LogInformation("No login is set, so trying {Count} of the user's own SSH keys.", keys.KeyCount);
        return new SignIn([new PrivateKeyAuthenticationMethod(username, [.. keys.Sources])]) { OwnKeys = keys, LockedKey = locked };
    }

    /// <summary>
    /// The key file to ask for a passphrase for, if <paramref name="ex"/> means the server wouldn't take what was
    /// offered without it. That comes last because typing it is work the user may not need to do (issue #858).
    /// </summary>
    private static (string KeyPath, string Reason)? LockedKeyLeft(Exception ex, SignIn signIn)
    {
        if (signIn.LockedKey is not { } locked) return null;
        if (signIn.OwnKeys is { Started: true } && ex is SshAuthenticationException or SshConnectionException)
            return (locked, $"The server didn't accept your other SSH keys. {locked} needs a passphrase, so it wasn't tried.");
        return signIn.OwnKeys is null && ex is SshAuthenticationException
            ? (locked, $"The server didn't accept the login on its own. The key file {locked} needs a passphrase, so it wasn't tried.")
            : null;
    }

    /// <summary>
    /// What to tell the user if <paramref name="ex"/> means the server wouldn't take the keys it was offered, with no
    /// password among them, otherwise null. A server that has seen too many keys hangs up instead of refusing, before
    /// the rest are offered.
    /// </summary>
    private static string? KeysRefused(Exception ex, SignIn signIn) => (ex, signIn) switch
    {
        (SshAuthenticationException, { OwnKeys.Started: true }) =>
            "No login is set, and the server didn't accept any of your SSH keys.",
        (SshConnectionException, { OwnKeys.Started: true }) =>
            "No login is set, and the server hung up while PolyTerm was trying your SSH keys. " +
            "If you have many, set the right key file on the connection.",
        (SshAuthenticationException, { KeyFileAlone: { } keyFile }) =>
            $"The server didn't accept the key file {keyFile}, or it wants a password too.",
        _ => null,
    };

    /// <summary>
    /// What to offer for what's set on the connection, in the order SSH.NET will try it: the key file, in-memory key
    /// bytes, then password/keyboard-interactive. Null if nothing is set.
    /// <para/>
    /// The connection's one saved secret can be the account's password or the key file's passphrase. If it unlocks the
    /// file it's the passphrase, and is never sent to the server (decided on issue #858). Without a way to unlock the
    /// file, the password is offered alone and <see cref="SignIn.LockedKey"/> names the file. A key file that doesn't
    /// exist is skipped too if there's something else to try.
    /// </summary>
    /// <param name="savedCredential">Set if <paramref name="cred"/> is a login the user typed: see <see cref="SessionContext.SavedCredentialAsync"/>.</param>
    /// <param name="passphrases">What the user typed for key files.</param>
    internal static async Task<SignIn?> ChooseWhatIsSetAsync(
        string username, CredentialMaterial? cred, Dictionary<string, JsonElement> settings,
        Func<CancellationToken, Task<CredentialMaterial?>>? savedCredential, TypedKeyPassphrases? passphrases,
        SshUserKeys userKeys, ILogger logger, CancellationToken ct)
    {
        var methods = new List<AuthenticationMethod>();
        string? lockedKey = null;
        string? skippedKey = null;
        var secretIsPassphrase = false;

        // 1. Key file path (from profile settings or credential material)
        var keyPath = GetSetting(settings, "privateKeyPath") ?? cred?.PrivateKeyPath;
        keyPath = string.IsNullOrWhiteSpace(keyPath) ? null : SshUserKeys.ExpandHome(keyPath.Trim());
        if (keyPath is not null && !File.Exists(keyPath))
        {
            if (cred is not ({ Secret.Length: > 0 } or { PrivateKey.Length: > 0 }))
                throw new FileNotFoundException($"Key file not found: {keyPath}", keyPath);
            logger.LogWarning("Key file not found: {KeyPath}; continuing without it.", keyPath);
            keyPath = null;
        }

        if (keyPath is not null)
        {
            IReadOnlyList<IPrivateKeySource>? key = null;
            try
            {
                key = [new PrivateKeyFile(keyPath)];
            }
            catch (Exception ex) when (SshUserKeys.NeedsPassphrase(keyPath, ex))
            {
                if (savedCredential is null)
                {
                    key = UnlockWithSaved(cred);
                    secretIsPassphrase = key is not null;
                }
                else
                {
                    using var saved = await LookUpSavedAsync().ConfigureAwait(false);
                    key = UnlockWithSaved(saved);
                }

                string? typed = null;
                var answered = passphrases is not null && passphrases.TryGet(keyPath, out typed);
                if (key is null && typed is not null) key = [SshUserKeys.Unlock(keyPath, typed, logger)];
                key ??= await userKeys.FindInAgentAsync(keyPath, logger, ct).ConfigureAwait(false);
                if (key is null && answered) skippedKey = keyPath;
                else if (key is null) lockedKey = keyPath;
            }
            catch (Exception ex) when (cred?.Secret is { Length: > 0 })
            {
                logger.LogWarning("Could not open private key '{KeyPath}' ({Error}); continuing with password authentication.",
                    keyPath, ex.Message);
            }

            if (key is not null)
                methods.Add(new PrivateKeyAuthenticationMethod(username, [.. key]));
        }

        // 2. In-memory private key bytes from credential provider
        if (cred?.PrivateKey is { Length: > 0 } keyBytes)
        {
            using var ms = new MemoryStream(keyBytes);
            var keyFile = new PrivateKeyFile(ms);
            methods.Add(new PrivateKeyAuthenticationMethod(username, keyFile));
        }

        // 3 & 4. Password + keyboard-interactive — both only when we have a secret.
        // KBI is only useful when we have something to respond with; adding it unconditionally
        // causes SSH.NET to exhaust it against servers that don't advertise keyboard-interactive.
        if (!secretIsPassphrase && cred?.Secret is { Length: > 0 } secret)
        {
            var secretStr = Encoding.UTF8.GetString(secret);
            methods.Add(new PasswordAuthenticationMethod(username, secretStr));

            var kbi = new KeyboardInteractiveAuthenticationMethod(username);
            kbi.AuthenticationPrompt += (_, e) =>
            {
                foreach (var prompt in e.Prompts)
                    if (!prompt.IsEchoed)
                        prompt.Response = secretStr;
            };
            methods.Add(kbi);
        }

        if (methods.Count == 0)
        {
            if (lockedKey is not null)
                throw new KeyPassphraseNeededException(lockedKey, $"The key file {lockedKey} needs a passphrase.");
            return skippedKey is null
                ? null
                : new SignIn([]) { NothingLeft = $"Without the key file {skippedKey}, there's no password to sign in with." };
        }

        return new SignIn(methods)
        {
            LockedKey = lockedKey,
            KeyFileAlone = methods is [PrivateKeyAuthenticationMethod] && cred?.PrivateKey is not { Length: > 0 } ? keyPath : null,
        };

        IReadOnlyList<IPrivateKeySource>? UnlockWithSaved(CredentialMaterial? saved)
        {
            if (saved?.Secret is not { Length: > 0 } secret) return null;
            try
            {
                return [new PrivateKeyFile(keyPath, Encoding.UTF8.GetString(secret))];
            }
            catch (Exception ex)
            {
                logger.LogInformation("The saved password isn't the passphrase of '{KeyPath}': {Error}", keyPath, ex.Message);
                return null;
            }
        }

        // The user has typed a login, so a vault that can't be read now shouldn't end the connect.
        async Task<CredentialMaterial?> LookUpSavedAsync()
        {
            try
            {
                return await savedCredential(ct).ConfigureAwait(false);
            }
            catch (Exception ex) when (!ct.IsCancellationRequested)
            {
                logger.LogWarning("Couldn't look up the saved login for the passphrase of '{KeyPath}': {Error}", keyPath, ex.Message);
                return null;
            }
        }
    }

    /// <summary>
    /// Resolves where inbound X11-forwarded connections should be bridged to: the configured
    /// <c>DISPLAY</c> if something's actually listening there, otherwise PolyTerm's own bundled X
    /// server (issue #76, Windows only - a no-op everywhere else via
    /// <see cref="NullBundledX11ServerProvider"/>) if one is available, falling back to the plain
    /// <c>DISPLAY</c> resolution either way if the bundled server isn't available or fails to start -
    /// matching the spec's "auto-start, port allocation" framing rather than requiring a manual
    /// install step. A failed bundled-server start is logged and swallowed, not fatal to the
    /// connection: X11Forwarder will simply have nothing to bridge to, same as today's un-configured-
    /// DISPLAY case.
    /// </summary>
    private async Task<X11DisplayEndpoint> ResolveX11DisplayEndpointAsync(CancellationToken ct)
    {
        var endpoint = X11DisplayEndpoint.ResolveFromEnvironment();
        if (endpoint.IsReachable(TimeSpan.FromMilliseconds(300)))
            return endpoint;

        if (!_bundledX11Server.IsAvailable(out _))
            return endpoint;

        try
        {
            return await _bundledX11Server.EnsureRunningAsync(ct).ConfigureAwait(false);
        }
        catch (Exception ex)
        {
            _logger.LogWarning(ex, "Failed to start the bundled X server; falling back to the configured DISPLAY endpoint.");
            return endpoint;
        }
    }

    private static string? GetSetting(Dictionary<string, JsonElement> settings, string key) =>
        settings.TryGetValue(key, out var v) && v.ValueKind == JsonValueKind.String
            ? v.GetString()
            : null;

    private static int? GetIntSetting(Dictionary<string, JsonElement> settings, string key) =>
        settings.TryGetValue(key, out var v) && v.ValueKind == JsonValueKind.Number
            ? v.GetInt32()
            : null;

    private static bool GetBoolSetting(Dictionary<string, JsonElement> settings, string key) =>
        settings.TryGetValue(key, out var v) &&
        v.ValueKind is JsonValueKind.True or JsonValueKind.False &&
        v.GetBoolean();
}

/// <summary>A user-facing connect failure with a short, friendly message; the original low-level exception is preserved as <see cref="Exception.InnerException"/>.</summary>
public sealed class SshConnectException(string message, Exception? innerException = null) : Exception(message, innerException);
