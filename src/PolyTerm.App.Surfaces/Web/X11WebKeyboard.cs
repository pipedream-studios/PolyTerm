using System.Runtime.CompilerServices;
using System.Runtime.InteropServices;
using Avalonia.Input;
using Avalonia.Platform;
using Avalonia.Threading;

namespace PolyTerm.App.Surfaces.Web;

/// <summary>
/// Manages keyboard input for an embedded WebKitGTK browser's X11 window on Linux (issues #736 and #747).
/// </summary>
/// <remarks>
/// Two X11 behaviours interact when WebKitGTK is embedded as a child window of Avalonia's main window:
/// <list type="bullet">
/// <item>When X11 input focus is on the main window, X11 delivers keys to a child window only while the
/// mouse pointer is over it. Clearing <c>GDK_KEY_PRESS_MASK</c>/<c>GDK_KEY_RELEASE_MASK</c> while another
/// control owns focus stops the page stealing keys under the mouse (issue #736).</item>
/// <item>Moving X11 input focus onto the embedded GTK window while the page owns focus keeps typing
/// going to the page even when the mouse moves off it, and returning X11 focus to the main window when
/// focus leaves restores typing to Avalonia controls (issue #747). A GTK <c>key-press-event</c> hook
/// intercepts registered window shortcuts (such as Ctrl+Shift+P) before WebKitGTK consumes them.</item>
/// </list>
/// </remarks>
internal static unsafe partial class X11WebKeyboard
{
    internal const int GdkKeyPressMask = 1 << 10;
    internal const int GdkKeyReleaseMask = 1 << 11;
    internal const int KeyMasks = GdkKeyPressMask | GdkKeyReleaseMask;

    // GdkModifierType bits from <gdk/gdktypes.h>.
    internal const uint GdkShiftMask = 1u << 0;
    internal const uint GdkControlMask = 1u << 2;
    internal const uint GdkMod1Mask = 1u << 3;
    internal const uint GdkSuperMask = 1u << 26;
    internal const uint GdkMetaMask = 1u << 28;

    private const int RevertToParent = 2;
    private const nuint CurrentTime = 0;
    private const uint FocusRetryIntervalMs = 16;
    private const int MaxFocusRetries = 15;

    private sealed class WidgetState
    {
        public bool AcceptsKeys;
        public nuint MainWindowXid;
        public ShortcutTable? Shortcuts;
        public bool SignalsConnected;
        public uint RetrySourceId;
        public int RetriesRemaining;
    }

    // Touched only on GTK's main-loop thread (owner of g_main_context_default). Guards against
    // dereferencing a GtkWidget* that GTK already destroyed while a UI-thread request was in flight.
    private static readonly Dictionary<nint, WidgetState> LiveWidgets = [];

    /// <summary>Pure helper for toggling GDK key masks without disturbing any other event mask bits.</summary>
    internal static int UpdateEventMask(int currentMask, bool acceptKeys) =>
        acceptKeys ? (currentMask | KeyMasks) : (currentMask & ~KeyMasks);

