using Avalonia.Controls;
using Avalonia.Media;
using Avalonia.VisualTree;
using PolyTerm.App.Surfaces;
using PolyTerm.App.Surfaces.Terminal;
using PolyTerm.App.ViewModels;

namespace PolyTerm.App.Views;

/// <summary>One terminal in the multiview: its title, and the terminal under it.</summary>
public partial class MultiviewTile : UserControl
{
    private bool _isActive;

    public MultiviewTile() : this(null) { }

    /// <param name="tab">The tab whose terminal this shows. It never changes.</param>
    internal MultiviewTile(SessionTabViewModel? tab)
    {
        InitializeComponent();
        SurfaceHost.ContentTemplate = new SessionSurfaceTemplateSelector();
        SurfaceFocus.SetHeldBack(this, true);
        DataContext = tab;
    }

    internal SessionTabViewModel? Tab => DataContext as SessionTabViewModel;

    /// <summary>The bar with the title, which can be clicked.</summary>
    internal Control Title => TitleBar;

    /// <summary>
    /// Whether this is the active tab's tile. Only that one may take the keyboard by itself when it appears, and then
    /// only if the window lets it (<see cref="SurfaceFocus.HeldBackProperty"/>).
    /// </summary>
    internal bool IsActive
    {
        get => _isActive;
        set
        {
            _isActive = value;
            Frame.Classes.Set("active", value);
            TitleText.FontWeight = value ? FontWeight.Bold : FontWeight.Normal;
            if (value) ClearValue(SurfaceFocus.HeldBackProperty);
            else SurfaceFocus.SetHeldBack(this, true);
        }
    }

    /// <summary>Whether it gets what is typed in the active tile. Marked in words too, not only by colour.</summary>
    internal bool IsLive
    {
        get => LiveMark.IsVisible;
        set
        {
            LiveMark.IsVisible = value;
            Frame.Classes.Set("live", value);
        }
    }

    /// <summary>Gives the terminal the keyboard. False if it isn't there yet; it then takes it by itself.</summary>
    internal bool FocusSurface() =>
        this.GetVisualDescendants().OfType<TerminalSurface>().FirstOrDefault()?.Focus() == true;
}
