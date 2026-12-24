using System.Collections.ObjectModel;

namespace PolyTerm.App.ViewModels;

/// <summary>
/// The tab groups and where grouped tabs sit in the strip (issue #723). A group's tabs are always next to each other:
/// every tab that is added, grouped or replaced goes through here, which picks its place. UI thread only.
/// </summary>
/// <remarks>
/// A group stays in <see cref="All"/> once its last tab has gone, so it can be used again with the same colour, until
/// it is ungrouped. <see cref="SavedTabGroups"/> keeps the list between runs.
/// </remarks>
public sealed class TabGroups
{
    /// <summary>The order new groups take their colours in. Red comes last, as people tend to keep it for production.</summary>
    private static readonly string[] s_newGroupColors = ["Teal", "Purple", "Orange", "Green", "Pink", "Yellow", "Blue", "Red"];

    private readonly ObservableCollection<SessionTabViewModel> _tabs;
    private readonly Func<SessionTabViewModel?> _activeTab;
    private readonly ObservableCollection<TabGroup> _all = [];

    /// <summary>Names groups have had in this run. A connection that was opening during a rename still has the old one.</summary>
    private readonly Dictionary<string, TabGroup> _formerNames = new(StringComparer.OrdinalIgnoreCase);

    /// <summary>Which tabs each group had when <see cref="Update"/> last looked, to tell what has changed.</summary>
    private Dictionary<TabGroup, List<SessionTabViewModel>> _members = [];

    /// <summary>True while several steps make up one change, so nobody is told about the steps.</summary>
    private bool _changing;

    internal TabGroups(ObservableCollection<SessionTabViewModel> tabs, Func<SessionTabViewModel?> activeTab)
    {
        _tabs      = tabs;
        _activeTab = activeTab;
        All        = new ReadOnlyObservableCollection<TabGroup>(_all);
        _tabs.CollectionChanged += (_, _) => Update();
    }

    /// <summary>Every known group, including those with no tab open, in the order they were made.</summary>
    public ReadOnlyObservableCollection<TabGroup> All { get; }

    /// <summary>
    /// A group's open tabs changed: which ones, or their order. Raised once the change is complete. Handlers mustn't
    /// change the tabs themselves.
    /// </summary>
    public event EventHandler<TabGroup>? MembersChanged;

    /// <summary>A group's last open tab has gone, so it is no longer in the strip. Raised after <see cref="MembersChanged"/>.</summary>
    public event EventHandler<TabGroup>? Closed;

    /// <summary>A group was renamed, or joined to another: its name before, the name it goes by now, and the colour it had for settings.</summary>
    internal event Action<string, string, string>? Renamed;

    /// <summary>Whether a saved connection uses a group, which <see cref="Ungroup"/> then keeps. Null means none does.</summary>
    internal Func<TabGroup, bool>? IsSaved { get; set; }

    /// <summary>The group's open tabs, in strip order.</summary>
    public IReadOnlyList<SessionTabViewModel> TabsIn(TabGroup group) => [.. _tabs.Where(t => t.Group == group)];

    /// <summary>The known group called <paramref name="name"/>, or null.</summary>
    public TabGroup? Find(string name) =>
        _all.FirstOrDefault(g => g.Name.Equals(name.Trim(), StringComparison.OrdinalIgnoreCase));

    /// <summary>The group called <paramref name="name"/>, made if there isn't one, with the colour fewest groups use.</summary>
    /// <param name="color">The colour for a new group; null, or one that isn't in <see cref="TabColors"/>, picks one.</param>
    public TabGroup GetOrCreate(string name, string? color = null)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(name);
        if (Find(name) is { } existing) return existing;

