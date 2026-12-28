using System.Collections.ObjectModel;
using System.Collections.Specialized;
using CommunityToolkit.Mvvm.ComponentModel;

namespace PolyTerm.App.ViewModels;

/// <summary>One entry in a picker of open tabs: all terminals (a null <paramref name="Group"/>), or one tab group.</summary>
public sealed record TabScopeChoice(TabGroup? Group)
{
    /// <summary>What a screen reader says for it.</summary>
    public override string ToString() => Group is null ? "All terminals" : $"Group {Group.Name}";
}

/// <summary>
/// Which open tabs something applies to: every terminal, or one tab group's. Broadcast (<see cref="BroadcastTarget"/>)
/// and multiview (<see cref="Multiview"/>) each have one. It only ever changes when it is started or stopped, or the user
/// picks another. In particular, when its group goes away it becomes nothing, never everything. UI thread only.
/// </summary>
public abstract class TabScope : ObservableObject
{
    private static readonly TabScopeChoice s_all = new((TabGroup?)null);

    private readonly TabGroups _groups;
    private readonly HashSet<SessionTabViewModel> _watched = [];
    private readonly ObservableCollection<TabScopeChoice> _choices = [s_all];
    private TabScopeChoice? _selected;

    private protected TabScope(ObservableCollection<SessionTabViewModel> tabs, TabGroups groups)
    {
        Tabs    = tabs;
        _groups = groups;
        Choices = new ReadOnlyObservableCollection<TabScopeChoice>(_choices);
    }

    private protected ObservableCollection<SessionTabViewModel> Tabs { get; }

    /// <summary>What can be picked: all terminals, then each group with a tab open, in the order the groups were made.</summary>
    public ReadOnlyObservableCollection<TabScopeChoice> Choices { get; }

    /// <summary>
    /// What is picked, or null while off. Setting it is the user's pick; while off, or for null or anything not in
    /// <see cref="Choices"/> (a picker clears its selection at times of its own), it does nothing.
    /// </summary>
    public TabScopeChoice? Selected
    {
        get => _selected;
        set
        {
            if (value == _selected) return;
            if (_selected is not null && value is not null && _choices.Contains(value))
            {
                Select(value);
                OnPicked();
            }
            else OnPropertyChanged(); // So the picker shows what is still selected.
        }
    }

    /// <summary>The group picked has gone, so nothing is any more.</summary>
    internal event EventHandler<TabGroup>? Lost;

    /// <summary>Turned on, for <paramref name="group"/>, or every terminal if null.</summary>
    internal virtual void Start(TabGroup? group)
    {
        Refresh();
        Select(group is null ? s_all : _choices.FirstOrDefault(c => c.Group == group));
    }

    /// <summary>Turned off: nothing is picked.</summary>
    internal void Stop() => Select(null);

    /// <summary>The tabs, or a tab in the scope, may have changed: work out afresh what follows from them.</summary>
    private protected abstract void Recount();

    /// <summary>Whether a tab is of use here. A group with none that are isn't offered.</summary>
    private protected virtual bool Offers(SessionTabViewModel tab) => true;

    /// <summary>The user picked another choice, which has taken effect.</summary>
    private protected virtual void OnPicked() { }

    /// <summary>A property of an open tab changed.</summary>
    private protected virtual void OnTabChanged(object? sender, System.ComponentModel.PropertyChangedEventArgs e) { }

    /// <summary>Something about the group picked changed, such as its name, or another choice was picked.</summary>
    private protected virtual void OnSelectedGroupChanged() { }

    private protected bool Covers(SessionTabViewModel tab) =>
        _selected is { } scope && (scope.Group is null || tab.Group == scope.Group);

    /// <summary>Starts following the tabs and groups. The last thing a subclass's constructor does.</summary>
    private protected void Watch()
    {
        Tabs.CollectionChanged += OnTabsChanged;
        _groups.MembersChanged += (_, _) => Refresh();
        _groups.Closed         += (_, group) => OnGroupClosed(group);
        WatchTabs();
    }

    private void Select(TabScopeChoice? choice)
    {
        if (_selected?.Group is { } before) before.PropertyChanged -= OnGroupPropertyChanged;
        _selected = choice;
        if (_selected?.Group is { } now) now.PropertyChanged += OnGroupPropertyChanged;

        Recount();
        OnPropertyChanged(nameof(Selected));
        OnSelectedGroupChanged();
    }

    private void OnGroupPropertyChanged(object? sender, System.ComponentModel.PropertyChangedEventArgs e)
    {
        if (e.PropertyName == nameof(TabGroup.Name)) OnSelectedGroupChanged();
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
    /// Brings <see cref="Choices"/> up to date. Entries are added and removed, never moved or replaced, and the one
    /// picked isn't removed while it is picked: a picker would drop its selection.
    /// </summary>
    private void Refresh()
    {
        var open = _groups.All.Where(g => Tabs.Any(t => t.Group == g && Offers(t))).ToList();
        for (var i = _choices.Count - 1; i > 0; i--)
            if (!open.Contains(_choices[i].Group!) && _choices[i] != _selected) _choices.RemoveAt(i);

        for (var i = 0; i < open.Count; i++)
            if (_choices.All(c => c.Group != open[i]))
                _choices.Insert(Math.Min(i + 1, _choices.Count), new TabScopeChoice(open[i]));

        Recount();
    }

    private void OnTabsChanged(object? sender, NotifyCollectionChangedEventArgs e) => WatchTabs();

    private void WatchTabs()
    {
        foreach (var gone in _watched.Except(Tabs).ToList())
        {
            gone.PropertyChanged -= OnTabChanged;
            _watched.Remove(gone);
        }
        foreach (var tab in Tabs)
            if (_watched.Add(tab)) tab.PropertyChanged += OnTabChanged;
        Recount();
    }
}
