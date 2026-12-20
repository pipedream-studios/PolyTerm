using Avalonia;
using Avalonia.Automation;
using Avalonia.Controls;
using Avalonia.Controls.Templates;
using Avalonia.Input;
using Avalonia.Layout;
using Avalonia.Media;
using Avalonia.Threading;
using PolyTerm.App.Actions;
using PolyTerm.App.Icons;

namespace PolyTerm.App.Views;

/// <summary>
/// Small modal picker shown when adding a parameterised action to a toolbar (issue #530): filters the available
/// choices as you type, lets Up/Down move the selection, Enter confirms and Escape cancels.
/// </summary>
internal sealed class ToolbarParameterPickerWindow : Window
{
    private readonly IReadOnlyList<ActionParameterChoice> _allChoices;
    private readonly TextBox _filter;
    private readonly ListBox _list;
    private readonly TextBlock _empty;
    private readonly Button _add;

    /// <summary>The choice the user confirmed, or null if cancelled.</summary>
    public ActionParameterChoice? SelectedChoice { get; private set; }

    public ToolbarParameterPickerWindow(string title, string emptyMessage, IReadOnlyList<ActionParameterChoice> choices)
    {
        _allChoices = choices;
        Title = title;
        Width = 360;
        Height = 380;
        MinWidth = 300;
        MinHeight = 240;
        ShowInTaskbar = false;
        WindowStartupLocation = WindowStartupLocation.CenterOwner;

        _filter = new TextBox
        {
            PlaceholderText = "Filter…",
            IsVisible = choices.Count > 0,
            Margin = new Thickness(0, 0, 0, 8),
        };
        AutomationProperties.SetName(_filter, "Filter choices");
        _filter.TextChanged += (_, _) => ApplyFilter();
        _filter.AddHandler(KeyDownEvent, OnFilterKeyDown, Avalonia.Interactivity.RoutingStrategies.Tunnel);

        _list = new ListBox
        {
            IsVisible = choices.Count > 0,
            ItemTemplate = new FuncDataTemplate<ActionParameterChoice>((choice, _) => BuildRow(choice)),
        };
        AutomationProperties.SetName(_list, title);
        _list.ContainerPrepared += (_, e) =>
        {
            if (e.Container is ListBoxItem item && item.DataContext is ActionParameterChoice choice)
                AutomationProperties.SetName(item, choice.AccessibleName);
        };
        _list.SelectionChanged += (_, _) => UpdateAddEnabled();
        _list.DoubleTapped += (_, _) => ConfirmSelected();

        _empty = new TextBlock
        {
            Text = emptyMessage,
            Opacity = 0.65,
            TextWrapping = TextWrapping.Wrap,
            HorizontalAlignment = HorizontalAlignment.Center,
            VerticalAlignment = VerticalAlignment.Center,
            IsVisible = choices.Count == 0,
        };

        _add = new Button { Content = "Add", IsDefault = true, MinWidth = 80, IsEnabled = false };
        _add.Click += (_, _) => ConfirmSelected();

        var cancel = new Button { Content = "Cancel", IsCancel = true, MinWidth = 80 };
        cancel.Click += (_, _) => Close(null);

        var buttons = new StackPanel
        {
            Orientation = Orientation.Horizontal,
            Spacing = 8,
            HorizontalAlignment = HorizontalAlignment.Right,
            Margin = new Thickness(0, 10, 0, 0),
            Children = { _add, cancel },
        };

        var body = new Grid { Children = { _list, _empty } };
        var root = new DockPanel { Margin = new Thickness(12) };
        DockPanel.SetDock(_filter, Dock.Top);
        DockPanel.SetDock(buttons, Dock.Bottom);
        root.Children.Add(_filter);
        root.Children.Add(buttons);
        root.Children.Add(body);
        Content = root;

        ApplyFilter();

        Opened += (_, _) => Dispatcher.UIThread.Post(() =>
        {
            if (_filter.IsVisible) _filter.Focus();
            else cancel.Focus();
        }, DispatcherPriority.Input);
    }

    /// <summary>Applies <paramref name="query"/> to the list (exposed internally for headless tests).</summary>
    internal void SetFilter(string query)
    {
        _filter.Text = query;
        ApplyFilter();
    }

    /// <summary>Currently visible filtered choices (exposed internally for headless tests).</summary>
    internal IReadOnlyList<ActionParameterChoice> VisibleChoices =>
        _list.ItemsSource as IReadOnlyList<ActionParameterChoice> ?? [];

    /// <summary>Confirms the currently selected item and closes with it.</summary>
    internal void ConfirmSelected()
    {
        if (_list.SelectedItem is not ActionParameterChoice choice) return;
        SelectedChoice = choice;
        Close(choice);
    }

    private void ApplyFilter()
    {
        var query = _filter.Text?.Trim() ?? "";
        var filtered = query.Length == 0
            ? _allChoices
            : _allChoices.Where(c =>
                c.Label.Contains(query, StringComparison.OrdinalIgnoreCase)
                || (c.Detail is not null && c.Detail.Contains(query, StringComparison.OrdinalIgnoreCase))).ToList();

        _list.ItemsSource = filtered;
        _list.SelectedIndex = filtered.Count > 0 ? 0 : -1;
        _list.IsVisible = filtered.Count > 0;
        _empty.IsVisible = filtered.Count == 0;
        if (_allChoices.Count > 0 && filtered.Count == 0)
            _empty.Text = "No matching items.";
        UpdateAddEnabled();
    }

    private void UpdateAddEnabled() => _add.IsEnabled = _list.SelectedItem is ActionParameterChoice;

    private void OnFilterKeyDown(object? sender, KeyEventArgs e)
    {
        var count = VisibleChoices.Count;
        if (count == 0) return;
        if (e.Key == Key.Down)
        {
            _list.SelectedIndex = (_list.SelectedIndex + 1) % count;
            e.Handled = true;
        }
        else if (e.Key == Key.Up)
        {
            _list.SelectedIndex = (_list.SelectedIndex - 1 + count) % count;
            e.Handled = true;
        }
        else if (e.Key == Key.Enter)
        {
            ConfirmSelected();
            e.Handled = true;
        }
    }

    private static Control BuildRow(ActionParameterChoice? choice)
    {
        if (choice is null) return new Panel();

        var icon = new IconPresenter
        {
            IconId = choice.IconId,
            FallbackText = choice.Glyph ?? "",
            Size = 16,
            VerticalAlignment = VerticalAlignment.Center,
            IsVisible = !string.IsNullOrEmpty(choice.IconId) || !string.IsNullOrEmpty(choice.Glyph),
        };
        var label = new TextBlock
        {
            Text = choice.Label,
            VerticalAlignment = VerticalAlignment.Center,
            Opacity = choice.IsEnabled ? 1.0 : 0.55,
        };
        var row = new StackPanel
        {
            Orientation = Orientation.Horizontal,
            Spacing = 8,
            Children = { icon, label },
        };
        if (!string.IsNullOrWhiteSpace(choice.Detail))
        {
            row.Children.Add(new TextBlock
            {
                Text = choice.Detail,
                VerticalAlignment = VerticalAlignment.Center,
                Opacity = 0.55,
                FontSize = 11,
            });
        }
        if (!choice.IsEnabled && !string.IsNullOrWhiteSpace(choice.DisabledToolTip))
            ToolTip.SetTip(row, choice.DisabledToolTip);
        return row;
    }
}
