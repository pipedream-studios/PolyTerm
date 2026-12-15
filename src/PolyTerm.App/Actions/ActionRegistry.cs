using System.ComponentModel;
using PolyTerm.App.CommandPalette;
using PolyTerm.App.ViewModels;

namespace PolyTerm.App.Actions;

/// <summary>
/// Every UI action, by stable ID (issue #449). The main toolbar, the menu bar (issue #529) and the command
/// palette all read from here. The registry follows the main view model and its active tab, and updates each
/// action's state when they change.
/// </summary>
public sealed class ActionRegistry
{
    private const string RecordingActiveColor = "PolyTerm.Recording.Active";
    private const string SftpDefaultToolTip = "Toggle SFTP Panel";

    private readonly MainViewModel _viewModel;
    private readonly Dictionary<string, UiAction> _byId;
    private readonly UiAction _sftp, _recordStart, _recordPause, _recordResume, _recordStop, _recordToggle,
        _broadcast, _tree, _ctrlAltDelete, _themeDark, _themeLight, _themeSystem,
        _sftpCustomiseToolbar, _copyOnSelect, _keepEndedTabs, _bitwardenLogin;
    private readonly UiAction _sftpUp, _sftpRefresh, _sftpNewFolder, _sftpEdit, _sftpRename, _sftpPermissions,
        _sftpDelete, _sftpDownload, _sftpUpload;
    private SessionTabViewModel? _tab;

    // The active tab's SFTP browser, and what is watched on it so the SFTP actions follow its state.
    private SftpBrowserViewModel? _browser;
    private readonly List<System.Windows.Input.ICommand> _browserCommands = [];

    /// <summary>
    /// The browser the SFTP actions apply to: the active tab's, while its panel is open. A tab keeps its browser
    /// after the panel is closed, but then there is nothing on screen to act on.
    /// </summary>
    private SftpBrowserViewModel? Browser => _tab is { SftpPanelOpen: true } ? _browser : null;

    /// <summary>All actions, in the order the command palette lists them.</summary>
    public IReadOnlyList<UiAction> Actions { get; }

