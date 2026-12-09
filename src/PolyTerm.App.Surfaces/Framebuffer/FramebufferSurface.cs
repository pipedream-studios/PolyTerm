using System.Globalization;
using System.Runtime.InteropServices;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Input;
using Avalonia.Interactivity;
using Avalonia.Media;
using Avalonia.Media.Imaging;
using Avalonia.Platform;
using Avalonia.Threading;
using PolyTerm.Engine;

namespace PolyTerm.App.Surfaces.Framebuffer;

/// <summary>
/// Avalonia custom control that renders an <see cref="IFramebufferChannel"/>'s pixel updates into a
/// <see cref="WriteableBitmap"/>, and translates pointer/keyboard input back into
/// <see cref="PointerEvent"/>/<see cref="KeyEvent"/> calls. First real consumer of
/// <see cref="SurfaceKind.Framebuffer"/> (VNC today) — same overall shape as
/// <see cref="Terminal.TerminalSurface"/> (owns rendering, translates input), not its content.
/// </summary>
public sealed class FramebufferSurface : Control, IDisposable
{
    public static readonly StyledProperty<IFramebufferChannel?> ChannelProperty =
        AvaloniaProperty.Register<FramebufferSurface, IFramebufferChannel?>(nameof(Channel));

    public IFramebufferChannel? Channel
    {
        get => GetValue(ChannelProperty);
        set => SetValue(ChannelProperty, value);
    }

    public static readonly StyledProperty<ClipboardSync?> ClipboardSyncProperty =
        AvaloniaProperty.Register<FramebufferSurface, ClipboardSync?>(nameof(ClipboardSync));

    /// <summary>The session's clipboard sync, or null if it doesn't share the clipboard.</summary>
    public ClipboardSync? ClipboardSync
    {
        get => GetValue(ClipboardSyncProperty);
        set => SetValue(ClipboardSyncProperty, value);
    }

    /// <summary>
    /// How often the local clipboard is checked while this view has focus. Avalonia has no event for it
    /// changing, and another program can change it without taking focus away.
    /// </summary>
    private static readonly TimeSpan ClipboardCheckInterval = TimeSpan.FromMilliseconds(500);

    private readonly DispatcherTimer _clipboardTimer;
    private IFramebufferChannel? _attachedChannel;
    private WriteableBitmap? _bitmap;
    private readonly object _bitmapLock = new();
    private volatile bool _pendingRender;
    private readonly DispatcherTimer _renderTimer;

    private readonly HeldInput _held = new();

    /// <summary>Whose keyboard rules to follow. Settable so tests can cover each from any OS.</summary>
    internal KeyboardHost KeyboardHost { get; set; } = CharacterKeys.CurrentHost;
    /// <summary>Reads the local lock-key toggle states for Scancode-mode RDP synchronize events. Settable for tests.</summary>
    internal Func<LockKeys?> ReadLocalLockKeys { get; set; } = LocalLockKeys.Read;
    /// <summary>Reads the current input event timestamp in milliseconds (Win32 GetMessageTime on Windows). Settable for tests.</summary>
    internal Func<int> ReadMessageTime { get; set; } = LocalLockKeys.ReadMessageTime;
    /// <summary>Reads currently held X11 dead keys for Linux Scancode rollover recovery. Settable for tests.</summary>
    internal Func<IReadOnlyList<PhysicalKey>> ReadPressedDeadKeys { get; set; } = LocalLockKeys.ReadPressedDeadKeys;
    private const uint AltGrMaxDeltaMs = 16;
    private bool IsScancodeMode => _attachedChannel?.KeyboardMode == FramebufferKeyboardMode.Scancode;
    private bool _lockKeysSyncPending = true;
    private bool _lastKeyWasNumPad;
    private bool _altGrCtrlSuppressed;
    private int _heldBackCtrlTime;
    private readonly HashSet<PhysicalKey> _tappedOnRollover = [];
    private (int X, int Y) _lastRemotePointer;
    private WindowBase? _window;
    private FramebufferTextInputClient? _textInputClient;

    static FramebufferSurface()
    {
        // Only on macOS in Unicode mode, where dead keys need local composition. Elsewhere it would
        // turn input methods on; in Scancode mode dead keys are composed by the remote OS instead.
        TextInputMethodClientRequestedEvent.AddClassHandler<FramebufferSurface>((surface, e) =>
        {
            if (surface.KeyboardHost == KeyboardHost.MacOS && !surface.IsScancodeMode)
                e.Client = surface._textInputClient ??= new FramebufferTextInputClient(surface);
        });
    }

    public FramebufferSurface()
    {
        Focusable = true;
        ClipToBounds = true;
        _renderTimer = new DispatcherTimer(TimeSpan.FromMilliseconds(16), DispatcherPriority.Render,
            (_, _) => { if (_pendingRender) { _pendingRender = false; InvalidateVisual(); } });
        // Not the constructor that takes a callback, which also starts the timer.
        _clipboardTimer = new DispatcherTimer { Interval = ClipboardCheckInterval };
        _clipboardTimer.Tick += (_, _) => SendLocalClipboard();
    }

