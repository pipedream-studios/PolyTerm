using System.Runtime.InteropServices;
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
