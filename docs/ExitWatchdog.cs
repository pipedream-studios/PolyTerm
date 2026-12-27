using Microsoft.Extensions.Logging;

namespace PolyTerm.App;

/// <summary>
/// Ends PolyTerm if it's still running a while after it should have quit (issue #797). On macOS the event loop
/// sometimes misses being told to stop: the windows are gone, but the process stays, and an update waiting for it
/// gives up.
/// </summary>
internal static class ExitWatchdog
{
    /// <summary>Longer than a normal exit takes, and much shorter than the two minutes the updaters wait.</summary>
    internal static readonly TimeSpan Delay = TimeSpan.FromSeconds(10);

    /// <summary>
    /// Starts waiting, on a thread that doesn't keep the process alive: after a normal exit, nothing happens.
    /// </summary>
    /// <param name="exitCode">Asked for when the time is up, as an <c>Exit</c> handler may still change it.</param>
    /// <param name="delay"><see cref="Delay"/> unless given.</param>
    /// <param name="exit">Ends the process. Tests replace it.</param>
    internal static void Start(ILogger logger, Func<int> exitCode, TimeSpan? delay = null, Action<int>? exit = null)
    {
        var wait = delay ?? Delay;
        new Thread(() =>
        {
            Thread.Sleep(wait);
            try
            {
                logger.LogWarning("PolyTerm was still running {Seconds} s after it should have exited. Ending it now.", wait.TotalSeconds);
                FileLog.CloseCurrent();
            }
            finally
            {
                (exit ?? Environment.Exit)(exitCode());
            }
        })
        {
            IsBackground = true,
            Name = "Exit watchdog",
        }.Start();
    }
}
