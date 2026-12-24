using System.Runtime.CompilerServices;
using System.Runtime.InteropServices;
using Avalonia.Platform;

namespace PolyTerm.App.Surfaces.Web;

/// <summary>
/// Makes an embedded browser's X11 window transparent to the mouse and keyboard. X11 sends keys to the window under the
/// mouse, if that is inside the focused one, so a page gets what is typed in the rest of the app while the mouse is over
/// it, whatever has the focus in Avalonia (issue #725).
/// </summary>
internal static partial class X11InputShape
{
    private const int ShapeInput = 2, ShapeSet = 0;

    // A connection of its own, as the web view has: Avalonia's isn't public. Only used on the UI thread.
    private static readonly Lazy<nint> Display = new(Connect);

    /// <summary>Lets input through <paramref name="window"/> to the app's own window, or gives it back. Does nothing unless it is an X11 window.</summary>
    public static void SetTransparent(IPlatformHandle? window, bool transparent)
    {
        if (window is not { HandleDescriptor: "XID", Handle: not 0 }) return;
        try
        {
            if (Display.Value == 0) return;
            if (transparent) XShapeCombineRectangles(Display.Value, window.Handle, ShapeInput, 0, 0, 0, 0, ShapeSet, 0);
            else XShapeCombineMask(Display.Value, window.Handle, ShapeInput, 0, 0, 0, ShapeSet);
            _ = XSync(Display.Value, 0); // Before the next key, and for IgnoreError.
        }
        catch (Exception ex) when (ex is DllNotFoundException or EntryPointNotFoundException)
        {
            // GTK, which the page is drawn with, needs both libraries, so they are there.
        }
    }

    /// <summary>
    /// Opens the connection, with errors on it ignored. The page's window can be gone already, such as when the app's window
    /// is destroyed from outside, and by default an X error ends the process. This hook is for this connection alone: the
    /// error handler for the whole process belongs to Avalonia and GTK. Xlib only asks it while waiting for a reply, so
    /// each request has to be followed by XSync.
    /// </summary>
    private static unsafe nint Connect()
    {
        var display = XOpenDisplay(0);
        if (display == 0) return 0;
        var codes = XAddExtension(display);
        if (codes == 0) return 0;
        XESetError(display, Marshal.ReadInt32(codes), &IgnoreError);
        return display;
    }

    [UnmanagedCallersOnly(CallConvs = [typeof(CallConvCdecl)])]
    private static unsafe int IgnoreError(nint display, nint error, nint codes, int* result)
    {
        *result = 0;
        return 1; // Handled, so Xlib doesn't call the process's handler.
    }

    [LibraryImport("libX11.so.6")]
    private static partial nint XOpenDisplay(nint name);

    /// <summary>Returns Xlib's <c>XExtCodes</c>, whose first field is the extension's number.</summary>
    [LibraryImport("libX11.so.6")]
    private static partial nint XAddExtension(nint display);

    [LibraryImport("libX11.so.6")]
    private static unsafe partial nint XESetError(nint display, int extension, delegate* unmanaged[Cdecl]<nint, nint, nint, int*, int> handler);

    [LibraryImport("libX11.so.6")]
    private static partial int XSync(nint display, int discard);

    [LibraryImport("libXext.so.6")]
    private static partial void XShapeCombineRectangles(nint display, nint window, int kind, int x, int y, nint rectangles, int count, int operation, int ordering);

    [LibraryImport("libXext.so.6")]
    private static partial void XShapeCombineMask(nint display, nint window, int kind, int x, int y, nint mask, int operation);
}
