using System.Runtime.InteropServices;
using Avalonia.Controls;
using Avalonia.Platform;
using Avalonia.Threading;

namespace PolyTerm.App.Surfaces.Web;

/// <summary>Repeats a click that macOS dropped, for <see cref="DroppedClickWatcher"/>. macOS only.</summary>
internal static partial class MacMouse
{
    private const string ObjC = "/usr/lib/libobjc.A.dylib";
    private const nint LeftMouseDown = 1;
    private const nint LeftMouseUp = 2;

    public static bool LeftButtonIsDown => (Send(objc_getClass("NSEvent"), Selector("pressedMouseButtons")) & 1) != 0;

    /// <summary>
    /// Sends the click whose release is being handled to Avalonia's view again, press included. Does nothing if that view
    /// doesn't have the keyboard: then the click wasn't Avalonia's, or didn't take the keyboard from the page.
    /// </summary>
    public static void RepeatClick(TopLevel topLevel)
    {
        if (topLevel.TryGetPlatformHandle() is not IMacOSTopLevelPlatformHandle { NSView: not 0 and var view, NSWindow: not 0 and var window }) return;
        if (Send(window, Selector("firstResponder")) != view) return;
        var release = Send(Send(objc_getClass("NSApplication"), Selector("sharedApplication")), Selector("currentEvent"));
        if (release == 0 || Send(release, Selector("type")) != LeftMouseUp) return;

        var at = SendForPoint(release, Selector("locationInWindow"));
        var modifiers = Send(release, Selector("modifierFlags"));
        // Posted, as Avalonia is still busy with the release.
        Dispatcher.UIThread.Post(() =>
        {
            if (topLevel.TryGetPlatformHandle() is null) return; // closed since
            Mouse("mouseDown:", LeftMouseDown, 1);
            Mouse("mouseUp:", LeftMouseUp, 0);
        }, DispatcherPriority.Input);

        void Mouse(string handler, nint type, float pressure) =>
            Send(view, Selector(handler), CreateMouseEvent(objc_getClass("NSEvent"),
                Selector("mouseEventWithType:location:modifierFlags:timestamp:windowNumber:context:eventNumber:clickCount:pressure:"),
                type, at, modifiers, Environment.TickCount64 / 1000.0, Send(window, Selector("windowNumber")), 0, 0, 1, pressure));
    }

    private static nint Selector(string name) => sel_registerName(name);

    [StructLayout(LayoutKind.Sequential)]
    private struct NSPoint
    {
        public double X, Y;
    }

    [LibraryImport(ObjC, StringMarshalling = StringMarshalling.Utf8)]
    private static partial nint objc_getClass(string name);

    [LibraryImport(ObjC, StringMarshalling = StringMarshalling.Utf8)]
    private static partial nint sel_registerName(string name);

    [LibraryImport(ObjC, EntryPoint = "objc_msgSend")]
    private static partial nint Send(nint receiver, nint selector);

    [LibraryImport(ObjC, EntryPoint = "objc_msgSend")]
    private static partial void Send(nint receiver, nint selector, nint argument);

    /// <summary>Two doubles come back in registers on both Apple silicon and Intel, so this needs no <c>_stret</c>.</summary>
    [LibraryImport(ObjC, EntryPoint = "objc_msgSend")]
    private static partial NSPoint SendForPoint(nint receiver, nint selector);

    [LibraryImport(ObjC, EntryPoint = "objc_msgSend")]
    private static partial nint CreateMouseEvent(nint receiver, nint selector, nint type, NSPoint location, nint modifiers,
        double timestamp, nint windowNumber, nint context, nint eventNumber, nint clickCount, float pressure);
}