    // ─── Visual tree lifecycle ────────────────────────────────────────────────

    protected override void OnAttachedToVisualTree(VisualTreeAttachmentEventArgs e)
    {
        base.OnAttachedToVisualTree(e);
        // Coming off screen detaches, and Channel doesn't change when the same view is put back (issue #364).
        if (_attachedChannel is null) Reattach(Channel);
        _renderTimer.Start();
        // The surface keeps focus inside a window that isn't active, so losing focus doesn't cover this.
        _window = TopLevel.GetTopLevel(this) as WindowBase;
        if (_window is not null)
        {
            _window.Activated += OnWindowActivated;
            _window.Deactivated += OnWindowDeactivated;
        }
        ConnectClipboard();
        _clipboardTimer.Start();
        Dispatcher.UIThread.Post(() => Focus(), DispatcherPriority.Loaded);
    }

    protected override void OnDetachedFromVisualTree(VisualTreeAttachmentEventArgs e)
    {
        base.OnDetachedFromVisualTree(e);
        _renderTimer.Stop();
        _clipboardTimer.Stop();
        if (_window is not null)
        {
            _window.Activated -= OnWindowActivated;
            _window.Deactivated -= OnWindowDeactivated;
            _window = null;
        }
        ReleaseHeldInput();
        Detach();
        Dispose();
    }

    /// <summary>Releases the current <see cref="WriteableBitmap"/>, if any. Safe to call more than once — a later <see cref="BlitAndInvalidate"/> just recreates it.</summary>
    public void Dispose()
    {
        lock (_bitmapLock)
        {
            _bitmap?.Dispose();
            _bitmap = null;
        }
    }

    protected override void OnPropertyChanged(AvaloniaPropertyChangedEventArgs change)
    {
        base.OnPropertyChanged(change);
        if (change.Property == ChannelProperty)
            Reattach(change.NewValue as IFramebufferChannel);
        else if (change.Property == ClipboardSyncProperty)
            ConnectClipboard();
    }

    // ─── Clipboard (issue #391) ───────────────────────────────────────────────

    /// <summary>Gives the session's clipboard sync this window's clipboard, once there are both.</summary>
    private void ConnectClipboard()
    {
        if (ClipboardSync is not { } sync || TopLevel.GetTopLevel(this)?.Clipboard is not { } clipboard) return;
        sync.UseClipboard(new AvaloniaLocalClipboard(clipboard));
        SendLocalClipboard();
    }

    /// <summary>
    /// Offers the local clipboard to the remote, but only while this view has focus in the active window:
    /// what's copied while working elsewhere isn't shared until the user comes back.
    /// </summary>
    private void SendLocalClipboard()
    {
        if (ClipboardSync is { } sync && IsFocused && _window is { IsActive: true })
            _ = sync.SendLocalAsync();
    }

    protected override void OnGotFocus(FocusChangedEventArgs e)
    {
        base.OnGotFocus(e);
        SendLocalClipboard();
        _lockKeysSyncPending = true;
        SyncLockKeys();
    }

    private void OnWindowActivated(object? sender, EventArgs e)
    {
        SendLocalClipboard();
        _lockKeysSyncPending = true;
        if (IsFocused) SyncLockKeys();
    }

    private void SyncLockKeys()
    {
        // Only sync in Scancode mode: in Unicode mode characters already carry their resolved case
        // and numpad digits arrive as text, while turning remote CapsLock on causes xrdp to invert
        // the case of Unicode letters (issue #402).
        var channel = _attachedChannel;
        if (channel is null || !IsScancodeMode || ReadLocalLockKeys() is not { } locks) return;
        _ = channel.SyncLockKeysAsync(locks).AsTask();
    }

    private void Reattach(IFramebufferChannel? channel)
    {
        ReleaseHeldInput(); // to the old channel, which is the one that saw the presses
        Detach();
        _attachedChannel = channel;
        _lockKeysSyncPending = true;
        if (channel is null) return;
        channel.RegionUpdated += OnRegionUpdated;
        PaintCurrentFrame(channel); // after subscribing, so no update can fall between the two
        if (IsFocused && _window is { IsActive: true })
            SyncLockKeys();
    }

    /// <summary>
    /// Fills the view with what the remote shows now (issue #364). Updates only cover what changes, so
    /// without this, a view of a session already running (every switch back to its tab builds one) stays
    /// blank wherever the desktop is still.
    /// </summary>
    private void PaintCurrentFrame(IFramebufferChannel channel)
    {
        var width = channel.Width;
        var height = channel.Height;
        // The size and the pixels are read separately, so a resize can come between them.
        if (channel.CaptureSnapshot() is { Length: > 0 } frame && frame.Length == width * height * 4)
            BlitAndInvalidate(new FramebufferRegionUpdatedEventArgs { X = 0, Y = 0, Width = width, Height = height, Data = frame });
    }