    public ActionRegistry(MainViewModel viewModel, ActionHandlers handlers)
    {
        _viewModel = viewModel;

        _sftp = new("action.sftp.toggle", "SFTP", SftpDefaultToolTip, "📁", handlers.ToggleSftp)
        {
            MenuHeader = "Toggle _SFTP Panel", PaletteTitle = "Toggle SFTP Panel", Category = "Session",
            ShowToolTipWhenDisabled = true,
        };
        _recordStart = new("action.recording.start", "Record", "Start Recording…", "⏺", handlers.StartRecording)
        {
            MenuHeader = "Start _Recording…", PaletteTitle = "Start Recording…", Category = "Session",
            ColorKey = RecordingActiveColor,
        };
        _recordStop = new("action.recording.stop", "Stop", "Stop Recording", "⏹", handlers.StopRecording)
        {
            MenuHeader = "Stop _Recording", PaletteTitle = "Stop Recording", Category = "Session",
        };
        // The palette has one entry for pausing and resuming; it sits on this action.
        _recordPause = new("action.recording.pause", "Pause", "Pause Recording", "⏸", handlers.ToggleRecordingPause)
        {
            MenuHeader = "_Pause Recording", PaletteTitle = "Pause/Resume Recording", Category = "Session",
        };
        _recordResume = new("action.recording.resume", "Resume", "Resume Recording", "⏵", handlers.ToggleRecordingPause)
        {
            MenuHeader = "_Resume Recording", ColorKey = RecordingActiveColor,
        };
        // One button for the start of a recording and its pauses. It looks like whichever of Record, Pause and
        // Resume applies, and runs that one. Stopping stays a separate action. The built-in layout already has
        // Record, Pause and Resume take each other's place, so Customise toolbar doesn't offer this as a second Record.
        _recordToggle = new("action.recording.toggle", "Record", "Start Recording…", "⏺",
            () => RecordingStep().Execute())
        {
            OfferedOnToolbar = false,
        };
        _broadcast = new("action.broadcast.toggle", "Broadcast", "Toggle Broadcast Mode", "📢", handlers.ToggleBroadcast)
        {
            PaletteTitle = "Toggle Broadcast Mode", Category = "Session",
        };
        _tree = new("action.tree.toggle", "Tree", "Toggle Connection Tree", "🌳", handlers.ToggleConnectionTree)
        {
            MenuHeader = "_Connection Tree", PaletteTitle = "Toggle Connection Tree", Category = "View",
        };
        _ctrlAltDelete = new("action.session.ctrlAltDelete", "Ctrl+Alt+Del", "Send Ctrl+Alt+Delete", "⌨",
            handlers.SendCtrlAltDelete)
        {
            MenuHeader = "Send Ctrl+Alt+Delete", PaletteTitle = "Send Ctrl+Alt+Delete", Category = "Session",
            PaletteOnlyWhenEnabled = true,
        };
        _sftpCustomiseToolbar = new("action.sftp.customiseToolbar", "SFTP Toolbar",
            "Change the toolbar of this tab's SFTP panel.", "🛠️", handlers.CustomiseSftpToolbar)
        {
            MenuHeader = "Customise SFTP Toolbar…", ShowToolTipInMenu = true, OfferedOnToolbar = false,
        };
        _copyOnSelect = new("action.terminal.copyOnSelect", "Copy on Select",
            "Copy terminal text to the clipboard as soon as you finish selecting it with the mouse.", "📋",
            handlers.ToggleCopyOnSelect)
        {
            MenuHeader = "C_opy on Select", ShowToolTipInMenu = true, OfferedOnToolbar = false,
        };
        _keepEndedTabs = new("action.session.keepEndedTabs", "Keep Ended Sessions",
            "When a terminal session ends by itself, keep its tab open with its output, the reason it ended, and Reconnect and Close buttons.",
            "🔌", handlers.ToggleKeepEndedTabs)
        {
            MenuHeader = "_Keep Ended Sessions Open", ShowToolTipInMenu = true, OfferedOnToolbar = false,
        };
        _bitwardenLogin = new("action.vault.bitwardenLogin", "Bitwarden", "Bitwarden Login…", "🔑",
            handlers.BitwardenLogin)
        {
            MenuHeader = "_Bitwarden Login…", IsVisible = false, OfferedOnToolbar = false,
        };
        // These pick between a theme's two variants, so a theme with one has no use for them.
        _themeDark = new("action.theme.dark", "Dark", "Theme: Dark", "🌙", handlers.ThemeDark)
        {
            PaletteTitle = "Theme: Dark", Category = "Theme", PaletteOnlyWhenEnabled = true, OfferedOnToolbar = false,
        };
        _themeLight = new("action.theme.light", "Light", "Theme: Light", "🔆", handlers.ThemeLight)
        {
            PaletteTitle = "Theme: Light", Category = "Theme", PaletteOnlyWhenEnabled = true, OfferedOnToolbar = false,
        };
        _themeSystem = new("action.theme.system", "System", "Theme: System", "🌗", handlers.ThemeSystem)
        {
            PaletteTitle = "Theme: System", Category = "Theme", PaletteOnlyWhenEnabled = true, OfferedOnToolbar = false,
        };

        // The SFTP browser's toolbar (issue #457). These act on the active tab's browser, so they only apply while
        // its panel is open, and the palette lists them only then. A button shows what the toolbar always did:
        // an icon for Up and Refresh, an icon and text for Download and Upload, and text for the rest. Edit,
        // Rename, Permissions and Delete are the toolbar counterparts of the row menu's, acting on the selected
        // entry: that menu has no keyboard-accessible way to open it at all (issue #25), so these are the only way
        // to reach them without a working right-click.
        _sftpUp = new("action.sftp.up", "Up", "Go to parent directory", "↑",
            () => { if (Browser is { ParentPath: not null } b) b.NavigateUpCommand.Execute(null); })
        {
            PaletteTitle = "SFTP: Go to Parent Directory", Category = "SFTP", PaletteOnlyWhenEnabled = true,
            Toolbar = ToolbarLayoutStore.Sftp, Compact = CompactButton.IconOnly,
        };
        _sftpRefresh = new("action.sftp.refresh", "Refresh", "Refresh", "⟳",
            () => { if (Browser is { IsBusy: false } b) b.RefreshCommand.Execute(null); })
        {
            PaletteTitle = "SFTP: Refresh", Category = "SFTP", PaletteOnlyWhenEnabled = true,
            Toolbar = ToolbarLayoutStore.Sftp, Compact = CompactButton.IconOnly, AutomationId = "SftpRefreshButton",
        };
        _sftpNewFolder = new("action.sftp.newFolder", "+ Folder", "Create new folder", "📁",
            () => { if (Browser is { IsBusy: false } b) _ = b.MkDirAsync(); })
        {
            PaletteTitle = "SFTP: New Folder…", Category = "SFTP", PaletteOnlyWhenEnabled = true,
            Toolbar = ToolbarLayoutStore.Sftp, Compact = CompactButton.TextOnly,
        };
        _sftpEdit = new("action.sftp.edit", "Edit…", "Open the selected file in a local editor and re-upload on save", "✏️",
            () => Browser?.EditSelectedCommand.Execute(null))
        {
            PaletteTitle = "SFTP: Edit Selected File…", Category = "SFTP", PaletteOnlyWhenEnabled = true,
            Toolbar = ToolbarLayoutStore.Sftp, Compact = CompactButton.TextOnly,
        };
        _sftpRename = new("action.sftp.rename", "Rename…", "Rename the selected entry", "🏷️",
            () => Browser?.RenameSelectedCommand.Execute(null))
        {
            PaletteTitle = "SFTP: Rename Selected…", Category = "SFTP", PaletteOnlyWhenEnabled = true,
            Toolbar = ToolbarLayoutStore.Sftp, Compact = CompactButton.TextOnly,
        };
        _sftpPermissions = new("action.sftp.permissions", "Permissions…", "Change permissions (chmod) for the selected entry", "🔑",
            () => Browser?.ChmodSelectedCommand.Execute(null))
        {
            PaletteTitle = "SFTP: Permissions of Selected…", Category = "SFTP", PaletteOnlyWhenEnabled = true,
            Toolbar = ToolbarLayoutStore.Sftp, Compact = CompactButton.TextOnly, AutomationId = "SftpChmodSelectedButton",
        };
        _sftpDelete = new("action.sftp.delete", "Delete", "Delete the selected entry", "🗑️",
            () => Browser?.DeleteSelectedCommand.Execute(null))
        {
            PaletteTitle = "SFTP: Delete Selected…", Category = "SFTP", PaletteOnlyWhenEnabled = true,
            Toolbar = ToolbarLayoutStore.Sftp, Compact = CompactButton.TextOnly,
        };
        _sftpDownload = new("action.sftp.download", "Download", "Download selected file", "↓",
            () => Browser?.DownloadCommand.Execute(null))
        {
            PaletteTitle = "SFTP: Download Selected File…", Category = "SFTP", PaletteOnlyWhenEnabled = true,
            Toolbar = ToolbarLayoutStore.Sftp,
        };
        _sftpUpload = new("action.sftp.upload", "Upload", "Upload files to current directory", "↑",
            () => Browser?.UploadCommand.Execute(null))
        {
            PaletteTitle = "SFTP: Upload Files…", Category = "SFTP", PaletteOnlyWhenEnabled = true,
            Toolbar = ToolbarLayoutStore.Sftp,
        };

        Actions =
        [
            new("action.connection.new", "New", "New SSH Connection…", "➕", handlers.NewConnection)
            {
                PaletteTitle = "New Connection…", Category = "Session", AutomationId = "NewConnectionButton",
            },
            new("action.connection.quick", "Quick", "Quick Connect (Ctrl+Shift+K)", "⚡", handlers.QuickConnect)
            {
                MenuHeader = "_Quick Connect…", PaletteTitle = "Quick Connect…", Category = "Session",
                Shortcut = "Ctrl+Shift+K", AutomationId = "QuickConnectButton",
            },
            new("action.shell.new", "Shell", "New Local Shell", "🐚", handlers.NewLocalShell)
            {
                MenuHeader = "_New Local Shell", PaletteTitle = "New Local Shell", Category = "Session",
                AutomationId = "NewLocalShellButton",
            },
            _sftp,
            _recordStart,
            _recordStop,
            _recordPause,
            _recordResume,
            _recordToggle,
            new("action.macros.manage", "Macros", "Manage Macros", "📜", handlers.ManageMacros)
            {
                MenuHeader = "_Manage Macros…", PaletteTitle = "Manage Macros…", Category = "Session",
            },
            new("action.folder.new", "Folder", "New Folder…", "🗂", handlers.NewFolder)
            {
                PaletteTitle = "New Folder…", Category = "Connections",
            },
            new("action.import.mremoteng", "mRemoteNG", "Import mRemoteNG…", "📥", handlers.ImportMRemoteNg)
            {
                MenuHeader = "_mRemoteNG (confCons.xml)…", PaletteTitle = "Import mRemoteNG…", Category = "Import",
            },
            new("action.import.mobaxterm", "MobaXterm", "Import MobaXterm…", "📥", handlers.ImportMobaXterm)
            {
                MenuHeader = "Moba_Xterm (.mxtsessions)…", PaletteTitle = "Import MobaXterm…", Category = "Import",
            },
            _themeDark,
            _themeLight,
            _themeSystem,
            new("action.mcp.policyPrompt", "MCP Prompt", "MCP Approval Policy: Prompt", "❓", handlers.McpPolicyPrompt)
            {
                MenuHeader = "_Prompt (default)", PaletteTitle = "MCP Approval Policy: Prompt", Category = "MCP",
                OfferedOnToolbar = false,
            },
            new("action.mcp.policyAllow", "MCP Allow", "MCP Approval Policy: Allow", "✅", handlers.McpPolicyAllow)
            {
                MenuHeader = "_Allow", PaletteTitle = "MCP Approval Policy: Allow", Category = "MCP",
                OfferedOnToolbar = false,
            },
            new("action.mcp.policyDeny", "MCP Deny", "MCP Approval Policy: Deny", "⛔", handlers.McpPolicyDeny)
            {
                MenuHeader = "_Deny", PaletteTitle = "MCP Approval Policy: Deny", Category = "MCP",
                OfferedOnToolbar = false,
            },
            new("action.mcp.rateLimit", "Rate Limit", "MCP Rate Limit…", "⏱", handlers.McpRateLimit)
            {
                MenuHeader = "_Rate Limit…", PaletteTitle = "MCP Rate Limit…", Category = "MCP",
                OfferedOnToolbar = false,
            },
            _tree,
            _broadcast,
            new("action.tab.close", "Close Tab", "Close Active Tab", "✖", handlers.CloseActiveTab)
            {
                PaletteTitle = "Close Active Tab", Category = "Session", OfferedOnToolbar = false, // every tab has its own close button
            },
            _ctrlAltDelete,
            new("action.session.detached", "Detached",
                "Sessions kept running in the background when their tab was closed - reopen one here.", "📌",
                handlers.DetachedSessions)
            {
                MenuHeader = "_Detached Sessions…", ShowToolTipInMenu = true, OfferedOnToolbar = false,
            },
            new("action.palette.open", "Palette", "Command Palette (Ctrl+Shift+P)", "🔍", handlers.CommandPalette)
            {
                MenuHeader = "_Command Palette…", Shortcut = "Ctrl+Shift+P", OfferedOnToolbar = false,
            },
            new("action.terminal.appearance", "Appearance", "Terminal Appearance…", "🎨", handlers.TerminalAppearance)
            {
                MenuHeader = "Terminal _Appearance…", OfferedOnToolbar = false,
            },
            new("action.toolbar.customise", "Toolbar",
                "Drag buttons onto the toolbar, along it and off it, and choose how they look.", "🛠️",
                handlers.CustomiseToolbar)
            {
                MenuHeader = "Customise Tool_bar…", ShowToolTipInMenu = true, OfferedOnToolbar = false,
            },
            _sftpCustomiseToolbar,
            _copyOnSelect,
            _keepEndedTabs,
            new("action.vault.settings", "Vault", "Vault Provider…", "🔐", handlers.VaultSettings)
            {
                MenuHeader = "_Vault Provider…", OfferedOnToolbar = false,
            },
            _bitwardenLogin,
            new("action.help.logFolder", "Logs", "Show PolyTerm's log files and crash reports.", "📂",
                handlers.OpenLogFolder)
            {
                MenuHeader = "Open _Log Folder", ShowToolTipInMenu = true, OfferedOnToolbar = false,
            },
            new("action.help.about", "About", "About PolyTerm", "ℹ️", handlers.About)
            {
                MenuHeader = "_About PolyTerm", OfferedOnToolbar = false,
            },
            _sftpUp, _sftpRefresh, _sftpNewFolder, _sftpEdit, _sftpRename, _sftpPermissions, _sftpDelete, _sftpDownload,
            _sftpUpload,
            new("action.app.exit", "Exit", "Exit", "🚪", handlers.Exit)
            {
                MenuHeader = "E_xit",
            },
        ];
        _byId = Actions.ToDictionary(a => a.Id, StringComparer.Ordinal);

        _viewModel.PropertyChanged += OnViewModelPropertyChanged;
        WatchActiveTab();
        UpdateState();
    }

