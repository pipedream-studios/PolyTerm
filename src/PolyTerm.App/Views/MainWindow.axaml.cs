using System.Text;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Controls.ApplicationLifetimes;
using Avalonia.Input;
using Avalonia.Interactivity;
using Avalonia.Platform.Storage;
using Avalonia.Threading;
using Avalonia.VisualTree;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using PolyTerm.App.Actions;
using PolyTerm.App.CommandPalette;
using PolyTerm.App.Import;
using PolyTerm.App.Macros;
using PolyTerm.App.McpBridge;
using PolyTerm.App.Surfaces;
using PolyTerm.App.Surfaces.Framebuffer;
using PolyTerm.App.Surfaces.Terminal;
using PolyTerm.App.Surfaces.Web;
using PolyTerm.App.Themes;
using PolyTerm.App.Updates;
using PolyTerm.App.Vault;
using PolyTerm.App.ViewModels;
using PolyTerm.Engine;
using PolyTerm.Protocols.Ssh.X11;

namespace PolyTerm.App.Views;

/// <summary>
/// Main application window: hosts the connection tree, session tabs, and the menu/toolbar
/// actions (new connection, import, recording, quick connect, theme switching).
/// </summary>
public sealed partial class MainWindow : Window
{
    private readonly CollapsibleColumn _sidebarColumn;
    private bool _awaitingFrameSize;
    private ActionRegistry? _actions;
    private ToolbarLayout? _toolbarLayout, _sftpToolbarLayout;
    private ThemeMenu? _themeMenu;

    /// <summary>The tab header being pressed, if its tab was active before the press.</summary>
    private TabItem? _pressedActiveTab;

    public MainWindow()
    {
        InitializeComponent();
        OpenSessions = () => (DataContext as MainViewModel)?.OpenSessionCount ?? 0;
        if (App.Themes is { } themes)
        {
            EventHandler onThemeChanged = (_, _) => ShowThemeState();
            themes.Changed += onThemeChanged;
            Closed += (_, _) => themes.Changed -= onThemeChanged;
        }
        EventHandler<string> onToolbarChanged = (_, toolbar) =>
        {
            if (toolbar == ToolbarLayoutStore.Main) ShowToolbar();
            else if (toolbar == ToolbarLayoutStore.Sftp) ShowSftpToolbar();
        };
        App.Toolbars.Changed += onToolbarChanged;
        Closed += (_, _) => App.Toolbars.Changed -= onToolbarChanged;

        // Default width/min come from the XAML column definition, so they're declared in one place.
        var sidebar = MainContentGrid.ColumnDefinitions[0];
        _sidebarColumn = new CollapsibleColumn(sidebar, sidebar.Width.Value, sidebar.MinWidth);

        WebTabPages.AddTo(SessionTabs);
        MultiviewHost.AddTo(SessionTabs);
        SessionTabs.ContainerClearing += (_, _) => Dispatcher.UIThread.Post(FocusActiveSurfaceIfNothingIs, DispatcherPriority.Input);
        SessionTabs.AddHandler(PointerPressedEvent, (_, e) => _pressedActiveTab = TabOf(e) is { IsSelected: true } tab ? tab : null,
            RoutingStrategies.Tunnel, handledEventsToo: true);
        SessionTabs.AddHandler(PointerPressedEvent, OnTabPressed, RoutingStrategies.Bubble, handledEventsToo: true);
        TabDrag.AddTo(SessionTabs);

        // Bubbles up from whichever terminal tab did the copying.
        AddHandler(TerminalSurface.TextCopiedEvent, (_, e) => (DataContext as MainViewModel)?.ShowCopiedNotice(e.CharacterCount));
    }

    /// <summary>
    /// Builds the menu bar from <see cref="ActionRegistry"/> and <see cref="MenuBarLayout.Default"/> (issue #529),
    /// fills the dynamic Theme submenu, and on macOS mirrors it into the global menu bar (issue #307).
    /// </summary>
    private void ShowMenuBar()
    {
        if (_actions is null) return;
        _themeMenu?.Detach();
        _themeMenu = null;

        MenuBarBuilder.Populate(
            MainMenu,
            _actions,
            MenuBarLayout.Default,
            onCustom: (key, parameter) =>
            {
                if (key == MenuBarLayout.NewConnectionProtocol)
                    RunAction(() => OpenNewConnectionAsync(parameter), "New Connection");
            },
            fillSlot: (slotId, item) =>
            {
                if (slotId == MenuBarLayout.ThemeSlot)
                {
                    _themeMenu = new ThemeMenu(item, App.Themes, App.ChooseTheme, App.ChooseAppearance,
                        () => RunAction(() => new ManageThemesWindow(App.Themes, App.InstalledThemes, App.ChooseTheme, App.InstalledSchemes).ShowDialog(this), "Manage Themes"),
                        () => RunAction(() => new InterfaceFontWindow(App.Themes.Current.Font, App.Settings.InterfaceFontFamily,
                            App.Settings.InterfaceFontSize, Themes.InterfaceFont.Installed(), App.SetInterfaceFont).ShowDialog(this), "Interface Font"));
                }
            });

        if (OperatingSystem.IsMacOS())
            UseNativeMenuBar();
    }

    /// <summary>
    /// macOS: moves the menu into the global menu bar (issue #307). The in-window menu is hidden but kept,
    /// because it is what the native menu mirrors: its action bindings keep driving the native items. Exit
    /// and About are left out, since the app menu built in <see cref="App"/> provides About PolyTerm and
    /// Quit PolyTerm (⌘Q). Ctrl shortcuts become ⌘ ones.
    /// </summary>
    private void UseNativeMenuBar()
    {
        NativeMenu.SetMenu(this, NativeMenuMirror.Build(
            MainMenu,
            exclude: item => MenuBarBuilder.GetActionId(item) is "action.app.exit" or "action.help.about",
            mapGesture: NativeMenuMirror.ToMacGesture));
        MainMenu.IsVisible = false;
    }

    /// <summary>
    /// Fits the window inside the working area of whichever screen it actually opened on — the fixed
    /// 1200x800 default (set in the .axaml) is larger than plenty of real displays (small laptops,
    /// scaled-up monitors, fixed-resolution RDP/VM sessions), and left alone the window would open
    /// partially off-screen with no way to reach its own title bar. It's re-centred as well as shrunk,
    /// because <c>WindowStartupLocation</c> has already placed it for the larger size (see
    /// <see cref="WindowFit"/>). Runs in <see cref="OnOpened"/>, not the constructor, because
    /// <see cref="Window.Screens"/> only resolves the correct monitor once the window has actually
    /// been placed.
    /// </summary>
    protected override void OnOpened(EventArgs e)
    {
        base.OnOpened(e);

        FitToScreen();
        _awaitingFrameSize = FrameSize is null;

        // The vault item's first check, then one each time the window gains focus, at most every 30 s (issue #487).
        // Both are no-ops unless this run's vault is one that has to be asked, as KeePass is.
        _ = (DataContext as MainViewModel)?.Vault?.StartAsync();
        Activated += (_, _) => _ = (DataContext as MainViewModel)?.Vault?.OnWindowActivatedAsync();

        // The keyring item's checks (issue #489): no-ops except on Linux, and cheap enough to run on every focus.
        _ = (DataContext as MainViewModel)?.Keyring?.StartAsync();
        Activated += (_, _) => _ = (DataContext as MainViewModel)?.Keyring?.OnWindowActivatedAsync();
    }

    /// <summary>
    /// X11 can't report the frame's size until the window manager has shown the window, after
    /// <see cref="OnOpened"/>, so that first fit leaves no room for the title bar and the bottom ends
    /// up off-screen. This fits once more when the size arrives.
    /// </summary>
    protected override void OnPropertyChanged(AvaloniaPropertyChangedEventArgs change)
    {
        base.OnPropertyChanged(change);

        if (change.Property == IsActiveProperty && DataContext is MainViewModel vm)
            vm.WindowIsActive = IsActive;

        if (change.Property == WindowStateProperty && WindowState == WindowState.Minimized)
            _stateBeforeMinimised = change.GetOldValue<WindowState>();

        if (_awaitingFrameSize && change.Property == FrameSizeProperty && FrameSize is not null)
        {
            _awaitingFrameSize = false;
            // Posted because Avalonia updates FrameSize just before ClientSize, and the two must match.
            Dispatcher.UIThread.Post(FitToScreen);
        }
    }

    private void FitToScreen()
    {
        // A window manager may have maximised it by the second pass, which already fits.
        if (WindowState != WindowState.Normal) return;

        var screen = Screens.ScreenFromWindow(this) ?? Screens.Primary;
        if (screen is null) return;

        if (WindowFit.Calculate(
                ClientSize, FrameSize, new Size(MinWidth, MinHeight), screen.WorkingArea, screen.Scaling)
            is not { } placement)
            return;

        Width    = placement.ClientSize.Width;
        Height   = placement.ClientSize.Height;
        Position = placement.Position;
    }

