using System.Globalization;
using System.Text;
using Microsoft.Extensions.Logging;
using Serilog;
using Serilog.Core;
using Serilog.Events;
using Serilog.Extensions.Logging;
using Serilog.Sinks.Async;
using Serilog.Sinks.File;

namespace PolyTerm.App;

/// <summary>
/// The app's persistent file log (issue #366): a Serilog file sink behind
/// <c>Microsoft.Extensions.Logging</c>, in the same folder as <see cref="CrashLog"/>'s reports.
/// <list type="bullet">
/// <item>Each running copy writes its own <c>polyterm-p{PID}-{date}.log</c>. Two processes writing one
/// file lose lines on macOS and Linux with either of the sink's file modes, including the shared one,
/// without reporting an error.</item>
/// <item>A new file starts each day and at <see cref="FileSizeLimitBytes"/>. <see cref="LogFileCleanup"/>
/// deletes old files each time one is opened.</item>
/// <item>Entries are queued and written on a background thread. If the queue fills, new entries are
/// dropped rather than blocking the caller.</item>
/// <item>A folder that can't be written to leaves the app without a file log; nothing is thrown.</item>
/// </list>
/// </summary>
internal sealed class FileLog : IDisposable
{
    /// <summary>The size at which a log file is closed and the next one started.</summary>
    internal const long FileSizeLimitBytes = 10 * 1024 * 1024;

    /// <summary>How many entries can wait to be written before new ones are dropped.</summary>
    internal const int QueueCapacity = 10_000;

    /// <summary>The longest <see cref="Dispose"/> waits for queued entries by default, so a stuck disk can't hang an exit.</summary>
    internal static readonly TimeSpan CloseTimeout = TimeSpan.FromSeconds(2);

    private static FileLog? _current;

    private readonly Logger _logger;
    private readonly QueueMonitor _monitor;
    private readonly TimeSpan _closeTimeout;
    private int _closed;

    private FileLog(Logger logger, QueueMonitor monitor, TimeSpan closeTimeout)
    {
        _logger = logger;
        _monitor = monitor;
        _closeTimeout = closeTimeout;
    }

    /// <summary>
    /// Creates a file log in <paramref name="directory"/>. No file is opened, and no clean-up runs, until the
    /// first entry reaches the background thread. Returns null when there's no directory or the sink can't
    /// be set up.
    /// </summary>
    internal static FileLog? TryCreate(
        string? directory,
        int processId,
        long fileSizeLimitBytes = FileSizeLimitBytes,
        long maxTotalBytes = LogFileCleanup.MaxTotalBytes,
        TimeSpan? closeTimeout = null)
    {
        if (directory is null) return null;
        try
        {
            var monitor = new QueueMonitor();
            var hooks = new Hooks(processId, fileSizeLimitBytes, maxTotalBytes);
            // The sink puts the date, and a sequence number after a size roll, before ".log".
            var path = Path.Combine(directory, string.Create(CultureInfo.InvariantCulture, $"{LogFileCleanup.FilePrefix}{processId}-.log"));
            var logger = new LoggerConfiguration()
                // Filtering is Microsoft.Extensions.Logging's job (see AppLogFilters), so accept everything here.
                .MinimumLevel.Verbose()
                .WriteTo.Async(
                    sinks => sinks.File(
                        new FileLogFormatter(),
                        path,
                        rollingInterval: RollingInterval.Day,
                        rollOnFileSizeLimit: true,
                        fileSizeLimitBytes: fileSizeLimitBytes,
                        // The sink only counts this process's own files, so LogFileCleanup does retention.
                        retainedFileCountLimit: null,
                        hooks: hooks),
                    bufferSize: QueueCapacity,
                    blockWhenFull: false,
                    monitor: monitor)
                .CreateLogger();
            return new FileLog(logger, monitor, closeTimeout ?? CloseTimeout);
        }
        catch
        {
            return null; // the app must start without a file log rather than not start
        }
    }

    /// <summary>Makes <paramref name="fileLog"/> the one that <see cref="CloseCurrent"/> flushes.</summary>
    internal static void SetCurrent(FileLog? fileLog) => Interlocked.Exchange(ref _current, fileLog)?.Dispose();

