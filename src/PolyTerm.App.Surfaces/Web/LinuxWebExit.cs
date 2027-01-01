using System.Diagnostics;
using System.Runtime.InteropServices;
using Avalonia.Threading;

namespace PolyTerm.App.Surfaces.Web;

/// <summary>
/// Lets PolyTerm end cleanly on Linux once a web tab has been opened (issue #925). Without this it crashes while
/// exiting, and on Ubuntu the process then stays for about 25 seconds while the crash is written up. There are two
/// causes:
/// <list type="bullet">
/// <item>Avalonia only posts a browser's removal when its window closes, and then shuts its dispatcher down. The browser
/// stays and tells the stopped dispatcher that it got the focus, which throws where nothing can catch it. Hence
/// <see cref="CloseBrowsers()"/>.</item>
/// <item>WebKitGTK takes down what its pages shared in an exit handler. Those run on the main thread, but WebKitGTK's
/// own thread is Avalonia's GTK thread, and it aborts the process when it's called from another one. Hence
/// <see cref="SkipExitHandlers"/>.</item>
/// </list>
/// Neither does anything on other platforms, or while no web tab has been opened.
/// </summary>
public static unsafe partial class LinuxWebExit
{
    /// <summary>Far longer than it takes, and short enough to still quit if GTK is stuck.</summary>
    internal static readonly TimeSpan CloseTimeout = TimeSpan.FromSeconds(2);

    private static bool _browserOpened;

    /// <summary>Called when a page is put in a window, which is what starts WebKitGTK.</summary>
    internal static void BrowserOpened() => _browserOpened = true;

    /// <summary>
    /// Closes the browsers of the windows that have closed. Call it on the UI thread while the app exits, after the
    /// windows have closed and before the dispatcher shuts down.
    /// </summary>
    public static void CloseBrowsers()
    {
        if (OperatingSystem.IsLinux() && _browserOpened)
            CloseBrowsers(() => X11WebKeyboard.InvokeOnGtkThreadAsync(static () => { }), CloseTimeout);
    }

    /// <param name="reachGtk">Completes once GTK's thread has done everything asked of it before.</param>
    /// <param name="timeout">When to give up on GTK.</param>
    internal static void CloseBrowsers(Func<Task> reachGtk, TimeSpan timeout)
    {
        // Asks GTK to close the browsers.
        Dispatcher.UIThread.RunJobs(DispatcherPriority.Background);
        var closed = reachGtk();
        // A browser that isn't closed yet may be waiting for the UI thread.
        for (var waited = Stopwatch.StartNew(); !closed.Wait(10) && waited.Elapsed < timeout;)
            Dispatcher.UIThread.RunJobs(DispatcherPriority.Background);
        // What they said before they closed.
        Dispatcher.UIThread.RunJobs(DispatcherPriority.Background);
    }

    /// <summary>
    /// Makes the process end without running the exit handlers native libraries have added. Call it last in <c>Main</c>:
    /// .NET still exits as usual, and the exit code stays.
    /// </summary>
    public static void SkipExitHandlers()
    {
        if (OperatingSystem.IsLinux() && _browserOpened) EndBeforeExitHandlers();
    }

    /// <summary>Exit handlers run newest first, so one that ends the process keeps the older ones from running.</summary>
    internal static void EndBeforeExitHandlers()
    {
        try
        {
            var exitNow = NativeLibrary.GetExport(NativeLibrary.Load(LibC), "_exit");
            _ = on_exit((delegate* unmanaged[Cdecl]<int, nint, void>)exitNow, 0);
        }
        catch (Exception ex) when (ex is DllNotFoundException or EntryPointNotFoundException)
        {
            // A C library other than glibc. PolyTerm then ends as it did before.
        }
    }

    private const string LibC = "libc.so.6";

    /// <summary>Like <c>atexit</c>, but the handler is also given the exit code.</summary>
    [LibraryImport(LibC)]
    private static partial int on_exit(delegate* unmanaged[Cdecl]<int, nint, void> handler, nint argument);
}
