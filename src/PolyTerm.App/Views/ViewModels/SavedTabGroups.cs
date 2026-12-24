using System.Collections.Specialized;
using System.ComponentModel;
using Avalonia.Threading;

namespace PolyTerm.App.ViewModels;

/// <summary>
/// Keeps the tab groups and what is saved in step (issue #724): the list of groups in settings, and the group names in
/// saved connections, which change with the group's. UI thread only.
/// </summary>
internal sealed class SavedTabGroups
{
    private readonly TabGroups _groups;
    private readonly ConnectionTreeViewModel _tree;
    private readonly TabGroupStore? _store;

    /// <summary>
    /// Names that saved connections may still have after a rename, with their colours: while they are being updated,
    /// and afterwards if that failed. They are saved with the groups, so the next run has them, but aren't groups in this one.
    /// </summary>
    private readonly Dictionary<string, string> _oldNames = new(StringComparer.OrdinalIgnoreCase);

    /// <param name="store">Null, as in most tests, keeps the groups only until PolyTerm quits.</param>
    public SavedTabGroups(TabGroups groups, ConnectionTreeViewModel tree, TabGroupStore? store)
    {
        _groups = groups;
        _tree   = tree;
        _store  = store;

        foreach (var (name, color) in store?.Load() ?? [])
        {
            if (groups.Find(name) is not null) continue;
            var group = groups.GetOrCreate(name, color);
            if (TabColors.Normalize(color) is null) group.UnknownColor = color;
        }
        var loaded = groups.All.ToList();

        groups.IsSaved  = group => tree.UsesTabGroup(group.Name);
        groups.Renamed += OnRenamed;
        foreach (var group in loaded) group.PropertyChanged += OnGroupChanged;
        ((INotifyCollectionChanged)groups.All).CollectionChanged += OnGroupsChanged;

        if (loaded.Count > 0) Work = ForgetUnusedAsync(loaded);
    }

    /// <summary>The latest work on the saved connections. It never fails. Each piece waits for the one before.</summary>
    internal Task Work { get; private set; } = Task.CompletedTask;

    private void Save()
    {
        // A group by that name again speaks for itself.
        foreach (var group in _groups.All) _oldNames.Remove(group.Name);
        _store?.Save([.. _groups.All.Select(g => (g.Name, g.SavedColor)), .. _oldNames.Select(o => (o.Key, o.Value))]);
    }

    private void OnGroupsChanged(object? sender, NotifyCollectionChangedEventArgs e)
    {
        foreach (var group in e.OldItems?.OfType<TabGroup>() ?? []) group.PropertyChanged -= OnGroupChanged;
        foreach (var group in e.NewItems?.OfType<TabGroup>() ?? []) group.PropertyChanged += OnGroupChanged;
        Save();
    }

    private void OnGroupChanged(object? sender, PropertyChangedEventArgs e)
    {
        if (e.PropertyName is nameof(TabGroup.Name) or nameof(TabGroup.Color)) Save();
    }

    private void OnRenamed(string from, string to, string color)
    {
        KeepOldName(from, color, keep: true);
        // The tree's own copies at once, as Edit, Rename and Duplicate work on those.
        _tree.RenameTabGroupInNodes(from, to);
        Work = RenameAsync(Work, from, to, color);
    }

    private async Task RenameAsync(Task before, string from, string to, string color)
    {
        await before.ConfigureAwait(false);
        var done = await _tree.RenameTabGroupAsync(from, to).ConfigureAwait(false);
        await Dispatcher.UIThread.InvokeAsync(() => KeepOldName(from, color, keep: !done));
    }

    private void KeepOldName(string name, string color, bool keep)
    {
        if (keep) _oldNames[name] = color;
        else if (!_oldNames.Remove(name)) return;
        Save();
    }

    /// <summary>
    /// Drops the groups from earlier runs that no connection uses and no tab is in, so that the list doesn't grow for
    /// ever. If the connections can't be read, all of them stay.
    /// </summary>
    private async Task ForgetUnusedAsync(IReadOnlyList<TabGroup> loaded)
    {
        if (await _tree.TabGroupsInUseAsync().ConfigureAwait(false) is not { } used) return;
        await Dispatcher.UIThread.InvokeAsync(() =>
        {
            foreach (var group in loaded.Where(g => !used.Contains(g.Name) && !_tree.UsesTabGroup(g.Name))) _groups.Forget(group);
        });
    }
}
