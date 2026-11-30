namespace PolyTerm.Protocols.RdpFreerdp;

/// <summary>
/// Collapses repeats in FreeRDP's log (issue #355): sharing a folder full of sockets, for one, makes it
/// log two errors per file, hundreds of lines a second. Messages are counted by the line of FreeRDP's
/// source that logged them, not by their text, which often carries a path or a number.
/// <list type="bullet">
/// <item>In each <see cref="Window"/> a line gets <see cref="Burst"/> messages through, or
/// <see cref="VerboseBurst"/> at Debug and Trace, where one line writing many different messages in a
/// connect is normal.</item>
/// <item>The rest are counted, and reported with the last of them when the window ends.</item>
/// <item>A line that went over gets nothing but that report in the next window, so a flood that carries
/// on is one entry per window. It's back to normal after a window in which it stayed within the burst.</item>
/// </list>
/// Not thread-safe.
/// </summary>
internal sealed class FreeRdpLogLimiter
{
    internal const int Burst = 10;
    internal const int VerboseBurst = 100;
    internal static readonly TimeSpan Window = TimeSpan.FromSeconds(10);

    private readonly Dictionary<(string Tag, int Line, int Level), State> _lines = [];

    /// <summary>
    /// True if <paramref name="message"/> should be logged. If this line's window has ended with messages
    /// held back, <paramref name="ended"/> reports them: log it first.
    /// </summary>
    public bool Admit(in FreeRdpLogMessage message, TimeSpan now, out Summary? ended)
    {
        ended = null;
        var key = (message.Tag, message.Line, message.Level);
        if (!_lines.TryGetValue(key, out var state))
        {
            var burst = message.Level < FreeRdpLogLevels.Info ? VerboseBurst : Burst;
            _lines.Add(key, state = new State(burst, now));
        }
        else if (now - state.Start >= Window)
        {
            ended = state.Restart(now);
        }

        state.Seen++;
        if (!state.Muted && state.Seen <= state.Burst)
            return true;

        state.Held++;
        state.Last = message;
        return false;
    }

    /// <summary>
    /// Ends every window that has run its time, or all of them with <paramref name="all"/>, and returns
    /// what they held back. Without this, nothing would report a flood that stopped.
    /// </summary>
    public IReadOnlyList<Summary> EndWindows(TimeSpan now, bool all = false)
    {
        List<Summary>? summaries = null;
        List<(string, int, int)>? quiet = null;
        foreach (var (key, state) in _lines)
        {
            if (!all && now - state.Start < Window) continue;
            // A line with nothing in its window is forgotten, muted or not.
            if (state.Seen == 0)
                (quiet ??= []).Add(key);
            else if (state.Restart(now) is { } summary)
                (summaries ??= []).Add(summary);
        }

        if (quiet is not null)
        {
            foreach (var key in quiet)
                _lines.Remove(key);
        }

        return summaries ?? (IReadOnlyList<Summary>)[];
    }

    /// <summary><paramref name="Held"/> messages weren't logged in the <paramref name="Over"/> up to now; <paramref name="Last"/> was the latest.</summary>
    internal readonly record struct Summary(FreeRdpLogMessage Last, int Held, TimeSpan Over);

    private sealed class State(int burst, TimeSpan start)
    {
        public int Burst { get; } = burst;
        public TimeSpan Start = start;
        public int Seen;
        public int Held;
        public bool Muted;
        public FreeRdpLogMessage Last;

        public Summary? Restart(TimeSpan now)
        {
            Summary? summary = Held > 0 ? new Summary(Last, Held, now - Start) : null;
            Muted = Seen > Burst;
            Start = now;
            Seen = 0;
            Held = 0;
            return summary;
        }
    }
}

/// <summary>One message from FreeRDP's log. <paramref name="Level"/> is a WLOG_* value.</summary>
internal readonly record struct FreeRdpLogMessage(int Level, string Tag, string Function, int Line, string Text);
