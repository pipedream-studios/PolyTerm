using System.Collections.Immutable;
using System.Runtime.InteropServices;
using MarcusW.VncClient;
using MarcusW.VncClient.Output;
using MarcusW.VncClient.Protocol.Implementation.MessageTypes.Outgoing;
using MarcusW.VncClient.Protocol.MessageTypes;
using MarcusW.VncClient.Rendering;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Logging.Abstractions;
using PolyTerm.Engine;

namespace PolyTerm.Protocols.Vnc;

/// <summary>
/// Bridges <see cref="MarcusW.VncClient"/>'s <see cref="IRenderTarget"/> (the library's own pixel-buffer
/// callback interface) to our <see cref="IFramebufferChannel"/>. Deliberately reimplemented from scratch
/// rather than reusing the library's own <c>MarcusW.VncClient.Avalonia</c> package (which ships a
/// working <c>VncView</c>/<c>RfbRenderTarget</c> Avalonia control that does this exact job) — using
/// that would mean <c>PolyTerm.Protocols.Vnc</c> takes an Avalonia dependency and <c>IFramebufferChannel</c>
/// stays a dead, unused abstraction for VNC specifically. Confirmed via the library's own real source
/// (<c>RfbRenderTarget.GrabFramebufferReference</c>/<c>AvaloniaFramebufferReference</c> on GitHub) that
/// there's no per-region dirty-rect tracking anywhere in the library either — every update, however
/// small, triggers a full-buffer repaint via <c>InvalidateVisual()</c>. This mirrors that exact
/// behavior: every <see cref="IFramebufferReference"/> grab+dispose cycle raises <see cref="RegionUpdated"/>
/// for the whole current framebuffer, not a computed sub-rectangle.
/// </summary>
internal sealed class VncFramebufferChannel : IFramebufferChannel, IRenderTarget, IOutputHandler, IDisposable
{
    /// <summary>
    /// R at bit-shift 0, G at 8, B at 16, A at 24 — in little-endian memory this lays out as bytes
    /// [R,G,B,A], matching <see cref="FramebufferFormat.Rgba32"/>'s contract and Avalonia's
    /// <c>PixelFormat.Rgba8888</c> memory-byte-order convention that <c>FramebufferSurface</c> blits
    /// against. Deliberately NOT <see cref="PixelFormat.Plain"/> (R:24,G:16,B:8,A:0): confirmed via a
    /// real end-to-end test against a fake RFB server (<c>VncPixelFormatTests</c>) that Plain's
    /// bit-shift convention produces bytes in [A,B,G,R] order once written to little-endian memory —
    /// a genuine, confirmed color-scrambling bug this custom format fixes, not just a naming choice.
    /// </summary>
    private static readonly PixelFormat TargetFormat =
        new("PolyTermRgba32", bitsPerPixel: 32, depth: 32, bigEndian: false, trueColor: true, hasAlpha: true,
            redMax: 255, greenMax: 255, blueMax: 255, alphaMax: 255,
            redShift: 0, greenShift: 8, blueShift: 16, alphaShift: 24);

    private readonly object _bufferLock = new();
    private readonly VncClipboard _clipboard = new();
    private readonly bool _shareClipboard;
    private readonly ILogger _logger;
    private byte[]? _buffer;
    private GCHandle _handle;
    private int _width;
    private int _height;

    public VncFramebufferChannel(bool shareClipboard = true, ILogger? logger = null)
    {
        _shareClipboard = shareClipboard;
        _logger = logger ?? NullLogger.Instance;
    }

    /// <summary>Set by <see cref="VncSession"/> once <c>VncClient.ConnectAsync</c> returns — null until then.</summary>
    public RfbConnection? Connection { get; set; }

    /// <summary>Tracks all currently-held mouse buttons — the RFB protocol's PointerEvent message always carries the full current button state, not just what changed.</summary>
    private MouseButtons _heldButtons = MouseButtons.None;

    public FramebufferFormat Format => FramebufferFormat.Rgba32;
    public int Width  { get { lock (_bufferLock) return _width; } }
    public int Height { get { lock (_bufferLock) return _height; } }

    public event EventHandler<FramebufferRegionUpdatedEventArgs>? RegionUpdated;

    public bool SharesClipboard => _shareClipboard;

    /// <summary>
    /// New text was copied on the remote (issue #393), with this platform's line endings. Raised on
    /// the receive-loop thread, which closing the connection waits for — handlers must not block on
    /// anything that could be closing or disposing this channel.
    /// </summary>
    public event EventHandler<ClipboardPayload>? ClipboardReceived;

    // ── IOutputHandler (called by MarcusW.VncClient on its receive-loop thread) ──────────────────

    public void RingBell() { }

    public void HandleServerClipboardUpdate(string text)
    {
        if (!_shareClipboard) return;
        try
        {
            if (_clipboard.Receive(text) is not { } payload) return;
            // The length only — clipboard text is often a password.
            _logger.LogDebug("VNC clipboard: received {Characters} characters from the remote.", payload.Text.Length);
            ClipboardReceived?.Invoke(this, payload);
        }
        catch (Exception ex)
        {
            _logger.LogError(ex, "VNC clipboard: handling text from the remote failed.");
        }
    }

