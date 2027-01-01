using Avalonia.Controls;
using Avalonia.VisualTree;
using PolyTerm.App.Actions;

namespace PolyTerm.App.Views;

/// <summary>
/// The main window's two toolbars, its own and the SFTP panels': drawing them from their saved layouts, and customising,
/// saving and resetting those.
/// </summary>
internal sealed class WindowToolbars
{
    private readonly Window _window;
    private readonly MainToolbar _toolbar;
    private readonly Func<ActionRegistry?> _actions;
    private readonly Action<Func<Task>, string> _runAction;
    private ToolbarLayout? _toolbarLayout, _sftpToolbarLayout;

    /// <summary>Whether a toolbar is being edited. One is edited at a time, so a second Customise does nothing.</summary>
    private bool _editingToolbar;

    /// <param name="window">The main window, which the SFTP panels take their toolbar from and the tiles to drag open over.</param>
    /// <param name="toolbar">The main toolbar.</param>
    /// <param name="actions">The window's actions now, or null if it has no view model yet. The buttons are for these.</param>
    /// <param name="runAction">Runs something the window does and reports a failure: <see cref="MainWindow"/>'s own.</param>
    internal WindowToolbars(Window window, MainToolbar toolbar, Func<ActionRegistry?> actions, Action<Func<Task>, string> runAction)
    {
        _window = window;
        _toolbar = toolbar;
        _actions = actions;
        _runAction = runAction;

        EventHandler<string> onToolbarChanged = (_, changed) =>
        {
            if (changed == ToolbarLayoutStore.Main) ShowToolbar();
            else if (changed == ToolbarLayoutStore.Sftp) ShowSftpToolbar();
        };
        App.Toolbars.Changed += onToolbarChanged;
        window.Closed += (_, _) => App.Toolbars.Changed -= onToolbarChanged;
    }

    /// <summary>Draws the main toolbar from its saved layout, or the built-in one if it has none (issue #453). Run again when the layout changes.</summary>
    internal void ShowToolbar()
    {
        if (_actions() is not { } actions) return;
        var previous = _toolbarLayout;
        _toolbarLayout = ToolbarLayout.Build(actions, App.Toolbars.GetItems(ToolbarLayoutStore.Main, ToolbarLayout.DefaultMain));
        _toolbar.Show(_toolbarLayout, App.Toolbars.GetOptions(ToolbarLayoutStore.Main));
        previous?.Dispose();
    }

    /// <summary>
    /// Gives every SFTP panel its toolbar, from the saved layout or the built-in one (issue #457). The panels take
    /// it from the main window, through <see cref="SftpBrowserView.ToolbarProperty"/>. Run again when the layout changes.
    /// </summary>
    internal void ShowSftpToolbar()
    {
        if (_actions() is not { } actions) return;
        var previous = _sftpToolbarLayout;
        var store = App.Toolbars;
        _sftpToolbarLayout = ToolbarLayout.Build(actions, store.GetItems(ToolbarLayoutStore.Sftp, ToolbarLayout.DefaultSftp));
        SftpBrowserView.SetToolbar(_window, new ToolbarContext(_sftpToolbarLayout, store.GetOptions(ToolbarLayoutStore.Sftp),
            Customise: panel => _runAction(() => EditToolbarAsync(ToolbarLayoutStore.Sftp, ToolbarLayout.DefaultSftp, panel.BeginEdit, panel.EndEdit), "Customise SFTP Toolbar"),
            Reset: () => store.Reset(ToolbarLayoutStore.Sftp),
            CanReset: IsToolbarSaved(ToolbarLayoutStore.Sftp)));
        previous?.Dispose();
    }

    /// <summary>"Reset to default" applies only while something about the toolbar is saved.</summary>
    internal static bool IsToolbarSaved(string toolbar) =>
        App.Toolbars.IsCustomised(toolbar) || !App.Toolbars.GetOptions(toolbar).IsDefault;

    /// <summary>Customises the main toolbar by dragging on it (issue #473), see <see cref="EditToolbarAsync"/>.</summary>
    internal void CustomiseToolbar() =>
        _runAction(() => EditToolbarAsync(ToolbarLayoutStore.Main, ToolbarLayout.DefaultMain, _toolbar.BeginEdit, _toolbar.EndEdit), "Customise Toolbar");

    /// <summary>Customises the SFTP toolbar of the shown tab's panel (issue #477), as its right-click menu does.</summary>
    internal void CustomiseSftpToolbar() =>
        _window.GetVisualDescendants().OfType<SftpBrowserView>().FirstOrDefault(v => v.IsEffectivelyVisible)?.CustomiseToolbar();

    /// <summary>
    /// Customises a toolbar by dragging on it (issues #473 and #475): <paramref name="begin"/> turns its buttons into
    /// tiles, and a small window offers the other actions to drag onto it, and the toolbar's look. Done saves what
    /// the toolbar then shows, and every copy of it follows at once; Cancel leaves it as it was.
    /// </summary>
    private async Task EditToolbarAsync(string toolbar, IReadOnlyList<string> builtIn, Action<ToolbarEditor> begin, Action end)
    {
        if (_actions() is not { } actions || _editingToolbar) return;
        _editingToolbar = true;
        try
        {
            var builtInItems = builtIn.Select(id => new ToolbarItem(id)).ToList();
            var editor = new ToolbarEditor(actions, App.Toolbars.GetItems(toolbar, builtInItems), App.Toolbars.GetOptions(toolbar), builtInItems, toolbar);
            var palette = new ToolbarPaletteWindow(editor);
            var closed = new TaskCompletionSource();
            palette.Closed += (_, _) => closed.TrySetResult();

            begin(editor);
            palette.Show(_window);
            await closed.Task;
            end();
            if (palette.Accepted) SaveToolbar(toolbar, builtInItems, editor);
        }
        finally
        {
            _editingToolbar = false;
        }
    }

    private static void SaveToolbar(string toolbar, IReadOnlyList<ToolbarItem> builtIn, ToolbarEditor editor)
    {
        // The built-in items go in as "none", so an action a later build adds still reaches this toolbar.
        if (editor.IsDefault)
            App.Toolbars.Reset(toolbar);
        else
        {
            var items = editor.ToToolbarItems();
            App.Toolbars.SetItems(toolbar, items.SequenceEqual(builtIn) ? null : items, editor.Options);
        }
    }
}