    private void Detach()
    {
        if (_attachedChannel is not null)
        {
            _attachedChannel.RegionUpdated -= OnRegionUpdated;
            _attachedChannel = null;
        }
    }

    // ─── Rendering ────────────────────────────────────────────────────────────

    // Raised on an engine thread — marshal to the UI thread before touching the bitmap.
    private void OnRegionUpdated(object? sender, FramebufferRegionUpdatedEventArgs e) =>
        Dispatcher.UIThread.Post(() => BlitAndInvalidate(e));

    private void BlitAndInvalidate(FramebufferRegionUpdatedEventArgs e)
    {
        if (!MemoryMarshal.TryGetArray(e.Data, out var segment) || segment.Array is null)
            return; // shouldn't happen given how VncFramebufferChannel/RdpFreerdpFramebufferChannel construct Data — be defensive

        var channel = _attachedChannel;
        if (channel is null) return; // detached between the event being raised and this UI-thread callback running

        // The bitmap always matches the CHANNEL's full frame size, not this specific region's size —
        // VNC currently always sends region == full frame (its underlying library has no dirty-rect
        // tracking - see VncFramebufferChannel's own comment), but RDP now sends real sub-rectangles,
        // and blitting one at row 0 regardless of e.X/e.Y (the previous behavior here) would have
        // silently overwritten only the top-left corner with garbage-positioned pixel data.
        var fullWidth = Math.Max(1, channel.Width);
        var fullHeight = Math.Max(1, channel.Height);
        // A region sent before the desktop shrank can be wider than it is now, and would run off the bitmap.
        if (e.X < 0 || e.X + e.Width > fullWidth) return;

        lock (_bitmapLock)
        {
            if (_bitmap is null || _bitmap.PixelSize.Width != fullWidth || _bitmap.PixelSize.Height != fullHeight)
            {
                _bitmap?.Dispose();
                _bitmap = new WriteableBitmap(new PixelSize(fullWidth, fullHeight),
                    new Vector(96, 96), PixelFormat.Rgba8888, AlphaFormat.Unpremul);
            }

            using var fb = _bitmap.Lock();
            var srcStride = e.Width * 4;
            var dstColumnOffset = e.X * 4;
            for (var row = 0; row < e.Height; row++)
            {
                var dstY = e.Y + row;
                if (dstY < 0 || dstY >= fullHeight) continue; // defensive - a well-behaved channel never sends an out-of-bounds region
                Marshal.Copy(segment.Array, segment.Offset + row * srcStride,
                    fb.Address + dstY * fb.RowBytes + dstColumnOffset, srcStride);
            }
        }

        _pendingRender = true;
    }

    public override void Render(DrawingContext context)
    {
        base.Render(context);
        WriteableBitmap? bitmap;
        lock (_bitmapLock) bitmap = _bitmap;
        if (bitmap is null) return;
        context.DrawImage(bitmap, new Rect(bitmap.Size), Bounds);
    }

    protected override void OnSizeChanged(SizeChangedEventArgs e)
    {
        base.OnSizeChanged(e);
        if (_attachedChannel is null) return;
        var scaling = TopLevel.GetTopLevel(this)?.RenderScaling ?? 1.0;
        var width  = (int)(e.NewSize.Width * scaling);
        var height = (int)(e.NewSize.Height * scaling);
        if (width < 1 || height < 1) return;
        _ = _attachedChannel.ResizeAsync(width, height).AsTask();
    }

    // ─── Pointer input ────────────────────────────────────────────────────────

    protected override void OnPointerPressed(PointerPressedEventArgs e)
    {
        base.OnPointerPressed(e);
        Focus();
        // Clicking into a remote window (for example after an xrdp login dialog transitions into a
        // fresh desktop session without PolyTerm ever losing focus) re-arms lock-key sync for the
        // next keystroke.
        _lockKeysSyncPending = true;
        ReleaseStaleModifiers(e.KeyModifiers); // first, or the remote reads the click as e.g. Super+click
        SendPointer(e.GetPosition(this), ToPointerButton(e.GetCurrentPoint(this).Properties.PointerUpdateKind), PointerEventKind.Press);
    }

    protected override void OnPointerReleased(PointerReleasedEventArgs e)
    {
        base.OnPointerReleased(e);
        ReleaseStaleModifiers(e.KeyModifiers);
        SendPointer(e.GetPosition(this), ToPointerButton(e.GetCurrentPoint(this).Properties.PointerUpdateKind), PointerEventKind.Release);
    }

