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

    /// <param name="store">Null, as in most tests, keeps the groups only until PolyTerm quits.</param>
    public SavedTabGroups(TabGroups groups, ConnectionTreeViewModel tree, TabGroupStore? store)
    {
        _groups = groups;
        _tree   = tree;
        _store  = store;

        foreach (var (name, color) in store?.Load() ?? []) groups.GetOrCreate(name, color);
        var loaded = groups.All.ToList();

        groups.IsSaved  = group => tree.UsesTabGroup(group.Name);
        groups.Renamed += OnRenamed;
        foreach (var group in loaded) group.PropertyChanged += OnGroupChanged;
        ((INotifyCollectionChanged)groups.All).CollectionChanged += OnGroupsChanged;

        if (loaded.Count > 0) Work = ForgetUnusedAsync(loaded);
    }

    /// <summary>The latest work on the saved connections. It never fails. Each piece waits for the one before.</summary>
    internal Task Work { get; private set; } = Task.CompletedTask;

    private void Save() => _store?.Save(_groups.All);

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

    private void OnRenamed(string from, string to)
    {
        // The tree's own copies at once, as Edit, Rename and Duplicate work on those.
        _tree.RenameTabGroupInNodes(from, to);
        Work = RenameAsync(Work, from, to);
    }

    private async Task RenameAsync(Task before, string from, string to)
    {
        await before.ConfigureAwait(false);
        await _tree.RenameTabGroupAsync(from, to).ConfigureAwait(false);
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
