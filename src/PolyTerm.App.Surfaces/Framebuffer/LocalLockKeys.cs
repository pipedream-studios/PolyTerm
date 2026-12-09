using System.Runtime.InteropServices;
using Avalonia.Input;
using PolyTerm.Engine;

namespace PolyTerm.App.Surfaces.Framebuffer;

/// <summary>
/// Reads the local computer's lock-key toggle states (CapsLock, NumLock, ScrollLock) so Scancode-mode
/// RDP sessions can be synchronized on focus and input (issue #402). Returns <see langword="null"/>
/// if the state can't be read (for example on a headless or non-X11 Linux display), so the caller
/// skips syncing instead of sending a guess.
/// </summary>
internal static partial class LocalLockKeys
{
    public static LockKeys? Read()
    {
        try
        {
            if (OperatingSystem.IsWindows()) return ReadWindows();
            if (OperatingSystem.IsMacOS()) return ReadMacOS();
            if (OperatingSystem.IsLinux()) return ReadLinuxX11();
        }
        catch (DllNotFoundException) { }
        catch (EntryPointNotFoundException) { }
        return null;
    }

    private static LockKeys ReadWindows()
    {
        var locks = LockKeys.None;
        if ((GetKeyState(0x14) & 1) != 0) locks |= LockKeys.CapsLock;   // VK_CAPITAL
        if ((GetKeyState(0x90) & 1) != 0) locks |= LockKeys.NumLock;    // VK_NUMLOCK
        if ((GetKeyState(0x91) & 1) != 0) locks |= LockKeys.ScrollLock; // VK_SCROLL
        return locks;
    }

    private static LockKeys ReadMacOS()
    {
        // kCGEventSourceStateCombinedSessionState = 0; kCGEventFlagMaskAlphaShift = 0x10000.
        // macOS keyboards have no NumLock toggle — their numeric keypad always produces digits,
        // so report NumLock on to keep remote number-pad digits working.
        var flags = CGEventSourceFlagsState(0);
        var locks = LockKeys.NumLock;
        if ((flags & 0x00010000UL) != 0) locks |= LockKeys.CapsLock;
        return locks;
    }

    private static LockKeys? ReadLinuxX11()
    {
        var display = XOpenDisplay(0);
        if (display == 0) return null;
        try
        {
            const uint XkbUseCoreKbd = 0x0100;
            if (XkbGetState(display, XkbUseCoreKbd, out var state) != 0)
                return null;

            var numMask = XkbKeysymToModifiers(display, 0xff7f); // XK_Num_Lock
            if (numMask == 0) numMask = 0x10; // standard Mod2Mask fallback
            var scrollMask = XkbKeysymToModifiers(display, 0xff14); // XK_Scroll_Lock

            var locks = LockKeys.None;
            if ((state.LockedMods & 0x02) != 0) locks |= LockKeys.CapsLock; // LockMask
            if ((state.LockedMods & numMask) != 0) locks |= LockKeys.NumLock;
            if (scrollMask != 0 && (state.LockedMods & scrollMask) != 0) locks |= LockKeys.ScrollLock;
            return locks;
        }
        finally
        {
            _ = XCloseDisplay(display);
        }
    }

    /// <summary>
    /// On Linux X11, returns every writing-system <see cref="PhysicalKey"/> currently held down on
    /// the X server whose XKB mapping has a dead-key keysym (<c>XK_dead_*</c>, <c>0xFE50..0xFE9F</c>)
    /// in the active keyboard layout group. Used in Scancode mode to flush a still-held dead key
    /// ahead of a completing key (or modifier change) when <c>XFilterEvent</c> swallowed both presses
    /// and the completing key came up first (issue #402).
    /// </summary>
    public static IReadOnlyList<PhysicalKey> ReadPressedDeadKeys()
    {
        if (!OperatingSystem.IsLinux()) return [];
        try
        {
            return ReadLinuxX11PressedDeadKeys();
        }
        catch (DllNotFoundException) { }
        catch (EntryPointNotFoundException) { }
        return [];
    }

    private static unsafe IReadOnlyList<PhysicalKey> ReadLinuxX11PressedDeadKeys()
    {
        var display = XOpenDisplay(0);
        if (display == 0) return [];
        try
        {
            var keymap = stackalloc byte[32];
            _ = XQueryKeymap(display, keymap);

            List<PhysicalKey>? result = null;
            var groupRead = false;
            var group = 0;

            foreach (var (keycode, physicalKey) in LinuxWritingSystemKeycodes)
            {
                if ((keymap[keycode >> 3] & (1 << (keycode & 7))) == 0)
                    continue;

                if (!groupRead)
                {
                    groupRead = true;
                    const uint XkbUseCoreKbd = 0x0100;
                    if (XkbGetState(display, XkbUseCoreKbd, out var state) == 0)
                        group = state.Group;
                }

                if (IsDeadKey(display, keycode, group))
                    (result ??= []).Add(physicalKey);
            }

            return result is null ? [] : result;
        }
        finally
        {
            _ = XCloseDisplay(display);
        }
    }