    /// <summary>The action with this ID. Throws if there is none.</summary>
    public UiAction this[string id] => _byId[id];

    /// <summary>The action with this ID, or null if there is none (an ID from a newer build, say).</summary>
    public UiAction? Find(string id) => _byId.GetValueOrDefault(id);

    /// <summary>
    /// The command palette's view of the registry: an entry for each action that has a
    /// <see cref="UiAction.PaletteTitle"/>. State only hides entries marked
    /// <see cref="UiAction.PaletteOnlyWhenEnabled"/>.
    /// </summary>
    public IEnumerable<PaletteCommand> PaletteCommands() => Actions
        .Where(a => a.PaletteTitle is not null && (a.IsEnabled || !a.PaletteOnlyWhenEnabled))
        .Select(a => new PaletteCommand(a.PaletteTitle!, a.Category, a.Shortcut, a.Execute));

    /// <summary>
    /// Sets whether the Dark, Light and System actions apply: they don't while the theme in use has only one
    /// variant (issue #452). They apply until this says otherwise.
    /// </summary>
    public void SetAppearanceChoice(bool available) =>
        _themeDark.IsEnabled = _themeLight.IsEnabled = _themeSystem.IsEnabled = available;

    /// <summary>Updates the checked state of the Copy on Select action to match the saved setting.</summary>
    public void SetCopyOnSelect(bool enabled) => _copyOnSelect.IsChecked = enabled;

