using System.Runtime.CompilerServices;
using System.Runtime.InteropServices;
using Avalonia.Platform;

namespace PolyTerm.App.Surfaces.Web;

/// <summary>
/// Controls whether an embedded WebKitGTK browser's X11 window accepts keyboard events from the X server,
/// while leaving pointer clicks, hover, and scroll wheel intact (issue #736).
/// </summary>
/// <remarks>
/// X11 delivers key events to the window under the mouse when it is a descendant of the focused window.
/// Because WebKitGTK embeds an X11 child window inside PolyTerm's main window and selects XInput2 key
/// events on it, resting the mouse over a web tab stole typing meant for Quick Connect, the broadcast bar,
/// menus, and shortcuts. Clearing <c>GDK_KEY_PRESS_MASK</c> and <c>GDK_KEY_RELEASE_MASK</c> on the GTK
/// window lets X11 propagate key events up to Avalonia while keeping mouse clicks, hover, and scrolling
/// working on the page.
/// </remarks>
internal static unsafe partial class X11WebKeyboard
{
    internal const int GdkKeyPressMask = 1 << 10;
    internal const int GdkKeyReleaseMask = 1 << 11;
    internal const int KeyMasks = GdkKeyPressMask | GdkKeyReleaseMask;

    // Touched only on GTK's main-loop thread (owner of g_main_context_default). Guards against
    // dereferencing a GtkWidget* that GTK already destroyed while a UI-thread request was in flight.
    private static readonly HashSet<nint> LiveWidgets = [];

    /// <summary>Pure helper for toggling GDK key masks without disturbing any other event mask bits.</summary>
    internal static int UpdateEventMask(int currentMask, bool acceptKeys) =>
        acceptKeys ? (currentMask | KeyMasks) : (currentMask & ~KeyMasks);

    /// <summary>
    /// Updates whether the WebKitGTK X11 window accepts key press/release events. Does nothing outside
    /// Linux X11 or once the underlying GTK widget has been destroyed.
    /// </summary>
    /// <param name="handle">Platform handle from <c>NativeWebView.TryGetPlatformHandle()</c>.</param>
    /// <param name="accept">True when the embedded page owns keyboard focus; false otherwise.</param>
    /// <param name="track">True on initial adapter creation to register the widget's GTK destroy hook.</param>
    public static void SetAcceptsKeys(IPlatformHandle? handle, bool accept, bool track = false)
    {
        if (!OperatingSystem.IsLinux()) return;
        if (handle is not { HandleDescriptor: "XID", Handle: not 0 }) return;
        if (handle is not IGtkWebViewPlatformHandle { WebKitWebView: not 0 } gtk) return;

        var widget = gtk.WebKitWebView;
        RunOnGtkThread(() => ApplyOnGtkThread(widget, accept, track));
    }

    private static void ApplyOnGtkThread(nint widget, bool accept, bool track)
    {
        try
        {
            if (track && LiveWidgets.Add(widget))
            {
                fixed (byte* sig = "destroy"u8)
                {
                    _ = g_signal_connect_data(widget, sig, &OnWidgetDestroyed, widget, 0, 0);
                }
            }

            if (!LiveWidgets.Contains(widget)) return;

            var top = gtk_widget_get_toplevel(widget);
            var topWin = top != 0 ? gtk_widget_get_window(top) : 0;
            var widgetWin = gtk_widget_get_window(widget);
            var winForDisplay = topWin != 0 ? topWin : widgetWin;
            if (winForDisplay == 0) return;

            var display = gdk_window_get_display(winForDisplay);
            // Trap X errors (e.g. BadWindow if the host window was destroyed externally):
            // gdk_x11_display_error_trap_pop syncs the X connection before popping, so the new
            // event mask is applied at the X server before the next key event arrives.
            if (display != 0) gdk_x11_display_error_trap_push(display);
            try
            {
                UpdateWindow(widgetWin, accept);
                if (topWin != 0 && topWin != widgetWin)
                    UpdateWindow(topWin, accept);

                var cur = widgetWin != 0 ? gdk_window_get_parent(widgetWin) : 0;
                while (cur != 0 && cur != topWin)
                {
                    UpdateWindow(cur, accept);
                    cur = gdk_window_get_parent(cur);
                }
            }
            finally
            {
                if (display != 0) _ = gdk_x11_display_error_trap_pop(display);
            }
        }
        catch (Exception ex) when (ex is DllNotFoundException or EntryPointNotFoundException)
        {
            // Not running under GTK3/X11.
        }
    }

