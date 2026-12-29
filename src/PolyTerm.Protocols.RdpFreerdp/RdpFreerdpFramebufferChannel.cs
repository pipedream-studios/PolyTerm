using System.Runtime.InteropServices;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Logging.Abstractions;
using PolyTerm.Engine;

namespace PolyTerm.Protocols.RdpFreerdp;

/// <summary>
/// Bridges the native shim's callback-based framebuffer/state model to <see cref="IFramebufferChannel"/>
/// — the same role <c>VncFramebufferChannel</c> plays for VNC (issue #67). Unlike VNC's underlying
/// library (<c>MarcusW.VncClient</c>, which really has no dirty-rect tracking at all - see
/// <c>VncFramebufferChannel</c>'s own comment), FreeRDP's own GDI layer tracks a real per-frame
/// invalid region (<c>update-&gt;BeginPaint</c>/<c>EndPaint</c>, exposed by the shim as just the
/// changed sub-rectangle) - <see cref="RegionUpdated"/> reflects that real sub-rectangle instead of
/// re-sending the whole frame on every change, which is what made RDP sessions feel laggy even for a
/// single moved/redrawn button (confirmed the difference directly: a full 1024x768 frame is ~3MB
/// copied+allocated+blitted per update; a button repaint is usually a few KB).
/// </summary>
internal sealed class RdpFreerdpFramebufferChannel : IFramebufferChannel, IDisposable
{
    // PTR_FLAGS_*/KBD_FLAGS_* from FreeRDP's own input.h.
    private const ushort PtrFlagsMove = 0x0800;
    private const ushort PtrFlagsDown = 0x8000;
    private const ushort PtrFlagsButton1 = 0x1000;
    private const ushort PtrFlagsButton2 = 0x2000;
    private const ushort PtrFlagsButton3 = 0x4000;
    private const ushort PtrFlagsWheel = 0x0200;
    private const ushort PtrFlagsWheelNegative = 0x0100;

    /// <summary>
    /// FreeRDP limits the TCP connect (15 seconds) and activation (9 seconds), but not the steps between:
    /// a server that stops answering there would be waited on for good (issue #411). The same as SSH's.
    /// </summary>
    private static readonly TimeSpan DefaultConnectTimeout = TimeSpan.FromSeconds(30);

    private readonly TimeSpan _connectTimeout;
    private readonly TaskCompletionSource _released = new(TaskCreationOptions.RunContinuationsAsynchronously);
    private readonly object _lock = new();
    private readonly NativeMethods.FramebufferCallback _onFramebuffer;
    private readonly NativeMethods.StateCallback _onState;
    private readonly NativeMethods.ClipboardCallback _onClipboard;
    private readonly NativeMethods.CertificateCallback _onCertificate;
    private readonly RdpClipboard _clipboard = new();
    /// <summary>
    /// The connect timeout. It doesn't run while the certificate is being decided on, which can mean
    /// waiting for the user. Never disposed: the shim's thread may still be using it, and cancelling it
    /// is all that's left to do by then. The same goes for <see cref="_givenUp"/>.
    /// </summary>
    private readonly CancellationTokenSource _deadline = new();
    /// <summary>Cancelled once nobody is waiting for the connect any more, to withdraw a certificate question.</summary>
    private readonly CancellationTokenSource _givenUp = new();
    private IHostKeyPolicy? _hostKeyPolicy;
    /// <summary>Why the certificate wasn't trusted, which FreeRDP only reports as a failed TLS connect.</summary>
    private Func<Exception, Exception>? _certificateError;
    /// <summary>
    /// Stops <see cref="Dispose"/> freeing the handle while <see cref="SendClipboardAsync"/> is using it.
    /// Never held while freeing: that waits for the shim's threads, one of which may be in a callback.
    /// </summary>
    private readonly object _clipboardSendLock = new();
    private readonly ILogger _logger;
    private readonly FramebufferKeyboardMode _keyboardMode;
    private readonly uint _keyboardLayout;
    private nint _handle;
    private bool _shareClipboard;
    private int _width;
    private int _height;
    /// <summary>
    /// The full desktop image, patched incrementally as each dirty-rect <see cref="RegionUpdated"/>
    /// arrives, so <see cref="CaptureSnapshot"/> can still return a complete picture at any point -
    /// only the small changed region itself gets sent as the event payload.
    /// </summary>
    private byte[]? _fullFrame;
    private bool _hasNonBlackPixel;
    private bool _connected;
    private TaskCompletionSource<bool>? _connectTcs;
    private Exception? _connectError;
    private string? _username;
    private string? _domain;

