using System.Runtime.InteropServices;
using Avalonia.Platform;

namespace PolyTerm.App.Surfaces.Web;

/// <summary>
/// Stops a page on macOS taking the keyboard by itself (issue #748). WebKit makes its view the window's first responder
/// whenever a page focuses one of its elements, while loading or later, even with the user typing somewhere else.
/// </summary>
/// <remarks>
/// WebKit has a switch for this, which isn't public API. It only stops what the page asks for: a click on the page and
/// <c>makeFirstResponder:</c> still work. Without the switch, the page behaves as it would have anyway.
/// </remarks>
internal static partial class MacWebKeyboard
{
    private const string ObjC = "/usr/lib/libobjc.A.dylib";
    private const string Switch = "_setShouldSuppressFirstResponderChanges:";

    /// <summary>Sets whether the page may take the keyboard. Does nothing outside macOS.</summary>
    /// <param name="handle">Platform handle from <c>NativeWebView.TryGetPlatformHandle()</c>.</param>
    /// <param name="accept">True when the page has the keyboard already; false otherwise.</param>
    public static void SetMayTakeKeyboard(IPlatformHandle? handle, bool accept)
    {
        if (!OperatingSystem.IsMacOS()) return;
        if (handle is not IAppleWKWebViewPlatformHandle { WKWebView: not 0 and var view }) return;
        if (IsSupportedBy(object_getClass(view))) objc_msgSend(view, sel_registerName(Switch), !accept);
    }

    /// <summary>Whether this version of WebKit has the switch. macOS only.</summary>
    internal static bool IsSupportedBy(nint webViewClass) =>
        class_respondsToSelector(webViewClass, sel_registerName(Switch));

    [LibraryImport(ObjC)]
    private static partial nint object_getClass(nint obj);

    [LibraryImport(ObjC, StringMarshalling = StringMarshalling.Utf8)]
    private static partial nint sel_registerName(string name);

    [LibraryImport(ObjC)]
    [return: MarshalAs(UnmanagedType.I1)]
    private static partial bool class_respondsToSelector(nint cls, nint selector);

    [LibraryImport(ObjC)]
    private static partial void objc_msgSend(nint receiver, nint selector, [MarshalAs(UnmanagedType.I1)] bool argument);
}