    /// <summary>Updates the checked state of the Keep Ended Sessions Open action to match the saved setting (issue #351).</summary>
    public void SetKeepEndedTabs(bool enabled) => _keepEndedTabs.IsChecked = enabled;

    /// <summary>Shows or hides the Bitwarden Login action (visible only when Bitwarden is the active provider).</summary>
    public void SetBitwardenLoginAvailable(bool available) => _bitwardenLogin.IsVisible = available;

    /// <summary>Stops following the view model. The actions keep their last state.</summary>
    public void Detach()
    {
        _viewModel.PropertyChanged -= OnViewModelPropertyChanged;
        if (_tab is not null) _tab.PropertyChanged -= OnTabPropertyChanged;
        _tab = null;
        WatchBrowser(null);
    }

    private void OnViewModelPropertyChanged(object? sender, PropertyChangedEventArgs e)
    {
        if (e.PropertyName == nameof(MainViewModel.ActiveTab))
            WatchActiveTab();
        else if (e.PropertyName is not (nameof(MainViewModel.BroadcastEnabled)
                 or nameof(MainViewModel.ConnectionTreeVisible)))
            return;
        UpdateState();
    }

    private void OnTabPropertyChanged(object? sender, PropertyChangedEventArgs e)
    {
        // A tab also raises changes such as its title, often and for nothing here.
        if (e.PropertyName == nameof(SessionTabViewModel.SftpBrowser)) WatchBrowser(_tab?.SftpBrowser);
        if (e.PropertyName is nameof(SessionTabViewModel.IsEnded)
            or nameof(SessionTabViewModel.IsRecording)
            or nameof(SessionTabViewModel.SftpBrowser)
            or nameof(SessionTabViewModel.SftpPanelOpen)
            or nameof(SessionTabViewModel.IsRecordingPaused)
            or nameof(SessionTabViewModel.IsRecordingActive)
            or nameof(SessionTabViewModel.CanOpenSftp)
            or nameof(SessionTabViewModel.SftpUnavailableReason)
            or nameof(SessionTabViewModel.SftpToolTip))
            UpdateState();
    }