    public FramebufferFormat Format => FramebufferFormat.Rgba32;
    public int Width { get { lock (_lock) return _width; } }
    public int Height { get { lock (_lock) return _height; } }

    public event EventHandler<FramebufferRegionUpdatedEventArgs>? RegionUpdated;

    public bool SharesClipboard => _shareClipboard;

    public FramebufferKeyboardMode KeyboardMode => _keyboardMode;

    internal uint KeyboardLayout => _keyboardLayout;

    /// <summary>
    /// New text was copied on the remote (issue #389), with this platform's line endings. Raised on one
    /// of the shim's own threads, which <see cref="Dispose"/> waits for - so a handler must not block on
    /// anything that could be disposing this channel.
    /// </summary>
    public event EventHandler<ClipboardPayload>? ClipboardReceived;

    /// <summary>
    /// The connection ended after <see cref="ConnectAsync"/> succeeded (issue #380). Raised on the shim's
    /// own background thread, which <see cref="Dispose"/> waits for — handlers must not call
    /// <see cref="Dispose"/> synchronously from here.
    /// </summary>
    public event EventHandler<RdpDisconnectedEventArgs>? Disconnected;

    /// <summary>
    /// Completes once the native connection has been freed, which ends the shim's thread. Stays
    /// incomplete if there never was one.
    /// </summary>
    internal Task Released => _released.Task;

    /// <param name="keyboardLayout">The layout to announce to the server, from <see cref="RdpKeyboardLayout"/>. 0 announces none.</param>
    public RdpFreerdpFramebufferChannel(ILogger? logger = null, TimeSpan? connectTimeout = null,
        FramebufferKeyboardMode keyboardMode = FramebufferKeyboardMode.Unicode, uint keyboardLayout = RdpKeyboardLayout.None)
    {
        _logger = logger ?? NullLogger.Instance;
        _connectTimeout = connectTimeout ?? DefaultConnectTimeout;
        _keyboardMode = keyboardMode;
        _keyboardLayout = keyboardLayout;
        // Kept as fields so these delegates - and the native thunks the CLR creates for them - stay
        // alive for the channel's whole lifetime; letting them get GC'd while the shim might still
        // call back would corrupt the process.
        _onFramebuffer = OnFramebuffer;
        _onState = OnState;
        _onClipboard = OnClipboard;
        _onCertificate = OnCertificate;
    }

    /// <summary>
    /// Connects via the native shim and waits for the first state callback (success or failure) before
    /// returning. A connect that fails, times out or is cancelled frees the native connection itself,
    /// without waiting for that: see <see cref="Released"/>.
    /// <paramref name="hostKeyPolicy"/> decides whether the server's certificate is trusted (issue #350),
    /// and the timeout waits while it does.
    /// </summary>
    /// <exception cref="CredentialFailureException">The login or the account is why the connect failed.</exception>
    /// <exception cref="HostKeyRejectedException">The server's certificate wasn't trusted.</exception>
    /// <exception cref="TimeoutException">The server didn't answer in time.</exception>
    /// <exception cref="InvalidOperationException">The connect failed for any other reason.</exception>
    public async Task ConnectAsync(string host, int port, string username, string password, string? domain,
                                   int width, int height, IReadOnlyList<RdpDriveShare> driveShares,
                                   bool shareClipboard, IHostKeyPolicy hostKeyPolicy, CancellationToken ct)
    {
        _width = width;
        _height = height;
        _shareClipboard = shareClipboard;
        _username = username;
        _domain = domain;
        _hostKeyPolicy = hostKeyPolicy;
        _connectTcs = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);

