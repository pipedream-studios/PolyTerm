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
    private readonly ISessionManager _sessions;

    internal Multiview(ObservableCollection<SessionTabViewModel> tabs, TabGroups groups, ISessionManager sessions,
        Func<SessionTabViewModel?> activeTab, Action<SessionTabViewModel> activate) : base(tabs, groups)
    {
        _sessions  = sessions;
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

    /// <summary>
    /// Whether what is typed in one tile goes to them all (issue #818). It is for the tiles on show, so it goes off when
    /// they do, and never comes on by itself.
    /// </summary>
    [ObservableProperty] private bool _isLive;

    /// <summary>The tiles that get what is typed in the active one, itself included. Empty unless <see cref="IsLive"/>.</summary>
    [ObservableProperty] private IReadOnlyList<SessionTabViewModel> _receivers = [];

    /// <summary>Who gets the typing, in words. Empty unless <see cref="IsLive"/>.</summary>
    [ObservableProperty] private string _liveText = "";

    /// <summary>
    /// Raised when <see cref="IsLive"/> went off by itself, as there are no tiles left. Someone may still be typing, and
    /// the rest must not go to whatever shows next.
    /// </summary>
    internal event EventHandler? LiveLost;

    /// <summary>Turns live typing off, if on, because the tiles are going without the user having asked for that.</summary>
    internal void LoseLive()
    {
        if (!IsLive) return;
        IsLive = false;
        LiveLost?.Invoke(this, EventArgs.Empty);
    }

    /// <summary>Where else to send what was just typed in <paramref name="tab"/>, worked out afresh. Send to these straight away; don't keep them.</summary>
    internal IReadOnlyList<ITerminalChannel> OthersFor(SessionTabViewModel tab) =>
        IsLive && _tiles.Contains(tab) && Receives(tab)
            ? [.. _tiles.Where(t => t != tab && Receives(t)).Select(t => t.Terminal!)]
            : [];

    // The same rule as broadcast: connected, and not a serial console.
    private bool Receives(SessionTabViewModel tab) => tab.Terminal is not null && _sessions.AcceptsBroadcast(tab.SessionId);

    partial void OnIsLiveChanged(bool value) => RecountReceivers();

    private void RecountReceivers()
    {
        var active = _activeTab();
        var alone  = active is null || !Receives(active);
        List<SessionTabViewModel> now = IsLive && !alone ? [.. _tiles.Where(Receives)] : [];
        if (!now.SequenceEqual(Receivers)) Receivers = now;
        LiveText = !IsLive ? ""
            : active?.IsEnded == true ? "Typing goes nowhere: this session has ended"
            : alone || now.Count == 1 ? "Typing goes to this terminal only"
            : now.Count == _tiles.Count ? $"Typing goes to {(now.Count == 2 ? "both" : $"all {now.Count}")} terminals at once"
            : $"Typing goes to {now.Count} of the {_tiles.Count} terminals at once";
    }

    // A session that ends, or loses its connection and gets it back, starts or stops taking typing.
    private protected override void OnTabChanged(object? sender, System.ComponentModel.PropertyChangedEventArgs e)
    {
        if (e.PropertyName is nameof(SessionTabViewModel.IsEnded) or nameof(SessionTabViewModel.IsConnected)
            or nameof(SessionTabViewModel.Terminal))
            RecountReceivers();
    }

    /// <summary>Turns multiview on, for the active tab's group or else every terminal, or off.</summary>
    [RelayCommand]
    internal void Toggle()
    {
        if (IsOn)
        {
            IsLive = false;
            Stop();
        }
        else if (CanStart) Start(_activeTab()?.Group);
    }

    /// <summary>Turns multiview off, leaving <paramref name="tab"/> showing by itself.</summary>
    internal void Leave(SessionTabViewModel tab)
    {
        IsLive = false;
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

    internal void OnActiveTabChanged()
    {
        IsShown = IsOn && _activeTab() is { } tab && _tiles.Contains(tab);
        if (!IsShown) IsLive = false;
        RecountReceivers();
    }

    private protected override bool Offers(SessionTabViewModel tab) => tab.Surface == SurfaceKind.Terminal;

    private protected override void OnPicked() => ActivateATile();

    private void ActivateATile()
    {
        if (!IsShown && _tiles.Count > 0) _activate(_tiles[0]);
    }

    private protected override void Recount()
    {
        CanStart = Tabs.Any(Offers);
        if (Selected is null) LoseLive(); // First, before another terminal shows and takes the keyboard.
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