    /// <summary>
    /// Translates a GDK keyval and modifier bitmask into an Avalonia <see cref="Key"/> and
    /// <see cref="KeyModifiers"/> for shortcut matching, ignoring lock keys (CapsLock/NumLock) and
    /// pointer button bits.
    /// </summary>
    internal static (Key Key, KeyModifiers Modifiers) MapGdkKey(uint keyval, uint state)
    {
        var modifiers = KeyModifiers.None;
        if ((state & GdkShiftMask) != 0) modifiers |= KeyModifiers.Shift;
        if ((state & GdkControlMask) != 0) modifiers |= KeyModifiers.Control;
        if ((state & GdkMod1Mask) != 0) modifiers |= KeyModifiers.Alt;
        if ((state & (GdkSuperMask | GdkMetaMask)) != 0) modifiers |= KeyModifiers.Meta;

        var key = keyval switch
        {
            >= 0x0041 and <= 0x005A => Key.A + (int)(keyval - 0x0041), // 'A'..'Z'
            >= 0x0061 and <= 0x007A => Key.A + (int)(keyval - 0x0061), // 'a'..'z'
            >= 0x0030 and <= 0x0039 => Key.D0 + (int)(keyval - 0x0030), // '0'..'9'
            >= 0xFFBE and <= 0xFFC9 => Key.F1 + (int)(keyval - 0xFFBE), // F1..F12
            0x0020 => Key.Space,
            0xFF08 => Key.Back,
            0xFF09 => Key.Tab,
            0xFF0D => Key.Return,
            0xFF1B => Key.Escape,
            0xFF50 => Key.Home,
            0xFF51 => Key.Left,
            0xFF52 => Key.Up,
            0xFF53 => Key.Right,
            0xFF54 => Key.Down,
            0xFF55 => Key.PageUp,
            0xFF56 => Key.PageDown,
            0xFF57 => Key.End,
            0xFF63 => Key.Insert,
            0xFFFF => Key.Delete,
            0x002C => Key.OemComma,
            0x002E => Key.OemPeriod,
            0x002F => Key.OemQuestion,
            0x002D => Key.OemMinus,
            0x003D => Key.OemPlus,
            _ => Key.None,
        };

        return (key, modifiers);
    }

    /// <summary>
    /// Updates whether the WebKitGTK X11 window accepts key press/release events and owns X11 input focus.
    /// Does nothing outside Linux X11 or once the underlying GTK widget has been destroyed.
    /// </summary>
    /// <param name="handle">Platform handle from <c>NativeWebView.TryGetPlatformHandle()</c>.</param>
    /// <param name="mainWindow">Platform handle from the hosting <c>TopLevel.TryGetPlatformHandle()</c>.</param>
    /// <param name="accept">True when the embedded page owns keyboard focus; false otherwise.</param>
    /// <param name="track">True on initial adapter creation to register the widget's GTK hooks.</param>
    /// <param name="shortcuts">Window-level shortcuts to intercept before WebKitGTK consumes them.</param>
    public static void SetAcceptsKeys(
        IPlatformHandle? handle,
        IPlatformHandle? mainWindow,
        bool accept,
        bool track = false,
        ShortcutTable? shortcuts = null)
    {
        if (!OperatingSystem.IsLinux()) return;
        if (handle is not { HandleDescriptor: "XID", Handle: not 0 }) return;
        if (handle is not IGtkWebViewPlatformHandle { WebKitWebView: not 0 } gtk) return;

        var widget = gtk.WebKitWebView;
        var mainXid = mainWindow is { HandleDescriptor: "XID", Handle: not 0 } ? (nuint)mainWindow.Handle : 0;
        RunOnGtkThread(() => ApplyOnGtkThread(widget, mainXid, accept, track, shortcuts));
    }

    private static void ApplyOnGtkThread(nint widget, nuint mainWindowXid, bool accept, bool track, ShortcutTable? shortcuts)
    {
        try
        {
            if (track && !LiveWidgets.ContainsKey(widget))
            {
                LiveWidgets[widget] = new WidgetState();
                fixed (byte* sig = "destroy"u8)
                    _ = g_signal_connect_data(widget, sig, (nint)(delegate* unmanaged[Cdecl]<nint, nint, void>)&OnWidgetDestroyed, widget, 0, 0);
            }

            if (!LiveWidgets.TryGetValue(widget, out var state)) return;

            state.AcceptsKeys = accept;
            if (mainWindowXid != 0) state.MainWindowXid = mainWindowXid;
            if (shortcuts is not null) state.Shortcuts = shortcuts;

            if (!accept) CancelFocusRetry(state);

            if (!state.SignalsConnected)
            {
                state.SignalsConnected = true;
                fixed (byte* keySig = "key-press-event"u8)
                    _ = g_signal_connect_data(widget, keySig, (nint)(delegate* unmanaged[Cdecl]<nint, nint, nint, int>)&OnWidgetKeyPress, widget, 0, 0);
                fixed (byte* btnSig = "button-press-event"u8)
                    _ = g_signal_connect_data(widget, btnSig, (nint)(delegate* unmanaged[Cdecl]<nint, nint, nint, int>)&OnWidgetButtonPress, widget, 0, 0);
                fixed (byte* mapSig = "map"u8)
                    _ = g_signal_connect_data(widget, mapSig, (nint)(delegate* unmanaged[Cdecl]<nint, nint, void>)&OnWidgetMapped, widget, 0, 0);
            }

            var needsRetry = ApplyStateOnGtkThread(widget, state);
            if (needsRetry) ScheduleFocusRetry(widget, state);
            else CancelFocusRetry(state);
        }
        catch (Exception ex) when (ex is DllNotFoundException or EntryPointNotFoundException)
        {
            // Not running under GTK3/X11.
        }
    }