        var driveNames = driveShares.Select(d => d.Name).ToArray();
        var drivePaths = driveShares.Select(d => d.Path).ToArray();
        // Started first: the certificate can arrive, and stop the clock, before Connect even returns.
        _deadline.CancelAfter(_connectTimeout);
        var handle = NativeMethods.Connect(host, port, username, password, domain ?? "", width, height,
            driveNames, drivePaths, driveShares.Count, shareClipboard, _keyboardLayout, _onFramebuffer, _onState,
            _onClipboard, _onCertificate, 0);
        if (handle == 0)
            throw new InvalidOperationException("The native RDP shim rejected the connection arguments.");
        _handle = handle;

        using var stopWaiting = CancellationTokenSource.CreateLinkedTokenSource(ct, _deadline.Token);
        try
        {
            if (!await _connectTcs.Task.WaitAsync(stopWaiting.Token).ConfigureAwait(false))
                throw _connectError!;
            _deadline.CancelAfter(Timeout.InfiniteTimeSpan);
        }
        catch (Exception ex)
        {
            await _givenUp.CancelAsync().ConfigureAwait(false);
            // Not awaited, and not on this thread: freeing waits for the shim's thread, which may be in a
            // name lookup that can't be interrupted, and the connect is over either way.
            _ = Task.Run(Dispose, CancellationToken.None);
            if (ex is OperationCanceledException && !ct.IsCancellationRequested)
                throw new TimeoutException(
                    $"The RDP connect to {host}:{port} didn't finish within {_connectTimeout.TotalSeconds:0} seconds.", ex);
            throw;
        }
    }

    /// <summary>
    /// Runs on the shim's connect thread, which waits for the answer. <see cref="IHostKeyPolicy"/> is
    /// asynchronous as it may ask the user, so this blocks on it, as SSH's host key callback does.
    /// </summary>
    private int OnCertificate(nint userData, nint host, int port, nint pem, int length)
    {
        // An exception can't cross back into native code: it would take the whole process down.
        try
        {
            _deadline.CancelAfter(Timeout.InfiniteTimeSpan);
            try
            {
                var serverHost = Marshal.PtrToStringUTF8(host) ?? "";
                var bytes = new byte[length];
                Marshal.Copy(pem, bytes, 0, length);

                var key = RdpServerCertificate.Read(bytes, serverHost, port);
                var decision = _hostKeyPolicy!.EvaluateAsync(key, _givenUp.Token).GetAwaiter().GetResult();
                if (decision == HostKeyDecision.Trust)
                    return 1;

                _logger.LogWarning("RDP certificate rejected for {Host}:{Port} — it changed or the policy rejected it.",
                    serverHost, port);
                _certificateError = cause => new HostKeyRejectedException(
                    $"The certificate from {serverHost}:{port} wasn't trusted: it differs from the recorded one. " +
                    "If the change is expected, accept the new certificate when PolyTerm asks, or run " +
                    $"'polyterm hostkeys forget {serverHost} --port {port}'.", cause);
                return 0;
            }
            finally
            {
                // The steps still to come get the whole timeout.
                _deadline.CancelAfter(_connectTimeout);
            }
        }
        catch (Exception ex)
        {
            if (!_givenUp.IsCancellationRequested)
                _logger.LogError(ex, "RDP: checking the server's certificate failed.");
            _certificateError = _ => new InvalidOperationException(
                $"The server's certificate couldn't be checked: {ex.Message}", ex);
            return 0;
        }
    }

    /// <summary>
    /// Everything passed on from here is opaque (issue #361): a remote desktop has no transparency, but
    /// FreeRDP leaves the alpha byte at 0 for some of what a server draws - all of xrdp's own login and
    /// error screens, for one - which would show as nothing at all.
    /// </summary>
    internal void OnFramebuffer(nint userData, nint buffer, int fullWidth, int fullHeight,
        int regionX, int regionY, int regionWidth, int regionHeight, int stride)
    {
        if (fullWidth <= 0 || fullHeight <= 0 || regionWidth <= 0 || regionHeight <= 0) return;

        // Tightly-packed copy of just the changed region - this is the event payload, deliberately
        // small (RegionUpdated consumers like FramebufferSurface blit it at [regionX, regionY], not
        // assume it's the whole frame).
        var regionRowBytes = regionWidth * 4;
        var region = new byte[regionRowBytes * regionHeight];
        for (var row = 0; row < regionHeight; row++)
            Marshal.Copy(IntPtr.Add(buffer, row * stride), region, row * regionRowBytes, regionRowBytes);
        MakeOpaque(region);

        if (!Volatile.Read(ref _hasNonBlackPixel) && HasNonBlackPixel(region))
            Volatile.Write(ref _hasNonBlackPixel, true);

        var update = new FramebufferRegionUpdatedEventArgs
        {
            X = regionX, Y = regionY, Width = regionWidth, Height = regionHeight, Data = region,
        };

        lock (_lock)
        {
            var newDesktop = _fullFrame is null || _width != fullWidth || _height != fullHeight;
            if (newDesktop)
            {
                _fullFrame = new byte[fullWidth * fullHeight * 4];
                MakeOpaque(_fullFrame); // black wherever nothing has been drawn yet
            }
            _width = fullWidth;
            _height = fullHeight;

            // Patch the persisted full-frame copy so CaptureSnapshot() (the MCP screenshot tool)
            // keeps returning a complete image, not just whatever last changed.
            var fullRowBytes = fullWidth * 4;
            for (var row = 0; row < regionHeight; row++)
            {
                var destOffset = (regionY + row) * fullRowBytes + regionX * 4;
                Array.Copy(region, row * regionRowBytes, _fullFrame!, destOffset, regionRowBytes);
            }

            // The first update of a desktop covers all of it, because the first thing a server draws
            // may not: a view would show nothing around it.
            if (newDesktop)
                update = new FramebufferRegionUpdatedEventArgs
                {
                    X = 0, Y = 0, Width = fullWidth, Height = fullHeight, Data = (byte[])_fullFrame!.Clone(),
                };
        }

        RegionUpdated?.Invoke(this, update);
    }

    private static void MakeOpaque(byte[] rgba)
    {
        for (var alpha = 3; alpha < rgba.Length; alpha += 4)
            rgba[alpha] = byte.MaxValue;
    }

    private static bool HasNonBlackPixel(byte[] rgba)
    {
        for (var i = 0; i < rgba.Length; i += 4)
        {
            if ((rgba[i] | rgba[i + 1] | rgba[i + 2]) != 0)
                return true;
        }
        return false;
    }

    internal void OnState(nint userData, int state, nint message, uint errorCode, int credentialsMissing)
    {
        // An exception can't cross back into native code: it would take the whole process down.
        try
        {
            if (state == 1)
            {
                _connected = true;
                _connectTcs?.TrySetResult(true);
                return;
            }

            var text = message != 0 ? Marshal.PtrToStringUTF8(message) : null;
            if (_connectTcs is { Task.IsCompleted: false })
            {
                var error = RdpConnectError.ToException(text, errorCode, credentialsMissing != 0, _username, _domain);
                _connectError = _certificateError?.Invoke(error) ?? error;
                _connectTcs.TrySetResult(false);
                return;
            }

            if (_connected)
            {
                _connected = false;
                Disconnected?.Invoke(this, new RdpDisconnectedEventArgs(text, errorCode, Volatile.Read(ref _hasNonBlackPixel)));
            }
        }
        catch (Exception ex)
        {
            _logger.LogError(ex, "RDP: handling a connection state change failed.");
        }
    }

    private unsafe void OnClipboard(nint userData, nint data, int length)
    {
        // An exception can't cross back into native code: it would take the whole process down.
        try
        {
            if (data == 0 || length <= 0) return;
            if (length > RdpClipboard.MaxRemoteBytes)
            {
                _logger.LogWarning("RDP clipboard: ignored {Bytes} bytes from the remote, over the {Limit} byte limit.",
                    length, RdpClipboard.MaxRemoteBytes);
                return;
            }

            if (_clipboard.Receive(new ReadOnlySpan<byte>((void*)data, length)) is not { } payload) return;
            // The length only - clipboard text is often a password.
            _logger.LogDebug("RDP clipboard: received {Characters} characters from the remote.", payload.Text.Length);
            ClipboardReceived?.Invoke(this, payload);
        }
        catch (Exception ex)
        {
            _logger.LogError(ex, "RDP clipboard: handling text from the remote failed.");
        }
    }

    public ValueTask SendPointerAsync(PointerEvent e, CancellationToken ct = default)
    {
        if (_handle == 0) return ValueTask.CompletedTask;

        ushort flags;
        if (e.Button is PointerButton.WheelUp or PointerButton.WheelDown)
        {
            flags = (ushort)(PtrFlagsWheel | (e.Button == PointerButton.WheelDown ? PtrFlagsWheelNegative : 0) | 0x0078);
        }
        else
        {
            var buttonFlag = e.Button switch
            {
                PointerButton.Left => PtrFlagsButton1,
                PointerButton.Right => PtrFlagsButton2,
                PointerButton.Middle => PtrFlagsButton3,
                _ => (ushort)0,
            };
            flags = e.Kind switch
            {
                PointerEventKind.Move => PtrFlagsMove,
                PointerEventKind.Press => (ushort)(buttonFlag | PtrFlagsDown),
                PointerEventKind.Release => buttonFlag,
                _ => (ushort)0,
            };
        }

        NativeMethods.prdp_send_mouse(_handle, flags, e.X, e.Y);
        return ValueTask.CompletedTask;
    }

    public ValueTask SendKeyAsync(KeyEvent e, CancellationToken ct = default)
    {
        if (_handle == 0) return ValueTask.CompletedTask;
        var down = e.Kind == KeyEventKind.Press ? 1 : 0;

        // A character key sent as a key, for a shortcut such as Ctrl+C (issue #398). It has to go as a
        // scancode: Unicode input carries only a character, which the host doesn't combine with the
        // modifiers held. The host's own keyboard layout decides what the key means.
        if (e.PhysicalKey is { } physicalKey)
        {
            if (RdpScancodes.TryMapPhysical(physicalKey, out var positionScancode))
                NativeMethods.prdp_send_key(_handle, down, positionScancode);
            return ValueTask.CompletedTask;
        }

        // Printable characters arrive as a numeric X11 keysym string (FramebufferSurface.OnTextInput's
        // CharToKeySymbol: the code point directly for Latin-1, 0x01000000 + code point beyond it -
        // same convention VncFramebufferChannel consumes via MarcusW.VncClient's own KeySymbol enum).
        // Routed through the shim's Unicode keyboard-input entry point rather than a scancode: RDP
        // scancodes are physical-key-based (sending 'a' and 'A' would need a synthesized Shift
        // press/release around the same key, which this single press-or-release event has no state to
        // drive), while Unicode input already carries the exact resulting character and needs no
        // shift/layout handling at all - the correct mechanism for typed text, not a workaround.
        if (int.TryParse(e.KeySymbol, out var keysym))
        {
            var codePoint = keysym <= 0xFF ? keysym : keysym - 0x01000000;
            if (codePoint is < 0 or > 0xFFFF) return ValueTask.CompletedTask; // outside the BMP - not representable as the single UTF-16 code unit prdp_send_unicode_key takes
            NativeMethods.prdp_send_unicode_key(_handle, down, (ushort)codePoint);
            return ValueTask.CompletedTask;
        }

        // Otherwise a named control key (FramebufferSurface.ControlKeyMap's output - Return,
        // arrows, F-keys, modifiers, ...), which genuinely is a physical key with no associated
        // character, so a real scancode is correct here.
        if (!RdpScancodes.TryMap(e.KeySymbol, out var scancode))
            return ValueTask.CompletedTask;

        NativeMethods.prdp_send_key(_handle, down, scancode);
        return ValueTask.CompletedTask;
    }

    public ValueTask SyncLockKeysAsync(LockKeys locks, CancellationToken ct = default)
    {
        if (_handle == 0) return ValueTask.CompletedTask;
        NativeMethods.prdp_sync_lock_keys(_handle, (uint)locks);
        return ValueTask.CompletedTask;
    }

    /// <summary>
    /// Unlike RDP's own MSTSC ActiveX path (which has native SAS support via <c>AdvancedSettings2.SasSequence</c>),
    /// the FreeRDP client API this shim binds has no equivalent "send the real SAS" primitive exposed at
    /// this layer - matching VNC's own approach (see <c>VncFramebufferChannel</c>), this synthesizes
    /// Ctrl+Alt+Del as plain key events instead. Revisit if FreeRDP's client.h grows a real SAS API.
    /// </summary>
    public ValueTask SendCtrlAltDeleteAsync(CancellationToken ct = default)
    {
        if (_handle == 0) return ValueTask.CompletedTask;
        // Via RdpScancodes rather than duplicated magic numbers - Delete is an "extended" scancode
        // (0x53 | 0x100), and hardcoding just 0x53 here previously sent the numpad-period scancode
        // instead of the real Delete key.
        RdpScancodes.TryMap("Control_L", out var ctrl);
        RdpScancodes.TryMap("Alt_L", out var alt);
        RdpScancodes.TryMap("Delete", out var del);
        NativeMethods.prdp_send_key(_handle, 1, ctrl);
        NativeMethods.prdp_send_key(_handle, 1, alt);
        NativeMethods.prdp_send_key(_handle, 1, del);
        NativeMethods.prdp_send_key(_handle, 0, del);
        NativeMethods.prdp_send_key(_handle, 0, alt);
        NativeMethods.prdp_send_key(_handle, 0, ctrl);
        return ValueTask.CompletedTask;
    }

    /// <summary>Not implemented yet — the FreeRDP shim has no dynamic-resolution entry point.</summary>
    public ValueTask<FramebufferResizeResult> ResizeAsync(int width, int height, CancellationToken ct = default) =>
        ValueTask.FromResult(FramebufferResizeResult.NotSent("RDP sessions do not support dynamic desktop resizing yet."));

    /// <summary>
    /// Offers <paramref name="payload"/> to the remote as its clipboard. Safe to call with the same local
    /// text repeatedly: only a change is sent, and text that came from the remote never is - see
    /// <see cref="RdpClipboard"/>. Only plain text is supported. Does nothing if the connection doesn't
    /// share the clipboard.
    /// </summary>
    public ValueTask SendClipboardAsync(ClipboardPayload payload, CancellationToken ct = default)
    {
        lock (_clipboardSendLock)
        {
            if (_handle == 0 || !_shareClipboard || _clipboard.PrepareToSend(payload) is not { } data)
                return ValueTask.CompletedTask;
            NativeMethods.prdp_set_clipboard_text(_handle, data, data.Length);
        }

        _logger.LogDebug("RDP clipboard: offered {Characters} characters to the remote.", payload.Text.Length);
        return ValueTask.CompletedTask;
    }

    public byte[]? CaptureSnapshot()
    {
        lock (_lock) return _fullFrame is null ? null : (byte[])_fullFrame.Clone();
    }

    public void Dispose()
    {
        // First: freeing waits for the shim's thread, which may be waiting for the certificate's answer.
        _givenUp.Cancel();

        nint handle;
        lock (_clipboardSendLock)
        {
            handle = _handle;
            _handle = 0;
        }

        if (handle != 0)
        {
            NativeMethods.prdp_disconnect(handle);
            NativeMethods.prdp_free(handle);
            // The shim can call back until prdp_free returns, so the delegates have to last that long.
            GC.KeepAlive(this);
            _released.TrySetResult();
        }
    }
}
