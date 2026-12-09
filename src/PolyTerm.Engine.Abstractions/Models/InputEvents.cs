namespace PolyTerm.Engine;

/// <summary>A mouse event sent to a graphical-desktop session via <see cref="IFramebufferChannel.SendPointerAsync"/>.</summary>
public sealed class PointerEvent
{
    public required int X { get; init; }
    public required int Y { get; init; }
    public required PointerButton Button { get; init; }
    public required PointerEventKind Kind { get; init; }
}

public enum PointerButton { None, Left, Middle, Right, WheelUp, WheelDown }
public enum PointerEventKind { Move, Press, Release }

/// <summary>A keyboard event sent to a graphical-desktop session via <see cref="IFramebufferChannel.SendKeyAsync"/>.</summary>
public sealed class KeyEvent
{
    /// <summary>Key identifier (not a raw scan code) — the exact symbol set is protocol-defined.</summary>
    public required string KeySymbol { get; init; }
    public required KeyEventKind Kind { get; init; }
    public ModifierKeys Modifiers { get; init; }

    /// <summary>
    /// Set when a key that normally types a character is sent as a key, as for a shortcut: which key on
    /// the keyboard it is, whatever the layout, by its W3C-style name ("C", "Digit1", "BracketLeft").
    /// <see cref="KeySymbol"/> then holds the character on it. A protocol that identifies keys by
    /// position uses this; one that identifies them by character ignores it.
    /// </summary>
    public string? PhysicalKey { get; init; }
}

public enum KeyEventKind { Press, Release }

[Flags]
public enum ModifierKeys
{
    None    = 0,
    Shift   = 1 << 0,
    Control = 1 << 1,
    Alt     = 1 << 2,
    /// <summary>The Windows/Command/Super key.</summary>
    Meta    = 1 << 3,
}

/// <summary>
/// How typed character keys are sent to a graphical-desktop channel (issue #402).
/// </summary>
public enum FramebufferKeyboardMode
{
    /// <summary>Send composed characters as typed text (default; shortcuts still go as physical keys).</summary>
    Unicode = 0,
    /// <summary>Send every physical key press and release as a key position so the remote desktop's layout interprets it.</summary>
    Scancode = 1,
}

/// <summary>
/// Lock-key toggle states synchronized with a remote desktop (matches MS-RDPBCGR
/// <c>TS_SYNC_EVENT</c> / FreeRDP <c>KBD_SYNC_*</c> bit positions).
/// </summary>
[Flags]
public enum LockKeys
{
    None       = 0,
    ScrollLock = 1 << 0,
    NumLock    = 1 << 1,
    CapsLock   = 1 << 2,
}

/// <summary>Pixel format of framebuffer data delivered by an <see cref="IFramebufferChannel"/>.</summary>
public enum FramebufferFormat { Bgra32, Rgba32, Rgb24 }