    protected override void OnPointerMoved(PointerEventArgs e)
    {
        base.OnPointerMoved(e);
        ReleaseStaleModifiers(e.KeyModifiers);
        SendPointer(e.GetPosition(this), PointerButton.None, PointerEventKind.Move);
    }

    /// <summary>Also raised after every ordinary release, by which point the button is no longer held.</summary>
    protected override void OnPointerCaptureLost(PointerCaptureLostEventArgs e)
    {
        base.OnPointerCaptureLost(e);
        ReleaseHeldButtons();
    }

    /// <summary>VNC has no dedicated wheel message — a wheel tick is sent as an immediate press+release of the wheel "button", the conventional RFB approach.</summary>
    protected override void OnPointerWheelChanged(PointerWheelEventArgs e)
    {
        base.OnPointerWheelChanged(e);
        ReleaseStaleModifiers(e.KeyModifiers);
        var button = e.Delta.Y > 0 ? PointerButton.WheelUp : PointerButton.WheelDown;
        var pos = e.GetPosition(this);
        SendPointer(pos, button, PointerEventKind.Press);
        SendPointer(pos, button, PointerEventKind.Release);
        e.Handled = true;
    }

    private void SendPointer(Point p, PointerButton button, PointerEventKind kind)
    {
        var channel = _attachedChannel;
        if (channel is null) return;
        var (x, y) = ToRemoteCoords(p, channel);
        _lastRemotePointer = (x, y);
        if (button != PointerButton.None || _held.HasButtons)
            PressHeldBackKeys(); // a click, scroll or drag has to see Option as Alt
        if (button is PointerButton.Left or PointerButton.Right or PointerButton.Middle)
        {
            if (kind == PointerEventKind.Press) _held.Press(button);
            else if (kind == PointerEventKind.Release) _held.Release(button);
        }
        _ = channel.SendPointerAsync(new PointerEvent { X = x, Y = y, Button = button, Kind = kind }).AsTask();
    }

    private (int X, int Y) ToRemoteCoords(Point p, IFramebufferChannel channel) =>
        ComputeRemoteCoords(p.X, p.Y, Bounds.Width, Bounds.Height, channel.Width, channel.Height);

    /// <summary>Pure coordinate-scaling/clamping core of <see cref="ToRemoteCoords"/>, extracted (not just made <c>internal</c>, since the original took a live <see cref="Point"/>/<see cref="IFramebufferChannel"/>) so it's unit-testable without a real control/attached channel.</summary>
    internal static (int X, int Y) ComputeRemoteCoords(double pointerX, double pointerY, double boundsWidth, double boundsHeight, int channelWidth, int channelHeight)
    {
        if (boundsWidth <= 0 || boundsHeight <= 0 || channelWidth <= 0 || channelHeight <= 0)
            return (0, 0);
        var x = (int)(pointerX / boundsWidth * channelWidth);
        var y = (int)(pointerY / boundsHeight * channelHeight);
        return (Math.Clamp(x, 0, channelWidth - 1), Math.Clamp(y, 0, channelHeight - 1));
    }

    internal static PointerButton ToPointerButton(PointerUpdateKind kind) => kind switch
    {
        PointerUpdateKind.LeftButtonPressed or PointerUpdateKind.LeftButtonReleased     => PointerButton.Left,
        PointerUpdateKind.RightButtonPressed or PointerUpdateKind.RightButtonReleased   => PointerButton.Right,
        PointerUpdateKind.MiddleButtonPressed or PointerUpdateKind.MiddleButtonReleased => PointerButton.Middle,
        _ => PointerButton.None,
    };

    // ─── Keyboard input ───────────────────────────────────────────────────────

    /// <summary>
    /// Printable characters go through here as an immediate press+release pair — X11 keysyms in the
    /// Latin-1 range (0x00-0xFF) map directly to the character's code point, and beyond that the X11
    /// Unicode keysym convention is <c>0x01000000 + code point</c> (see the X11 keysymdef.h spec).
    /// Non-printable/control keys are handled separately in <see cref="OnKeyDown"/>/<see cref="OnKeyUp"/>,
    /// as are character keys that are part of a shortcut such as Ctrl+C. Those handlers mark the
    /// key-down handled, which stops it typing text here as well.
    /// </summary>
    protected override void OnTextInput(TextInputEventArgs e)
    {
        base.OnTextInput(e);
        var channel = _attachedChannel;
        if (channel is null || string.IsNullOrEmpty(e.Text)) return;
        e.Handled = true;
        // In Scancode mode every character key goes through OnKeyDown/OnKeyUp as a physical key;
        // ignore any text event an OS or IME still raises so characters aren't typed twice (issue #402).
        if (channel.KeyboardMode == FramebufferKeyboardMode.Scancode) return;
        // The remote drops text while it holds Alt, which it does if Option was used for e.g. an arrow key.
        if (KeyboardHost == KeyboardHost.MacOS)
            ReleaseKeys(_held.HoldBackAgain(KeyModifiers.Alt));

        foreach (var c in e.Text)
        {
            var symbol = CharToKeySymbol(c);
            _ = channel.SendKeyAsync(new KeyEvent { KeySymbol = symbol, Kind = KeyEventKind.Press }).AsTask();
            _ = channel.SendKeyAsync(new KeyEvent { KeySymbol = symbol, Kind = KeyEventKind.Release }).AsTask();
        }
    }

