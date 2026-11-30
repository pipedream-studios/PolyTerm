using System.Collections.Concurrent;
using System.Diagnostics;
using Microsoft.Extensions.Logging;

namespace PolyTerm.Protocols.RdpFreerdp;

/// <summary>
/// Passes FreeRDP's log messages on to <see cref="ILogger"/>, under
/// <c>FreeRDP.&lt;tag&gt;</c> (issue #355). <see cref="Receive"/> runs on FreeRDP's threads and never
/// blocks: a logger can (the console's waits when its queue is full), so the logging happens on a thread
/// of its own, fed by a bounded queue that drops what doesn't fit. Repeats are collapsed on the way in
/// (see <see cref="FreeRdpLogLimiter"/>), so a flood doesn't push other messages out of it.
/// </summary>
internal sealed class FreeRdpLogForwarder : IDisposable
{
    internal const int QueueCapacity = 2000;

    /// <summary>
    /// FreeRDP writes the secret that lets a session be reconnected into its debug log: its own messages
    /// naming it say <c>ServerAutoReconnectCookie</c> or <c>ClientAutoReconnectCookie</c>. This relies on
    /// FreeRDP's wording, so check it when FreeRDP is upgraded.
    /// </summary>
    private const string SecretMarker = "AutoReconnectCookie";

    private static readonly TimeSpan SweepInterval = TimeSpan.FromSeconds(1);

    private readonly ILoggerFactory _loggerFactory;
    private readonly Func<TimeSpan> _clock;
    private readonly FreeRdpLogLimiter _limiter = new();
    private readonly object _limiterLock = new();
    private readonly BlockingCollection<Item> _queue;
    private readonly Dictionary<string, ILogger> _loggers = []; // the writer thread's own
    private readonly Thread _writer;
    private int _dropped;

    public FreeRdpLogForwarder(ILoggerFactory loggerFactory, Func<TimeSpan>? clock = null, int capacity = QueueCapacity)
    {
        _loggerFactory = loggerFactory;
        var started = Stopwatch.GetTimestamp();
        _clock = clock ?? (() => Stopwatch.GetElapsedTime(started));
        _queue = new BlockingCollection<Item>(capacity);
        // Read here, so the first sweep is timed from now however long the thread takes to get going.
        var created = _clock();
        _writer = new Thread(() => Write(created)) { IsBackground = true, Name = "FreeRDP log" };
        _writer.Start();
    }

    /// <summary>Takes one message. Never blocks.</summary>
    public void Receive(in FreeRdpLogMessage message)
    {
        if (message.Level < FreeRdpLogLevels.Info && message.Text.Contains(SecretMarker, StringComparison.Ordinal))
            return;

        lock (_limiterLock)
        {
            var admitted = _limiter.Admit(message, _clock(), out var ended);
            if (ended is { } summary)
                Enqueue(new Item(summary.Last, summary.Held, summary.Over, null));
            if (admitted)
                Enqueue(new Item(message, 0, default, null));
        }
    }

    /// <summary>
    /// Waits for everything received so far to be logged, repeats still being counted included. For
    /// tests. False if that took longer than <paramref name="timeout"/>.
    /// </summary>
    internal bool Flush(TimeSpan timeout)
    {
        using var done = new ManualResetEventSlim();
        EndWindows(_clock(), all: true);
        return _queue.TryAdd(new Item(default, 0, default, done), timeout) && done.Wait(timeout);
    }

    /// <summary>Logs what's queued and stops the writer thread.</summary>
    public void Dispose()
    {
        if (_queue.IsAddingCompleted) return;
        _queue.CompleteAdding();
        // The queue isn't disposed: Receive may still be called, and the writer may be stuck in a logger.
        _writer.Join(TimeSpan.FromSeconds(2));
    }

    // Summaries are queued like any other message, never logged directly: that would put them ahead of
    // the messages they follow.
    private void EndWindows(TimeSpan now, bool all = false)
    {
        lock (_limiterLock)
        {
            foreach (var summary in _limiter.EndWindows(now, all))
                Enqueue(new Item(summary.Last, summary.Held, summary.Over, null));
        }
    }

    private void Enqueue(in Item item)
    {
        try
        {
            if (!_queue.TryAdd(item))
                Interlocked.Increment(ref _dropped);
        }
        catch (InvalidOperationException)
        {
            // disposed
        }
    }

    private void Write(TimeSpan lastSweep)
    {
        while (!_queue.IsCompleted)
        {
            // An exception here would end the process: a logger factory that has been disposed, say.
            try
            {
                if (_queue.TryTake(out var item, SweepInterval))
                {
                    if (item.Done is { } done)
                        done.Set();
                    else
                        Log(item.Message, item.Held, item.Over);
                }

                if (_clock() - lastSweep < SweepInterval) continue;
                lastSweep = _clock();

                EndWindows(lastSweep);

                if (Interlocked.Exchange(ref _dropped, 0) is var dropped and > 0)
                {
                    LoggerFor("").LogWarning(
                        "{Count} FreeRDP log messages were dropped because they arrived faster than they could be logged.",
                        dropped);
                }
            }
            catch
            {
                // losing a log message is all that can be done
            }
        }
    }

    private void Log(in FreeRdpLogMessage message, int held, TimeSpan over)
    {
        var logger = LoggerFor(message.Tag);
        var level = FreeRdpLogLevels.ToLogLevel(message.Level);
        if (held == 0)
        {
            logger.Log(level, "{Function}: {Message}", message.Function, message.Text);
        }
        else
        {
            logger.Log(level, "{Function}: {Count} more from the same line in {Seconds} s weren't logged. The last: {Message}",
                message.Function, held, (int)Math.Round(over.TotalSeconds), message.Text);
        }
    }

    private ILogger LoggerFor(string tag)
    {
        if (!_loggers.TryGetValue(tag, out var logger))
        {
            var category = tag.Length == 0 ? FreeRdpLogLevels.Category : $"{FreeRdpLogLevels.Category}.{tag}";
            _loggers.Add(tag, logger = _loggerFactory.CreateLogger(category));
        }

        return logger;
    }

    /// <summary>A message (<paramref name="Held"/> 0), a summary of repeats, or <see cref="Flush"/>'s marker.</summary>
    private readonly record struct Item(FreeRdpLogMessage Message, int Held, TimeSpan Over, ManualResetEventSlim? Done);
}