    // ── IRenderTarget (called by MarcusW.VncClient on its own background thread) ──────────────────

    public IFramebufferReference GrabFramebufferReference(Size size, IImmutableSet<Screen> layout)
    {
        lock (_bufferLock)
        {
            if (_buffer is null || _width != size.Width || _height != size.Height)
            {
                if (_handle.IsAllocated) _handle.Free();
                _width  = size.Width;
                _height = size.Height;
                _buffer = new byte[Math.Max(1, _width) * Math.Max(1, _height) * 4]; // RGBA32, tightly packed
                _handle = GCHandle.Alloc(_buffer, GCHandleType.Pinned);
            }

            return new VncFramebufferReference(_handle.AddrOfPinnedObject(), size, TargetFormat, OnFramebufferReleased);
        }
    }

    private void OnFramebufferReleased()
    {
        byte[] snapshot;
        int w, h;
        lock (_bufferLock)
        {
            if (_buffer is null) return;
            w = _width;
            h = _height;
            snapshot = (byte[])_buffer.Clone(); // copy out — the pinned buffer gets reused/overwritten by the next grab
        }
        RegionUpdated?.Invoke(this, new FramebufferRegionUpdatedEventArgs { X = 0, Y = 0, Width = w, Height = h, Data = snapshot });
    }

    // ── IFramebufferChannel (called by the App layer) ─────────────────────────────────────────────

    public ValueTask SendPointerAsync(PointerEvent e, CancellationToken ct = default)
    {
        var connection = Connection;
        if (connection is null) return ValueTask.CompletedTask;

        var button = e.Button switch
        {
            PointerButton.Left        => MouseButtons.Left,
            PointerButton.Middle      => MouseButtons.Middle,
            PointerButton.Right       => MouseButtons.Right,
            PointerButton.WheelUp     => MouseButtons.WheelUp,
            PointerButton.WheelDown   => MouseButtons.WheelDown,
            _                         => MouseButtons.None,
        };

        _heldButtons = e.Kind switch
        {
            PointerEventKind.Press   => _heldButtons | button,
            PointerEventKind.Release => _heldButtons & ~button,
            _                        => _heldButtons, // Move: carry whatever's already held
        };

        EnqueueInput(connection, new PointerEventMessage(new Position(e.X, e.Y), _heldButtons), ct);
        return ValueTask.CompletedTask;
    }

    public ValueTask SendKeyAsync(KeyEvent e, CancellationToken ct = default)
    {
        var connection = Connection;
        if (connection is null || !Enum.TryParse<KeySymbol>(e.KeySymbol, out var symbol))
            return ValueTask.CompletedTask;

        EnqueueInput(connection, new KeyEventMessage(e.Kind == KeyEventKind.Press, symbol), ct);
        return ValueTask.CompletedTask;
    }

    /// <summary>
    /// RFB has no dedicated "send Ctrl+Alt+Del" message — real VNC clients' equivalent button just
    /// sends the same three keys a physical keypress would generate, in order: press Ctrl, press Alt,
    /// press Delete, then release in reverse. Unlike RDP (see <c>RdpFreerdpFramebufferChannel</c>'s own
    /// implementation), nothing OS-level intercepts this at the protocol level, so plain key events
    /// genuinely are the correct mechanism here, not a workaround.
    /// </summary>
    public ValueTask SendCtrlAltDeleteAsync(CancellationToken ct = default)
    {
        var connection = Connection;
        if (connection is null) return ValueTask.CompletedTask;

        EnqueueInput(connection, new KeyEventMessage(true, KeySymbol.Control_L), ct);
        EnqueueInput(connection, new KeyEventMessage(true, KeySymbol.Alt_L), ct);
        EnqueueInput(connection, new KeyEventMessage(true, KeySymbol.Delete), ct);
        EnqueueInput(connection, new KeyEventMessage(false, KeySymbol.Delete), ct);
        EnqueueInput(connection, new KeyEventMessage(false, KeySymbol.Alt_L), ct);
        EnqueueInput(connection, new KeyEventMessage(false, KeySymbol.Control_L), ct);
        return ValueTask.CompletedTask;
    }

    /// <summary>
    /// Queues a mouse or keyboard message, dropping it if the connection is going away (issue #374).
    /// The library doesn't guard this: while it closes a connection, or cleans one up after it drops,
    /// the sender is still attached but its queue is already completed or disposed, so queuing throws
    /// <see cref="InvalidOperationException"/> (or its subclass <see cref="ObjectDisposedException"/>).
    /// It also reads the sender twice, so clearing it in between throws <see cref="NullReferenceException"/>.
    /// Input is queued from the UI thread, where an escaping exception ends the app. The connection's
    /// state can't be checked instead: it still says connected for part of that time.
    /// </summary>
    private static void EnqueueInput<TMessageType>(RfbConnection connection, IOutgoingMessage<TMessageType> message, CancellationToken ct)
        where TMessageType : class, IOutgoingMessageType
    {
        try
        {
            connection.EnqueueMessage(message, ct);
        }
        catch (Exception ex) when (ex is InvalidOperationException or NullReferenceException)
        {
            // There's nowhere left to send it.
        }
    }