    protected override void OnKeyDown(KeyEventArgs e)
    {
        base.OnKeyDown(e);
        var key = ResolveKey(e);
        var isNumPadKey = IsNumPadKey(e.PhysicalKey);
        if (_lockKeysSyncPending || (isNumPadKey && !_lastKeyWasNumPad))
        {
            _lockKeysSyncPending = false;
            // Don't sync right before a lock key itself: the local OS has already toggled it, so
            // syncing first and then forwarding the press would flip the remote twice.
            if (key is not (Key.CapsLock or Key.NumLock or Key.Scroll))
                SyncLockKeys();
        }
        _lastKeyWasNumPad = isNumPadKey;

        // Not for a modifier's own press: X11 reports the state from before it, so it'd look unheld.
        // This runs for every other key, mapped or not, ahead of any text it goes on to type.
        var isModifier = HeldInput.ModifierFor(key) != KeyModifiers.None;
        if (!isModifier)
        {
            ReleaseStaleModifiers(e.KeyModifiers);
            _held.UseHeldBack();
        }

        // Windows reports AltGr as synthetic LeftCtrl followed immediately by RightAlt with the same
        // Win32 message timestamp. Holding back LeftCtrl in Scancode mode lets us discard it when
        // RightAlt arrives within the same tick (so xrdp sees only AltGr, not Ctrl+AltGr), while
        // flushing Control_L for a real Ctrl+RightAlt shortcut, any other key, modifier, or click (issue #402).
        if (KeyboardHost == KeyboardHost.Windows && IsScancodeMode)
        {
            if (key == Key.LeftCtrl)
            {
                if (_attachedChannel is null) return;
                if (_altGrCtrlSuppressed && _held.IsHeld(Key.RightAlt))
                {
                    e.Handled = true;
                    return;
                }
                _altGrCtrlSuppressed = false;
                if (_held.IsHeld(Key.LeftCtrl))
                {
                    SendControlKey(key, e.KeyModifiers, KeyEventKind.Press, e);
                    return;
                }
                if (!_held.IsHeldBack(Key.LeftCtrl))
                    _heldBackCtrlTime = ReadMessageTime();
                _held.HoldBack(Key.LeftCtrl);
                e.Handled = true;
                return;
            }
            if (key == Key.RightAlt)
            {
                if (unchecked((uint)(ReadMessageTime() - _heldBackCtrlTime)) <= AltGrMaxDeltaMs
                    && _held.DiscardHeldBack(Key.LeftCtrl))
                {
                    _altGrCtrlSuppressed = true;
                }
                else
                {
                    PressHeldBackKeys();
                }
            }
            else if (isModifier)
            {
                PressHeldBackKeys();
            }
        }

        if (!ControlKeyMap.ContainsKey(key))
        {
            PressCharacterKey(e);
        }
        else if (KeyboardHost == KeyboardHost.MacOS && !IsScancodeMode && key is Key.LeftAlt or Key.RightAlt)
        {
            if (_attachedChannel is null) return;
            _held.HoldBack(key);
            e.Handled = true;
        }
        else
        {
            if (KeyboardHost == KeyboardHost.Linux && IsScancodeMode
                && key is Key.LeftShift or Key.RightShift or Key.RightAlt
                && !_held.IsHeld(key))
            {
                // If an XFilterEvent-swallowed dead key is still physically down when Shift/AltGr
                // goes down (for example dead '^' followed by Shift+E for 'Ê'), flush the dead key
                // before pressing the modifier so the remote doesn't see a shifted dead key.
                FlushHeldDeadKeys(PhysicalKey.None, e.KeyModifiers);
            }
            if (!isModifier) PressHeldBackKeys(); // e.g. Option+Tab
            SendControlKey(key, e.KeyModifiers, KeyEventKind.Press, e);
        }
    }

