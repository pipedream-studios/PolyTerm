using System.Runtime.InteropServices;
using System.Runtime.Versioning;
using System.Text.Json;
using Microsoft.Extensions.Logging;
using PolyTerm.Engine;
using PolyTerm.Protocols.LocalShell.Platform;

namespace PolyTerm.Protocols.LocalShell;

/// <summary>
/// A session running a local shell process through a platform pseudo-terminal (ConPTY on Windows,
/// <c>forkpty</c>-based PTY on Unix). Has no remote endpoint, so file transfer, forwarding, and reconnect
/// are all unsupported.
/// </summary>
public sealed class LocalShellSession : IProtocolSession
{
    private readonly SessionContext _ctx;
    private readonly ILogger<LocalShellSession> _logger;
    private readonly Lock _disconnectLock = new();

    private LocalShellTerminalChannel? _terminal;
    private SessionState _state = SessionState.Created;

    public Guid SessionId => _ctx.SessionId;
    public ConnectionProfile Profile => _ctx.Profile;
    public SessionState State => _state;

    public event EventHandler<SessionStateChangedEventArgs>? StateChanged;
    public event EventHandler<SessionErrorEventArgs>? ErrorOccurred;

    /// <summary>The shell terminal channel, available once connected.</summary>
    public ITerminalChannel? Terminal => _terminal;
    public IFileTransferChannel? FileTransfer => null;
    public IFramebufferChannel? Framebuffer => null;
    public ITunnelManager? Tunnels => null;
    public INativeHostChannel? NativeHost => null;
    public IWebChannel? Web => null;

    public LocalShellSession(SessionContext ctx, ILogger<LocalShellSession> logger)
    {
        _ctx    = ctx;
        _logger = logger;
    }

    /// <summary>
    /// Starts the configured shell (or platform default) in a new pseudo-terminal: on Windows in the background, because
    /// its console layer can take a while (issue #884), elsewhere before this returns. On failure, transitions to <see cref="SessionState.Faulted"/> and raises
    /// <see cref="ErrorOccurred"/> before rethrowing.
    /// </summary>
    public async Task ConnectAsync(CancellationToken ct = default)
    {
        SetState(SessionState.Connecting);
        try
        {
            var settings   = _ctx.Profile.Settings;
            var shell      = GetSetting(settings, "shell") ?? DefaultShell();
            var arguments  = GetSetting(settings, "arguments");
            var workingDir = GetSetting(settings, "workingDir");

            var pty = OperatingSystem.IsWindows()
                ? await Task.Run(() => CreatePty(shell, arguments, workingDir), ct).ConfigureAwait(false)
                : CreatePty(shell, arguments, workingDir);

            var terminal = new LocalShellTerminalChannel(pty);
            lock (_disconnectLock)
            {
                if (_state == SessionState.Closed)
                {
                    terminal.Dispose();
                    throw new OperationCanceledException("The session was closed while its shell was starting.");
                }
                _terminal = terminal;
                SetState(SessionState.Connected);
            }
            _logger.LogInformation("Local shell started: {Shell}", shell);
            _ = CloseWhenShellExitsAsync(pty, terminal);
        }
        catch (Exception ex) when (_state != SessionState.Closed)
        {
            _logger.LogError(ex, "Local shell failed to start.");
            SetState(SessionState.Faulted);
            ErrorOccurred?.Invoke(this, new SessionErrorEventArgs { Exception = ex, IsFatal = true });
            throw;
        }
    }

    /// <summary>
    /// Disposes the terminal channel, which kills the shell process. Safe to call more than once and
    /// from several threads at once (the user closing the tab as the shell exits on its own): the
    /// teardown runs once, and later callers find the session already closed.
    /// </summary>
    public Task DisconnectAsync(CancellationToken ct = default)
    {
        lock (_disconnectLock)
        {
            if (_state == SessionState.Closed) return Task.CompletedTask;
            SetState(SessionState.Closing);
            _terminal?.Dispose();
            SetState(SessionState.Closed);
        }
        return Task.CompletedTask;
    }

    /// <summary>
    /// Closes the session when the shell exits on its own (<c>exit</c>, logout, the shell dying), so the
    /// tab shows it as closed, the same as an SSH session whose remote shell ended (#264). Without this
    /// the session stayed Connected over a dead PTY (issue #87). A shell killed by
    /// <see cref="DisconnectAsync"/> also completes the wait, but the session has left Connected by then.
    /// </summary>
    private async Task CloseWhenShellExitsAsync(IPseudoTerminal pty, LocalShellTerminalChannel terminal)
    {
        try
        {
            await pty.WaitForExitAsync(CancellationToken.None).ConfigureAwait(false);
            if (_state != SessionState.Connected) return;

            _logger.LogInformation("Local shell exited; closing the session.");
            await terminal.WaitForOutputDrainedAsync(TimeSpan.FromSeconds(1)).ConfigureAwait(false);
            await DisconnectAsync().ConfigureAwait(false);
        }
        catch (Exception ex)
        {
            _logger.LogDebug(ex, "Error closing the local shell session after the shell exited.");
        }
    }

    /// <summary>Disconnects if not already closed/faulted, then disposes the terminal channel.</summary>
    public async ValueTask DisposeAsync()
    {
        if (_state is not (SessionState.Closed or SessionState.Faulted))
            await DisconnectAsync().ConfigureAwait(false);
        _terminal?.Dispose();
    }

    private void SetState(SessionState next)
    {
        var prev = _state;
        _state = next;
        if (prev != next)
            StateChanged?.Invoke(this, new SessionStateChangedEventArgs { Previous = prev, Current = next });
    }

    private IPseudoTerminal CreatePty(string shell, string? arguments, string? workingDir)
    {
        if (OperatingSystem.IsWindows())
            return CreateWindowsPtyGuarded(shell, arguments, workingDir);
        if (OperatingSystem.IsLinux() || OperatingSystem.IsMacOS())
            return CreateUnixPtyGuarded(shell, arguments, workingDir);
        throw new PlatformNotSupportedException("Local shell not supported on this OS.");
    }

    [SupportedOSPlatform("windows")]
    private ConPtyTerminal CreateWindowsPtyGuarded(string shell, string? arguments, string? workingDir) =>
        ConPtyTerminal.Start(shell, arguments, workingDir, 80, 24, _logger, ConsoleLayer.Shipped);

    [SupportedOSPlatform("linux")]
    [SupportedOSPlatform("macos")]
    private static IPseudoTerminal CreateUnixPtyGuarded(string shell, string? arguments, string? workingDir) =>
        new UnixPtyTerminal(ShellCommand.FindUnixProgram(shell), ShellCommand.Split(arguments),
            workingDir is null ? null : ShellCommand.ExpandHome(workingDir), 80, 24);

    private static string DefaultShell() =>
        RuntimeInformation.IsOSPlatform(OSPlatform.Windows)
            ? "powershell.exe"
            : Environment.GetEnvironmentVariable("SHELL") ?? "/bin/bash";

    private static string? GetSetting(Dictionary<string, JsonElement> settings, string key) =>
        settings.TryGetValue(key, out var v) && v.ValueKind == JsonValueKind.String && !string.IsNullOrWhiteSpace(v.GetString())
            ? v.GetString()!.Trim()
            : null;
}
