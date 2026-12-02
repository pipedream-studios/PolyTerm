using Avalonia.Controls;
using Avalonia.Input;
using Avalonia.Interactivity;
using PolyTerm.App.Actions;

namespace PolyTerm.App.Views;

/// <summary>
/// The Customise toolbar dialog (issue #454): an available list and a current list with buttons between them, and
/// the toolbar's look. It edits a <see cref="ToolbarEditor"/> and closes with <c>true</c> for OK, <c>false</c> for
/// Cancel, so the caller saves nothing unless asked to. Everything has a button, and the lists take the keys the
/// buttons' tooltips name: Alt+Right adds, Delete and Alt+Left remove, Alt+Up and Alt+Down move.
/// </summary>
public sealed partial class CustomiseToolbarWindow : Window
{
    private static readonly string[] SizeNames = ["Small", "Normal", "Large"];

    // Set by the constructor that takes the editor; the parameterless one is for the XAML loader.
    private readonly ToolbarEditor _editor = null!;

    public CustomiseToolbarWindow() => InitializeComponent();

    public CustomiseToolbarWindow(ToolbarEditor editor) : this()
    {
        _editor     = editor;
        DataContext = editor;
        Title       = editor.Title;
        SizeBox.ItemsSource   = SizeNames;
        SizeBox.SelectedIndex = (int)editor.IconSize;
        SizeBox.SelectionChanged += (_, _) =>
        {
            if (SizeBox.SelectedIndex >= 0) _editor.IconSize = (ToolbarIconSize)SizeBox.SelectedIndex;
        };
        AvailableList.SelectionChanged += (_, _) => UpdateButtons();
        CurrentList.SelectionChanged   += (_, _) => UpdateButtons();
        // Tunnelling, so these run before a list uses the same keys itself.
        AvailableList.AddHandler(KeyDownEvent, AvailableList_KeyDown, RoutingStrategies.Tunnel);
        CurrentList.AddHandler(KeyDownEvent, CurrentList_KeyDown, RoutingStrategies.Tunnel);
        if (_editor.Available.Count > 0) AvailableList.SelectedIndex = 0;
        UpdateButtons();
    }

    protected override void OnOpened(EventArgs e)
    {
        base.OnOpened(e);
        (_editor.Current.Count > 0 ? CurrentList : AvailableList).Focus();
    }

    private void UpdateButtons()
    {
        AddButton.IsEnabled    = AvailableList.SelectedItem is not null;
        RemoveButton.IsEnabled = CurrentList.SelectedItem is not null;
        UpButton.IsEnabled     = CurrentList.SelectedIndex > 0;
        DownButton.IsEnabled   = CurrentList.SelectedIndex >= 0 && CurrentList.SelectedIndex < _editor.Current.Count - 1;
    }

    private void AddSelected()
    {
        if (AvailableList.SelectedItem is not ToolbarEntry entry) return;
        var row = AvailableList.SelectedIndex;
        var at = _editor.Add(entry, CurrentList.SelectedIndex);
        CurrentList.SelectedIndex = at;
        // The next action takes the place, so a run of them can be added one after another.
        AvailableList.SelectedIndex = Math.Min(row, _editor.Available.Count - 1);
        UpdateButtons();
    }

    private void RemoveSelected()
    {
        var row = CurrentList.SelectedIndex;
        if (row < 0) return;
        _editor.Remove(row);
        CurrentList.SelectedIndex = Math.Min(row, _editor.Current.Count - 1);
        if (AvailableList.SelectedIndex < 0 && _editor.Available.Count > 0) AvailableList.SelectedIndex = 0;
        UpdateButtons();
    }

    private void MoveSelected(int by)
    {
        var row = CurrentList.SelectedIndex;
        if (row < 0) return;
        CurrentList.SelectedIndex = by < 0 ? _editor.MoveUp(row) : _editor.MoveDown(row);
        UpdateButtons();
    }

    private void Add_Click(object? sender, RoutedEventArgs e) => AddSelected();

    private void Remove_Click(object? sender, RoutedEventArgs e) => RemoveSelected();

    private void Up_Click(object? sender, RoutedEventArgs e) => MoveSelected(-1);

    private void Down_Click(object? sender, RoutedEventArgs e) => MoveSelected(1);

    private void AddSeparator_Click(object? sender, RoutedEventArgs e)
    {
        CurrentList.SelectedIndex = _editor.AddSeparator(CurrentList.SelectedIndex);
        UpdateButtons();
    }

    private void AddSpacer_Click(object? sender, RoutedEventArgs e)
    {
        if (_editor.AddSpacer(CurrentList.SelectedIndex) is var at and >= 0) CurrentList.SelectedIndex = at;
        UpdateButtons();
    }

    private void AvailableList_DoubleTapped(object? sender, TappedEventArgs e) => AddSelected();

    private void AvailableList_KeyDown(object? sender, KeyEventArgs e)
    {
        if (e is not { Key: Key.Right, KeyModifiers: KeyModifiers.Alt }) return;
        AddSelected();
        e.Handled = true;
    }

    private void CurrentList_KeyDown(object? sender, KeyEventArgs e)
    {
        switch (e)
        {
            case { Key: Key.Delete, KeyModifiers: KeyModifiers.None }:
            case { Key: Key.Left, KeyModifiers: KeyModifiers.Alt }:
                RemoveSelected();
                break;
            case { Key: Key.Up, KeyModifiers: KeyModifiers.Alt }:
                MoveSelected(-1);
                break;
            case { Key: Key.Down, KeyModifiers: KeyModifiers.Alt }:
                MoveSelected(1);
                break;
            default:
                return;
        }
        e.Handled = true;
    }

    private void Reset_Click(object? sender, RoutedEventArgs e)
    {
        _editor.ResetToDefault();
        SizeBox.SelectedIndex = (int)_editor.IconSize;
        CurrentList.SelectedIndex   = -1;
        AvailableList.SelectedIndex = _editor.Available.Count > 0 ? 0 : -1;
        UpdateButtons();
    }

    private void Ok_Click(object? sender, RoutedEventArgs e) => Close(true);

    private void Cancel_Click(object? sender, RoutedEventArgs e) => Close(false);
}