    private void WatchActiveTab()
    {
        if (_tab is not null) _tab.PropertyChanged -= OnTabPropertyChanged;
        _tab = _viewModel.ActiveTab;
        if (_tab is not null) _tab.PropertyChanged += OnTabPropertyChanged;
        WatchBrowser(_tab?.SftpBrowser);
    }

    /// <summary>Follows this SFTP browser, the active tab's (or none), instead of the one before.</summary>
    private void WatchBrowser(SftpBrowserViewModel? browser)
    {
        if (browser == _browser) return;
        if (_browser is not null) _browser.PropertyChanged -= OnBrowserChanged;
        foreach (var command in _browserCommands) command.CanExecuteChanged -= OnBrowserChanged;
        _browserCommands.Clear();

        _browser = browser;
        if (browser is null) return;
        browser.PropertyChanged += OnBrowserChanged;
        // What a command allows changes while it runs, which the browser's own properties don't say.
        _browserCommands.AddRange([browser.EditSelectedCommand, browser.RenameSelectedCommand,
            browser.ChmodSelectedCommand, browser.DeleteSelectedCommand, browser.DownloadCommand, browser.UploadCommand]);
        foreach (var command in _browserCommands) command.CanExecuteChanged += OnBrowserChanged;
    }

    private void OnBrowserChanged(object? sender, EventArgs e) => UpdateSftpState();

