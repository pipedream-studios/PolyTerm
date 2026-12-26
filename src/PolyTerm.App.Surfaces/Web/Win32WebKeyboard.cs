using System.Runtime.InteropServices;
using Avalonia.Platform;

namespace PolyTerm.App.Surfaces.Web;

/// <summary>
/// Takes the keyboard off an embedded WebView2 browser on Windows (issue #748). Windows sends keys to the browser's own
/// window once that has the Win32 focus, and neither Avalonia nor its web view takes it back when another control is
/// focused, so a terminal would look focused while the typing went on into the page, even a hidden one.
/// </summary>
internal static partial class Win32WebKeyboard
{
    /// <summary>Gives the Win32 focus back to <paramref name="window"/> if it is in <paramref name="browser"/>.</summary>
    public static void GiveBack(IPlatformHandle? browser, IPlatformHandle? window)
    {
        if (!OperatingSystem.IsWindows()) return;
        if (browser is not { HandleDescriptor: "HWND", Handle: not 0 } || window is not { HandleDescriptor: "HWND", Handle: not 0 }) return;

        var focused = GetFocus();
        if (focused == browser.Handle || IsChild(browser.Handle, focused)) SetFocus(window.Handle);
    }

    [LibraryImport("user32.dll")]
    private static partial nint GetFocus();

    [LibraryImport("user32.dll")]
    private static partial nint SetFocus(nint hWnd);

    [LibraryImport("user32.dll")]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static partial bool IsChild(nint hWndParent, nint hWnd);
}