    /// <summary>
    /// Requests a single-screen desktop resize via RFB <c>SetDesktopSize</c> (the optional
    /// <c>ExtendedDesktopSize</c> extension). Reports whether a request was actually queued, returning
    /// <see cref="FramebufferResizeResult.NotSent"/> when dimensions are out of RFB's 16-bit range,
    /// when disconnected, when the server has not advertised <c>ExtendedDesktopSize</c>, when the
    /// desktop does not have exactly one screen, or when queuing fails as the connection closes. Even
    /// when sent, the server may still refuse or ignore the request.
    /// </summary>
    public ValueTask<FramebufferResizeResult> ResizeAsync(int width, int height, CancellationToken ct = default)
    {
        if (width is < 1 or > ushort.MaxValue || height is < 1 or > ushort.MaxValue)
            return ValueTask.FromResult(FramebufferResizeResult.NotSent(
                $"Invalid desktop size {width}x{height} — width and height must be between 1 and {ushort.MaxValue}."));

        var connection = Connection;
        if (connection is null || connection.ConnectionState != ConnectionState.Connected)
            return ValueTask.FromResult(FramebufferResizeResult.NotSent("VNC session is not connected."));

        if (!connection.DesktopIsResizable)
            return ValueTask.FromResult(FramebufferResizeResult.NotSent(
                "The VNC server does not support dynamic desktop resizing (ExtendedDesktopSize)."));

        var layout = connection.RemoteFramebufferLayout;
        if (layout.Count == 0)
            return ValueTask.FromResult(FramebufferResizeResult.NotSent(
                "The VNC server has not reported a screen layout yet."));
        if (layout.Count != 1)
            return ValueTask.FromResult(FramebufferResizeResult.NotSent(
                $"VNC resize only supports single-screen desktops (this session has {layout.Count} screens)."));

        var newSize = new Size(width, height);
        var message = new SetDesktopSizeMessage((currentSize, currentLayout) =>
        {
            if (currentLayout.Count != 1) return (currentSize, currentLayout);
            var screen = currentLayout.Single();
            var resized = new Screen(screen.Id, new Rectangle(Position.Origin, newSize), screen.Flags);
            return (newSize, ImmutableHashSet.Create(resized));
        });

        try
        {
            if (!connection.EnqueueMessage(message, ct))
                return ValueTask.FromResult(FramebufferResizeResult.NotSent("VNC session has no active connection to send the resize request on."));
        }
        catch (Exception ex) when (ex is InvalidOperationException or NullReferenceException)
        {
            return ValueTask.FromResult(FramebufferResizeResult.NotSent($"Could not queue VNC resize request: {ex.Message}"));
        }

        return ValueTask.FromResult(FramebufferResizeResult.RequestSent);
    }

    /// <summary>
    /// Sends <paramref name="payload"/> to the remote via RFB <c>ClientCutText</c> (issue #393). Safe
    /// to call repeatedly with unchanged text: only new plain text is sent, and text that came from
    /// the remote is never echoed back. Does nothing when clipboard sharing is off or disconnected.
    /// </summary>
    public ValueTask SendClipboardAsync(ClipboardPayload payload, CancellationToken ct = default)
    {
        var connection = Connection;
        if (!_shareClipboard || connection is null || _clipboard.PrepareToSend(payload) is not { } bytes)
            return ValueTask.CompletedTask;

        EnqueueInput(connection, new ClientCutTextMessage(bytes), ct);
        _logger.LogDebug("VNC clipboard: sent {Bytes} bytes to the remote.", bytes.Length);
        return ValueTask.CompletedTask;
    }

    /// <summary>Clones the current pinned framebuffer — a defensive copy is required since the pinned buffer is reused/overwritten by the next incoming update.</summary>
    public byte[]? CaptureSnapshot()
    {
        lock (_bufferLock) return _buffer is null ? null : (byte[])_buffer.Clone();
    }

    public void Dispose()
    {
        lock (_bufferLock)
        {
            if (_handle.IsAllocated) _handle.Free();
            _buffer = null;
        }
    }

    private sealed class VncFramebufferReference : IFramebufferReference
    {
        private readonly Action _onDispose;
        private bool _disposed;

        public IntPtr Address { get; }
        public Size Size { get; }
        public PixelFormat Format { get; }
        public double HorizontalDpi => 96.0;
        public double VerticalDpi => 96.0;

        public VncFramebufferReference(IntPtr address, Size size, PixelFormat format, Action onDispose)
        {
            Address    = address;
            Size       = size;
            Format     = format;
            _onDispose = onDispose;
        }

        public void Dispose()
        {
            if (_disposed) return;
            _disposed = true;
            _onDispose();
        }
    }
}
