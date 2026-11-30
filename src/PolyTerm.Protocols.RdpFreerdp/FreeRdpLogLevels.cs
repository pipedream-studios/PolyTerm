using Microsoft.Extensions.Logging;

namespace PolyTerm.Protocols.RdpFreerdp;

/// <summary>How FreeRDP's log (WLog) lines up with <c>Microsoft.Extensions.Logging</c> (issue #355).</summary>
public static class FreeRdpLogLevels
{
    /// <summary>The category FreeRDP's messages are logged under, followed by a dot and its own tag.</summary>
    public const string Category = "FreeRDP";

    /// <summary>FreeRDP's own environment variable for the level it logs at.</summary>
    public const string LevelVariable = "WLOG_LEVEL";

    /// <summary>
    /// FreeRDP's own environment variable for where its log goes. When it's set, FreeRDP's log is left
    /// alone and none of it reaches PolyTerm's.
    /// </summary>
    public const string AppenderVariable = "WLOG_APPENDER";

    // WLOG_* from winpr/wlog.h.
    internal const int Trace = 0;
    internal const int Debug = 1;
    internal const int Info = 2;
    internal const int Warn = 3;
    internal const int Error = 4;
    internal const int Fatal = 5;
    internal const int Off = 6;

    /// <summary>
    /// The level asked for by a <see cref="LevelVariable"/> value, or null if it isn't one FreeRDP
    /// recognises. The app logs <see cref="Category"/> at this level instead of its own.
    /// </summary>
    public static LogLevel? FromVariable(string? value) => value?.ToUpperInvariant() switch
    {
        "TRACE" => LogLevel.Trace,
        "DEBUG" => LogLevel.Debug,
        "INFO" => LogLevel.Information,
        "WARN" => LogLevel.Warning,
        "ERROR" => LogLevel.Error,
        "FATAL" => LogLevel.Error, // FreeRDP's FATAL is logged as Error
        "OFF" => LogLevel.None,
        _ => null,
    };

    internal static LogLevel ToLogLevel(int wlogLevel) => wlogLevel switch
    {
        Trace => LogLevel.Trace,
        Debug => LogLevel.Debug,
        Info => LogLevel.Information,
        Warn => LogLevel.Warning,
        _ => LogLevel.Error,
    };

    /// <summary>The lowest level FreeRDP needs to log at for <paramref name="logger"/> to get all it will take.</summary>
    internal static int LowestEnabled(ILogger logger)
    {
        if (logger.IsEnabled(LogLevel.Trace)) return Trace;
        if (logger.IsEnabled(LogLevel.Debug)) return Debug;
        if (logger.IsEnabled(LogLevel.Information)) return Info;
        if (logger.IsEnabled(LogLevel.Warning)) return Warn;
        if (logger.IsEnabled(LogLevel.Error)) return Error;
        return Off;
    }
}
