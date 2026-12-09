using System.Reflection;
using Avalonia.Controls;
using Avalonia.Interactivity;
using PolyTerm.App.Icons;
using Xunit;
using Xunit.v3;

[assembly: PolyTerm.App.Tests.CloseOpenWindows]

namespace PolyTerm.App.Tests;

/// <summary>Remembers every window a test shows, so <see cref="CloseOpenWindowsAttribute"/> can close it (issue #585).</summary>
internal static class OpenWindowTracker
{
    private static readonly object s_gate = new();
    private static readonly List<Window> s_windows = [];
    private static bool s_started;

    /// <summary>Starts remembering windows as they open. Safe to call for every test app; it only registers once.</summary>
    public static void Start()
    {
        lock (s_gate)
        {
            if (s_started) return;
            s_started = true;
        }
        Window.WindowOpenedEvent.AddClassHandler(typeof(Window), (sender, _) =>
        {
            if (sender is Window window) lock (s_gate) s_windows.Add(window);
        });
    }

    /// <summary>The windows shown since the last call.</summary>
    public static Window[] TakeAll()
    {
        lock (s_gate)
        {
            var all = s_windows.ToArray();
            s_windows.Clear();
            return all;
        }
    }
}

/// <summary>
/// Closes every window a test left open, then checks no icon is still listening for set changes (issue #585).
/// <see cref="IconLibrary.Changed"/> is static, and an <see cref="IconPresenter"/> stays subscribed while it is in a
/// visual tree. One left behind by an earlier test belongs to that test's dispatcher, so the next test that
/// changes the icon set (every one that calls <c>IconLibrary.Use(null)</c> in <c>Dispose</c>) failed with
/// "The calling thread cannot access this object because a different thread owns it", depending on test order.
/// </summary>
[AttributeUsage(AttributeTargets.Assembly)]
public sealed class CloseOpenWindowsAttribute : BeforeAfterTestAttribute
{
    public override void After(MethodInfo methodUnderTest, IXunitTest test)
    {
        foreach (var window in OpenWindowTracker.TakeAll())
        {
            // A window belongs to the dispatcher of the test that showed it, and this runs on another thread.
            window.Dispatcher.Invoke(() => window.Close());
        }

        var left = Subscribers();
        if (left > 0)
            throw new InvalidOperationException(
                $"{left} icon(s) are still in a visual tree after this test and will redraw on the wrong thread in a later one. " +
                "Close the window that shows them, or detach the control, before the test ends.");
    }

    private static int Subscribers()
    {
        var field = typeof(IconLibrary).GetField("Changed", BindingFlags.NonPublic | BindingFlags.Static);
        return (field?.GetValue(null) as Delegate)?.GetInvocationList().Length ?? 0;
    }
}
