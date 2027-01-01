using Avalonia;
using Avalonia.Controls;
using Avalonia.Input;
using Avalonia.Interactivity;
using Avalonia.Platform.Storage;
using Avalonia.Threading;
using Avalonia.VisualTree;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using PolyTerm.App.Actions;
using PolyTerm.App.CommandPalette;
using PolyTerm.App.Macros;
using PolyTerm.App.Surfaces;
using PolyTerm.App.Surfaces.Terminal;
using PolyTerm.App.Themes;
using PolyTerm.App.Vault;
using PolyTerm.App.ViewModels;
using PolyTerm.Engine;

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
    private ThemeMenu? _themeMenu;

    /// <summary>What the window does about quitting.</summary>
    internal WindowQuitting Quitting { get; }

    /// <summary>What the window does about updates.</summary>
    internal WindowUpdates Updates { get; }

    /// <summary>What the window does about the vault and the keyring.</summary>
    internal WindowVault Vault { get; }

    /// <summary>The window's dialogs for connections, and the new local shell.</summary>
    internal WindowConnections Connections { get; }

    /// <summary>The window's toolbar and the SFTP panels', and customising them.</summary>
    internal WindowToolbars Toolbars { get; }

    /// <summary>Importing connections from other programs.</summary>
    internal WindowImports Imports { get; }

    /// <summary>Sending macros to the window's sessions.</summary>
    internal WindowMacros Macros { get; }

    public MainWindow()
    {
        InitializeComponent();
        Quitting = new WindowQuitting(this, RunAction);
        Updates = new WindowUpdates(this, UpdateNotice, () => _actions, RunAction, Quitting);
        Vault = new WindowVault(this);
        Connections = new WindowConnections(this, Vault);
        Imports = new WindowImports(this);
        Macros = new WindowMacros(this);
        if (App.Themes is { } themes)
        {
            EventHandler onThemeChanged = (_, _) => ShowThemeState();
            themes.Changed += onThemeChanged;
            Closed += (_, _) => themes.Changed -= onThemeChanged;
        }
        Toolbars = new WindowToolbars(this, Toolbar, () => _actions, RunAction);

        // Default width/min come from the XAML column definition, so they're declared in one place.
        var sidebar = MainContentGrid.ColumnDefinitions[0];
        _sidebarColumn = new CollapsibleColumn(sidebar, sidebar.Width.Value, sidebar.MinWidth);

        WebTabPages.AddTo(SessionTabs);
        MultiviewHost.AddTo(SessionTabs);
        WindowFocus.AddTo(this, SessionTabs);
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
                    RunAction(() => Connections.OpenNewConnectionAsync(parameter), "New Connection");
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
    /// <see cref="TopLevel.Screens"/> only resolves the correct monitor once the window has actually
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
            Quitting.OnMinimised(before: change.GetOldValue<WindowState>());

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

    private void CustomiseToolbar_Click(object? sender, RoutedEventArgs e) => Toolbars.CustomiseToolbar();

    private void ResetToolbar_Click(object? sender, RoutedEventArgs e) => App.Toolbars.Reset(ToolbarLayoutStore.Main);

    private void ToolbarMenu_Opening(object? sender, System.ComponentModel.CancelEventArgs e) =>
        ResetToolbarMenuItem.IsEnabled = WindowToolbars.IsToolbarSaved(ToolbarLayoutStore.Main);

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
            Updates.ShowAutomaticUpdateChecks();
            ShowMenuBar();
            ShowThemeState();
            Toolbars.ShowToolbar();
            Toolbars.ShowSftpToolbar();

            vm.ConnectionTree.EditRequested  += OnEditRequested;
            vm.ConnectionTree.RenameRequested += OnRenameRequested;
            // A connect can fail off the UI thread; InvokeAsync brings the dialog back onto it.
            if (App.Services?.GetService<LinuxFreeRdpVersionCheck>() is { } freeRdpCheck)
                vm.ConnectionTree.ConfirmBeforeConnect = protocolId => Connections.ConfirmOldFreeRdpAsync(freeRdpCheck, protocolId);
            vm.ConnectionTree.AskForLogin = request => Avalonia.Threading.Dispatcher.UIThread.InvokeAsync(
                () => new LoginDialog(request).ShowDialog<LoginPromptResult?>(this));
            vm.ConnectionTree.AskForKeyPassphrase = request => Avalonia.Threading.Dispatcher.UIThread.InvokeAsync(
                () => new KeyPassphraseDialog(request).ShowDialog<KeyPassphraseAnswer?>(this));
            vm.ConnectionTree.FixVault = problem => Avalonia.Threading.Dispatcher.UIThread.InvokeAsync(() => Vault.FixVaultAsync(problem));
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
        NewConnection        = () => RunAction(() => Connections.OpenNewConnectionAsync(null), "New Connection"),
        QuickConnect         = () => RunAction(Connections.ShowQuickConnectAsync, "Quick Connect"),
        NewLocalShell        = () => RunAction(Connections.OpenNewLocalShellAsync, "New Local Shell"),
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
        ManageMacros         = Macros.OpenMacrosWindow,
        NewFolder            = () => RunAction(Connections.NewFolderAsync, "New Folder"),
        ImportMRemoteNg      = () => RunAction(Imports.ImportMRemoteNgAsync, "Import mRemoteNG"),
        ImportMobaXterm      = () => RunAction(Imports.ImportMobaXtermAsync, "Import MobaXterm"),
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
        CustomiseToolbar     = Toolbars.CustomiseToolbar,
        CustomiseSftpToolbar = Toolbars.CustomiseSftpToolbar,
        ToggleCopyOnSelect   = ToggleCopyOnSelect,
        ToggleKeepEndedTabs  = ToggleKeepEndedTabs,
        ToggleAskBeforeQuitting = ToggleAskBeforeQuitting,
        ToggleStartForAgents = ToggleStartForAgents,
        VaultSettings        = () => RunAction(() => Vault.RunVaultActionAsync(VaultAction.OpenVaultProvider), "Vault Provider"),
        VaultLogIn           = () => RunAction(Vault.VaultLogInAsync, "Vault Login"),
        OpenLogFolder        = () => RunAction(OpenLogFolderAsync, "Open Log Folder"),
        CheckForUpdates      = () => RunAction(Updates.CheckForUpdatesAsync, "Check for Updates"),
        ToggleAutomaticUpdateChecks = Updates.ToggleAutomaticUpdateChecks,
        RemoveEveryoneCopy   = () => RunAction(Updates.RemoveEveryoneCopyAsync, "Remove the Copy for Everyone"),
        About                = () => RunAction(() => new AboutWindow().ShowDialog(this), "About PolyTerm"),
        Exit                 = () => Quitting.TryQuit(),
        ConnectSaved         = node => RunAction(() => node.ConnectCommand.ExecuteAsync(null), "Connect"),
        GetMacros            = MacroStore.Load,
        RunMacro             = macro => RunAction(() => Macros.RunMacroAsync(vm, macro), "Run Macro"),
    };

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
    /// Warns the user that recording captures everything on screen verbatim, then prompts for a save path
    /// and starts recording the active tab (asciicast v2 or raw log, by extension).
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

    private async void QuickConnectInput_KeyDown(object? sender, KeyEventArgs e) => await Connections.QuickConnectFromBoxAsync(sender, e);

    private void TreeNewFolder_Click(object? sender, RoutedEventArgs e) => RunAction(Connections.NewFolderAsync, "New Folder");

    /// <summary>Opens the New Connection dialog from the connection tree context menu (defaulting to SSH).</summary>
    private void NewConnection_Click(object? sender, RoutedEventArgs e) =>
        RunAction(() => Connections.OpenNewConnectionAsync((sender as Control)?.Tag as string), "New Connection");

    private async void OnEditRequested(object? sender, ConnectionProfile profile) => await Connections.EditAsync(profile);

    private async void OnRenameRequested(object? sender, ConnectionProfile profile) => await Connections.RenameAsync(profile);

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

    // Flips the saved value, which WindowQuitting.OnClosing reads (issue #701).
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

    private void UpdateNotice_Click(object? sender, RoutedEventArgs e) => RunAction(Updates.OpenUpdateNoticeAsync, "Show Update");

    private async void VaultStatus_ActionRequested(object? sender, VaultAction action) => await Vault.RunVaultActionAsync(action);

    private async void KeyringStatus_ActionRequested(object? sender, VaultAction action) => await Vault.RunKeyringActionAsync(action);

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

    /// <summary>Every way to quit comes through here, so <see cref="WindowQuitting.OnClosing"/> can ask first.</summary>
    protected override void OnClosing(WindowClosingEventArgs e)
    {
        base.OnClosing(e);
        Quitting.OnClosing(e);
    }
}