    private static bool IsDeadKey(nint display, byte keycode, int group)
    {
        for (var level = 0; level < 4; level++)
        {
            var keysym = XkbKeycodeToKeysym(display, keycode, group, level);
            if (keysym is >= 0xFE50 and <= 0xFE9F) // XK_dead_grave .. XK_dead_*
                return true;
        }
        return false;
    }

    // X11 evdev keycodes matching Avalonia 12.2.1's X11KeyTransform.s_physicalKeyFromScanCode
    // writing-system keys (every physical key that can carry a dead-key keysym).
    private static readonly (byte Keycode, PhysicalKey Key)[] LinuxWritingSystemKeycodes =
    [
        (0x31, PhysicalKey.Backquote), (0x33, PhysicalKey.Backslash), (0x22, PhysicalKey.BracketLeft),
        (0x23, PhysicalKey.BracketRight), (0x3B, PhysicalKey.Comma), (0x13, PhysicalKey.Digit0),
        (0x0A, PhysicalKey.Digit1), (0x0B, PhysicalKey.Digit2), (0x0C, PhysicalKey.Digit3),
        (0x0D, PhysicalKey.Digit4), (0x0E, PhysicalKey.Digit5), (0x0F, PhysicalKey.Digit6),
        (0x10, PhysicalKey.Digit7), (0x11, PhysicalKey.Digit8), (0x12, PhysicalKey.Digit9),
        (0x15, PhysicalKey.Equal), (0x5E, PhysicalKey.IntlBackslash), (0x61, PhysicalKey.IntlRo),
        (0x84, PhysicalKey.IntlYen), (0x26, PhysicalKey.A), (0x38, PhysicalKey.B),
        (0x36, PhysicalKey.C), (0x28, PhysicalKey.D), (0x1A, PhysicalKey.E),
        (0x29, PhysicalKey.F), (0x2A, PhysicalKey.G), (0x2B, PhysicalKey.H),
        (0x1F, PhysicalKey.I), (0x2C, PhysicalKey.J), (0x2D, PhysicalKey.K),
        (0x2E, PhysicalKey.L), (0x3A, PhysicalKey.M), (0x39, PhysicalKey.N),
        (0x20, PhysicalKey.O), (0x21, PhysicalKey.P), (0x18, PhysicalKey.Q),
        (0x1B, PhysicalKey.R), (0x27, PhysicalKey.S), (0x1C, PhysicalKey.T),
        (0x1E, PhysicalKey.U), (0x37, PhysicalKey.V), (0x19, PhysicalKey.W),
        (0x35, PhysicalKey.X), (0x1D, PhysicalKey.Y), (0x34, PhysicalKey.Z),
        (0x14, PhysicalKey.Minus), (0x3C, PhysicalKey.Period), (0x30, PhysicalKey.Quote),
        (0x2F, PhysicalKey.Semicolon), (0x3D, PhysicalKey.Slash),
    ];

    /// <summary>
    /// Returns the Win32 message timestamp (milliseconds) of the event currently being dispatched,
    /// or <see cref="Environment.TickCount"/> off Windows. Used to tell Windows' synthetic AltGr
    /// pair (LeftCtrl + RightAlt in the same tick) apart from a real Ctrl+RightAlt shortcut.
    /// </summary>
    public static int ReadMessageTime() =>
        OperatingSystem.IsWindows() ? GetMessageTime() : Environment.TickCount;

    [LibraryImport("user32.dll")]
    private static partial short GetKeyState(int nVirtKey);

    [LibraryImport("user32.dll")]
    private static partial int GetMessageTime();

    [LibraryImport("/System/Library/Frameworks/CoreGraphics.framework/CoreGraphics")]
    private static partial ulong CGEventSourceFlagsState(int stateId);

    [LibraryImport("libX11.so.6")]
    private static partial nint XOpenDisplay(nint displayName);

    [LibraryImport("libX11.so.6")]
    private static partial int XCloseDisplay(nint display);

    [LibraryImport("libX11.so.6")]
    private static partial uint XkbKeysymToModifiers(nint display, nuint keysym);

    [LibraryImport("libX11.so.6")]
    private static partial int XkbGetState(nint display, uint deviceSpec, out XkbStateRec state);

    [LibraryImport("libX11.so.6")]
    private static unsafe partial int XQueryKeymap(nint display, byte* keysReturn);

    [LibraryImport("libX11.so.6")]
    private static partial nuint XkbKeycodeToKeysym(nint display, uint keycode, int group, int level);

    [StructLayout(LayoutKind.Sequential)]
    private struct XkbStateRec
    {
        public byte Group;
        public byte LockedGroup;
        public ushort BaseGroup;
        public ushort LatchedGroup;
        public byte Mods;
        public byte BaseMods;
        public byte LatchedMods;
        public byte LockedMods;
        public byte CompatState;
        public byte GrabMods;
        public byte CompatGrabMods;
        public byte LookupMods;
        public byte CompatLookupMods;
        public ushort PtrButtons;
    }
}