    /// <summary>
    /// Applies GDK key masks and X11 focus on the GTK thread. Returns true when <see cref="WidgetState.AcceptsKeys"/>
    /// is true and the embedded X11 window is not yet viewable (e.g. Avalonia's separate X11 connection has not yet
    /// flushed <c>XMapWindow</c> for its native host container after unhiding a cached tab), so a short retry should run.
    /// </summary>
    private static bool ApplyStateOnGtkThread(nint widget, WidgetState state)
    {
        var top = gtk_widget_get_toplevel(widget);
        var topWin = top != 0 ? gtk_widget_get_window(top) : 0;
        var widgetWin = gtk_widget_get_window(widget);
        var winForDisplay = topWin != 0 ? topWin : widgetWin;
        if (winForDisplay == 0) return state.AcceptsKeys;

        var accept = state.AcceptsKeys;
        var display = gdk_window_get_display(winForDisplay);
        var attemptedFocusToChild = false;
        var notViewable = false;

        // Trap X errors (e.g. BadWindow / BadMatch if a host window is unmapped or destroyed):
        // gdk_x11_display_error_trap_pop syncs the X connection before popping, so the new
        // event mask and focus are applied at the X server before the next key event arrives.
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

            if (display != 0 && state.MainWindowXid != 0)
            {
                var xdisplay = gdk_x11_display_get_xdisplay(display);
                if (xdisplay != 0)
                    (attemptedFocusToChild, notViewable) = SyncX11Focus(xdisplay, topWin, widgetWin, state.MainWindowXid, accept);
            }
        }
        finally
        {
            if (display != 0)
            {
                var xError = gdk_x11_display_error_trap_pop(display);
                if (accept && attemptedFocusToChild && xError != 0)
                    notViewable = true;
            }
        }