    protected override void OnKeyUp(KeyEventArgs e)
    {
        base.OnKeyUp(e);
        var key = ResolveKey(e);
        if (key == Key.LeftCtrl && _altGrCtrlSuppressed)
        {
            _altGrCtrlSuppressed = false;
            e.Handled = true;
            return;
        }

        if (_tappedOnRollover.Remove(e.PhysicalKey))
        {
            e.Handled = true;
            return;
        }

        if (KeyboardHost == KeyboardHost.Linux && IsScancodeMode
            && key is Key.LeftShift or Key.RightShift or Key.RightAlt
            && _held.IsHeld(key))
        {
            // If a shifted/AltGr dead key is still physically down when the modifier comes up
            // (for example Shift+'=' for dead grave, releasing Shift before '='), flush the dead
            // key while the modifier is still held on the remote.
            FlushHeldDeadKeys(PhysicalKey.None, e.KeyModifiers);
        }

        if (ReleaseCharacterKey(e.PhysicalKey, e.KeyModifiers))
        {
            e.Handled = true;
        }
        else if (KeyboardHost == KeyboardHost.Linux && IsScancodeMode
                 && !ControlKeyMap.ContainsKey(key)
                 && CharacterKeys.All.Contains(e.PhysicalKey)
                 && e.KeyModifiers is KeyModifiers.None or KeyModifiers.Shift)
        {
            // Avalonia's X11 event loop passes KeyPress through XFilterEvent, which consumes dead keys
            // and their completing key before OnKeyDown ever fires; KeyRelease is not filtered, so
            // flush any still-held filtered dead key first (preserving press order on rollover) and
            // then synthesize a press+release for this key (issue #402).
            if (_lockKeysSyncPending)
            {
                _lockKeysSyncPending = false;
                SyncLockKeys();
            }
            ReleaseStaleModifiers(e.KeyModifiers);
            FlushHeldDeadKeys(e.PhysicalKey, e.KeyModifiers);
            TapFilteredCharacterKey(e);
        }

        if (_held.ReleaseHeldBack(key) is { } tapped)
        {
            e.Handled = true;
            if (tapped) // Option on its own, or LeftCtrl on its own (Windows Scancode mode)
            {
                SendControlKey(key, e.KeyModifiers, KeyEventKind.Press, e);
                SendControlKey(key, e.KeyModifiers, KeyEventKind.Release, e);
            }
        }
        else
        {
            SendControlKey(key, e.KeyModifiers, KeyEventKind.Release, e);
        }
        // macOS raises one key-up for a pair of modifier keys, once both are up, and names only the
        // last. With both Shifts down, for example, this is where the other one gets released.
        if (HeldInput.ModifierFor(key) != KeyModifiers.None)
            ReleaseStaleModifiers(e.KeyModifiers);
    }

    /// <summary>
    /// Resolves the logical key for <paramref name="e"/>. In Scancode mode, maps physical modifier keys
    /// whose logical key is <see cref="Key.None"/> (such as Linux X11's <c>ISO_Level3_Shift</c> / AltGr)
    /// so they still reach the remote as the corresponding modifier scancode.
    /// </summary>
    private Key ResolveKey(KeyEventArgs e)
    {
        if (e.Key != Key.None || !IsScancodeMode) return e.Key;
        return e.PhysicalKey switch
        {
            PhysicalKey.AltLeft      => Key.LeftAlt,
            PhysicalKey.AltRight     => Key.RightAlt,
            PhysicalKey.ShiftLeft    => Key.LeftShift,
            PhysicalKey.ShiftRight   => Key.RightShift,
            PhysicalKey.ControlLeft  => Key.LeftCtrl,
            PhysicalKey.ControlRight => Key.RightCtrl,
            PhysicalKey.MetaLeft     => Key.LWin,
            PhysicalKey.MetaRight    => Key.RWin,
            _ => Key.None,
        };
    }

    private void SendControlKey(Key key, KeyModifiers modifiers, KeyEventKind kind, RoutedEventArgs e)
    {
        var channel = _attachedChannel;
        if (channel is null || !ControlKeyMap.TryGetValue(key, out var symbol)) return;
        e.Handled = true;
        if (kind == KeyEventKind.Press) _held.Press(key);
        else _held.Release(key);
        _ = channel.SendKeyAsync(new KeyEvent { KeySymbol = symbol, Kind = kind, Modifiers = ToModifiers(modifiers) }).AsTask();
    }

    // ─── Shortcuts on character keys (issue #398) ─────────────────────────────

