using System.Runtime.InteropServices;
using Microsoft.Extensions.Logging;

namespace PolyTerm.Protocols.RdpFreerdp;

/// <summary>
/// Sends FreeRDP's and WinPR's log to PolyTerm's (issue #355), where it has the same level, filters and
/// destinations as everything else. Left alone, it goes straight to stdout. WLog belongs to the whole
/// process, so this is set up once, at the level in force then.
/// </summary>
internal static class FreeRdpLog
{
    private static readonly object InstallLock = new();
    private static bool _installed;
    private static FreeRdpLogForwarder? _forwarder;

    // Held for the life of the process: FreeRDP can log at any time from now on.
    private static readonly NativeMethods.LogCallback OnLog = Receive;

    /// <summary>The one forwarding FreeRDP's log, or null if none is.</summary>
    internal static FreeRdpLogForwarder? Forwarder => _forwarder;

    /// <summary>
    /// Sets up the forwarding, if this is the first call. Every call must come before the connect that
    /// follows it: the shim can't be told where to log while FreeRDP is running.
    /// </summary>
    public static void Install(ILoggerFactory loggerFactory)
    {
        lock (InstallLock)
        {
            if (_installed) return;
            _installed = true;

            var logger = loggerFactory.CreateLogger(FreeRdpLogLevels.Category);
            if (!string.IsNullOrEmpty(Environment.GetEnvironmentVariable(FreeRdpLogLevels.AppenderVariable)))
            {
                logger.LogInformation("FreeRDP's log goes where {Variable} says, not to this one.",
                    FreeRdpLogLevels.AppenderVariable);
                return;
            }

            // A WLOG_LEVEL that FreeRDP recognises has already set its level; -1 leaves that alone.
            var level = FreeRdpLogLevels.FromVariable(
                    Environment.GetEnvironmentVariable(FreeRdpLogLevels.LevelVariable)) is null
                ? FreeRdpLogLevels.LowestEnabled(logger)
                : -1;

            _forwarder = new FreeRdpLogForwarder(loggerFactory);
            if (NativeMethods.prdp_set_log_callback(OnLog, level) != 1)
                logger.LogWarning("Couldn't set up FreeRDP's log; some or all of it may be missing from this one.");
        }
    }

    private static void Receive(int level, nint tag, nint function, int line, nint message)
    {
        // An exception can't cross back into native code: it would take the whole process down.
        try
        {
            _forwarder?.Receive(new FreeRdpLogMessage(level,
                Marshal.PtrToStringUTF8(tag) ?? "",
                Marshal.PtrToStringUTF8(function) ?? "",
                line,
                Marshal.PtrToStringUTF8(message) ?? ""));
        }
        catch
        {
            // there's nowhere to report a failure to log
        }
    }
}
