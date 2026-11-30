using Microsoft.Extensions.Logging;

namespace PolyTerm.App;

/// <summary>Where the app's log goes: the debugger, the console and <see cref="FileLog"/>.</summary>
internal static class AppLogging
{
    private const string ConsoleTimestampFormat = "yyyy-MM-dd HH:mm:ss.fff zzz ";

    /// <summary>Adds the app's log providers, then the level and filters that apply to all of them.</summary>
    /// <param name="builder">The logging builder to configure.</param>
    /// <param name="level">The minimum level.</param>
    /// <param name="includeVncKeystrokes">The <see cref="AppLogFilters.VncKeystrokesVariable"/> opt-in.</param>
    /// <param name="fileLog">The file log, or null to run without one.</param>
    /// <param name="wlogLevel">FreeRDP's <c>WLOG_LEVEL</c>, if set.</param>
    public static void Configure(ILoggingBuilder builder, LogLevel level, bool includeVncKeystrokes, FileLog? fileLog,
        string? wlogLevel = null)
    {
        builder.AddDebug().AddSimpleConsole(console => console.TimestampFormat = ConsoleTimestampFormat);
        if (fileLog is not null)
            builder.AddProvider(fileLog.CreateProvider());

        AppLogFilters.Apply(builder, level, includeVncKeystrokes, wlogLevel);
    }
}
