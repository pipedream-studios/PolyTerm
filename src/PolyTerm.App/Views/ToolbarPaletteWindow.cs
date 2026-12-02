using Avalonia;
using Avalonia.Controls;
using Avalonia.Controls.Templates;
using Avalonia.Input;
using Avalonia.Layout;
using PolyTerm.App.Actions;

namespace PolyTerm.App.Views;

/// <summary>
/// SPIKE #473: the small window shown while the toolbar is being edited. It holds a tile for every action that
/// isn't on the toolbar, plus a separator and a spacer. Drag a tile onto the toolbar to add it; drag a toolbar
/// tile back here to remove it. Throwaway.
/// </summary>
internal sealed class ToolbarPaletteWindow : Window
{
    private readonly ToolbarEditor _editor;

    /// <summary>True when Done was chosen, false for Cancel or closing the window.</summary>
    public bool Accepted { get; private set; }

    public ToolbarPaletteWindow(ToolbarEditor editor)
    {
        _editor = editor;
        Title = "Edit toolbar";
        Width = 560;
        Height = 380;
        MinWidth = 360;
        ShowInTaskbar = false;
        WindowStartupLocation = WindowStartupLocation.CenterOwner;

        var available = new ItemsControl
        {
            ItemsSource = editor.Available,
            ItemsPanel = new FuncTemplate<Panel?>(() => new WrapPanel()),
            ItemTemplate = new FuncDataTemplate<ToolbarEntry>((e, _) => ToolbarDrag.CreateTile(e, null)),
        };

        var spacerTile = ToolbarDrag.CreateTile(editor.SpacerEntry, null, () => editor.CanAddSpacer);
        editor.PropertyChanged += (_, e) =>
        {
            if (e.PropertyName == nameof(ToolbarEditor.CanAddSpacer)) spacerTile.Opacity = editor.CanAddSpacer ? 1 : 0.35;
        };
        var specials = new WrapPanel { Children = { ToolbarDrag.CreateTile(ToolbarEditor.SeparatorEntry, null), spacerTile } };

        var done = new Button { Content = "Done", IsDefault = true, MinWidth = 80 };
        done.Click += (_, _) => { Accepted = true; Close(); };
        var cancel = new Button { Content = "Cancel", IsCancel = true, MinWidth = 80 };
        cancel.Click += (_, _) => Close();

        var body = new DockPanel { Margin = new Thickness(16), LastChildFill = true };
        var buttons = new StackPanel { Orientation = Orientation.Horizontal, Spacing = 8, HorizontalAlignment = HorizontalAlignment.Right, Margin = new Thickness(0, 10, 0, 0), Children = { done, cancel } };
        DockPanel.SetDock(buttons, Dock.Bottom);
        var hint = new TextBlock
        {
            TextWrapping = Avalonia.Media.TextWrapping.Wrap,
            Text = "Drag a tile onto the toolbar to add it. Drag the buttons on the toolbar to move them. Drag one back here to remove it.",
        };
        DockPanel.SetDock(hint, Dock.Top);
        var heading = new TextBlock { Text = "Lines and spacing", FontWeight = Avalonia.Media.FontWeight.SemiBold, Margin = new Thickness(0, 10, 0, 4) };
        DockPanel.SetDock(heading, Dock.Bottom);
        DockPanel.SetDock(specials, Dock.Bottom);

        // Everything above the buttons takes drops: a toolbar tile dropped here comes off the toolbar.
        var dropZone = new Border
        {
            Background = Avalonia.Media.Brushes.Transparent,
            Margin = new Thickness(0, 10, 0, 0),
            Child = new ScrollViewer { Content = available },
        };
        DragDrop.SetAllowDrop(this, true);
        AddHandler(DragDrop.DragOverEvent, (_, e) =>
            e.DragEffects = ToolbarDrag.Current is { StripIndex: >= 0 } ? DragDropEffects.Move : DragDropEffects.None);
        AddHandler(DragDrop.DropEvent, (_, e) =>
        {
            if (ToolbarDrag.Current is not { StripIndex: >= 0 } src) return;
            _editor.Remove(src.StripIndex);
            e.Handled = true;
        });

        body.Children.Add(buttons);
        body.Children.Add(hint);
        body.Children.Add(specials);
        body.Children.Add(heading);
        body.Children.Add(dropZone);
        Content = body;
    }
}
