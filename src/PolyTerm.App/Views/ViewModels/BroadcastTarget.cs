using System.Collections.ObjectModel;
using System.ComponentModel;
using CommunityToolkit.Mvvm.ComponentModel;
using PolyTerm.Engine;

namespace PolyTerm.App.ViewModels;

/// <summary>One entry in the broadcast bar's target picker: all terminals (a null <paramref name="Group"/>), or one tab group.</summary>
public sealed record BroadcastChoice(TabGroup? Group)
{
    /// <summary>What a screen reader says for it.</summary>
    public override string ToString() => Group is null ? "All terminals" : $"Group {Group.Name}";
}

/// <summary>
/// Which sessions broadcast input goes to (issue #725): every open terminal, or one tab group's. It only ever changes
/// when broadcast is turned on or off, or the user picks another. In particular, when the target group goes away the
/// target becomes nothing (<see cref="Lost"/>), never everything. UI thread only.
/// </summary>
public sealed partial class BroadcastTarget : ObservableObject
{
    private static readonly BroadcastChoice s_all = new((TabGroup?)null);

    private readonly ObservableCollection<SessionTabViewModel> _tabs;
    private readonly TabGroups _groups;
    private readonly ISessionManager _sessions;
    private readonly HashSet<SessionTabViewModel> _watched = [];
    private readonly ObservableCollection<BroadcastChoice> _choices = [s_all];
    private BroadcastChoice? _selected;

    internal BroadcastTarget(ObservableCollection<SessionTabViewModel> tabs, TabGroups groups, ISessionManager sessions)
    {
        _tabs     = tabs;
        _groups   = groups;
        _sessions = sessions;
        Choices   = new ReadOnlyObservableCollection<BroadcastChoice>(_choices);

        _tabs.CollectionChanged += (_, _) => WatchTabs();
        _groups.MembersChanged  += (_, _) => Refresh();
        _groups.Closed          += (_, group) => OnGroupClosed(group);
        WatchTabs();
    }

    /// <summary>What can be picked: all terminals, then each group with a tab open, in the order the groups were made.</summary>
    public ReadOnlyObservableCollection<BroadcastChoice> Choices { get; }

    /// <summary>
    /// The target, or null while broadcast is off. Setting it is the user's pick; while broadcast is off, or for null or
    /// anything not in <see cref="Choices"/> (a picker clears its selection at times of its own), it does nothing.
    /// </summary>
    public BroadcastChoice? Selected
    {
        get => _selected;
        set
        {
            if (value == _selected) return;
            if (_selected is not null && value is not null && _choices.Contains(value)) Select(value);
            else OnPropertyChanged(); // So the picker shows what the target still is.
        }
    }

    /// <summary>How many sessions input would reach now.</summary>
    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(CountText))]
    private int _count;

    public string CountText => Count switch
    {
        0 => "No sessions",
        1 => "1 session",
        var n => $"{n} sessions",
    };

    /// <summary>The command box's hint.</summary>
    public string Hint => Selected?.Group is { } group
        ? $"Type to broadcast to group {group.Name}…"
        : "Type to broadcast to all terminals except serial…";

    /// <summary>The target group has gone, so there is no target any more.</summary>
    internal event EventHandler<TabGroup>? Lost;

    /// <summary>Broadcast was turned on: the target is <paramref name="group"/>, or every terminal if null.</summary>
    internal void Start(TabGroup? group)
    {
        Refresh();
        Select(group is null ? s_all : _choices.FirstOrDefault(c => c.Group == group));
    }

    /// <summary>Broadcast was turned off: nothing is the target.</summary>
    internal void Stop() => Select(null);

    /// <summary>The sessions input goes to if sent now, worked out afresh. Send to these straight away; don't keep them.</summary>
    internal IReadOnlyList<Guid> Sessions() => Selected is not { } target ? [] :
    [
        .. _tabs.Where(t => (target.Group is null || t.Group == target.Group)
                            && t.Terminal is not null && _sessions.AcceptsBroadcast(t.SessionId))
            .Select(t => t.SessionId),
    ];

    private void Select(BroadcastChoice? choice)
    {
        if (_selected?.Group is { } before) before.PropertyChanged -= OnTargetGroupChanged;
        _selected = choice;
        if (_selected?.Group is { } now) now.PropertyChanged += OnTargetGroupChanged;

        Count = Sessions().Count;
        OnPropertyChanged(nameof(Selected));
        OnPropertyChanged(nameof(Hint));
    }

    private void OnTargetGroupChanged(object? sender, PropertyChangedEventArgs e)
    {
        if (e.PropertyName == nameof(TabGroup.Name)) OnPropertyChanged(nameof(Hint));
    }

    private void OnGroupClosed(TabGroup group)
    {
        if (Selected?.Group == group)
        {
            Stop();
            Lost?.Invoke(this, group);
        }
        Refresh();
    }

    /// <summary>
    /// Brings <see cref="Choices"/> and <see cref="Count"/> up to date. Entries are added and removed, never moved or
    /// replaced, and the target's own isn't removed while it is the target: a picker would drop its selection.
    /// </summary>
    private void Refresh()
    {
        var open = _groups.All.Where(g => _tabs.Any(t => t.Group == g)).ToList();
        for (var i = _choices.Count - 1; i > 0; i--)
            if (!open.Contains(_choices[i].Group!) && _choices[i] != _selected) _choices.RemoveAt(i);

        for (var i = 0; i < open.Count; i++)
            if (_choices.All(c => c.Group != open[i]))
                _choices.Insert(Math.Min(i + 1, _choices.Count), new BroadcastChoice(open[i]));

        Count = Sessions().Count;
    }

    private void WatchTabs()
    {
        foreach (var gone in _watched.Except(_tabs).ToList())
        {
            gone.PropertyChanged -= OnTabChanged;
            _watched.Remove(gone);
        }
        foreach (var tab in _tabs)
            if (_watched.Add(tab)) tab.PropertyChanged += OnTabChanged;
        Count = Sessions().Count;
    }

    // A session that ends, or loses its connection and gets it back, starts or stops counting.
    private void OnTabChanged(object? sender, PropertyChangedEventArgs e)
    {
        if (e.PropertyName is nameof(SessionTabViewModel.IsEnded) or nameof(SessionTabViewModel.IsConnected)
            or nameof(SessionTabViewModel.Terminal))
            Count = Sessions().Count;
    }
}
