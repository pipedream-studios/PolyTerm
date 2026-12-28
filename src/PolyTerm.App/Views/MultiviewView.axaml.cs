using System.Collections.Specialized;
using System.ComponentModel;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Input;
using Avalonia.Interactivity;
using Avalonia.Threading;
using PolyTerm.App.Surfaces;
using PolyTerm.App.Surfaces.Terminal;
using PolyTerm.App.ViewModels;

namespace PolyTerm.App.Views;

/// <summary>
/// The tiles of <see cref="Multiview"/>, with a bar to pick what they show. It is only in the window while the tiles show
/// (<see cref="MultiviewHost"/>), as a terminal that is on show twice would be sized by both.
/// </summary>
public partial class MultiviewView : UserControl
{
    private MainViewModel? _vm;

    public MultiviewView() => InitializeComponent();

    private IEnumerable<MultiviewTile> Tiles => Grid.Children.OfType<MultiviewTile>();

    protected override void OnAttachedToVisualTree(VisualTreeAttachmentEventArgs e)
    {
        base.OnAttachedToVisualTree(e);
        if (DataContext is not MainViewModel vm) return;
        _vm = vm;
        ((INotifyCollectionChanged)vm.Multiview.Tiles).CollectionChanged += OnTilesChanged;
        vm.PropertyChanged += OnViewModelPropertyChanged;
        vm.Multiview.PropertyChanged += OnMultiviewPropertyChanged;
        ShowTiles();
    }

    protected override void OnDetachedFromVisualTree(VisualTreeAttachmentEventArgs e)
    {
        base.OnDetachedFromVisualTree(e);
        if (_vm is null) return;
        ((INotifyCollectionChanged)_vm.Multiview.Tiles).CollectionChanged -= OnTilesChanged;
        _vm.PropertyChanged -= OnViewModelPropertyChanged;
        _vm.Multiview.PropertyChanged -= OnMultiviewPropertyChanged;
        _vm = null;
        Grid.Children.Clear();
    }

    private void OnTilesChanged(object? sender, NotifyCollectionChangedEventArgs e) => ShowTiles();

    private void OnViewModelPropertyChanged(object? sender, PropertyChangedEventArgs e)
    {
        if (e.PropertyName != nameof(MainViewModel.ActiveTab)) return;
        MarkActive();
        Dispatcher.UIThread.Post(FocusActiveIfAllowed, DispatcherPriority.Loaded);
    }

    private void OnMultiviewPropertyChanged(object? sender, PropertyChangedEventArgs e)
    {
        if (e.PropertyName == nameof(Multiview.Receivers)) MarkActive();
    }

    // It is switched on to type, so the keyboard goes back to the terminal.
    private void LiveSwitch_Click(object? sender, RoutedEventArgs e) => FocusActive();

    // Tiles that stay are moved, not taken out and put back, so they keep their zoom and scroll position.
    private void ShowTiles()
    {
        var wanted = _vm!.Multiview.Tiles;
        foreach (var gone in Tiles.Where(t => !wanted.Contains(t.Tab!)).ToList()) Grid.Children.Remove(gone);
        for (var i = 0; i < wanted.Count; i++)
        {
            var at = Tiles.ToList().FindIndex(t => t.Tab == wanted[i]);
            if (at < 0) Grid.Children.Insert(i, NewTile(wanted[i]));
            else if (at != i) Grid.Children.Move(at, i);
        }
        MarkActive();
    }

    private MultiviewTile NewTile(SessionTabViewModel tab)
    {
        var tile = new MultiviewTile(tab) { IsActive = tab == _vm!.ActiveTab };
        // Clicking a terminal focuses it, as does a button of its bar.
        tile.GotFocus += (_, _) => Activate(tab);
        tile.Title.PointerPressed += (_, _) =>
        {
            Activate(tab);
            tile.FocusSurface();
        };
        tile.Title.DoubleTapped += (_, _) => _vm?.Multiview.Leave(tab);
        tile.AddHandler(TerminalSurface.TypedEvent, (_, e) =>
        {
            if (_vm is null) return;
            foreach (var other in _vm.Multiview.OthersFor(tab)) e.Input.SendTo(other);
        });
        return tile;
    }

    private void Activate(SessionTabViewModel tab)
    {
        if (_vm is not null && _vm.Multiview.Tiles.Contains(tab)) _vm.ActiveTab = tab;
    }

    private void MarkActive()
    {
        foreach (var tile in Tiles)
        {
            tile.IsActive = tile.Tab == _vm?.ActiveTab;
            tile.IsLive   = _vm?.Multiview.Receivers.Contains(tile.Tab!) == true;
        }
    }

    /// <summary>Gives the active tile the keyboard. False if there is none.</summary>
    internal bool FocusActive() => Tiles.FirstOrDefault(t => t.IsActive)?.FocusSurface() == true;

    /// <summary>
    /// The tab strip made another tile active. Its terminal has been there all along, so unlike one that has just
    /// appeared it doesn't focus itself.
    /// </summary>
    private void FocusActiveIfAllowed()
    {
        if (TopLevel.GetTopLevel(this) is not { } window || Tiles.FirstOrDefault(t => t.IsActive) is not { } tile) return;
        if (SurfaceFocus.GetHeldBack(tile)) return;
        // Someone moving along the tabs with the arrow keys would get no further than the next one.
        if (window.FocusManager?.GetFocusedElement() is TabItem header && header.Classes.Contains(":focus-visible")) return;
        tile.FocusSurface();
    }
}