    /// <summary>
    /// Sends a character key as a physical key when the channel is in Scancode mode (issue #402) or
    /// when it's part of a shortcut in Unicode mode (issue #398); otherwise leaves it to type its text.
    /// </summary>
    private void PressCharacterKey(KeyEventArgs e)
    {
        var channel = _attachedChannel;
        if (channel is null || IsAppShortcut(e.Key, e.KeyModifiers)) return;

        string keySymbol;
        if (channel.KeyboardMode == FramebufferKeyboardMode.Scancode)
        {
            if (!CharacterKeys.All.Contains(e.PhysicalKey)) return;
            var character = CharacterKeys.CharacterFor(e.Key, e.PhysicalKey, e.KeySymbol, e.KeyModifiers.HasFlag(KeyModifiers.Shift));
            keySymbol = character is { } c ? CharToKeySymbol(c) : "";
        }
        else
        {
            if (!CharacterKeys.SendsAsKey(e.PhysicalKey, e.KeyModifiers, e.KeySymbol, KeyboardHost)
                || CharacterKeys.CharacterFor(e.Key, e.PhysicalKey, e.KeySymbol, e.KeyModifiers.HasFlag(KeyModifiers.Shift)) is not { } character)
            {
                // It types text now, e.g. auto-repeating after Ctrl came up, so it isn't down as a key any more.
                ReleaseCharacterKey(e.PhysicalKey, e.KeyModifiers);
                return;
            }
            keySymbol = CharToKeySymbol(character);
        }

        e.Handled = true;
        PressHeldBackKeys(); // Option is part of this shortcut, e.g. Ctrl+Option+T
        var symbol = _held.PressCharacter(e.PhysicalKey, keySymbol);
        SendCharacterKey(channel, e.PhysicalKey, symbol, KeyEventKind.Press, e.KeyModifiers);
        // macOS may not report a key-up while Command is down, so the key is let go straight away.
        if (KeyboardHost == KeyboardHost.MacOS && e.KeyModifiers.HasFlag(KeyModifiers.Meta))
            ReleaseCharacterKey(e.PhysicalKey, e.KeyModifiers);
    }

    private bool ReleaseCharacterKey(PhysicalKey key, KeyModifiers modifiers)
    {
        var channel = _attachedChannel;
        if (channel is null || _held.ReleaseCharacter(key) is not { } symbol) return false;
        SendCharacterKey(channel, key, symbol, KeyEventKind.Release, modifiers);
        return true;
    }

    private void FlushHeldDeadKeys(PhysicalKey excluding, KeyModifiers modifiers)
    {
        var channel = _attachedChannel;
        if (channel is null) return;
        foreach (var deadKey in ReadPressedDeadKeys())
        {
            if (deadKey == excluding || _held.IsCharacterHeld(deadKey) || !_tappedOnRollover.Add(deadKey))
                continue;
            var character = CharacterKeys.CharacterFor(Key.None, deadKey, null, modifiers.HasFlag(KeyModifiers.Shift));
            var symbol = character is { } c ? CharToKeySymbol(c) : "";
            SendCharacterKey(channel, deadKey, symbol, KeyEventKind.Press, modifiers);
            SendCharacterKey(channel, deadKey, symbol, KeyEventKind.Release, modifiers);
        }
    }

    private void TapFilteredCharacterKey(KeyEventArgs e)
    {
        var channel = _attachedChannel;
        if (channel is null || IsAppShortcut(e.Key, e.KeyModifiers)) return;
        var character = CharacterKeys.CharacterFor(e.Key, e.PhysicalKey, e.KeySymbol, e.KeyModifiers.HasFlag(KeyModifiers.Shift));
        var symbol = character is { } c ? CharToKeySymbol(c) : "";
        e.Handled = true;
        SendCharacterKey(channel, e.PhysicalKey, symbol, KeyEventKind.Press, e.KeyModifiers);
        SendCharacterKey(channel, e.PhysicalKey, symbol, KeyEventKind.Release, e.KeyModifiers);
    }

    private static void SendCharacterKey(IFramebufferChannel channel, PhysicalKey key, string symbol,
        KeyEventKind kind, KeyModifiers modifiers) =>
        _ = channel.SendKeyAsync(new KeyEvent
        {
            KeySymbol = symbol, PhysicalKey = key.ToString(), Kind = kind, Modifiers = ToModifiers(modifiers),
        }).AsTask();

    private static bool IsNumPadKey(PhysicalKey key) => key is
        PhysicalKey.NumPad0 or PhysicalKey.NumPad1 or PhysicalKey.NumPad2 or PhysicalKey.NumPad3 or
        PhysicalKey.NumPad4 or PhysicalKey.NumPad5 or PhysicalKey.NumPad6 or PhysicalKey.NumPad7 or
        PhysicalKey.NumPad8 or PhysicalKey.NumPad9 or PhysicalKey.NumPadDecimal;

    /// <summary>PolyTerm's own window shortcuts (<c>MainWindow.OnKeyDown</c>), which keep working while a remote desktop has focus.</summary>
    private static bool IsAppShortcut(Key key, KeyModifiers modifiers) =>
        modifiers == (KeyModifiers.Control | KeyModifiers.Shift) && key is Key.K or Key.P;

    // ─── Releasing held input (issue #368) ────────────────────────────────────

    protected override void OnLostFocus(FocusChangedEventArgs e)
    {
        base.OnLostFocus(e);
        ReleaseHeldInput();
    }

    private void OnWindowDeactivated(object? sender, EventArgs e) => ReleaseHeldInput();

    /// <summary>Releases everything the remote still thinks is down, for when the real releases may not reach this surface.</summary>
    private void ReleaseHeldInput()
    {
        _altGrCtrlSuppressed = false;
        _tappedOnRollover.Clear();
        ReleaseHeldButtons(); // buttons before keys, so a modified drag ends still modified
        ReleaseHeldCharacters(); // and character keys before the modifiers held with them
        ReleaseKeys(_held.TakeKeys());
    }

