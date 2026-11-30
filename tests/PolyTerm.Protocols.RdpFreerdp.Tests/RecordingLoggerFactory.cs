using System.Collections.Concurrent;
using Microsoft.Extensions.Logging;

namespace PolyTerm.Protocols.RdpFreerdp.Tests;

/// <summary>Keeps everything logged to it. <see cref="Gate"/>, while unset, holds up whoever is logging.</summary>
internal sealed class RecordingLoggerFactory(LogLevel minimum = LogLevel.Trace) : ILoggerFactory
{
    public ConcurrentQueue<(string Category, LogLevel Level, string Message)> Entries { get; } = new();

    public ManualResetEventSlim Gate { get; } = new(initialState: true);

    public ILogger CreateLogger(string categoryName) => new Logger(this, categoryName, minimum);

    public void AddProvider(ILoggerProvider provider) => throw new NotSupportedException();

    public void Dispose()
    {
    }

    private sealed class Logger(RecordingLoggerFactory owner, string category, LogLevel minimum) : ILogger
    {
        public IDisposable? BeginScope<TState>(TState state)
            where TState : notnull => null;

        public bool IsEnabled(LogLevel logLevel) => logLevel >= minimum && logLevel != LogLevel.None;

        public void Log<TState>(LogLevel logLevel, EventId eventId, TState state, Exception? exception,
            Func<TState, Exception?, string> formatter)
        {
            if (!IsEnabled(logLevel)) return;
            owner.Gate.Wait(TimeSpan.FromSeconds(30));
            owner.Entries.Enqueue((category, logLevel, formatter(state, exception)));
        }
    }
}