    /// <summary>The action the one-button recording toggle currently stands in for.</summary>
    private UiAction RecordingStep() => _tab switch
    {
        { IsRecordingActive: true } => _recordPause,
        { IsRecordingPaused: true } => _recordResume,
        _                           => _recordStart,
    };

    private void UpdateState()
    {
        _sftp.IsEnabled       = _tab?.CanOpenSftp == true;
        _sftp.ToolTip         = _tab?.SftpToolTip ?? SftpDefaultToolTip;
        _sftp.DisabledToolTip = _tab?.SftpUnavailableReason;
        // An action that toggles something shows when it's on (issue #483): SFTP for the active tab's panel.
        _sftp.IsChecked       = _tab?.SftpPanelOpen == true;

        _recordStart.IsEnabled  = _tab is { IsEnded: false };
        _recordStart.IsVisible  = _tab?.IsRecording != true;
        _recordPause.IsVisible  = _tab?.IsRecordingActive == true;
        _recordResume.IsVisible = _tab?.IsRecordingPaused == true;
        _recordStop.IsEnabled   = _tab?.IsRecording == true;
        _recordStop.IsVisible   = _tab?.IsRecording == true;

        var step = RecordingStep();
        _recordToggle.IsEnabled = _tab is { IsEnded: false };
        _recordToggle.Label     = step.Label;
        _recordToggle.ToolTip   = step.ToolTip;
        _recordToggle.Glyph     = step.Glyph;
        _recordToggle.IconId    = step.Id;
        _recordToggle.ColorKey  = step.ColorKey;

        _broadcast.IsChecked = _viewModel.BroadcastEnabled;
        _tree.IsChecked      = _viewModel.ConnectionTreeVisible;

        _ctrlAltDelete.IsEnabled        = _tab?.CanSendCtrlAltDelete == true;
        _sftpCustomiseToolbar.IsEnabled = _tab?.SftpPanelOpen == true;

        UpdateSftpState();
    }

    /// <summary>The SFTP actions apply while the active tab has a browser, as its buttons did.</summary>
    private void UpdateSftpState()
    {
        var b = Browser;
        _sftpUp.IsEnabled       = b?.ParentPath is not null;
        _sftpRefresh.IsEnabled   = b is { IsBusy: false };
        _sftpNewFolder.IsEnabled = b is { IsBusy: false };
        _sftpEdit.IsEnabled        = b?.EditSelectedCommand.CanExecute(null) == true;
        _sftpRename.IsEnabled      = b?.RenameSelectedCommand.CanExecute(null) == true;
        _sftpPermissions.IsEnabled = b?.ChmodSelectedCommand.CanExecute(null) == true;
        _sftpDelete.IsEnabled      = b?.DeleteSelectedCommand.CanExecute(null) == true;
        _sftpDownload.IsEnabled    = b?.DownloadCommand.CanExecute(null) == true;
        _sftpUpload.IsEnabled      = b?.UploadCommand.CanExecute(null) == true;
    }
}
