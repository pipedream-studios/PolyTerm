using System.ComponentModel;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Controls.Templates;
using PolyTerm.App.ViewModels;

namespace PolyTerm.App.Views;

/// <summary>
/// Where the tab control's content is, holds the <see cref="MultiviewView"/> while <see cref="Multiview.IsShown"/>, and
/// takes the content away for as long. The active tab's terminal would otherwise be on show twice.
/// </summary>
public sealed class MultiviewHost : Panel
{
    private static readonly IDataTemplate s_nothing = new FuncDataTemplate<object?>((_, _) => new Panel());

    private readonly TabControl _tabs;
    private readonly IDataTemplate? _content;
    private Multiview? _multiview;

    private MultiviewHost(TabControl tabs)
    {
        _tabs    = tabs;
        _content = tabs.ContentTemplate;
        this[!MarginProperty] = tabs[!TabControl.PaddingProperty];
    }

    /// <summary>Puts one in the same place as <paramref name="tabs"/>' own content, whenever its template is applied.</summary>
    public static void AddTo(TabControl tabs)
    {
        var host = new MultiviewHost(tabs);
        tabs.TemplateApplied += (_, e) =>
        {
            (host.Parent as Panel)?.Children.Remove(host);
            if (e.NameScope.Find<Control>("PART_SelectedContentHost")?.Parent is Panel content) content.Children.Add(host);
        };
    }

    protected override void OnDataContextChanged(EventArgs e)
    {
        base.OnDataContextChanged(e);
        if (_multiview is not null) _multiview.PropertyChanged -= OnMultiviewChanged;
        _multiview = (DataContext as MainViewModel)?.Multiview;
        if (_multiview is not null) _multiview.PropertyChanged += OnMultiviewChanged;
        Show();
    }

    private void OnMultiviewChanged(object? sender, PropertyChangedEventArgs e)
    {
        if (e.PropertyName == nameof(Multiview.IsShown)) Show();
    }

    // Whichever is going goes first, so that a terminal is only ever in one place.
    private void Show()
    {
        var shown = _multiview?.IsShown == true;
        if (shown == Children.Count > 0) return;
        if (shown)
        {
            _tabs.ContentTemplate = s_nothing;
            Children.Add(new MultiviewView());
        }
        else
        {
            Children.Clear();
            _tabs.ContentTemplate = _content;
        }
    }
}
