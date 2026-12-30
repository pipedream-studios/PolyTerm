using Avalonia.Threading;
using CommunityToolkit.Mvvm.ComponentModel;
using PolyTerm.App.Surfaces.Terminal;
using PolyTerm.Engine;
using PolyTerm.Terminal;

namespace PolyTerm.App.ViewModels;

/// <summary>
/// What a tab shows of what its program says it is doing (issue #869): the program's latest status, and whether the
/// user has looked at a result. It follows the terminal itself, so it also works for a tab that isn't on show. UI
/// thread only, apart from the reports, which arrive on the thread that feeds the terminal.
/// </summary>
public sealed class TabStatus : ObservableObject, IDisposable
{
    internal const int MaxShownMessage = 200;

    private readonly Func<bool> _isLookedAt;
    private TerminalStatus? _following;
    private ITerminalChannel? _channel;
    private ProgramStatus _program = ProgramStatus.None;
    private bool _seen;

    private ProgramStatus _latest = ProgramStatus.None;
    private int _posted;

    /// <param name="isLookedAt">Whether the user is looking at the tab now.</param>
    public TabStatus(Func<bool> isLookedAt) => _isLookedAt = isLookedAt;

    /// <summary>Whether the program has said anything. Without it the tab has no icon, and no room for one.</summary>
    public bool HasStatus => _program.State != ProgramState.None;

    /// <summary>The state to show. A result the user has looked at shows as idle.</summary>
    public ProgramState Shown => _seen && IsResult ? ProgramState.Idle : _program.State;

    private bool IsResult => _program.State is ProgramState.Done or ProgramState.Error;

    /// <summary>The state in words, for the tab's name in a screen reader; null when there is nothing to say.</summary>
    public string? Words => Shown switch
    {
        ProgramState.Working => _program.Progress is { } percent ? $"working, {percent}%" : "working",
        ProgramState.Blocked => _program.Kind switch
        {
            "permission" => "waiting for your permission",
            "question"   => "waiting for your answer",
            "auth"       => "waiting for you to sign in",
            _            => "waiting for you",
        },
        ProgramState.Done  => "finished",
        ProgramState.Error => "failed",
        _                  => null,
    };

    /// <summary>The state in words, then the program's own message. That is untrusted: show it as plain text only.</summary>
    public string ToolTip
    {
        get
        {
            var words = Words ?? "idle";
            words = char.ToUpperInvariant(words[0]) + words[1..];
            return _program.Message is { } message ? $"{words}: {Shorten(message)}" : words;
        }
    }

    /// <summary>
    /// Follows <paramref name="channel"/> from now on, or nothing if it is null. Does nothing if it is followed already.
    /// </summary>
    public void Follow(ITerminalChannel? channel)
    {
        if (_channel == channel) return;
        Stop();
        Set(ProgramStatus.None);
        _channel = channel;
        if (channel is not null) _following = new TerminalStatus(channel, status => OnReported(channel, status));
    }

    /// <summary>The session has ended, and the program with it: only a result stays, for the user to find.</summary>
    public void SessionEnded()
    {
        Stop();
        if (!IsResult) Set(ProgramStatus.None);
    }

    /// <summary>Takes the icon away, for a program that crashed. It comes back with the program's next report.</summary>
    public void Clear()
    {
        _following?.Clear();
        Set(ProgramStatus.None);
    }

    /// <summary>The user is looking at the tab, so a result has been seen.</summary>
    public void MarkSeen()
    {
        if (IsResult && !_seen) Set(_program, seen: true);
    }

    public void Dispose() => Stop();

    private void Stop()
    {
        _following?.Dispose();
        _following = null;
        _channel = null;
    }

    // On the thread that feeds the terminal. However fast a program reports, at most one call waits for the UI
    // thread, and it takes the latest.
    private void OnReported(ITerminalChannel channel, ProgramStatus status)
    {
        Volatile.Write(ref _latest, status);
        if (Interlocked.Exchange(ref _posted, 1) == 1) return;
        Dispatcher.UIThread.Post(() =>
        {
            Volatile.Write(ref _posted, 0);
            if (_channel == channel) Set(Volatile.Read(ref _latest));
        }, DispatcherPriority.Background);
    }

    // Both at once, so that a result that was seen doesn't show again for a moment when the next status arrives.
    private void Set(ProgramStatus status, bool seen = false)
    {
        if (status == _program && seen == _seen) return;
        _program = status;
        _seen = seen || (IsResult && _isLookedAt());
        OnPropertyChanged(string.Empty);
    }

    private static string Shorten(string text)
    {
        if (text.Length <= MaxShownMessage) return text;
        var end = char.IsHighSurrogate(text[MaxShownMessage - 1]) ? MaxShownMessage - 1 : MaxShownMessage;
        return text[..end] + "…";
    }
}
