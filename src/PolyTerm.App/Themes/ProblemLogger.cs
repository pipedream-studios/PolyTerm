using Microsoft.Extensions.Logging;

namespace PolyTerm.App.Themes;

/// <summary>
/// Keeps what the theme loader logs, so that it can be shown to a theme's author, and passes it on. The loader
/// logs something only when it refuses, drops or ignores part of a theme.
/// </summary>
internal sealed class ProblemLogger(ILogger inner) : ILogger
{
    public List<string> Problems { get; } = [];

    public IDisposable? BeginScope<TState>(TState state) where TState : notnull => inner.BeginScope(state);

    public bool IsEnabled(LogLevel logLevel) => logLevel >= LogLevel.Information || inner.IsEnabled(logLevel);

    public void Log<TState>(LogLevel logLevel, EventId eventId, TState state, Exception? exception,
        Func<TState, Exception?, string> formatter)
    {
        // Information too: a misspelt section is only "not used by this version", and its author needs to know.
        if (logLevel >= LogLevel.Information) Problems.Add(formatter(state, exception));
        inner.Log(logLevel, eventId, state, exception, formatter);
    }
}
