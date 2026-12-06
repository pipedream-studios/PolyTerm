using Avalonia;
using Avalonia.Controls;
using Avalonia.Input;
using Avalonia.Interactivity;
using Avalonia.Platform.Storage;
using PolyTerm.App.Actions;
using PolyTerm.App.ViewModels;

namespace PolyTerm.App.Views;

/// <summary>SFTP file browser panel. Wires the view model's file-picker/dialog delegates to Avalonia's storage provider and shared dialogs.</summary>
public sealed partial class SftpBrowserView : UserControl
{
    /// <summary>
    /// The toolbar's layout and look (issue #457). The main window sets it on itself, and every panel in it inherits
    /// the value, so a change reaches all of them. A panel with none has no buttons.
    /// </summary>
    internal static readonly AttachedProperty<ToolbarContext?> ToolbarProperty =
        AvaloniaProperty.RegisterAttached<SftpBrowserView, Control, ToolbarContext?>("Toolbar", inherits: true);

    internal static ToolbarContext? GetToolbar(Control control) => control.GetValue(ToolbarProperty);

    internal static void SetToolbar(Control control, ToolbarContext? value) => control.SetValue(ToolbarProperty, value);

    static SftpBrowserView() =>
        ToolbarProperty.Changed.AddClassHandler<SftpBrowserView>((view, e) => view.ShowToolbar(e.NewValue as ToolbarContext));

    private ToolbarContext? _toolbar;

    public SftpBrowserView()
    {
        InitializeComponent();
        DataContextChanged += OnDataContextChanged;
        ApplySpacing(ToolbarSpacing.Normal);
    }

    /// <summary>
    /// Puts the layout's buttons either side of the path box, as <see cref="ToolbarOptions"/> say they look. The
    /// layout's spacer is the path box: with none, there is no path box (issue #475).
    /// </summary>
    private void ShowToolbar(ToolbarContext? toolbar)
    {
        _toolbar = toolbar;
        ApplySpacing(toolbar?.Options.Spacing ?? ToolbarSpacing.Normal);
        LeftItems.ItemsSource = toolbar is null ? null : Items(toolbar.Layout.Left, toolbar.Options);
        RightItems.ItemsSource = toolbar is null ? null : Items(toolbar.Layout.Right, toolbar.Options);
        ShowBar();
    }

    /// <summary>Shows the buttons, and the path box if the layout has one, unless the strip stands in for them.</summary>
    private void ShowBar()
    {
        var live = _strip is null;
        LeftItems.IsVisible = RightItems.IsVisible = live;
        PathBox.IsVisible = live && _toolbar?.Layout.HasSpacer != false;
    }

    /// <summary>
    /// The room round and between the buttons (issue #478), from <see cref="ToolbarMetrics"/> through the bar's
    /// resources, which the styles in <c>SftpBrowserView.axaml</c> use.
    /// </summary>
    private void ApplySpacing(ToolbarSpacing spacing)
    {
        var gap = ToolbarMetrics.SftpGap(spacing);
        Bar.Resources["SftpToolbar.ButtonPadding"]   = ToolbarMetrics.SftpPadding(spacing);
        Bar.Resources["SftpToolbar.ButtonMinWidth"]  = ToolbarMetrics.SftpMinWidth(spacing);
        Bar.Resources["SftpToolbar.LeftMargin"]      = new Thickness(0, 0, gap, 0);
        Bar.Resources["SftpToolbar.RightMargin"]     = new Thickness(gap, 0, 0, 0);
        Bar.Resources["SftpToolbar.SeparatorMargin"] = new Thickness(ToolbarMetrics.SftpSeparatorGap(spacing), 3);
    }

    private static List<object> Items(IReadOnlyList<object> items, ToolbarOptions options) =>
        items.Select(item => item is UiAction action ? SftpToolbarButton.For(action, options) : item).ToList();

    private ToolbarEditStrip? _strip;

    /// <summary>Whether this panel's toolbar is being edited by dragging (<see cref="BeginEdit"/>).</summary>
    internal bool IsEditing => _strip is not null;

    /// <summary>
    /// Swaps the buttons and the path box for tiles that edit <paramref name="editor"/> (issue #475), laid out as
    /// the bar is. The buttons stay as they were, and can't be clicked while the tiles stand in for them.
    /// <see cref="EndEdit"/> brings them back.
    /// </summary>
    internal void BeginEdit(ToolbarEditor editor)
    {
        EndEdit();
        _strip = new ToolbarEditStrip(editor);
        ShowBar();
        // The bar fills its last child, so the strip takes the whole bar.
        Bar.Children.Add(_strip);
    }

