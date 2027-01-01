using Avalonia;
using PolyTerm.App.Surfaces.Web;

namespace PolyTerm.App;

/// <summary>Process entry point for the Avalonia desktop app.</summary>
internal static class Program
{
    /// <summary>Starts the app with the classic desktop lifetime. STAThread is required for platform interop (e.g. clipboard, file dialogs) on Windows.</summary>
    [STAThread]
    public static void Main(string[] args)
    {
        // First, so even a crash during Avalonia/DI startup leaves a log (see CrashLog).
        CrashLog.Install();
        BuildAvaloniaApp().StartWithClassicDesktopLifetime(args);
        // Writes out anything still queued. A crash doesn't get here; CrashLog closes the log then.
        FileLog.CloseCurrent();
        LinuxWebExit.SkipExitHandlers();
    }

    /// <summary>Configures the Avalonia <see cref="App"/> with platform auto-detection, the Inter font, and trace logging.</summary>
    private static AppBuilder BuildAvaloniaApp() =>
        AppBuilder.Configure<App>()
            .UsePlatformDetect()
            .WithInterFont()
            .LogToTrace();
}
