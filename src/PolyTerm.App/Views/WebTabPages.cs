using System.Collections.Specialized;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Data;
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