    private static void UpdateWindow(nint gdkWin, bool accept)
    {
        if (gdkWin == 0) return;
        var mask = gdk_window_get_events(gdkWin);
        var updated = UpdateEventMask(mask, accept);
        if (updated != mask)
            gdk_window_set_events(gdkWin, updated);
    }

    private sealed class GtkWork(Action action)
    {
        public readonly Action Action = action;
        public readonly TaskCompletionSource Done = new(TaskCreationOptions.RunContinuationsAsynchronously);
    }

    private static void RunOnGtkThread(Action action)
    {
        try
        {
            var ctx = g_main_context_default();
            if (ctx != 0 && g_main_context_is_owner(ctx) != 0)
            {
                action();
                return;
            }

            var work = new GtkWork(action);
            var gc = GCHandle.Alloc(work);
            g_main_context_invoke(ctx, &InvokeCallback, GCHandle.ToIntPtr(gc));
            work.Done.Task.Wait(TimeSpan.FromMilliseconds(100));
        }
        catch (Exception ex) when (ex is DllNotFoundException or EntryPointNotFoundException)
        {
            // Not running under GLib/GTK.
        }
    }

    [UnmanagedCallersOnly(CallConvs = [typeof(CallConvCdecl)])]
    private static int InvokeCallback(nint userData)
    {
        var gc = GCHandle.FromIntPtr(userData);
        try
        {
            if (gc.Target is GtkWork work)
            {
                try { work.Action(); }
                finally { work.Done.TrySetResult(); }
            }
        }
        finally
        {
            gc.Free();
        }
        return 0; // G_SOURCE_REMOVE
    }

    [UnmanagedCallersOnly(CallConvs = [typeof(CallConvCdecl)])]
    private static void OnWidgetDestroyed(nint widget, nint userData) => LiveWidgets.Remove(userData);

    [LibraryImport("libgtk-3.so.0")]
    private static partial nint gtk_widget_get_toplevel(nint widget);

    [LibraryImport("libgtk-3.so.0")]
    private static partial nint gtk_widget_get_window(nint widget);

    [LibraryImport("libgdk-3.so.0")]
    private static partial int gdk_window_get_events(nint window);

    [LibraryImport("libgdk-3.so.0")]
    private static partial void gdk_window_set_events(nint window, int eventMask);

    [LibraryImport("libgdk-3.so.0")]
    private static partial nint gdk_window_get_parent(nint window);

    [LibraryImport("libgdk-3.so.0")]
    private static partial nint gdk_window_get_display(nint window);

    [LibraryImport("libgdk-3.so.0")]
    private static partial void gdk_x11_display_error_trap_push(nint display);

    [LibraryImport("libgdk-3.so.0")]
    private static partial int gdk_x11_display_error_trap_pop(nint display);

    [LibraryImport("libglib-2.0.so.0")]
    private static partial nint g_main_context_default();

    [LibraryImport("libglib-2.0.so.0")]
    private static partial int g_main_context_is_owner(nint context);

    [LibraryImport("libglib-2.0.so.0")]
    private static partial void g_main_context_invoke(nint context, delegate* unmanaged[Cdecl]<nint, int> function, nint data);

    [LibraryImport("libgobject-2.0.so.0")]
    private static partial ulong g_signal_connect_data(
        nint instance,
        byte* detailedSignal,
        delegate* unmanaged[Cdecl]<nint, nint, void> cHandler,
        nint data,
        nint destroyData,
        int connectFlags);
}