    private void ReleaseHeldCharacters()
    {
        var characters = _held.TakeCharacters();
        var channel = _attachedChannel;
        if (channel is null) return;
        foreach (var (key, symbol) in characters)
            SendCharacterKey(channel, key, symbol, KeyEventKind.Release, KeyModifiers.None);
    }

    /// <summary>Releases modifiers that were let go without a key-up reaching this surface, e.g. one taken by a system shortcut.</summary>
    private void ReleaseStaleModifiers(KeyModifiers reported) =>
        ReleaseKeys(_held.TakeModifiersNotDown(reported,
            HeldInput.ReliableModifiers(KeyboardHost == KeyboardHost.MacOS)));

    private void PressHeldBackKeys()
    {
        var channel = _attachedChannel;
        if (channel is null) return;
        foreach (var key in _held.TakeHeldBackToPress())
            _ = channel.SendKeyAsync(new KeyEvent { KeySymbol = ControlKeyMap[key], Kind = KeyEventKind.Press }).AsTask();
    }

    private void ReleaseKeys(IReadOnlyList<Key> keys)
    {
        var channel = _attachedChannel;
        if (channel is null) return;
        foreach (var key in keys)
            _ = channel.SendKeyAsync(new KeyEvent { KeySymbol = ControlKeyMap[key], Kind = KeyEventKind.Release }).AsTask();
    }

    private void ReleaseHeldButtons()
    {
        var buttons = _held.TakeButtons();
        var channel = _attachedChannel;
        if (channel is null) return;
        var (x, y) = _lastRemotePointer;
        foreach (var button in buttons)
            _ = channel.SendPointerAsync(new PointerEvent { X = x, Y = y, Button = button, Kind = PointerEventKind.Release }).AsTask();
    }

    internal static string CharToKeySymbol(char c) =>
        ((int)(c <= 0xFF ? c : 0x01000000 + c)).ToString(CultureInfo.InvariantCulture);

    /// <summary>
    /// Non-printable/control keys only — printable characters go through <see cref="OnTextInput"/>
    /// instead. Verified against Avalonia 11.2.7's actual <see cref="Key"/> enum: <c>Return</c>/<c>Enter</c>,
    /// <c>PageUp</c>/<c>Prior</c>, <c>PageDown</c>/<c>Next</c>, and <c>PrintScreen</c>/<c>Snapshot</c> are
    /// aliases sharing the same underlying value — only one of each pair is listed here, since a
    /// dictionary initializer with both throws at class-load time.
    /// </summary>
    internal static readonly Dictionary<Key, string> ControlKeyMap = new()
    {
        [Key.Enter] = "Return",
        [Key.Back] = "BackSpace",
        [Key.Escape] = "Escape",
        [Key.Tab] = "Tab",
        [Key.Up] = "Up", [Key.Down] = "Down", [Key.Left] = "Left", [Key.Right] = "Right",
        [Key.Home] = "Home", [Key.End] = "End",
        [Key.PageUp] = "Prior", [Key.PageDown] = "Next",
        [Key.Insert] = "Insert", [Key.Delete] = "Delete",
        [Key.LeftShift] = "Shift_L", [Key.RightShift] = "Shift_R",
        [Key.LeftCtrl] = "Control_L", [Key.RightCtrl] = "Control_R",
        [Key.LeftAlt] = "Alt_L", [Key.RightAlt] = "Alt_R",
        [Key.LWin] = "Super_L", [Key.RWin] = "Super_R",
        [Key.CapsLock] = "Caps_Lock", [Key.NumLock] = "Num_Lock", [Key.Scroll] = "Scroll_Lock",
        [Key.F1] = "F1", [Key.F2] = "F2", [Key.F3] = "F3", [Key.F4] = "F4",
        [Key.F5] = "F5", [Key.F6] = "F6", [Key.F7] = "F7", [Key.F8] = "F8",
        [Key.F9] = "F9", [Key.F10] = "F10", [Key.F11] = "F11", [Key.F12] = "F12",
        [Key.PrintScreen] = "Print", [Key.Pause] = "Pause",
    };

    internal static ModifierKeys ToModifiers(KeyModifiers mods)
    {
        var result = ModifierKeys.None;
        if (mods.HasFlag(KeyModifiers.Shift)) result |= ModifierKeys.Shift;
        if (mods.HasFlag(KeyModifiers.Control)) result |= ModifierKeys.Control;
        if (mods.HasFlag(KeyModifiers.Alt)) result |= ModifierKeys.Alt;
        if (mods.HasFlag(KeyModifiers.Meta)) result |= ModifierKeys.Meta;
        return result;
    }
}