    /// <summary>Draws the main toolbar from its saved layout, or the built-in one if it has none (issue #453). Run again when the layout changes.</summary>
    private void ShowToolbar()
    {
        if (_actions is null) return;
        var previous = _toolbarLayout;
        _toolbarLayout = ToolbarLayout.Build(_actions, App.Toolbars.GetItems(ToolbarLayoutStore.Main, ToolbarLayout.DefaultMain));
        Toolbar.Show(_toolbarLayout, App.Toolbars.GetOptions(ToolbarLayoutStore.Main));
        previous?.Dispose();
    }

    /// <summary>
    /// Gives every SFTP panel its toolbar, from the saved layout or the built-in one (issue #457). The panels take
    /// it from this window, through <see cref="SftpBrowserView.ToolbarProperty"/>. Run again when the layout changes.
    /// </summary>
    private void ShowSftpToolbar()
    {
        if (_actions is null) return;
        var previous = _sftpToolbarLayout;
        var store = App.Toolbars;
        _sftpToolbarLayout = ToolbarLayout.Build(_actions, store.GetItems(ToolbarLayoutStore.Sftp, ToolbarLayout.DefaultSftp));
        SftpBrowserView.SetToolbar(this, new ToolbarContext(_sftpToolbarLayout, store.GetOptions(ToolbarLayoutStore.Sftp),
            Customise: panel => RunAction(() => EditToolbarAsync(ToolbarLayoutStore.Sftp, ToolbarLayout.DefaultSftp, panel.BeginEdit, panel.EndEdit), "Customise SFTP Toolbar"),
            Reset: () => store.Reset(ToolbarLayoutStore.Sftp),
            CanReset: IsToolbarSaved(ToolbarLayoutStore.Sftp)));
        previous?.Dispose();
    }

    private static bool IsToolbarSaved(string toolbar) =>
        App.Toolbars.IsCustomised(toolbar) || !App.Toolbars.GetOptions(toolbar).IsDefault;

    /// <summary>Whether a toolbar is being edited. One is edited at a time, so a second Customise does nothing.</summary>
    private bool _editingToolbar;

    /// <summary>Customises the main toolbar by dragging on it (issue #473), see <see cref="EditToolbarAsync"/>.</summary>
    private void CustomiseToolbar_Click(object? sender, RoutedEventArgs e) => CustomiseToolbar();

    private void CustomiseToolbar() =>
        RunAction(() => EditToolbarAsync(ToolbarLayoutStore.Main, ToolbarLayout.DefaultMain, Toolbar.BeginEdit, Toolbar.EndEdit), "Customise Toolbar");

    /// <summary>Customises the SFTP toolbar of the shown tab's panel (issue #477), as its right-click menu does.</summary>
    private void CustomiseSftpToolbar() =>
        this.GetVisualDescendants().OfType<SftpBrowserView>().FirstOrDefault(v => v.IsEffectivelyVisible)?.CustomiseToolbar();