        return accept && notViewable;
    }

    private static (bool AttemptedFocusToChild, bool NotViewable) SyncX11Focus(
        nint xdisplay, nint topWin, nint widgetWin, nuint mainWindowXid, bool accept)
    {
        var topXid = topWin != 0 ? gdk_x11_window_get_xid(topWin) : 0;
        var widgetXid = widgetWin != 0 ? gdk_x11_window_get_xid(widgetWin) : 0;
        var targetWin = topWin != 0 ? topWin : widgetWin;
        var targetXid = topXid != 0 ? topXid : widgetXid;
        if (targetWin == 0 || targetXid == 0) return (false, accept);

        nuint currentFocus = 0;
        int revertTo = 0;
        _ = XGetInputFocus(xdisplay, &currentFocus, &revertTo);

        if (accept)
        {
            if (currentFocus == targetXid || currentFocus == widgetXid)
                return (false, false);

            // Only move X11 focus into the embedded GTK window when our main window (or one of its
            // children) currently owns X11 focus — never steal focus from dialogs or other apps.
            if (!IsWindowOrDescendant(xdisplay, currentFocus, mainWindowXid))
                return (false, false);

            if (gdk_window_is_viewable(targetWin) == 0)
                return (false, true);

            _ = XSetInputFocus(xdisplay, targetXid, RevertToParent, CurrentTime);
            return (true, false);
        }
        else
        {
            // Only return X11 focus to the main window when this embedded browser still holds it.
            var inBrowser = (topXid != 0 && IsWindowOrDescendant(xdisplay, currentFocus, topXid))
                || (widgetXid != 0 && currentFocus == widgetXid);
            if (inBrowser)
                _ = XSetInputFocus(xdisplay, mainWindowXid, RevertToParent, CurrentTime);
            return (false, false);
        }
    }

    private static void ScheduleFocusRetry(nint widget, WidgetState state)
    {
        state.RetriesRemaining = MaxFocusRetries;
        if (state.RetrySourceId != 0) return;
        state.RetrySourceId = g_timeout_add(FocusRetryIntervalMs, &OnRetryFocus, widget);
    }

    private static void CancelFocusRetry(WidgetState state)
    {
        state.RetriesRemaining = 0;
        if (state.RetrySourceId == 0) return;
        _ = g_source_remove(state.RetrySourceId);
        state.RetrySourceId = 0;
    }

    private static bool IsWindowOrDescendant(nint xdisplay, nuint window, nuint ancestor)
    {
        if (window == 0 || ancestor == 0) return false;
        // X11 special focus values: None (0), PointerRoot (1).
        if (window <= 1) return false;

        var cur = window;
        for (var depth = 0; depth < 32 && cur != 0; depth++)
        {
            if (cur == ancestor) return true;
            nuint root = 0, parent = 0;
            nuint* children = null;
            uint count = 0;
            if (XQueryTree(xdisplay, cur, &root, &parent, &children, &count) == 0)
                return false;
            if (children != null) _ = XFree(children);
            if (parent == cur || parent == root) return parent == ancestor;
            cur = parent;
        }
        return false;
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

    private static void RunOnGtkThread(Action action) => InvokeOnGtkThreadAsync(action).Wait(TimeSpan.FromMilliseconds(100));

    /// <summary>Runs <paramref name="action"/> on GTK's thread, after what it was asked to do before. Done at once where there is no GTK.</summary>
    internal static Task InvokeOnGtkThreadAsync(Action action)
    {
        try
        {
            var ctx = g_main_context_default();
            if (ctx != 0 && g_main_context_is_owner(ctx) != 0)
            {
                action();
                return Task.CompletedTask;
            }

            var work = new GtkWork(action);
            var gc = GCHandle.Alloc(work);
            g_main_context_invoke(ctx, &InvokeCallback, GCHandle.ToIntPtr(gc));
            return work.Done.Task;
        }
        catch (Exception ex) when (ex is DllNotFoundException or EntryPointNotFoundException)
        {
            // Not running under GLib/GTK.
            return Task.CompletedTask;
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
    private static int OnRetryFocus(nint userData)
    {
        try
        {
            if (!LiveWidgets.TryGetValue(userData, out var state)) return 0;
            if (!state.AcceptsKeys || state.RetriesRemaining <= 0)
            {
                state.RetrySourceId = 0;
                return 0;
            }

            state.RetriesRemaining--;
            var stillNeedsRetry = ApplyStateOnGtkThread(userData, state);
            if (stillNeedsRetry && state.RetriesRemaining > 0)
                return 1; // G_SOURCE_CONTINUE

            state.RetrySourceId = 0;
            return 0; // G_SOURCE_REMOVE
        }
        catch (Exception)
        {
            // Never let a managed exception unwind across an [UnmanagedCallersOnly] GLib callback.
            return 0;
        }
    }

    [UnmanagedCallersOnly(CallConvs = [typeof(CallConvCdecl)])]
    private static int OnWidgetKeyPress(nint widget, nint gdkEvent, nint userData)
    {
        try
        {
            if (!LiveWidgets.TryGetValue(userData, out var state)) return 0;
            var shortcuts = state.Shortcuts;
            if (shortcuts is null || gdkEvent == 0) return 0;

            uint keyval = 0, modifiers = 0;
            if (gdk_event_get_keyval(gdkEvent, &keyval) == 0 || gdk_event_get_state(gdkEvent, &modifiers) == 0)
                return 0;

            var (key, mods) = MapGdkKey(keyval, modifiers);
            if (key == Key.None || !shortcuts.Matches(key, mods)) return 0;

            Dispatcher.UIThread.Post(() => shortcuts.Execute(key, mods));
            return 1; // GDK_EVENT_STOP — keep WebKitGTK from consuming the app shortcut
        }
        catch (Exception)
        {
            // Never let a managed exception unwind across an [UnmanagedCallersOnly] GTK callback.
            return 0;
        }
    }

    [UnmanagedCallersOnly(CallConvs = [typeof(CallConvCdecl)])]
    private static int OnWidgetButtonPress(nint widget, nint gdkEvent, nint userData)
    {
        try
        {
            // Window managers (such as Mutter on GNOME/X11) handle click-to-focus by setting X11
            // focus back to the top-level Avalonia window before replaying the click to this child.
            // When Avalonia focus was already inside WebSurface, IsKeyboardFocusWithin does not
            // change, so re-assert X11 focus on the embedded browser here.
            ReapplyFocusIfNeeded(widget, userData);
            return 0; // GDK_EVENT_PROPAGATE — let WebKitGTK handle the click normally
        }
        catch (Exception)
        {
            // Never let a managed exception unwind across an [UnmanagedCallersOnly] GTK callback.
            return 0;
        }
    }

    [UnmanagedCallersOnly(CallConvs = [typeof(CallConvCdecl)])]
    private static void OnWidgetMapped(nint widget, nint userData)
    {
        try
        {
            ReapplyFocusIfNeeded(widget, userData);
        }
        catch (Exception)
        {
            // Never let a managed exception unwind across an [UnmanagedCallersOnly] GTK callback.
        }
    }

    private static void ReapplyFocusIfNeeded(nint widget, nint userData)
    {
        if (LiveWidgets.TryGetValue(userData, out var state) && state.AcceptsKeys && ApplyStateOnGtkThread(widget, state))
            ScheduleFocusRetry(widget, state);
    }

    [UnmanagedCallersOnly(CallConvs = [typeof(CallConvCdecl)])]
    private static void OnWidgetDestroyed(nint widget, nint userData)
    {
        if (LiveWidgets.Remove(userData, out var state))
            CancelFocusRetry(state);
    }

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
    private static partial int gdk_window_is_viewable(nint window);

    [LibraryImport("libgdk-3.so.0")]
    private static partial nuint gdk_x11_window_get_xid(nint window);

    [LibraryImport("libgdk-3.so.0")]
    private static partial nint gdk_x11_display_get_xdisplay(nint display);

    [LibraryImport("libgdk-3.so.0")]
    private static partial void gdk_x11_display_error_trap_push(nint display);

    [LibraryImport("libgdk-3.so.0")]
    private static partial int gdk_x11_display_error_trap_pop(nint display);

    [LibraryImport("libgdk-3.so.0")]
    private static partial int gdk_event_get_keyval(nint gdkEvent, uint* keyval);

    [LibraryImport("libgdk-3.so.0")]
    private static partial int gdk_event_get_state(nint gdkEvent, uint* state);

    [LibraryImport("libX11.so.6")]
    private static partial int XGetInputFocus(nint display, nuint* focusReturn, int* revertToReturn);

    [LibraryImport("libX11.so.6")]
    private static partial int XSetInputFocus(nint display, nuint focus, int revertTo, nuint time);

    [LibraryImport("libX11.so.6")]
    private static partial int XQueryTree(nint display, nuint window, nuint* rootReturn, nuint* parentReturn, nuint** childrenReturn, uint* nchildrenReturn);

    [LibraryImport("libX11.so.6")]
    private static partial int XFree(void* data);

    [LibraryImport("libglib-2.0.so.0")]
    private static partial nint g_main_context_default();

    [LibraryImport("libglib-2.0.so.0")]
    private static partial int g_main_context_is_owner(nint context);

    [LibraryImport("libglib-2.0.so.0")]
    private static partial void g_main_context_invoke(nint context, delegate* unmanaged[Cdecl]<nint, int> function, nint data);

    [LibraryImport("libglib-2.0.so.0")]
    private static partial uint g_timeout_add(uint interval, delegate* unmanaged[Cdecl]<nint, int> function, nint data);

    [LibraryImport("libglib-2.0.so.0")]
    private static partial int g_source_remove(uint tag);

    [LibraryImport("libgobject-2.0.so.0")]
    private static partial ulong g_signal_connect_data(
        nint instance,
        byte* detailedSignal,
        nint cHandler,
        nint data,
        nint destroyData,
        int connectFlags);
}
