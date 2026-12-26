using System.Collections.Specialized;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Data;
using Avalonia.Input;
using Avalonia.Interactivity;
using Avalonia.Threading;
using PolyTerm.App.Surfaces;
using PolyTerm.App.Surfaces.Web;
using PolyTerm.App.ViewModels;
using PolyTerm.Engine;

namespace PolyTerm.App.Views;

/// <summary>
/// The pages of the open web tabs, over the tab control's content. That content is built again each time a tab is shown,
/// and a browser is destroyed once its control leaves the window, which reloads the page and loses what was typed into it
/// (issue #734). So a page stays here from when its tab is first shown until the tab closes, hidden while another tab is active.
/// </summary>
public sealed class WebTabPages : Panel
{
    public static readonly StyledProperty<IReadOnlyList<SessionTabViewModel>?> TabsProperty =
        AvaloniaProperty.Register<WebTabPages, IReadOnlyList<SessionTabViewModel>?>(nameof(Tabs));

    public static readonly StyledProperty<SessionTabViewModel?> ActiveTabProperty =
        AvaloniaProperty.Register<WebTabPages, SessionTabViewModel?>(nameof(ActiveTab));

    /// <summary>The active tab when the keyboard was last dealt with, so that each tab shown is only dealt with once.</summary>
    private SessionTabViewModel? _shown;

    /// <summary>The window, while it isn't active and the page shown is to get the keyboard once it is.</summary>
    private WindowBase? _waitingFor;

    public IReadOnlyList<SessionTabViewModel>? Tabs
    {
        get => GetValue(TabsProperty);
        set => SetValue(TabsProperty, value);
    }

    public SessionTabViewModel? ActiveTab
    {
        get => GetValue(ActiveTabProperty);
        set => SetValue(ActiveTabProperty, value);
    }

    /// <summary>Puts the pages in the same place as <paramref name="tabs"/>' own content, whenever its template is applied.</summary>
    public static void AddTo(TabControl tabs)
    {
        var pages = new WebTabPages
        {
            [!TabsProperty] = new Binding(nameof(MainViewModel.Tabs)),
            [!ActiveTabProperty] = new Binding(nameof(MainViewModel.ActiveTab)),
            [!MarginProperty] = tabs[!TabControl.PaddingProperty],
        };
        tabs.TemplateApplied += (_, e) =>
        {
            (pages.Parent as Panel)?.Children.Remove(pages);
            if (e.NameScope.Find<Control>("PART_SelectedContentHost")?.Parent is Panel content) content.Children.Add(pages);
        };
    }

    protected override void OnPropertyChanged(AvaloniaPropertyChangedEventArgs change)
    {
        base.OnPropertyChanged(change);
        if (change.Property == TabsProperty)
        {
            if (change.OldValue is INotifyCollectionChanged before) before.CollectionChanged -= OnTabsChanged;
            if (change.NewValue is INotifyCollectionChanged now) now.CollectionChanged += OnTabsChanged;
            RemoveClosed();
        }
        else if (change.Property == ActiveTabProperty)
        {
            ShowActive();
        }
    }

    private void OnTabsChanged(object? sender, NotifyCollectionChangedEventArgs e) => RemoveClosed();

    // Only what has closed: a tab that moves keeps its page where it is, as taking it out would reload it.
    private void RemoveClosed()
    {
        foreach (var page in Children.Where(p => Tabs?.Contains(p.DataContext) != true).ToList()) Children.Remove(page);
    }

    private void ShowActive()
    {
        if (ActiveTab is { Surface: SurfaceKind.WebView } tab && Children.All(p => p.DataContext != tab))
            Children.Add(NewPage(tab));
        foreach (var page in Children) page.IsVisible = page.DataContext == ActiveTab;
        Dispatcher.UIThread.Post(FocusShown, DispatcherPriority.Loaded);
    }

    /// <summary>
    /// Gives the keyboard to the page of the tab just opened or selected (issue #748). A terminal takes it when it comes
    /// into the window, but a page may have been there all along, hidden.
    /// </summary>
    private void FocusShown()
    {
        if (TopLevel.GetTopLevel(this) is not { } window) return;
        // Focusing the page now would take the keyboard from the dialog, or other window, that has it.
        if (window is WindowBase { IsActive: false } inactive)
        {
            WaitFor(inactive);
            return;
        }
        StopWaiting();
        if (ActiveTab == _shown) return;
        _shown = ActiveTab;
        if (SurfaceFocus.GetHeldBack(this)) return;
        // Someone moving along the tabs with the arrow keys would get no further than the first page.
        if (window.FocusManager?.GetFocusedElement() is TabItem header && header.Classes.Contains(":focus-visible")) return;
        Children.OfType<WebSurface>().FirstOrDefault(p => p.IsVisible)?.FocusPage();
    }

    private void WaitFor(WindowBase window)
    {
        if (_waitingFor is not null) return;
        _waitingFor = window;
        window.Activated += OnActivated;
        window.AddHandler(PointerPressedEvent, OnPressedWhileWaiting, RoutingStrategies.Tunnel, handledEventsToo: true);
    }

    private void StopWaiting()
    {
        if (_waitingFor is not { } window) return;
        _waitingFor = null;
        window.Activated -= OnActivated;
        window.RemoveHandler(PointerPressedEvent, OnPressedWhileWaiting);
    }

    private void OnActivated(object? sender, EventArgs e) => Dispatcher.UIThread.Post(FocusShown, DispatcherPriority.Loaded);

    /// <summary>The click that activated the window says where the keyboard goes.</summary>
    private void OnPressedWhileWaiting(object? sender, PointerPressedEventArgs e)
    {
        StopWaiting();
        _shown = ActiveTab;
    }

    protected override void OnDetachedFromVisualTree(VisualTreeAttachmentEventArgs e)
    {
        base.OnDetachedFromVisualTree(e);
        StopWaiting();
    }

    private static WebSurface NewPage(SessionTabViewModel tab) => new()
    {
        DataContext = tab,
        [!WebSurface.ChannelProperty] = new Binding(nameof(SessionTabViewModel.Web)),
        [!WebSurface.PageTitleProperty] = new Binding(nameof(SessionTabViewModel.OscTitle))
        {
            Mode = BindingMode.OneWayToSource,
        },
    };
}
