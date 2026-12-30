using Avalonia.Threading;
using PolyTerm.Terminal;

namespace PolyTerm.App.ViewModels;

/// <summary>
/// Tells screen readers when the program in a tab the user isn't looking at needs them, has finished or has failed
/// (issue #869). Never for a frame of the icon, nor for work starting. A program can change its status as fast as it can
/// write, so a state has to last <c>settle</c> first, and a tab is announced at most once every <c>gap</c>.
/// </summary>
internal sealed class TabStatusAnnouncer(Action<string> announce, TimeSpan settle, TimeSpan gap)
{
    private readonly Dictionary<SessionTabViewModel, (ProgramState Waiting, DateTime? Last, IDisposable? Timer)> _tabs = [];

    /// <summary>The tab's status, or whether it has been seen, has changed.</summary>
    public void Changed(SessionTabViewModel tab)
    {
        var (waiting, last, timer) = _tabs.GetValueOrDefault(tab);
        var state = tab.Status.Shown is var shown and (ProgramState.Blocked or ProgramState.Done or ProgramState.Error) && !tab.IsLookedAt
            ? shown : ProgramState.None;
        if (state == waiting) return;

        timer?.Dispose();
        if (state == ProgramState.None)
        {
            _tabs[tab] = (state, last, null);
            return;
        }

        var wait = last + gap - DateTime.UtcNow is { } left && left > settle ? left : settle;
        _tabs[tab] = (state, last, DispatcherTimer.RunOnce(() =>
        {
            _tabs[tab] = (state, DateTime.UtcNow, null);
            if (!tab.IsLookedAt) announce($"{tab.Title}: {tab.Status.Words}");
        }, wait));
    }

    /// <summary>The tab is closed.</summary>
    public void Forget(SessionTabViewModel tab)
    {
        if (_tabs.Remove(tab, out var known)) known.Timer?.Dispose();
    }
}
