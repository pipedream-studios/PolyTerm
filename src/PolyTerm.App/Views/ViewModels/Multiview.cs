using System.Collections.ObjectModel;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using PolyTerm.Engine;

namespace PolyTerm.App.ViewModels;

/// <summary>
/// Shows several terminals at once, as tiles (issue #607): every open one, or one tab group's. The active tab's tile is
/// the active one. A tab that has no tile, such as a remote desktop, still shows by itself while it is active, and the
/// tiles come back with the next tab that has one. UI thread only.
/// </summary>
public sealed partial class Multiview : TabScope
{
    private readonly ObservableCollection<SessionTabViewModel> _tiles = [];
    private readonly Func<SessionTabViewModel?> _activeTab;
    private readonly Action<SessionTabViewModel> _activate;

    internal Multiview(ObservableCollection<SessionTabViewModel> tabs, TabGroups groups,
        Func<SessionTabViewModel?> activeTab, Action<SessionTabViewModel> activate) : base(tabs, groups)
    {
        _activeTab = activeTab;
        _activate  = activate;
        Tiles      = new ReadOnlyObservableCollection<SessionTabViewModel>(_tiles);
        Watch();
    }

    /// <summary>The tabs that have a tile, in strip order. Empty while multiview is off.</summary>
    public ReadOnlyObservableCollection<SessionTabViewModel> Tiles { get; }

    /// <summary>Whether multiview is on. The tiles may not be showing: see <see cref="IsShown"/>.</summary>
    [ObservableProperty] private bool _isOn;

    /// <summary>Whether the tiles are what the tab area shows: multiview is on, and the active tab has a tile.</summary>
    [ObservableProperty] private bool _isShown;

    /// <summary>Whether there is a terminal to show.</summary>
    [ObservableProperty] private bool _canStart;

    [ObservableProperty] private string _countText = "";

    /// <summary>Turns multiview on, for the active tab's group or else every terminal, or off.</summary>
    [RelayCommand]
    internal void Toggle()
    {
        if (IsOn) Stop();
        else if (CanStart) Start(_activeTab()?.Group);
    }

    /// <summary>Turns multiview off, leaving <paramref name="tab"/> showing by itself.</summary>
    internal void Leave(SessionTabViewModel tab)
    {
        _activate(tab);
        Stop();
    }

    /// <summary>A group with no terminals in it, such as one of remote desktops, starts with every terminal instead.</summary>
    internal override void Start(TabGroup? group)
    {
        base.Start(group is not null && Tabs.Any(t => t.Group == group && Offers(t)) ? group : null);
        ActivateATile();
    }

    /// <summary>The tab to make active when <paramref name="closing"/>, the active one, closes: the next tile. Null if the tiles aren't showing, or it is the last.</summary>
    internal SessionTabViewModel? NextTile(SessionTabViewModel closing)
    {
        if (!IsShown) return null;
        var at = _tiles.IndexOf(closing);
        return _tiles.ElementAtOrDefault(at + 1) ?? _tiles.ElementAtOrDefault(at - 1);
    }

    internal void OnActiveTabChanged() => IsShown = IsOn && _activeTab() is { } tab && _tiles.Contains(tab);

    private protected override bool Offers(SessionTabViewModel tab) => tab.Surface == SurfaceKind.Terminal;

    private protected override void OnPicked() => ActivateATile();

    private void ActivateATile()
    {
        if (!IsShown && _tiles.Count > 0) _activate(_tiles[0]);
    }

    private protected override void Recount()
    {
        CanStart = Tabs.Any(Offers);
        ShowTiles([.. Tabs.Where(t => Covers(t) && Offers(t))]);
        // With nothing left to show it turns off, rather than come back by itself with the next terminal.
        if (Selected is not null && _tiles.Count == 0)
        {
            Stop();
            return;
        }
        CountText = _tiles.Count == 1 ? "1 terminal" : $"{_tiles.Count} terminals";
        IsOn = Selected is not null;
        OnActiveTabChanged();
    }

    // Changes only what differs, as a tile that goes and comes back loses its zoom and scroll position.
    private void ShowTiles(List<SessionTabViewModel> wanted)
    {
        for (var i = _tiles.Count - 1; i >= 0; i--)
            if (!wanted.Contains(_tiles[i])) _tiles.RemoveAt(i);
        for (var i = 0; i < wanted.Count; i++)
        {
            var at = _tiles.IndexOf(wanted[i]);
            if (at < 0) _tiles.Insert(i, wanted[i]);
            else if (at != i) _tiles.Move(at, i);
        }
    }
}
