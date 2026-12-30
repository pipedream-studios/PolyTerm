using System.ComponentModel;
using PolyTerm.App.CommandPalette;
using PolyTerm.App.Macros;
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

    private sealed class BoundEntry(UiAction template, UiAction bound, string parameter, string? fallbackLabel)
    {
        public UiAction Template { get; } = template;
        public UiAction Bound { get; } = bound;
        public string Parameter { get; } = parameter;
        public string? LastKnownLabel { get; set; } = fallbackLabel;
    }

    private readonly MainViewModel _viewModel;
    private readonly ActionHandlers _handlers;
    private readonly Dictionary<string, UiAction> _byId;
    private readonly List<BoundEntry> _bound = [];
    private readonly UiAction _sftp, _recordStart, _recordPause, _recordResume, _recordStop, _recordToggle,
        _broadcast, _multiview, _tree, _ctrlAltDelete, _themeDark, _themeLight, _themeSystem,
        _sftpCustomiseToolbar, _copyOnSelect, _keepEndedTabs, _askBeforeQuitting, _startForAgents, _vaultLogIn, _automaticUpdateChecks, _removeEveryoneCopy,
        _moveTabLeft, _moveTabRight, _moveGroupLeft, _moveGroupRight;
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
        _handlers  = handlers;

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
        _multiview = new("action.multiview.toggle", "Multiview", "Show several terminals at once", "🔲", handlers.ToggleMultiview)
        {
            MenuHeader = "_Multiview", PaletteTitle = "Toggle Multiview", Category = "View",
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
        _askBeforeQuitting = new("action.app.askBeforeQuitting", "Ask Before Quitting",
            "Ask before PolyTerm quits while sessions are open, as quitting disconnects them all.", "✋",
            handlers.ToggleAskBeforeQuitting)
        {
            MenuHeader = "Ask _Before Quitting", ShowToolTipInMenu = true, OfferedOnToolbar = false,
        };
        _startForAgents = new("action.mcp.startApp", "Start for Agents",
            "When an AI agent uses one of PolyTerm's tools and PolyTerm isn't running, start it.", "🚀",
            handlers.ToggleStartForAgents)
        {
            MenuHeader = "_Start PolyTerm for Agents", ShowToolTipInMenu = true, OfferedOnToolbar = false,
        };
        // Hidden until SetAutomaticUpdateChecks says this PolyTerm can check by itself.
        _automaticUpdateChecks = new("action.help.automaticUpdateChecks", "Auto Updates",
            "Ask GitHub for the latest release when PolyTerm starts, at most once a day.", "🔄",
            handlers.ToggleAutomaticUpdateChecks)
        {
            MenuHeader = "Check for Updates Au_tomatically", ShowToolTipInMenu = true, IsVisible = false, OfferedOnToolbar = false,
        };
        // Hidden until SetEveryoneCopy says there's one to remove.
        _removeEveryoneCopy = new("action.help.removeEveryoneCopy", "Remove Copy",
            "Uninstall the other PolyTerm on this computer, which is installed for everyone.", "🗑️",
            handlers.RemoveEveryoneCopy)
        {
            MenuHeader = "_Remove the Copy for Everyone…", ShowToolTipInMenu = true, IsVisible = false, OfferedOnToolbar = false,
        };
        // Hidden until SetVaultLogIn names a vault. The ID names Bitwarden, the first vault with a log-in: IDs are a
        // public contract and aren't renamed.
        _vaultLogIn = new("action.vault.bitwardenLogin", "Vault", "Vault Login…", "🔑", handlers.VaultLogIn)
        {
            MenuHeader = "Vault _Login…", IsVisible = false, OfferedOnToolbar = false,
        };
        // The keyboard's way to do what dragging a tab, or a group's name, does (issue #727).
        _moveTabLeft = new("action.tab.moveLeft", "Tab Left", "Move Tab Left", "⬅️", handlers.MoveTabLeft)
        {
            MenuHeader = "Move Tab _Left", PaletteTitle = "Move Tab Left", Category = "Session",
            Shortcut = "Ctrl+Shift+PageUp", PaletteOnlyWhenEnabled = true, OfferedOnToolbar = false,
        };
        _moveTabRight = new("action.tab.moveRight", "Tab Right", "Move Tab Right", "➡️", handlers.MoveTabRight)
        {
            MenuHeader = "Move Tab Ri_ght", PaletteTitle = "Move Tab Right", Category = "Session",
            Shortcut = "Ctrl+Shift+PageDown", PaletteOnlyWhenEnabled = true, OfferedOnToolbar = false,
        };
        _moveGroupLeft = new("action.tabGroup.moveLeft", "Group Left", "Move Tab Group Left", "⏪", handlers.MoveGroupLeft)
        {
            PaletteTitle = "Move Tab Group Left", Category = "Session", PaletteOnlyWhenEnabled = true, OfferedOnToolbar = false,
        };
        _moveGroupRight = new("action.tabGroup.moveRight", "Group Right", "Move Tab Group Right", "⏩", handlers.MoveGroupRight)
        {
            PaletteTitle = "Move Tab Group Right", Category = "Session", PaletteOnlyWhenEnabled = true, OfferedOnToolbar = false,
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
            _startForAgents,
            _tree,
            _multiview,
            _broadcast,
            new("action.tab.close", "Close Tab", "Close Active Tab", "✖", handlers.CloseActiveTab)
            {
                PaletteTitle = "Close Active Tab", Category = "Session", OfferedOnToolbar = false, // every tab has its own close button
            },
            _moveTabLeft, _moveTabRight, _moveGroupLeft, _moveGroupRight,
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
            _askBeforeQuitting,
            new("action.vault.settings", "Vault", "Vault Provider…", "🔐", handlers.VaultSettings)
            {
                MenuHeader = "_Vault Provider…", OfferedOnToolbar = false,
            },
            _vaultLogIn,
            new("action.help.logFolder", "Logs", "Show PolyTerm's log files and crash reports.", "📂",
                handlers.OpenLogFolder)
            {
                MenuHeader = "Open _Log Folder", ShowToolTipInMenu = true, OfferedOnToolbar = false,
            },
            new("action.help.checkForUpdates", "Updates", "Check for Updates…", "⬇️", handlers.CheckForUpdates)
            {
                MenuHeader = "Check for _Updates…", PaletteTitle = "Check for Updates…", Category = "Help", OfferedOnToolbar = false,
            },
            _automaticUpdateChecks,
            _removeEveryoneCopy,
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
            new("action.connection.connect", "Connect…", "Connect to a saved connection", "🔌", () => { })
            {
                Category = "Connect",
                ParameterSpec = new ActionParameterSpec
                {
                    PickerTitle     = "Choose a connection",
                    EmptyMessage    = "No saved connections yet.",
                    MissingLabel    = "Missing connection",
                    MissingToolTip  = "This connection no longer exists.",
                    PaletteCategory = "Connect",
                    GetChoices      = () => SavedConnectionNodes().Select(n => ToConnectionChoice(n.Node, n.FolderPath)).ToList(),
                    Resolve         = param => FindSavedConnection(param) is { } match ? ToConnectionChoice(match.Node, match.FolderPath) : null,
                    Execute         = param =>
                    {
                        if (FindSavedConnection(param) is not { Node: { CanConnect: true } node }) return;
                        if (_handlers.ConnectSaved is { } connect) connect(node);
                        else node.ConnectCommand.Execute(null);
                    },
                },
            },
            new("action.macros.run", "Run Macro…", "Run a saved macro", "▶", () => { })
            {
                Category = "Macros",
                PaletteOnlyWhenEnabled = true,
                ParameterSpec = new ActionParameterSpec
                {
                    PickerTitle             = "Choose a macro",
                    EmptyMessage            = "No saved macros yet.",
                    MissingLabel            = "Missing macro",
                    MissingToolTip          = "This macro no longer exists.",
                    PaletteCategory         = "Macros",
                    PaletteTitlePrefix      = "Run Macro: ",
                    IsGloballyEnabled       = CanRunMacro,
                    GloballyDisabledToolTip = "Open a terminal session to run this macro.",
                    GetChoices              = () => LoadMacros().Select(ToMacroChoice).ToList(),
                    Resolve                 = param => FindMacro(param) is { } macro ? ToMacroChoice(macro) : null,
                    Execute                 = param =>
                    {
                        if (!CanRunMacro() || FindMacro(param) is not { } macro) return;
                        _handlers.RunMacro?.Invoke(macro);
                    },
                },
            },
        ];
        _byId = Actions.ToDictionary(a => a.Id, StringComparer.Ordinal);

        _viewModel.PropertyChanged += OnViewModelPropertyChanged;
        _viewModel.BroadcastTarget.PropertyChanged += OnBroadcastTargetChanged;
        _viewModel.Multiview.PropertyChanged += OnMultiviewChanged;
        _viewModel.ConnectionTree.PropertyChanged += OnConnectionTreePropertyChanged;
        _viewModel.Tabs.CollectionChanged += OnTabsChanged;
        MacroStore.Changed += OnMacrosChanged;
        WatchActiveTab();
        UpdateState();
    }

    /// <summary>The action with this ID. Throws if there is none.</summary>
    public UiAction this[string id] => _byId[id];

    /// <summary>The action with this ID, or null if there is none (an ID from a newer build, say).</summary>
    public UiAction? Find(string id) => _byId.GetValueOrDefault(id);

    /// <summary>
    /// Creates a live, bound <see cref="UiAction"/> for a parameterised action (issue #530), tracked by this registry
    /// so its label, icon and enabled state update as connections, macros and tabs change. Call <see cref="Unbind"/>
    /// when the toolbar holding it is disposed. Returns null if <paramref name="id"/> is unknown or not parameterised.
    /// </summary>
    public UiAction? Bind(string id, string parameter, string? fallbackLabel = null)
    {
        if (Find(id) is not { ParameterSpec: { } spec } template) return null;
        var bound = new UiAction(
            template.Id,
            !string.IsNullOrWhiteSpace(fallbackLabel) ? fallbackLabel : spec.MissingLabel,
            spec.MissingToolTip,
            template.Glyph,
            () => spec.Execute(parameter))
        {
            Parameter               = parameter,
            ShowToolTipWhenDisabled = true,
            AutomationId            = $"ToolbarButton.{template.Id}.{parameter}",
            Toolbar                 = template.Toolbar,
            Compact                 = template.Compact,
        };
        var entry = new BoundEntry(template, bound, parameter, fallbackLabel);
        _bound.Add(entry);
        UpdateBound(entry);
        return bound;
    }

    /// <summary>Stops tracking a bound action created by <see cref="Bind"/>.</summary>
    public void Unbind(UiAction bound)
    {
        for (var i = _bound.Count - 1; i >= 0; i--)
        {
            if (ReferenceEquals(_bound[i].Bound, bound))
            {
                _bound.RemoveAt(i);
                return;
            }
        }
    }

    /// <summary>Refreshes every bound parameterised action's label, icon, tooltip and enabled state.</summary>
    public void RefreshParameterised()
    {
        foreach (var entry in _bound) UpdateBound(entry);
    }

    /// <summary>
    /// The command palette's view of the registry: an entry for each plain action that has a
    /// <see cref="UiAction.PaletteTitle"/>, plus one entry per currently available choice of each parameterised action
    /// (issue #530). State only hides entries marked <see cref="UiAction.PaletteOnlyWhenEnabled"/>.
    /// </summary>
    public IEnumerable<PaletteCommand> PaletteCommands()
    {
        foreach (var a in Actions)
        {
            if (a.ParameterSpec is { } spec)
            {
                if (a.PaletteOnlyWhenEnabled && spec.IsGloballyEnabled?.Invoke() == false) continue;
                foreach (var choice in spec.GetChoices())
                {
                    if (!choice.IsEnabled) continue;
                    var title = string.IsNullOrEmpty(spec.PaletteTitlePrefix) ? choice.Label : spec.PaletteTitlePrefix + choice.Label;
                    var category = choice.Category ?? spec.PaletteCategory ?? a.Category;
                    var value = choice.Value;
                    yield return new PaletteCommand(title, category, null, () => spec.Execute(value));
                }
            }
            else if (a.PaletteTitle is not null && (a.IsEnabled || !a.PaletteOnlyWhenEnabled))
            {
                yield return new PaletteCommand(a.PaletteTitle, a.Category, a.Shortcut, a.Execute);
            }
        }
    }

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

    /// <summary>Updates the checked state of the Ask Before Quitting action to match the saved setting (issue #701).</summary>
    public void SetAskBeforeQuitting(bool enabled) => _askBeforeQuitting.IsChecked = enabled;

    /// <summary>Updates the checked state of the Start PolyTerm for Agents action to match the saved setting (issue #195).</summary>
    public void SetStartForAgents(bool enabled) => _startForAgents.IsChecked = enabled;

    /// <summary>
    /// Updates the checked state of the automatic update checks (issue #687), or hides the action: null when this
    /// PolyTerm can't check by itself, such as one from a package manager.
    /// </summary>
    public void SetAutomaticUpdateChecks(bool? enabled)
    {
        _automaticUpdateChecks.IsVisible = enabled is not null;
        _automaticUpdateChecks.IsChecked = enabled == true;
    }

    /// <summary>Shows the action that removes the PolyTerm installed for everyone, or hides it when there's none (issue #717).</summary>
    public void SetEveryoneCopy(bool installed) => _removeEveryoneCopy.IsVisible = installed;

    /// <summary>
    /// Shows the login action for the vault this run uses, named after it, or hides it: null when that vault has no
    /// log-in.
    /// </summary>
    public void SetVaultLogIn(string? vaultName)
    {
        if (vaultName is not null)
        {
            _vaultLogIn.Label      = vaultName;
            _vaultLogIn.ToolTip    = $"{vaultName} Login…";
            _vaultLogIn.MenuHeader = $"_{vaultName} Login…";
        }
        _vaultLogIn.IsVisible = vaultName is not null;
    }

    /// <summary>Stops following the view model. The actions keep their last state.</summary>
    public void Detach()
    {
        _viewModel.PropertyChanged -= OnViewModelPropertyChanged;
        _viewModel.BroadcastTarget.PropertyChanged -= OnBroadcastTargetChanged;
        _viewModel.Multiview.PropertyChanged -= OnMultiviewChanged;
        _viewModel.ConnectionTree.PropertyChanged -= OnConnectionTreePropertyChanged;
        _viewModel.Tabs.CollectionChanged -= OnTabsChanged;
        MacroStore.Changed -= OnMacrosChanged;
        if (_tab is not null) _tab.PropertyChanged -= OnTabPropertyChanged;
        _tab = null;
        _bound.Clear();
        WatchBrowser(null);
    }

    private void OnConnectionTreePropertyChanged(object? sender, PropertyChangedEventArgs e)
    {
        if (e.PropertyName == nameof(ConnectionTreeViewModel.RootNodes))
            RefreshParameterised();
    }

    private void OnMacrosChanged(object? sender, EventArgs e) => RefreshParameterised();

    private void OnTabsChanged(object? sender, EventArgs e) => UpdateMoveState();

    /// <summary>
    /// The moves apply while there is another tab to move past. At the end of the strip they stay enabled and do nothing,
    /// as a key pressed once too often shouldn't go to the terminal instead.
    /// </summary>
    private void UpdateMoveState()
    {
        var several = _viewModel.Tabs.Count > 1;
        _moveTabLeft.IsEnabled   = _moveTabRight.IsEnabled   = several && _tab is not null;
        _moveGroupLeft.IsEnabled = _moveGroupRight.IsEnabled = several && _tab?.Group is not null;
    }

    private IEnumerable<(ConnectionNodeViewModel Node, string? FolderPath)> SavedConnectionNodes() =>
        FlattenSavedNodes(_viewModel.ConnectionTree.RootNodes, folderPath: null);

    private static IEnumerable<(ConnectionNodeViewModel Node, string? FolderPath)> FlattenSavedNodes(
        IEnumerable<ConnectionNodeViewModel> nodes, string? folderPath)
    {
        foreach (var node in nodes)
        {
            if (node.IsFolder)
            {
                var nextPath = folderPath is null ? node.Name : $"{folderPath} / {node.Name}";
                foreach (var child in FlattenSavedNodes(node.Children, nextPath))
                    yield return child;
            }
            else if (!node.IsAdHoc)
            {
                yield return (node, folderPath);
            }
        }
    }

    private (ConnectionNodeViewModel Node, string? FolderPath)? FindSavedConnection(string parameter)
    {
        if (!Guid.TryParse(parameter, out var id)) return null;
        foreach (var entry in SavedConnectionNodes())
        {
            if (entry.Node.Profile.Id == id) return entry;
        }
        return null;
    }

    private static ActionParameterChoice ToConnectionChoice(ConnectionNodeViewModel node, string? folderPath) => new(
        Value: node.Profile.Id.ToString("D"),
        Label: node.Name,
        ToolTip: $"Connect to {node.Name}",
        IconId: node.IconId,
        Glyph: node.Icon,
        IsEnabled: node.CanConnect,
        DisabledToolTip: node.UnavailableReason,
        Detail: folderPath);

    private IReadOnlyList<MacroDefinition> LoadMacros() => _handlers.GetMacros?.Invoke() ?? [];

    private MacroDefinition? FindMacro(string parameter) =>
        Guid.TryParse(parameter, out var id)
            ? LoadMacros().FirstOrDefault(m => m.Id == id)
            : null;

    private static ActionParameterChoice ToMacroChoice(MacroDefinition macro) => new(
        Value: macro.Id.ToString("D"),
        Label: macro.Name,
        ToolTip: $"Run macro: {macro.Name}");

    /// <summary>While broadcast is on a macro goes to its target (issue #725), not to the active tab.</summary>
    private bool CanRunMacro() => _viewModel.BroadcastEnabled
        ? _viewModel.BroadcastTarget.Sessions().Count > 0
        : _tab is { IsEnded: false, Terminal: not null };

    private void OnMultiviewChanged(object? sender, PropertyChangedEventArgs e)
    {
        if (e.PropertyName is nameof(Multiview.IsOn) or nameof(Multiview.CanStart)) UpdateState();
    }

    private void OnBroadcastTargetChanged(object? sender, PropertyChangedEventArgs e)
    {
        if (e.PropertyName == nameof(BroadcastTarget.Count)) RefreshParameterised();
    }

    private static void UpdateBound(BoundEntry entry)
    {
        var spec = entry.Template.ParameterSpec!;
        var bound = entry.Bound;
        if (spec.Resolve(entry.Parameter) is not { } choice)
        {
            bound.IsEnabled       = false;
            bound.Label           = !string.IsNullOrWhiteSpace(entry.LastKnownLabel) ? entry.LastKnownLabel : spec.MissingLabel;
            bound.ToolTip         = spec.MissingToolTip;
            bound.DisabledToolTip = spec.MissingToolTip;
            bound.IconId          = entry.Template.IconId;
            bound.Glyph           = entry.Template.Glyph;
            return;
        }

        if (!string.IsNullOrWhiteSpace(choice.Label))
            entry.LastKnownLabel = choice.Label;

        var globallyEnabled = spec.IsGloballyEnabled?.Invoke() ?? true;
        var enabled = choice.IsEnabled && globallyEnabled;
        var toolTip = !choice.IsEnabled && choice.DisabledToolTip is not null
            ? choice.DisabledToolTip
            : !globallyEnabled && spec.GloballyDisabledToolTip is not null
                ? spec.GloballyDisabledToolTip
                : choice.ToolTip;

        bound.IsEnabled       = enabled;
        bound.Label           = choice.Label;
        bound.ToolTip         = toolTip;
        bound.DisabledToolTip = enabled ? null : toolTip;
        bound.IconId          = choice.IconId ?? entry.Template.IconId;
        bound.Glyph           = choice.Glyph ?? entry.Template.Glyph;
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
        if (e.PropertyName == nameof(SessionTabViewModel.Group)) UpdateMoveState();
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
        _multiview.IsChecked = _viewModel.Multiview.IsOn;
        _multiview.IsEnabled = _viewModel.Multiview.CanStart;

        _ctrlAltDelete.IsEnabled        = _tab?.CanSendCtrlAltDelete == true;
        _sftpCustomiseToolbar.IsEnabled = _tab?.SftpPanelOpen == true;

        UpdateMoveState();
        UpdateSftpState();
        RefreshParameterised();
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