    /// <summary>Puts the buttons and the path box back. Saving the result is up to the caller, and the buttons follow it when the layout changes.</summary>
    internal void EndEdit()
    {
        if (_strip is null) return;
        Bar.Children.Remove(_strip);
        _strip = null;
        ShowBar();
    }

    /// <summary>The right-click menu applies while there is a toolbar and it isn't being edited here already.</summary>
    private void ToolbarMenu_Opening(object? sender, System.ComponentModel.CancelEventArgs e)
    {
        CustomiseMenuItem.IsEnabled = _toolbar is not null && !IsEditing;
        ResetMenuItem.IsEnabled = _toolbar is { CanReset: true } && !IsEditing;
    }

    private void CustomiseToolbar_Click(object? sender, RoutedEventArgs e) => CustomiseToolbar();

    /// <summary>Starts editing this panel's toolbar, unless it is being edited already.</summary>
    internal void CustomiseToolbar()
    {
        if (!IsEditing) _toolbar?.Customise(this);
    }

    private void ResetToolbar_Click(object? sender, RoutedEventArgs e) => _toolbar?.Reset();

    /// <summary>
    /// Binds the view model's UI-facing delegates: save/open file pickers (via the owning
    /// <see cref="TopLevel"/>'s storage provider), a name-prompt dialog (<see cref="InputDialog"/>),
    /// and a yes/no confirmation dialog (<see cref="ConfirmDialog"/>).
    /// </summary>
    private void OnDataContextChanged(object? sender, EventArgs e)
    {
        if (DataContext is not SftpBrowserViewModel vm) return;

        vm.PickSavePathAsync = async name =>
        {
            var topLevel = TopLevel.GetTopLevel(this);
            if (topLevel is null) return null;
            var file = await topLevel.StorageProvider.SaveFilePickerAsync(
                new FilePickerSaveOptions
                {
                    Title             = "Download File",
                    SuggestedFileName = name,
                });
            return file?.Path.LocalPath;
        };

        vm.PickOpenPathsAsync = async () =>
        {
            var topLevel = TopLevel.GetTopLevel(this);
            if (topLevel is null) return [];
            var files = await topLevel.StorageProvider.OpenFilePickerAsync(
                new FilePickerOpenOptions
                {
                    Title         = "Upload Files",
                    AllowMultiple = true,
                });
            return files.Select(f => f.Path.LocalPath).ToList();
        };

        vm.PromptForNameAsync = async (title, initial) =>
        {
            var owner = TopLevel.GetTopLevel(this) as Window;
            if (owner is null) return null;
            return await new InputDialog(title, initial).ShowDialog<string?>(owner);
        };

        vm.ConfirmAsync = async (title, message) =>
        {
            var owner = TopLevel.GetTopLevel(this) as Window;
            if (owner is null) return false;
            return await new ConfirmDialog(title, message).ShowDialog<bool>(owner);
        };
    }

    private void OnEntryDoubleTapped(object? sender, TappedEventArgs e)
    {
        if (DataContext is SftpBrowserViewModel vm && vm.SelectedEntry is { } entry)
            _ = vm.OpenEntryAsync(entry);
    }

    private void PathBox_KeyDown(object? sender, KeyEventArgs e)
    {
        if (e.Key == Key.Enter && DataContext is SftpBrowserViewModel vm)
        {
            e.Handled = true;
            _ = vm.NavigateFromBarAsync(PathBox.Text ?? "/");
        }
    }

    private void EntryEdit_Click(object? sender, RoutedEventArgs e)
    {
        if (DataContext is not SftpBrowserViewModel vm) return;
        if (TryGetContextEntry(sender) is { } entry)
            _ = vm.EditInLocalEditorAsync(entry);
    }

    private void EntryRename_Click(object? sender, RoutedEventArgs e)
    {
        if (DataContext is not SftpBrowserViewModel vm) return;
        if (TryGetContextEntry(sender) is { } entry)
            _ = vm.RenameAsync(entry);
    }

    private void EntryDelete_Click(object? sender, RoutedEventArgs e)
    {
        if (DataContext is not SftpBrowserViewModel vm) return;
        if (TryGetContextEntry(sender) is { } entry)
            _ = vm.DeleteAsync(entry);
    }

    private void EntryChmod_Click(object? sender, RoutedEventArgs e)
    {
        if (DataContext is not SftpBrowserViewModel vm) return;
        if (TryGetContextEntry(sender) is { } entry)
            _ = vm.ChmodAsync(entry);
    }

    /// <summary>Resolves the <see cref="RemoteEntryViewModel"/> targeted by a context-menu command (via the placement target's data context).</summary>
    private static RemoteEntryViewModel? TryGetContextEntry(object? sender) =>
        sender is MenuItem { Parent: ContextMenu cm } &&
        cm.PlacementTarget?.DataContext is RemoteEntryViewModel entry
            ? entry : null;
}
