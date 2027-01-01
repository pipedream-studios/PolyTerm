using System.Diagnostics;
using System.Runtime.CompilerServices;
using System.Runtime.InteropServices;
using Avalonia.Headless.XUnit;
using Avalonia.Threading;
using AwesomeAssertions;
using PolyTerm.App.Surfaces.Web;
using Xunit;

namespace PolyTerm.App.Surfaces.Tests;

/// <summary>Issue #925: PolyTerm crashed while exiting on Linux once a web tab had been opened.</summary>
public sealed partial class LinuxWebExitTests
{
    private const string ChildVariable = "POLYTERM_TEST_EXIT_CHILD";

    /// <summary>The child's exit code. Also the number of the signal that kills a process, for the handler below.</summary>
    private const int ExitCode = 9;

    [AvaloniaFact]
    public void ClosingTheBrowsers_RunsWhatTheWindowsLeftForLater_AndWaitsForGtkMeanwhile()
    {
        var did = new List<string>();
        var gtk = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        Dispatcher.UIThread.Post(() => did.Add("removal"), DispatcherPriority.Background);

        LinuxWebExit.CloseBrowsers(
            () =>
            {
                did.Add("gtk asked");
                // GTK's thread needs the UI thread before it can go on.
                _ = Task.Run(() => Dispatcher.UIThread.Invoke(() => did.Add("gtk's question")), TestContext.Current.CancellationToken)
                    .ContinueWith(_ =>
                    {
                        Dispatcher.UIThread.Post(() => did.Add("gtk's last event"));
                        gtk.SetResult();
                    }, TaskScheduler.Default);
                return gtk.Task;
            },
            TimeSpan.FromMinutes(1));

        did.Should().Equal("removal", "gtk asked", "gtk's question", "gtk's last event");
    }

    [AvaloniaFact]
    public void ClosingTheBrowsers_GivesUpOnAStuckGtk()
    {
        var taken = Stopwatch.StartNew();

        LinuxWebExit.CloseBrowsers(() => new TaskCompletionSource().Task, TimeSpan.FromMilliseconds(100));

        taken.Elapsed.Should().BeGreaterThan(TimeSpan.FromMilliseconds(90)).And.BeLessThan(TimeSpan.FromSeconds(30));
    }

    /// <summary>In a process of its own, with an exit handler that kills it. WebKitGTK's aborts.</summary>
    [Fact]
    public async Task OlderExitHandlersDontRun_AndTheExitCodeStays()
    {
        Assert.SkipUnless(OperatingSystem.IsLinux(), "Linux only.");
        var start = new ProcessStartInfo(Path.Combine(AppContext.BaseDirectory, typeof(LinuxWebExitTests).Assembly.GetName().Name!))
        {
            RedirectStandardOutput = true,
            RedirectStandardError = true,
        };
        start.Environment[ChildVariable] = "1";

        using var child = Process.Start(start)!;
        var output = child.StandardOutput.ReadToEndAsync(TestContext.Current.CancellationToken);
        var error = child.StandardError.ReadToEndAsync(TestContext.Current.CancellationToken);
        await child.WaitForExitAsync(TestContext.Current.CancellationToken);

        child.ExitCode.Should().Be(ExitCode, "it said: {0}{1}", await output, await error);
    }

    [ModuleInitializer]
    internal static unsafe void BeTheChild()
    {
        if (!OperatingSystem.IsLinux() || Environment.GetEnvironmentVariable(ChildVariable) is null) return;
        // raise(exit code): kills the process if it's called.
        _ = on_exit((delegate* unmanaged[Cdecl]<int, nint, void>)NativeLibrary.GetExport(NativeLibrary.Load("libc.so.6"), "raise"), 0);
        LinuxWebExit.EndBeforeExitHandlers();
        Environment.Exit(ExitCode);
    }

    [LibraryImport("libc.so.6")]
    private static unsafe partial int on_exit(delegate* unmanaged[Cdecl]<int, nint, void> handler, nint argument);
}