        var group = new TabGroup(name.Trim(), TabColors.Normalize(color)
            ?? s_newGroupColors.MinBy(c => _all.Count(g => g.Color == c))!);
        _formerNames.Remove(group.Name);
        _all.Add(group);
        return group;
    }

    /// <summary>
    /// The group a saved connection or a detached session names, which may have been renamed since. Null if there is
    /// none by that name, now or earlier in this run.
    /// </summary>
    internal TabGroup? FindByAnyName(string name) =>
        Find(name) ?? (_formerNames.TryGetValue(name.Trim(), out var renamed) && _all.Contains(renamed) ? renamed : null);

    /// <summary>
    /// Renames <paramref name="group"/>. If another group has that name already the two become one: the tabs join the
    /// other group, and <paramref name="group"/> goes.
    /// </summary>
    public void Rename(TabGroup group, string name)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(name);
        var before = group.Name;
        if (Find(name) is not { } other || other == group)
        {
            if (before == name.Trim()) return;
            _formerNames.Remove(name.Trim());
            group.Name = name.Trim();
            if (!before.Equals(group.Name, StringComparison.OrdinalIgnoreCase)) _formerNames[before] = group;
            Renamed?.Invoke(before, group.Name, group.SavedColor);
            return;
        }

        _all.Remove(group);
        Change(() =>
        {
            foreach (var tab in TabsIn(group)) Place(tab, other);
        });
        // A detached session may still hold the old group. With this name it finds the other one when it comes back.
        group.Name = other.Name;
        foreach (var former in _formerNames.Where(f => f.Value == group).Select(f => f.Key).ToList()) _formerNames[former] = other;
        _formerNames[before] = other;
        Renamed?.Invoke(before, other.Name, group.SavedColor);
    }

    /// <summary>
    /// Takes every tab out of <paramref name="group"/>, leaving them where they are, and forgets the group unless a
    /// saved connection uses it.
    /// </summary>
    public void Ungroup(TabGroup group)
    {
        if (IsSaved?.Invoke(group) != true) _all.Remove(group);
        Change(() =>
        {
            foreach (var tab in TabsIn(group)) tab.Group = null;
        });
    }

    /// <summary>Forgets a group, unless a tab is in it.</summary>
    internal void Forget(TabGroup group)
    {
        if (!_tabs.Any(t => t.Group == group)) _all.Remove(group);
    }

    /// <summary>
    /// Puts an open tab in <paramref name="group"/>, after the tabs already there, or takes it out of its group (null).
    /// It only moves if it has to. A tab that has closed meanwhile is ignored.
    /// </summary>
    public void SetGroup(SessionTabViewModel tab, TabGroup? group)
    {
        if (tab.Group == group || !_tabs.Contains(tab)) return;
        Change(() => Place(tab, group));
    }

    /// <summary>Adds a new tab: after its group's last one, or at the end of the strip.</summary>
    internal void Add(SessionTabViewModel tab, TabGroup? group = null) => Change(() =>
    {
        tab.Group = group;
        var last = LastIndexOf(group);
        _tabs.Insert(last < 0 ? _tabs.Count : last + 1, tab);
    });

    /// <summary>
    /// Puts <paramref name="replacement"/>, which is already open, in <paramref name="old"/>'s place and group, and
    /// removes <paramref name="old"/>. A group with just that tab stays open throughout.
    /// </summary>
    internal void Replace(SessionTabViewModel old, SessionTabViewModel replacement) => Change(() =>
    {
        replacement.Group = old.Group;
        var from = _tabs.IndexOf(replacement);
        var to   = _tabs.IndexOf(old);
        Move(from, from < to ? to - 1 : to);
        _tabs.Remove(old);
    });

    /// <summary>The group a detached session was in, made again if it has been ungrouped since.</summary>
    internal TabGroup Restore(TabGroup group) => FindByAnyName(group.Name) ?? GetOrCreate(group.Name, group.Color);

    /// <summary>The group for a connection whose settings name <paramref name="name"/>, made if there isn't one; null for no name.</summary>
    internal TabGroup? ForConnection(string? name) => name is null ? null : FindByAnyName(name) ?? GetOrCreate(name);

    private void Place(SessionTabViewModel tab, TabGroup? group)
    {
        tab.Group = null;
        var from = _tabs.IndexOf(tab);
        var last = LastIndexOf(group);

        // With no tabs to join it stays put, unless that is between two tabs of the group it is leaving.
        if (last < 0 && from > 0 && from < _tabs.Count - 1
            && _tabs[from - 1].Group is { } around && _tabs[from + 1].Group == around)
            last = LastIndexOf(around);

        tab.Group = group;
        if (last >= 0) Move(from, last < from ? last + 1 : last);
    }

    private int LastIndexOf(TabGroup? group)
    {
        if (group is null) return -1;
        for (var i = _tabs.Count - 1; i >= 0; i--)
            if (_tabs[i].Group == group) return i;
        return -1;
    }

    /// <summary>
    /// Moves a tab. Moving the active one directly makes the TabControl drop its selection and pick another tab, so
    /// the tabs it passes are moved to its other side instead.
    /// </summary>
    private void Move(int from, int to)
    {
        if (from == to) return;
        if (_tabs[from] != _activeTab())
        {
            _tabs.Move(from, to);
            return;
        }

        for (; from < to; from++) _tabs.Move(from + 1, from);
        for (; from > to; from--) _tabs.Move(from - 1, from);
    }

    private void Change(Action change)
    {
        _changing = true;
        try { change(); }
        finally { _changing = false; }
        Update();
    }

    /// <summary>Marks each group's first tab, which shows its name, and tells of any group whose tabs have changed.</summary>
    private void Update()
    {
        if (_changing) return;

        for (var i = 0; i < _tabs.Count; i++)
            _tabs[i].IsFirstInGroup = _tabs[i].Group is { } group && (i == 0 || _tabs[i - 1].Group != group);

        var before = _members;
        _members = _tabs.Where(t => t.Group is not null).GroupBy(t => t.Group!).ToDictionary(g => g.Key, g => g.ToList());

        var changed = before.Keys.Union(_members.Keys)
            .Where(g => !(before.GetValueOrDefault(g) ?? []).SequenceEqual(_members.GetValueOrDefault(g) ?? []))
            .ToList();
        var closed = before.Keys.Where(g => !_members.ContainsKey(g)).ToList();
        foreach (var group in changed) MembersChanged?.Invoke(this, group);
        foreach (var group in closed) Closed?.Invoke(this, group);
    }
}