    /// <summary>Writes out what's queued and closes the app's file log, if it has one. Safe to call twice; never throws.</summary>
    internal static void CloseCurrent() => Interlocked.Exchange(ref _current, null)?.Dispose();

    /// <summary>
    /// For a crash: records the exception as the log's last entry, then closes it so the lines leading up
    /// to the crash are on disk. Never throws.
    /// </summary>
    internal static void CloseCurrentAfterCrash(Exception? exception)
    {
        try
        {
            Volatile.Read(ref _current)?._logger
                .ForContext(Constants.SourceContextPropertyName, typeof(CrashLog).FullName)
                .Fatal(exception, "Unhandled exception - PolyTerm is terminating");
        }
        catch
        {
            // the crash report still gets written
        }

        CloseCurrent();
    }

    /// <summary>
    /// A provider to register with <c>ILoggingBuilder.AddProvider</c>. Don't use Serilog's
    /// <c>AddSerilog</c> instead: it adds a Trace filter for its provider, which overrides every other
    /// filter, so the VNC library's keystrokes would reach the file (issue #343).
    /// </summary>
    internal ILoggerProvider CreateProvider() => new SerilogLoggerProvider(_logger, dispose: false);

    /// <summary>Writes out what's queued and closes the file, waiting at most the close timeout (<see cref="CloseTimeout"/> by default).</summary>
    public void Dispose()
    {
        if (Interlocked.Exchange(ref _closed, 1) != 0) return;
        try
        {
            // A thread of its own: during a crash the thread pool may be unable to run anything.
            var closer = new Thread(Close) { IsBackground = true, Name = "FileLog close" };
            closer.Start();
            closer.Join(_closeTimeout);
        }
        catch
        {
            // best effort only
        }
    }

    private void Close()
    {
        try
        {
            if (_monitor.DroppedCount is var dropped and > 0)
            {
                // Wait for room, or this warning would be dropped too.
                var droppedWait = _closeTimeout < TimeSpan.Zero ? CloseTimeout / 2 : _closeTimeout / 2;
                SpinWait.SpinUntil(() => _monitor.QueuedCount < QueueCapacity, droppedWait);
                _logger.ForContext(Constants.SourceContextPropertyName, typeof(FileLog).FullName)
                    .Warning("{Count} log entries were dropped because they arrived faster than they could be written", dropped);
            }

            _logger.Dispose();
        }
        catch
        {
            // an exception here would end the process from a background thread
        }
    }

    /// <summary>Keeps hold of the async wrapper's queue so dropped entries can be reported.</summary>
    private sealed class QueueMonitor : IAsyncLogEventSinkMonitor
    {
        private IAsyncLogEventSinkInspector? _inspector;

        public long DroppedCount => _inspector?.DroppedMessagesCount ?? 0;

        public int QueuedCount => _inspector?.Count ?? 0;

        public void StartMonitoring(IAsyncLogEventSinkInspector inspector) => _inspector = inspector;

        public void StopMonitoring(IAsyncLogEventSinkInspector inspector)
        {
        }
    }

    /// <summary>Runs on the background thread each time the sink opens a file.</summary>
    private sealed class Hooks(int processId, long fileSizeLimitBytes, long maxTotalBytes) : FileLifecycleHooks
    {
        public override Stream OnFileOpened(string path, Stream underlyingStream, Encoding encoding)
        {
            // An exception here would stop the sink opening the file.
            try
            {
                // Logs name hosts and users, so other users of the machine shouldn't be able to read them.
                if (!OperatingSystem.IsWindows())
                    File.SetUnixFileMode(path, UnixFileMode.UserRead | UnixFileMode.UserWrite);
            }
            catch
            {
                // for example a filesystem without Unix permissions
            }

            // Leave room for this file to fill up without taking the folder over the total cap.
            LogFileCleanup.Run(Path.GetDirectoryName(path)!, path, processId,
                maxTotalBytes - fileSizeLimitBytes, DateTime.UtcNow, LogFileCleanup.IsProcessRunning);
            return underlyingStream;
        }
    }
}