    /// <summary>
    /// Customises a toolbar by dragging on it (issues #473 and #475): <paramref name="begin"/> turns its buttons into
    /// tiles, and a small window offers the other actions to drag onto it, and the toolbar's look. Done saves what
    /// the toolbar then shows, and every copy of it follows at once; Cancel leaves it as it was.
    /// </summary>
    private async Task EditToolbarAsync(string toolbar, IReadOnlyList<string> builtIn, Action<ToolbarEditor> begin, Action end)
    {
        if (_actions is null || _editingToolbar) return;
        _editingToolbar = true;
        try
        {
            var builtInItems = builtIn.Select(id => new ToolbarItem(id)).ToList();
            var editor = new ToolbarEditor(_actions, App.Toolbars.GetItems(toolbar, builtInItems), App.Toolbars.GetOptions(toolbar), builtInItems, toolbar);
            var palette = new ToolbarPaletteWindow(editor);
            var closed = new TaskCompletionSource();
            palette.Closed += (_, _) => closed.TrySetResult();

            begin(editor);
            palette.Show(this);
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

    private void ResetToolbar_Click(object? sender, RoutedEventArgs e) => App.Toolbars.Reset(ToolbarLayoutStore.Main);

    /// <summary>"Reset to default" applies only while something about the toolbar is saved.</summary>
    private void ToolbarMenu_Opening(object? sender, System.ComponentModel.CancelEventArgs e) =>
        ResetToolbarMenuItem.IsEnabled = IsToolbarSaved(ToolbarLayoutStore.Main);

    /// <summary>Builds the menu bar and toolbars, and wires up tree edit/rename requests and the close/reattach dialogs (issue #77 Phase 1), once the <see cref="MainViewModel"/> is bound.</summary>
    protected override void OnDataContextChanged(EventArgs e)
    {
        base.OnDataContextChanged(e);
        if (DataContext is MainViewModel vm)
        {
            vm.WindowIsActive = IsActive;
            _actions?.Detach();
            _actions = new ActionRegistry(vm, ActionHandlersFor(vm));
            SurfaceShortcuts.SetTable(this, new ShortcutTable(
                _actions.Actions.Where(static a => a.Gesture is not null).Select(static a => a.Gesture!),
                (key, modifiers) => { if (_actions is not null) TryRunShortcut(_actions, key, modifiers); },
                (key, modifiers) => _actions is not null && FindShortcut(_actions, key, modifiers) is not null));
            // Only shown when the vault this run uses has a log-in; one chosen in settings but waiting for a
            // restart has nothing running to log in to.
            _actions.SetVaultLogIn(vm.Vault?.Active is { LogInAction: not null } vault ? vault.Definition.DisplayName : null);
            _actions.SetCopyOnSelect(App.Settings.TerminalCopyOnSelect);
            vm.KeepEndedTabsOpen = App.Settings.KeepEndedTabsOpen;
            _actions.SetKeepEndedTabs(App.Settings.KeepEndedTabsOpen);
            _actions.SetAskBeforeQuitting(App.Settings.AskBeforeQuitting);
            _actions.SetStartForAgents(App.Settings.StartForAgents);
            ShowAutomaticUpdateChecks();
            ShowMenuBar();
            ShowThemeState();
            ShowToolbar();
            ShowSftpToolbar();

            vm.ConnectionTree.EditRequested  += OnEditRequested;
            vm.ConnectionTree.RenameRequested += OnRenameRequested;
            // A connect can fail off the UI thread; InvokeAsync brings the dialog back onto it.
            if (App.Services?.GetService<LinuxFreeRdpVersionCheck>() is { } freeRdpCheck)
                vm.ConnectionTree.ConfirmBeforeConnect = protocolId => ConfirmOldFreeRdpAsync(freeRdpCheck, protocolId);
            vm.ConnectionTree.AskForLogin = request => Avalonia.Threading.Dispatcher.UIThread.InvokeAsync(
                () => new LoginDialog(request).ShowDialog<LoginPromptResult?>(this));
            vm.ConnectionTree.AskForKeyPassphrase = request => Avalonia.Threading.Dispatcher.UIThread.InvokeAsync(
                () => new KeyPassphraseDialog(request).ShowDialog<KeyPassphraseAnswer?>(this));
            vm.ConnectionTree.FixVault = problem => Avalonia.Threading.Dispatcher.UIThread.InvokeAsync(() => FixVaultAsync(problem));
            vm.ConnectionTree.ConfirmOpenFolder = (folderName, count) => Avalonia.Threading.Dispatcher.UIThread.InvokeAsync(
                () => new ConfirmDialog(
                    "Open All in Tab Group",
                    $"Open {count} connections in \"{folderName}\"?",
                    "Open All",
                    destructive: false).ShowDialog<bool>(this));

            _sidebarColumn.SetVisible(vm.ConnectionTreeVisible);
            vm.PropertyChanged += (_, args) =>
            {
                if (args.PropertyName == nameof(MainViewModel.ConnectionTreeVisible))
                    _sidebarColumn.SetVisible(vm.ConnectionTreeVisible);
            };

            vm.ConfirmCloseAsync = sessionName =>
                new CloseSessionDialog(sessionName).ShowDialog<CloseSessionChoice>(this);
            vm.PickDetachedSessionAsync = items =>
                new DetachedSessionsDialog(items).ShowDialog<DetachedSessionItem?>(this);
        }
    }

    /// <summary>
    /// Routes through the tapped row's own <see cref="ConnectionNodeViewModel.ConnectCommand"/> (rather
    /// than a tree-wide "connect selected" command) so double-click shares the same busy-tracking and
    /// error-handling path as the context menu's "Connect" item.
    /// </summary>
    private void ConnectionTree_DoubleTapped(object? sender, TappedEventArgs e)
    {
        // Anywhere on the row counts, its indent and edges included (#844).
        var row = (e.Source as Visual)?.FindAncestorOfType<TreeViewItem>(includeSelf: true);
        if (row is { DataContext: ConnectionNodeViewModel { CanConnect: true } node })
            RunAction(() => node.ConnectCommand.ExecuteAsync(null), "Connect");
    }

    /// <summary>Runs the matching registry action shortcut (such as Ctrl+Shift+K for quick connect and Ctrl+Shift+P for the command palette).</summary>
    protected override void OnKeyDown(KeyEventArgs e)
    {
        base.OnKeyDown(e);
        if (e.Handled || _actions is null) return;

        if (TryRunShortcut(_actions, e))
            e.Handled = true;
    }

    /// <summary>
    /// Runs the first enabled action in <paramref name="actions"/> whose <see cref="UiAction.Gesture"/> matches
    /// <paramref name="e"/>. Disabled actions are ignored so their keystrokes still reach the focused control
    /// (such as the terminal, issue #581).
    /// </summary>
    internal static bool TryRunShortcut(ActionRegistry actions, KeyEventArgs e)
    {
        foreach (var action in actions.Actions)
        {
            if (action.IsEnabled && action.Gesture is { } gesture && gesture.Matches(e))
            {
                action.Execute();
                return true;
            }
        }

        return false;
    }

    internal static bool TryRunShortcut(ActionRegistry actions, Key key, KeyModifiers modifiers)
    {
        if (FindShortcut(actions, key, modifiers) is not { } action) return false;
        action.Execute();
        return true;
    }

    /// <summary>The first enabled action with this shortcut, or null.</summary>
    internal static UiAction? FindShortcut(ActionRegistry actions, Key key, KeyModifiers modifiers) =>
        actions.Actions.FirstOrDefault(a => a.IsEnabled && a.Gesture is { } g && g.Key == key && g.KeyModifiers == modifiers);

    /// <summary>
    /// Runs an async UI action from a synchronous handler (menu, toolbar or shortcut) and observes any
    /// unexpected failure immediately instead of letting it wait for GC as an unobserved task (issue #581).
    /// </summary>
    private void RunAction(Func<Task> action, string actionName)
    {
        Broadcast.UserActed();
        _ = ObserveActionAsync(action, actionName, DataContext as MainViewModel,
            App.Services?.GetService<ILogger<MainWindow>>());
    }

    /// <summary>
    /// Awaits <paramref name="action"/>, logging any unexpected failure immediately and showing it in
    /// <see cref="MainViewModel.ConnectionError"/> so menu and toolbar actions never fail silently (issue #581).
    /// </summary>
    internal static async Task ObserveActionAsync(
        Func<Task> action,
        string actionName,
        MainViewModel? vm,
        ILogger? logger)
    {
        try
        {
            await action().ConfigureAwait(true);
        }
        catch (OperationCanceledException)
        {
            // Cancellation (such as closing a dialog or picker) isn't an error.
        }
        catch (Exception ex)
        {
            logger?.LogError(ex, "Action {ActionName} failed.", actionName);
            if (vm is not null)
                vm.ConnectionError = $"{actionName} failed: {ex.Message}";
        }
    }

    /// <summary>Opens the command palette (Ctrl+Shift+P) and runs whichever command the user confirms.</summary>
    private async Task ShowCommandPaletteAsync()
    {
        var dlgVm  = new CommandPaletteViewModel(BuildPaletteCommands());
        var dialog = new CommandPaletteWindow { DataContext = dlgVm };
        await dialog.ShowDialog(this);

        if (dlgVm is { Confirmed: true, SelectedCommand: not null })
            dlgVm.SelectedCommand.Execute();
    }

    /// <summary>
    /// What each action does (<see cref="ActionRegistry"/>). The menu bar, toolbars and command palette
    /// all invoke these handlers through the registry.
    /// </summary>
    private ActionHandlers ActionHandlersFor(MainViewModel vm) => new()
    {
        NewConnection        = () => RunAction(() => OpenNewConnectionAsync(null), "New Connection"),
        QuickConnect         = () => RunAction(ShowQuickConnectAsync, "Quick Connect"),
        NewLocalShell        = () => RunAction(OpenNewLocalShellAsync, "New Local Shell"),
        ToggleSftp           = () => vm.ActiveTab?.ToggleSftpPanel(),
        StartRecording       = () => RunAction(StartRecordingAsync, "Start Recording"),
        StopRecording        = () => vm.ActiveTab?.StopRecording(),
        ToggleRecordingPause = ToggleRecordingPause,
        ToggleBroadcast      = () => vm.ToggleBroadcastCommand.Execute(null),
        ToggleMultiview      = () =>
        {
            Broadcast.UserActed();
            vm.Multiview.Toggle();
        },
        ManageMacros         = OpenMacrosWindow,
        NewFolder            = () => RunAction(NewFolderAsync, "New Folder"),
        ImportMRemoteNg      = () => RunAction(ImportMRemoteNgAsync, "Import mRemoteNG"),
        ImportMobaXterm      = () => RunAction(ImportMobaXtermAsync, "Import MobaXterm"),
        ThemeDark            = () => App.ChooseAppearance(ThemeManager.Dark),
        ThemeLight           = () => App.ChooseAppearance(ThemeManager.Light),
        ThemeSystem          = () => App.ChooseAppearance(ThemeManager.FollowSystem),
        McpPolicyPrompt      = () => SetAndSaveMcpPolicy("Prompt"),
        McpPolicyAllow       = () => SetAndSaveMcpPolicy("Allow"),
        McpPolicyDeny        = () => SetAndSaveMcpPolicy("Deny"),
        McpRateLimit         = () => RunAction(PromptMcpRateLimitAsync, "MCP Rate Limit"),
        ToggleConnectionTree = () => vm.ConnectionTreeVisible = !vm.ConnectionTreeVisible,
        CloseActiveTab       = () =>
        {
            Broadcast.UserActed();
            if (vm.ActiveTab is { } tab) vm.CloseTabCommand.Execute(tab);
        },
        MoveTabLeft          = () => { if (vm.ActiveTab is { } tab) vm.Groups.Step(tab, -1); },
        MoveTabRight         = () => { if (vm.ActiveTab is { } tab) vm.Groups.Step(tab, 1); },
        MoveGroupLeft        = () => { if (vm.ActiveTab?.Group is { } group) vm.Groups.StepGroup(group, -1); },
        MoveGroupRight       = () => { if (vm.ActiveTab?.Group is { } group) vm.Groups.StepGroup(group, 1); },
        SendCtrlAltDelete    = () =>
        {
            if (vm.ActiveTab is { CanSendCtrlAltDelete: true } tab)
                RunAction(tab.SendCtrlAltDeleteAsync, "Send Ctrl+Alt+Delete");
        },
        DetachedSessions     = () =>
        {
            Broadcast.UserActed();
            vm.ReattachCommand.Execute(null);
        },
        CommandPalette       = () => RunAction(ShowCommandPaletteAsync, "Command Palette"),
        TerminalAppearance   = () => RunAction(() => new TerminalAppearanceWindow().ShowDialog(this), "Terminal Appearance"),
        CustomiseToolbar     = CustomiseToolbar,
        CustomiseSftpToolbar = CustomiseSftpToolbar,
        ToggleCopyOnSelect   = ToggleCopyOnSelect,
        ToggleKeepEndedTabs  = ToggleKeepEndedTabs,
        ToggleAskBeforeQuitting = ToggleAskBeforeQuitting,
        ToggleStartForAgents = ToggleStartForAgents,
        VaultSettings        = () => RunAction(() => RunVaultActionAsync(VaultAction.OpenVaultProvider), "Vault Provider"),
        VaultLogIn           = () => RunAction(VaultLogInAsync, "Vault Login"),
        OpenLogFolder        = () => RunAction(OpenLogFolderAsync, "Open Log Folder"),
        CheckForUpdates      = () => RunAction(CheckForUpdatesAsync, "Check for Updates"),
        ToggleAutomaticUpdateChecks = ToggleAutomaticUpdateChecks,
        RemoveEveryoneCopy   = () => RunAction(RemoveEveryoneCopyAsync, "Remove the Copy for Everyone"),
        About                = () => RunAction(() => new AboutWindow().ShowDialog(this), "About PolyTerm"),
        Exit                 = () => TryQuit(),
        ConnectSaved         = node => RunAction(() => node.ConnectCommand.ExecuteAsync(null), "Connect"),
        GetMacros            = MacroStore.Load,
        RunMacro             = macro => RunAction(() => RunMacroAsync(vm, macro), "Run Macro"),
    };

    private async Task RunMacroAsync(MainViewModel vm, MacroDefinition macro)
    {
        if (vm.BroadcastEnabled)
            await BroadcastMacroAsync(vm, macro);
        else
            await SendMacroToActiveSessionAsync(vm, macro);

        // Return focus to the active tab's surface (terminal, remote desktop or web) — or clear focus if none can
        // take it — so subsequent typing or Space/Enter never re-triggers the toolbar button that was just clicked.
        Avalonia.Threading.Dispatcher.UIThread.Post(() => FocusActiveSurface(this), Avalonia.Threading.DispatcherPriority.Input);
    }

    /// <summary>
    /// Clicking a tab's ✕ focuses it, and the focus goes when the tab does. If that was a background tab, the active
    /// tab's surface was there all along and doesn't focus itself, so typing would go nowhere (issue #729).
    /// </summary>
    private void FocusActiveSurfaceIfNothingIs()
    {
        // Focusing a surface now would take the keyboard from the dialog, or other window, that has it.
        if (!IsActive)
        {
            Activated -= OnActivatedAfterTabClosed;
            Activated += OnActivatedAfterTabClosed;
            return;
        }
        if (FocusManager?.GetFocusedElement() is null && !SurfaceFocus.GetHeldBack(this)) FocusActiveSurface(this);
    }

    private void OnActivatedAfterTabClosed(object? sender, EventArgs e)
    {
        Activated -= OnActivatedAfterTabClosed;
        // After the window has put the focus back where it was, if it can.
        Dispatcher.UIThread.Post(FocusActiveSurfaceIfNothingIs, DispatcherPriority.Input);
    }

    /// <summary>
    /// Clicking a tab focuses its header. A tab that wasn't active then shows its surface, which focuses itself, but the
    /// active one's surface is there already, so typing would go nowhere (issue #730).
    /// </summary>
    private void OnTabPressed(object? sender, PointerPressedEventArgs e)
    {
        // Its ✕ keeps the focus it takes, as it needs that for the click.
        // At once, not posted: a double-click opens a dialog after this, and the focus must not leave that.
        if (_pressedActiveTab is { IsFocused: true }) FocusActiveSurface(this);
        _pressedActiveTab = null;
    }

    private static TabItem? TabOf(RoutedEventArgs e) => (e.Source as Visual)?.FindAncestorOfType<TabItem>(includeSelf: true);

    internal static void FocusActiveSurface(TopLevel host)
    {
        // With several terminals on show, the first one found needn't be the active one.
        if (host.GetVisualDescendants().OfType<MultiviewView>().FirstOrDefault() is { } multiview && multiview.FocusActive()) return;
        var surface = host.GetVisualDescendants()
            .OfType<Control>()
            .FirstOrDefault(c => c is TerminalSurface or FramebufferSurface or WebSurface && c.IsEffectivelyVisible);
        // A web surface isn't focusable itself: the page in it is.
        if (surface is WebSurface web ? web.FocusPage() : surface?.Focus() == true) return;
        host.FocusManager?.Focus(null);
    }

    private static string ExpandMacroText(MainViewModel vm, MacroDefinition macro)
    {
        var text = MacroExpander.Expand(macro.Body, vm.ActiveTab?.Profile, vm.ActiveTab?.Title, vm.ActiveTab?.LoginUsername);
        return macro.AppendEnter ? text + "\r" : text;
    }

    private static async Task<bool> SendMacroToActiveSessionAsync(MainViewModel vm, MacroDefinition macro)
    {
        if (vm.ActiveTab?.Terminal is not { } terminal) return false;
        var text = ExpandMacroText(vm, macro);
        var data = Encoding.UTF8.GetBytes(text);
        await terminal.SendInputAsync(data);
        TerminalInput.NoteSent(terminal, data);
        return true;
    }

    private static async Task<bool> BroadcastMacroAsync(MainViewModel vm, MacroDefinition macro)
    {
        if (!vm.BroadcastEnabled || vm.BroadcastTarget.Sessions().Count == 0) return false;
        var text = ExpandMacroText(vm, macro);
        await vm.BroadcastCommand.ExecuteAsync(text);
        return true;
    }

    /// <summary>
    /// Every entry in the command palette: the registry's actions (including expanded saved connections and macros,
    /// issue #530), the themes, and any ad-hoc detected COM port connections.
    /// </summary>
    private List<PaletteCommand> BuildPaletteCommands()
    {
        List<PaletteCommand> commands = [.. _actions?.PaletteCommands() ?? [], .. _themeMenu?.PaletteCommands() ?? []];

        if (DataContext is MainViewModel vm)
        {
            // Saved connections come from ActionRegistry via action.connection.connect; only ad-hoc nodes
            // (detected USB COM ports, issue #33) are appended here.
            foreach (var node in FlattenConnectableNodes(vm.ConnectionTree.RootNodes).Where(n => n.IsAdHoc))
                commands.Add(new(node.Name, "Connect", null, () => RunAction(() => node.ConnectCommand.ExecuteAsync(null), "Connect")));
        }

        return commands;
    }

    private static IEnumerable<ConnectionNodeViewModel> FlattenConnectableNodes(IEnumerable<ConnectionNodeViewModel> nodes)
    {
        foreach (var node in nodes)
        {
            if (node.CanConnect)
                yield return node;
            foreach (var child in FlattenConnectableNodes(node.Children))
                yield return child;
        }
    }

    /// <summary>
    /// Prompts for an mRemoteNG confCons.xml file, imports it via <see cref="MRemoteNgImporter"/>
    /// (trying mRemoteNG's default master password first, then prompting for a real one if that
    /// fails to decrypt anything), writes any decrypted passwords to the OS keychain, persists the
    /// resulting profiles (folders before their children), reloads the tree, and reports a summary.
    /// </summary>
    private async Task ImportMRemoteNgAsync()
    {
        if (DataContext is not MainViewModel vm) return;

        var files = await StorageProvider.OpenFilePickerAsync(new FilePickerOpenOptions
        {
            Title          = "Import mRemoteNG Connections",
            AllowMultiple  = false,
            FileTypeFilter =
            [
                new FilePickerFileType("mRemoteNG XML") { Patterns = ["confCons.xml", "*.xml"] },
                new FilePickerFileType("All files")     { Patterns = ["*"] },
            ],
        });

        if (files.Count == 0) return;

        var path       = files[0].Path.LocalPath;
        var store      = App.Services.GetRequiredService<IProfileStore>();
        var credWriter = App.Services.GetService<ICredentialWriter>();

        Import.ImportResult result;
        try { result = MRemoteNgImporter.Import(path); }
        catch (Exception ex)
        {
            vm.ConnectionError = $"Import failed: {ex.Message}";
            return;
        }

        if (result.PasswordDecryptFailedCount > 0)
        {
            var masterPassword = await new InputDialog(
                $"mRemoteNG Master Password ({result.PasswordDecryptFailedCount} password(s) need it — blank to skip)",
                "").ShowDialog<string?>(this);

            if (!string.IsNullOrEmpty(masterPassword))
            {
                try { result = MRemoteNgImporter.Import(path, masterPassword); }
                catch (Exception ex)
                {
                    vm.ConnectionError = $"Import failed: {ex.Message}";
                    return;
                }
            }
        }

        // Persist — parents are always before children in the list (depth-first walk).
        // Attach a decrypted password's credential before saving so it's written in one pass.
        var importedPasswordCount = await PersistMRemoteNgImportAsync(result, store, credWriter);

        await vm.ConnectionTree.LoadCommand.ExecuteAsync(null);

        var conns   = result.Profiles.Count(p => !p.IsFolder);
        var folders = result.Profiles.Count(p => p.IsFolder);
        var msg     = $"Imported {conns} connection{(conns == 1 ? "" : "s")}";
        if (folders > 0) msg += $" in {folders} folder{(folders == 1 ? "" : "s")}";
        if (result.Skipped.Count > 0)
            msg += $" · {result.Skipped.Count} skipped (unsupported protocol)";
        if (importedPasswordCount > 0)
            msg += $" · {importedPasswordCount} password{(importedPasswordCount == 1 ? "" : "s")} imported";
        if (result.PasswordDecryptFailedCount > 0)
            msg += $" · {result.PasswordDecryptFailedCount} password{(result.PasswordDecryptFailedCount == 1 ? "" : "s")} could not be decrypted (wrong master password?)";
        vm.ImportResult = msg;
    }

    /// <summary>
    /// Persists imported profiles (folders before children), writing any decrypted connection or
    /// folder passwords to <paramref name="credWriter"/> and attaching the resulting
    /// <see cref="CredentialReference"/> before saving each profile.
    /// </summary>
    internal static async Task<int> PersistMRemoteNgImportAsync(
        Import.ImportResult result,
        IProfileStore store,
        ICredentialWriter? credWriter,
        CancellationToken ct = default)
    {
        var importedPasswordCount = 0;
        foreach (var profile in result.Profiles)
        {
            if (credWriter is not null && result.DecryptedPasswords.TryGetValue(profile.Id, out var password))
            {
                var username = ProfileInheritance.TryGetNonEmptyUsername(profile.Settings, out var u) ? u : "";
                profile.Credential = await credWriter.WriteAsync($"PolyTerm/{profile.Id}", username, password, ct);
                importedPasswordCount++;
            }
            await store.SaveAsync(profile, ct);
        }
        return importedPasswordCount;
    }

    /// <summary>
    /// Prompts for a MobaXterm .mxtsessions file, imports it via <see cref="MobaXtermImporter"/>,
    /// persists the resulting profiles (folders before their children), reloads the tree, and
    /// reports a summary (imported/skipped counts; passwords are never imported).
    /// </summary>
    private async Task ImportMobaXtermAsync()
    {
        if (DataContext is not MainViewModel vm) return;

        var files = await StorageProvider.OpenFilePickerAsync(new FilePickerOpenOptions
        {
            Title          = "Import MobaXterm Sessions",
            AllowMultiple  = false,
            FileTypeFilter =
            [
                new FilePickerFileType("MobaXterm Sessions") { Patterns = ["*.mxtsessions"] },
                new FilePickerFileType("All files")           { Patterns = ["*"] },
            ],
        });

        if (files.Count == 0) return;

        var store = App.Services.GetRequiredService<IProfileStore>();
        Import.ImportResult result;
        try
        {
            var path = files[0].Path.LocalPath;
            result = MobaXtermImporter.Import(path);
        }
        catch (Exception ex)
        {
            vm.ConnectionError = $"Import failed: {ex.Message}";
            return;
        }

        foreach (var profile in result.Profiles)
            await store.SaveAsync(profile);

        await vm.ConnectionTree.LoadCommand.ExecuteAsync(null);

        var conns   = result.Profiles.Count(p => !p.IsFolder);
        var folders = result.Profiles.Count(p => p.IsFolder);
        var msg     = $"Imported {conns} connection{(conns == 1 ? "" : "s")}";
        if (folders > 0) msg += $" in {folders} folder{(folders == 1 ? "" : "s")}";
        if (result.Skipped.Count > 0)
            msg += $" · {result.Skipped.Count} skipped (unsupported session type)";
        msg += " · Passwords were not imported";
        vm.ImportResult = msg;
    }

    /// <summary>
    /// Warns the user that recording captures all on-screen output (see docs/todos.md's Security
    /// section — command output, file contents, anything a script echoes, all land in the file
    /// verbatim), then prompts for a save path and starts recording the active tab (asciicast v2 or
    /// raw log, by extension).
    /// </summary>
    private async Task StartRecordingAsync()
    {
        if (DataContext is not MainViewModel vm) return;
        var tab = vm.ActiveTab;
        if (tab is null || tab.IsRecording) return;

        var confirmed = await new ConfirmDialog(
            "Start Recording?",
            "This records everything that appears in the terminal — command output, file contents, "
                + "and any secret a script prints to the screen — to a plain file on disk. Typed input "
                + "isn't recorded, but sharing the resulting file shares everything it captured. "
                + "You can pause recording before running something sensitive.",
            actionLabel: "Start Recording",
            destructive: false).ShowDialog<bool>(this);
        if (!confirmed) return;

        var file = await StorageProvider.SaveFilePickerAsync(new Avalonia.Platform.Storage.FilePickerSaveOptions
        {
            Title             = "Save Recording",
            SuggestedFileName = $"polyterm-{DateTime.Now:yyyyMMdd-HHmmss}",
            FileTypeChoices   =
            [
                new Avalonia.Platform.Storage.FilePickerFileType("asciicast v2") { Patterns = ["*.cast"] },
                new Avalonia.Platform.Storage.FilePickerFileType("Raw terminal log") { Patterns = ["*.log"] },
            ],
        });

        if (file is null) return;

        var path      = file.Path.LocalPath;
        var asciicast = path.EndsWith(".cast", StringComparison.OrdinalIgnoreCase);
        tab.StartRecording(path, asciicast);
    }

    /// <summary>Toggles pause/resume on the active tab's in-progress recording.</summary>
    private void ToggleRecordingPause()
    {
        if (DataContext is not MainViewModel vm) return;
        var tab = vm.ActiveTab;
        if (tab is null || !tab.IsRecording) return;

        if (tab.IsRecordingPaused) tab.ResumeRecording();
        else tab.PauseRecording();
    }

    /// <summary>Shows the quick-connect dialog and, if confirmed, opens the parsed profile directly (no vault save).</summary>
    private async Task ShowQuickConnectAsync()
    {
        if (DataContext is not MainViewModel vm) return;
        var dlgVm  = new QuickConnectViewModel();
        var dialog = new QuickConnectWindow { DataContext = dlgVm };
        await dialog.ShowDialog(this);

        if (!dlgVm.Confirmed || dlgVm.ParsedProfile is null) return;

        try
        {
            await vm.ConnectionTree.ConnectDirectAsync(dlgVm.ParsedProfile);
        }
        catch (Exception ex)
        {
            vm.ConnectionError = ex.Message;
        }
    }

    /// <summary>
    /// Inline quick-connect box above the connection tree: on Enter, parses the same
    /// <c>[user@]host[:port]</c>/<c>scheme://…</c> syntax as the Quick Connect dialog and opens
    /// the session directly (no vault save), clearing the box on success.
    /// </summary>
    private async void QuickConnectInput_KeyDown(object? sender, KeyEventArgs e)
    {
        if (e.Key != Key.Enter) return;
        if (DataContext is not MainViewModel vm || sender is not TextBox box) return;

        var raw = box.Text?.Trim() ?? "";
        if (string.IsNullOrEmpty(raw)) return;

        var parsed = QuickConnectViewModel.Parse(raw);
        if (!parsed.IsSuccess)
        {
            e.Handled = true;
            vm.ConnectionError = parsed.Error ?? "Could not parse a host from that input.";
            return;
        }

        e.Handled = true;
        try
        {
            await vm.ConnectionTree.ConnectDirectAsync(parsed.Profile!);
            box.Text = "";
        }
        catch (Exception ex)
        {
            vm.ConnectionError = ex.Message;
        }
    }

    /// <summary>Prompts for a name and creates a new folder profile at the vault root.</summary>
    private void TreeNewFolder_Click(object? sender, RoutedEventArgs e) => RunAction(NewFolderAsync, "New Folder");

    private async Task NewFolderAsync()
    {
        var name = await new InputDialog("New Folder", "").ShowDialog<string?>(this);
        if (string.IsNullOrWhiteSpace(name)) return;

        var store = App.Services.GetRequiredService<IProfileStore>();
        await store.SaveAsync(new ConnectionProfile
        {
            Name       = name.Trim(),
            IsFolder   = true,
            ProtocolId = "",
        });

        if (DataContext is MainViewModel vm)
            await vm.ConnectionTree.LoadCommand.ExecuteAsync(null);
    }

    /// <summary>Opens the New Connection dialog from the connection tree context menu (defaulting to SSH).</summary>
    private void NewConnection_Click(object? sender, RoutedEventArgs e) =>
        RunAction(() => OpenNewConnectionAsync((sender as Control)?.Tag as string), "New Connection");

    /// <summary>
    /// Opens the New Connection dialog for creating a fresh profile, optionally pre-selecting
    /// <paramref name="protocolId"/> (used by File &gt; New Connection &gt; &lt;protocol&gt;).
    /// </summary>
    private async Task OpenNewConnectionAsync(string? protocolId)
    {
        if (NewConnectionDialog(protocolId, draft: null) is { } dialog)
            await dialog.ShowDialog(this);
    }

    /// <summary>
    /// The New Connection dialog, filled in from <paramref name="draft"/> if an agent asked for it (issue #196).
    /// Null if the window has no view model yet.
    /// </summary>
    internal NewConnectionWindow? NewConnectionDialog(string? protocolId, NewConnectionDraft? draft)
    {
        if (DataContext is not MainViewModel vm) return null;
        var store      = App.Services.GetRequiredService<IProfileStore>();
        var registry   = App.Services.GetRequiredService<IProtocolRegistry>();
        var credWriter = App.Services.GetService<ICredentialWriter>();
        var credProviders = App.Services.GetServices<ICredentialProvider>().ToList();
        var bundledX11Server = App.Services.GetRequiredService<IBundledX11ServerProvider>();
        return new NewConnectionWindow
        {
            DataContext = new NewConnectionViewModel(store, vm.ConnectionTree, registry, credWriter: credWriter,
                initialProtocolId: protocolId, credentialProviders: credProviders, bundledX11Server: bundledX11Server, tabGroups: vm.Groups,
                draft: draft),
            PickerVault = PickerVault(),
        };
    }

    /// <summary>Opens the Edit Folder or Edit Connection dialog pre-populated with an existing profile.</summary>
    private async void OnEditRequested(object? sender, ConnectionProfile profile)
    {
        if (DataContext is not MainViewModel vm) return;
        var store         = App.Services.GetRequiredService<IProfileStore>();
        var credWriter    = App.Services.GetService<ICredentialWriter>();
        var credProviders = App.Services.GetServices<ICredentialProvider>().ToList();

        // Folders have no protocol, so they use the folder dialog rather than the connection dialog.
        if (profile.IsFolder)
        {
            var folderDialog = new EditFolderWindow
            {
                DataContext = new EditFolderViewModel(store, profile, vm.ConnectionTree, credWriter, credProviders),
                PickerVault = PickerVault(),
            };
            await folderDialog.ShowDialog(this);
            return;
        }

        var registry   = App.Services.GetRequiredService<IProtocolRegistry>();
        var bundledX11Server = App.Services.GetRequiredService<IBundledX11ServerProvider>();
        var dialog = new NewConnectionWindow
        {
            DataContext = new NewConnectionViewModel(store, vm.ConnectionTree, registry, profile, credWriter,
                credentialProviders: credProviders, bundledX11Server: bundledX11Server, tabGroups: vm.Groups),
            PickerVault = PickerVault(),
        };
        await dialog.ShowDialog(this);
    }

    /// <summary>
    /// The vault state and actions the connection dialog's credential picker shows (issue #491), or null when this run
    /// uses no external vault.
    /// </summary>
    private CredentialPickerVault? PickerVault() =>
        (DataContext as MainViewModel)?.Vault is { ProviderId: not null } monitor
            ? new CredentialPickerVault(monitor, (action, owner) => RunVaultActionAsync(action, owner))
            : null;

    /// <summary>Opens the rename dialog for a profile requested from the connection tree.</summary>
    private async void OnRenameRequested(object? sender, ConnectionProfile profile)
    {
        if (DataContext is not MainViewModel vm) return;
        var store = App.Services.GetRequiredService<IProfileStore>();
        var dialog = new RenameWindow
        {
            DataContext = new RenameViewModel(store, profile, vm.ConnectionTree),
        };
        await dialog.ShowDialog(this);
    }

    /// <summary>Opens a new local shell session directly, without going through the vault.</summary>
    private async Task OpenNewLocalShellAsync()
    {
        if (DataContext is not MainViewModel vm) return;
        var sessions = App.Services.GetRequiredService<ISessionManager>();
        var profile  = new PolyTerm.Engine.ConnectionProfile
        {
            Name       = "Local Shell",
            ProtocolId = "local-shell",
        };
        using var connecting = vm.BeginConnecting("Starting local shell");
        try
        {
            await sessions.OpenDirectAsync(profile);
        }
        catch (Exception ex)
        {
            vm.ConnectionError = ex.Message;
        }
    }

    /// <summary>
    /// Opens the non-modal Macros window, wiring its run/broadcast delegates to the active tab
    /// and the existing broadcast pipeline. Variables always expand against whichever tab is
    /// active at the moment a macro is run, not whichever was active when this window was opened.
    /// </summary>
    private void OpenMacrosWindow()
    {
        if (DataContext is not MainViewModel vm) return;

        var macrosVm = new MacrosViewModel(MacroStore.Load(), MacroStore.Save)
        {
            SendToActiveSessionAsync = macro => SendMacroToActiveSessionAsync(vm, macro),
            BroadcastAsync           = macro => BroadcastMacroAsync(vm, macro),
        };

        new MacrosWindow { DataContext = macrosVm }.Show(this);
    }

    private async Task OpenLogFolderAsync()
    {
        var directory = CrashLog.ResolveLogDirectory();
        try
        {
            if (directory is not null)
            {
                // It may not exist yet, for example when the log level is None.
                var folder = Directory.CreateDirectory(directory);
                if (await Launcher.LaunchDirectoryInfoAsync(folder))
                    return;
            }
        }
        catch (Exception ex)
        {
            App.Services.GetService<ILogger<MainWindow>>()?.LogWarning(ex, "Couldn't open the log folder {Directory}.", directory);
        }

        if (DataContext is MainViewModel vm)
        {
            // The error banner stays up and has a copy button, so the path can be pasted into a file manager.
            vm.ConnectionError = directory is null ? "Couldn't find the log folder." : $"Couldn't open the log folder: {directory}";
        }
    }

    /// <summary>Gives each session tab header its right-click menu (Rename, Tab Colour, groups, Clear Status, Copy Error, Close).</summary>
    private void TabHeader_Loaded(object? sender, RoutedEventArgs e)
    {
        if (sender is Control { DataContext: SessionTabViewModel tab } header && ViewModelOf(header) is { } vm)
            header.ContextMenu = TabHeaderMenu.Build(tab, vm.Groups,
                t => RunAction(() => RenameTabAsync(t), "Rename Tab"),
                t => RunAction(() => NewGroupAsync(vm, t), "New Group"),
                t => RunAction(() => CopyTabErrorAsync(t), "Copy Error"));
    }

    /// <summary>Gives a tab group's name its right-click menu (issue #723).</summary>
    private void TabGroup_Loaded(object? sender, RoutedEventArgs e)
    {
        if (sender is Control { DataContext: SessionTabViewModel tab } name && ViewModelOf(name) is { } vm)
            name.ContextMenu = TabGroupMenu.Build(tab,
                g => RunAction(() => RenameGroupAsync(vm, g), "Rename Group"),
                vm.Groups.Ungroup,
                g => RunAction(() => vm.CloseGroupAsync(g), "Close All Tabs"));
    }

    /// <summary>Double-clicking the group's name renames the group, not the tab it is on.</summary>
    private void TabGroup_DoubleTapped(object? sender, TappedEventArgs e)
    {
        e.Handled = true;
        if (sender is Control { DataContext: SessionTabViewModel { Group: { } group } } name && ViewModelOf(name) is { } vm)
            RunAction(() => RenameGroupAsync(vm, group), "Rename Group");
    }

    /// <summary>The main view model, from the tab strip that <paramref name="inTabStrip"/> is in.</summary>
    private static MainViewModel? ViewModelOf(Control inTabStrip) =>
        inTabStrip.FindAncestorOfType<TabControl>()?.DataContext as MainViewModel;

    /// <summary>Asks for a name and puts the tab in that group, which may be one that exists already.</summary>
    private async Task NewGroupAsync(MainViewModel vm, SessionTabViewModel tab)
    {
        var name = await new InputDialog("New Group", "").ShowDialog<string?>(this);
        if (!string.IsNullOrWhiteSpace(name) && vm.Tabs.Contains(tab)) vm.Groups.SetGroup(tab, vm.Groups.GetOrCreate(name));
    }

    private async Task RenameGroupAsync(MainViewModel vm, TabGroup group)
    {
        var name = await new InputDialog("Rename Group", group.Name).ShowDialog<string?>(this);
        // The group may have been ungrouped, or joined to another, while the question was open.
        if (!string.IsNullOrWhiteSpace(name) && vm.Groups.All.Contains(group)) vm.Groups.Rename(group, name);
    }

    private async Task CopyTabErrorAsync(SessionTabViewModel tab)
    {
        if (DataContext is MainViewModel vm)
            await ErrorClipboard.CopyAsync(this, vm, tab.LastErrorMessage);
    }

    /// <summary>Double-clicking a tab header renames the tab.</summary>
    private void TabHeader_DoubleTapped(object? sender, TappedEventArgs e)
    {
        if (sender is Control { DataContext: SessionTabViewModel tab })
            RunAction(() => RenameTabAsync(tab), "Rename Tab");
    }

    /// <summary>Prompts for a tab name; clearing it (empty) goes back to the automatic title. Cancel leaves it unchanged.</summary>
    private async Task RenameTabAsync(SessionTabViewModel tab)
    {
        var name = await new InputDialog("Rename Tab (leave empty for automatic)", tab.CustomTitle ?? tab.Title)
            .ShowDialog<string?>(this);
        if (name is null) return;
        tab.CustomTitle = string.IsNullOrWhiteSpace(name) ? null : name.Trim();
    }

    // Flips the saved value, then updates the action's IsChecked so both in-window and macOS menus stay in sync.
    private void ToggleCopyOnSelect()
    {
        App.SetTerminalCopyOnSelect(!App.Settings.TerminalCopyOnSelect);
        _actions?.SetCopyOnSelect(App.Settings.TerminalCopyOnSelect);
    }

    // Flips the saved value and tells the view model, which reads it as sessions end (issue #351).
    private void ToggleKeepEndedTabs()
    {
        App.SetKeepEndedTabsOpen(!App.Settings.KeepEndedTabsOpen);
        if (DataContext is MainViewModel vm) vm.KeepEndedTabsOpen = App.Settings.KeepEndedTabsOpen;
        _actions?.SetKeepEndedTabs(App.Settings.KeepEndedTabsOpen);
    }

    // Flips the saved value, which OnClosing reads (issue #701).
    private void ToggleAskBeforeQuitting()
    {
        App.SetAskBeforeQuitting(!App.Settings.AskBeforeQuitting);
        _actions?.SetAskBeforeQuitting(App.Settings.AskBeforeQuitting);
    }

    // Flips the saved value, which polyterm-mcp reads from the settings file (issue #195).
    private void ToggleStartForAgents()
    {
        App.SetStartForAgents(!App.Settings.StartForAgents);
        _actions?.SetStartForAgents(App.Settings.StartForAgents);
    }

    /// <summary>Null when the window is used without the app's services, as some tests do.</summary>
    private static UpdateChecker? Updates => App.Services?.GetService<UpdateChecker>();

    // An update the check at start-up found. That window doesn't block this one.
    private UpdateWindow? _foundUpdate;
    // What the status bar's notice is about (issue #843), with what found it.
    private (UpdateChecker Updates, LatestRelease Release)? _updateNotice;
    // The last version the user was told about in this run, by a check or by asking. They aren't told about it again.
    private ReleaseVersion? _mentionedUpdate;

    /// <summary>Help → Check for Updates (issue #687).</summary>
    private async Task CheckForUpdatesAsync()
    {
        if (Updates is not { } updates) return;
        if (_foundUpdate is { } open)
        {
            open.Activate();
            return;
        }
        await ShowUpdateWindowAsync(MakeUpdateWindow(updates));
    }

    /// <summary>Shows a window the user asked for. What it offers then needs no notice.</summary>
    internal async Task ShowUpdateWindowAsync(UpdateWindow window)
    {
        await window.ShowDialog(this);
        if (window.Offered is not { } release) return;
        _mentionedUpdate = release.Version;
        if (_updateNotice is { } notice && !notice.Release.Version.IsNewerThan(release.Version)) HideUpdateNotice();
    }

    /// <summary>Says in the status bar that there's a newer version, without getting in the way of a session (issue #843).</summary>
    private void ShowUpdateNotice(UpdateChecker updates, LatestRelease release)
    {
        if (release.Version == _mentionedUpdate) return;
        _mentionedUpdate = release.Version;
        _updateNotice = (updates, release);
        UpdateNotice.Content = $"PolyTerm {release.Version} is available";
        UpdateNotice.IsVisible = true;
    }

    private void HideUpdateNotice()
    {
        _updateNotice = null;
        UpdateNotice.IsVisible = false;
    }

    private void UpdateNotice_Click(object? sender, RoutedEventArgs e) => RunAction(OpenUpdateNoticeAsync, "Show Update");

    private async Task OpenUpdateNoticeAsync()
    {
        if (_updateNotice is not { } notice) return;
        if (_foundUpdate is { } open)
        {
            // It's about an older version, and may be downloading it. The notice stays for afterwards.
            open.Activate();
            return;
        }
        HideUpdateNotice();
        await ShowUpdateWindowAsync(MakeUpdateWindow(notice.Updates, notice.Release));
        // The click took the focus from the session, and the notice that had it is gone.
        Dispatcher.UIThread.Post(() => FocusActiveSurface(this), DispatcherPriority.Input);
    }

    private UpdateWindow MakeUpdateWindow(UpdateChecker updates, LatestRelease? found = null) =>
        new(updates, found, App.Services?.GetService<Updater>())
        {
            OpenSessions = OpenSessions,
            Quit = QuitForUpdate,
        };

    private void ToggleAutomaticUpdateChecks()
    {
        if (Updates is not { } updates) return;
        updates.ChecksAutomatically = !updates.ChecksAutomatically;
        ShowAutomaticUpdateChecks();
    }

    private void ShowAutomaticUpdateChecks() =>
        _actions?.SetAutomaticUpdateChecks(Updates is { AutomaticChecksPossible: true } updates ? updates.ChecksAutomatically : null);

    /// <summary>Asks the first-launch question if it hasn't been answered, then checks at start-up (issue #687) and while PolyTerm is open (issue #843).</summary>
    /// <param name="failure">Why the update PolyTerm closed for wasn't installed, to say so first (issue #691). Null otherwise.</param>
    internal void StartUpdateChecks(UpdateChecker updates, string? failure, CancellationToken cancel) =>
        RunAction(async () =>
        {
            await CheckForUpdatesAtStartUpAsync(updates, cancel, failure: failure);
            await KeepCheckingForUpdatesAsync(updates, cancel);
        }, "Checking for updates");

    /// <param name="wait">See <see cref="UpdateChecker.KeepCheckingAsync"/>.</param>
    internal Task KeepCheckingForUpdatesAsync(
        UpdateChecker updates, CancellationToken cancel, Func<TimeSpan, CancellationToken, Task>? wait = null) =>
        updates.KeepCheckingAsync(release => ShowUpdateNotice(updates, release), cancel, wait);

    /// <param name="delay">Null for <see cref="UpdateChecker.StartUpDelay"/>.</param>
    internal async Task CheckForUpdatesAtStartUpAsync(
        UpdateChecker updates, CancellationToken cancel, TimeSpan? delay = null, string? failure = null)
    {
        if (failure is not null) await UpdateWindow.ForFailure(failure).ShowDialog(this);

        if (updates.ShouldAsk)
        {
            var question = new UpdateQuestionDialog();
            await question.ShowDialog(this);
            if (question.Answer is not { } answer) return;
            updates.ChecksAutomatically = answer;
            ShowAutomaticUpdateChecks();
        }

        await OfferToRemoveEveryoneCopyAsync(App.Settings, App.Settings.Save);

        if (await updates.CheckAtStartUpAsync(cancel, delay) is not { } release) return;

        // Not on top of a dialog the user is in the middle of.
        while (!cancel.IsCancellationRequested && OwnedWindows.FirstOrDefault(w => w.IsVisible) is { } busy)
        {
            var closed = new TaskCompletionSource();
            busy.Closed += (_, _) => closed.TrySetResult();
            await closed.Task.WaitAsync(cancel);
        }
        // They may have checked by hand in the meantime, and seen it.
        if (release.Version == _mentionedUpdate || cancel.IsCancellationRequested) return;

        // Not over a session, if they were that quick to open one.
        if (OpenSessions() > 0)
        {
            ShowUpdateNotice(updates, release);
            return;
        }

        _mentionedUpdate = release.Version;
        // It comes up by itself, so it mustn't take the keys from someone typing in a session.
        _foundUpdate = MakeUpdateWindow(updates, release);
        _foundUpdate.ShowActivated = false;
        _foundUpdate.Closed += (_, _) => _foundUpdate = null;
        _foundUpdate.Show(this);
    }

    /// <summary>The PolyTerm that's installed for everyone, beside this one. Null when there can't be one. Tests replace it.</summary>
    internal IEveryoneCopy? EveryoneCopy { get; set; } = App.Services?.GetService<IEveryoneCopy>();

    /// <summary>Offers, once, to remove the PolyTerm that's installed for everyone (issue #717). After that it's in the Help menu.</summary>
    internal async Task OfferToRemoveEveryoneCopyAsync(AppSettings settings, Action save)
    {
        if (EveryoneCopy is not { } copy || !await Task.Run(copy.IsInstalled)) return;
        _actions?.SetEveryoneCopy(true);
        if (settings.OfferedToRemoveEveryoneCopy) return;

        if (!await ShowRemoveEveryoneCopyAsync(copy)) return;
        settings.OfferedToRemoveEveryoneCopy = true;
        save();
    }

    /// <summary>Help → Remove the Copy for Everyone.</summary>
    private Task RemoveEveryoneCopyAsync() => EveryoneCopy is { } copy ? ShowRemoveEveryoneCopyAsync(copy) : Task.CompletedTask;

    /// <summary>False if PolyTerm quit with the dialog still open.</summary>
    private async Task<bool> ShowRemoveEveryoneCopyAsync(IEveryoneCopy copy)
    {
        var dialog = new RemoveEveryoneCopyDialog(copy);
        await dialog.ShowDialog(this);
        if (dialog.Removed) _actions?.SetEveryoneCopy(false);
        return dialog.Answered;
    }

    private async void VaultStatus_ActionRequested(object? sender, VaultAction action) => await RunVaultActionAsync(action);

    private async void KeyringStatus_ActionRequested(object? sender, VaultAction action) => await RunKeyringActionAsync(action);

    /// <summary>
    /// Runs one of the keyring item's actions (issue #489), then checks the keyring again. Never throws, since its
    /// caller is async void.
    /// </summary>
    internal async Task RunKeyringActionAsync(VaultAction action)
    {
        var vm = DataContext as MainViewModel;
        var monitor = vm?.Keyring;
        try
        {
            if (action == VaultAction.KeyringUnlock && monitor?.Keyring is { } keyring)
            {
                // The keyring shows its own prompt; nothing to say if it was cancelled, the item still shows Locked.
                if (await keyring.UnlockAsync().ConfigureAwait(true)) vm?.ShowStatusNotice("Keyring unlocked");
            }
            else if (action == VaultAction.KeyringHelp && monitor?.State is { } state)
            {
                var checkAgain = await new ConfirmDialog("Linux Keyring", KeyringStatusDescriber.Help(state),
                    "Check Again", destructive: false).ShowDialog<bool>(this).ConfigureAwait(true);
                if (!checkAgain) return;
            }

            if (monitor is not null) await monitor.RefreshAsync().ConfigureAwait(true);
        }
        catch (Exception ex)
        {
            App.Services.GetService<ILogger<MainWindow>>()?.LogWarning(ex, "Keyring action {Action} failed.", action.Id);
            vm?.ShowStatusNotice($"{action.Label.TrimEnd('…')} failed: {ex.Message}");
        }
    }

    /// <summary>
    /// Runs one of the vault item's actions (issue #487), then has the item read the vault again: some vaults are
    /// only known by checking. Never throws, since its callers are async void.
    /// </summary>
    /// <param name="action">The action.</param>
    /// <param name="owner">The window its dialog opens over: this one unless given, such as the credential picker (issue #491).</param>
    /// <returns>Whether the action went ahead: false if its dialog was cancelled, it failed, or it didn't apply.</returns>
    internal async Task<bool> RunVaultActionAsync(VaultAction action, Window? owner = null)
    {
        var vm = DataContext as MainViewModel;
        var monitor = vm?.Vault;
        owner ??= this;
        try
        {
            var done = true;
            if (action == VaultAction.OpenVaultProvider)
                await new VaultSettingsWindow().ShowDialog(owner).ConfigureAwait(true);
            else if (action != VaultAction.Refresh) // for Refresh, the refresh below is the action
                done = monitor?.Active is { } vault
                    && await vault.RunAsync(action, owner, notice => vm?.ShowStatusNotice(notice)).ConfigureAwait(true);

            if (monitor is not null) await monitor.RefreshAsync(verify: action == VaultAction.Refresh).ConfigureAwait(true);
            return done;
        }
        catch (Exception ex)
        {
            App.Services.GetService<ILogger<MainWindow>>()?.LogWarning(ex, "Vault action {Action} failed.", action.Id);
            vm?.ShowStatusNotice($"{action.Label.TrimEnd('…')} failed: {ex.Message}");
            return false;
        }
    }

    /// <summary>
    /// Offers to fix a vault that a connect from the tree couldn't get its credential from (issue #490): the vault
    /// does that itself (<see cref="ActiveVault.FixAsync"/>), with its own dialog where PolyTerm can fix the problem
    /// and Retry where it can't. Never throws: a failure counts as cancelled, and the connect shows its own error.
    /// </summary>
    /// <returns>True to try the connect again.</returns>
    internal Task<bool> ConfirmOldFreeRdpAsync(LinuxFreeRdpVersionCheck check, string protocolId)
    {
        if (check.GetVersionRequiringWarning(protocolId) is not { } version)
            return Task.FromResult(true);

        return Dispatcher.UIThread.InvokeAsync(async () =>
        {
            // Re-check on the UI thread in case another connect dismissed it while waiting.
            if (check.GetVersionRequiringWarning(protocolId) is not { } current)
                return true;

            var result = await new OldFreeRdpWarningDialog(current, LinuxFreeRdpVersionCheck.MinimumRecommended)
                .ShowDialog<OldFreeRdpWarningResult?>(this);
            if (result is not { Connect: true })
                return false;

            if (result.DismissForGood)
                check.DismissForGood();
            return true;
        });
    }

    internal async Task<bool> FixVaultAsync(VaultUnavailableException problem)
    {
        var monitor = (DataContext as MainViewModel)?.Vault;
        if (monitor?.Active is not { } vault) return false;
        try
        {
            return await vault.FixAsync(problem, action => RunVaultActionAsync(action), async message =>
            {
                var retry = await new ConfirmDialog(vault.Definition.DisplayName, message, "Retry", destructive: false)
                    .ShowDialog<bool>(this).ConfigureAwait(true);
                if (retry) await monitor.RefreshAsync().ConfigureAwait(true);
                return retry;
            }).ConfigureAwait(true);
        }
        catch (Exception ex)
        {
            App.Services.GetService<ILogger<MainWindow>>()?.LogWarning(ex, "Offering to fix the vault ({Problem}) failed.", problem.Problem);
            return false;
        }
    }

    /// <summary>The menu bar's vault login: the vault's own, without going through the status bar item.</summary>
    private async Task VaultLogInAsync()
    {
        if ((DataContext as MainViewModel)?.Vault?.Active?.LogInAction is { } logIn)
            await RunVaultActionAsync(logIn).ConfigureAwait(true);
    }

    /// <summary>Brings View → Theme and the Dark, Light and System actions up to date with the theme in use.</summary>
    private void ShowThemeState()
    {
        _themeMenu?.Refresh();
        _actions?.SetAppearanceChoice(App.Themes.Current.HasBothVariants);
    }

    /// <summary>
    /// Sets the global default MCP approval policy — takes effect immediately for future tool calls
    /// (<c>ApprovalGateService</c> reads <see cref="App.Settings"/> live, no restart needed) — and
    /// persists it. Individual connections can still override this via their own "MCP policy" field.
    /// </summary>
    private static void SetAndSaveMcpPolicy(string policy)
    {
        App.Settings.McpApprovalPolicy = policy;
        App.Settings.Save();
    }

    /// <summary>Prompts for a new per-connection MCP calls-per-minute limit and persists it. Blank/non-numeric input leaves the setting unchanged; 0 or less disables the limit.</summary>
    private async Task PromptMcpRateLimitAsync()
    {
        var input = await new InputDialog(
            "MCP Rate Limit (calls/minute per connection, 0 = unlimited)",
            App.Settings.McpMaxCallsPerMinute.ToString(System.Globalization.CultureInfo.InvariantCulture)).ShowDialog<string?>(this);

        if (input is null) return;
        if (!int.TryParse(input, out var limit)) return;

        App.Settings.McpMaxCallsPerMinute = limit;
        App.Settings.Save();
    }

    private static IClassicDesktopStyleApplicationLifetime? DesktopLifetime =>
        Application.Current?.ApplicationLifetime as IClassicDesktopStyleApplicationLifetime;

    /// <summary>How many sessions quitting would end. Tests replace it.</summary>
    internal Func<int> OpenSessions { get; set; }

    /// <summary>Quits by closing the windows, so that <see cref="OnClosing"/> can ask first. Tests replace it.</summary>
    internal Action TryQuit { get; set; } = () => DesktopLifetime?.TryShutdown();

    /// <summary>Quits without asking: the update window has, and its installer is waiting for PolyTerm to go.</summary>
    internal void QuitForUpdate()
    {
        // Shutdown can't be cancelled, but it still raises Closing, which would put the question up.
        _mayClose = true;
        DesktopLifetime?.Shutdown();
    }

    /// <summary>The question about open sessions has been answered with yes, or doesn't apply.</summary>
    private bool _mayClose;
    private ConfirmDialog? _quitQuestion;
    private WindowState _stateBeforeMinimised;

    /// <summary>
    /// Asks before quitting ends open sessions (issue #701). Every way to quit comes through here: the window's close
    /// button, the Exit action, and Quit in the macOS app menu and Dock.
    /// </summary>
    protected override void OnClosing(WindowClosingEventArgs e)
    {
        base.OnClosing(e);
        if (e.Cancel || _mayClose || IsEndOfSession(e.CloseReason, e.IsProgrammatic, OperatingSystem.IsWindows())) return;

        if (_quitQuestion is { } open)
        {
            e.Cancel = true;
            open.Activate();
            return;
        }

        var sessions = App.Settings.AskBeforeQuitting ? OpenSessions() : 0;
        if (sessions == 0) return;

        e.Cancel = true;
        var closingWindow = e.CloseReason == WindowCloseReason.WindowClosing;
        // Posted, because the platform is still waiting to hear whether the window closes.
        Dispatcher.UIThread.Post(() => RunAction(() => AskBeforeQuittingAsync(sessions, closingWindow), "Quit"));
    }

    /// <summary>
    /// Whether the window closes because the user is logging out or the computer is shutting down, which PolyTerm
    /// mustn't hold up.
    /// </summary>
    /// <remarks>
    /// Avalonia says so itself, except on Windows for a log-out or an installer that needs PolyTerm closed: those
    /// arrive as an ordinary shutdown. There, only Windows asks for one that PolyTerm's own code didn't. On macOS that
    /// combination is Quit in the Dock menu.
    /// </remarks>
    internal static bool IsEndOfSession(WindowCloseReason reason, bool isProgrammatic, bool onWindows) =>
        reason == WindowCloseReason.OSShutdown
        || (onWindows && reason == WindowCloseReason.ApplicationShutdown && !isProgrammatic);

    private async Task AskBeforeQuittingAsync(int sessions, bool closingWindow)
    {
        if (_quitQuestion is not null || !IsVisible) return;

        // A minimised window can still be closed, from the taskbar or the Dock, and would hide the question.
        if (WindowState == WindowState.Minimized) WindowState = _stateBeforeMinimised;
        Activate();

        var message = sessions == 1
            ? "1 open session will be disconnected."
            : $"{sessions} open sessions will be disconnected.";
        _quitQuestion = new ConfirmDialog("Quit PolyTerm?", message, "Quit", destructive: false);
        bool quit;
        try
        {
            quit = await _quitQuestion.ShowDialog<bool>(this);
        }
        finally
        {
            _quitQuestion = null;
        }
        if (!quit) return;

        _mayClose = true;
        try
        {
            if (closingWindow) Close();
            else TryQuit();
        }
        finally
        {
            _mayClose = false; // Another window can still have refused.
        }
    }
}
