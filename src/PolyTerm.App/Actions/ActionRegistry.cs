using System.ComponentModel;
using PolyTerm.App.CommandPalette;
using PolyTerm.App.ViewModels;

namespace PolyTerm.App.Actions;

/// <summary>
/// Every UI action, by stable ID (issue #449). The main toolbar and the command palette both read from
/// here. The registry follows the main view model and its active tab, and updates each action's state when
/// they change.
/// </summary>
public sealed class ActionRegistry
{
    private const string RecordingActiveColor = "PolyTerm.Recording.Active";
    private const string SftpDefaultToolTip = "Toggle SFTP Panel";

    private readonly MainViewModel _viewModel;
    private readonly Dictionary<string, UiAction> _byId;
    private readonly UiAction _sftp, _recordStart, _recordPause, _recordResume, _recordStop, _recordToggle,
        _broadcast, _ctrlAltDelete, _themeDark, _themeLight, _themeSystem;
    private SessionTabViewModel? _tab;

    /// <summary>All actions, in the order the command palette lists them.</summary>
    public IReadOnlyList<UiAction> Actions { get; }

    public ActionRegistry(MainViewModel viewModel, ActionHandlers handlers)
    {
        _viewModel = viewModel;

        _sftp = new("action.sftp.toggle", "SFTP", SftpDefaultToolTip, "📁", handlers.ToggleSftp)
        {
            PaletteTitle = "Toggle SFTP Panel", Category = "Session", ShowToolTipWhenDisabled = true,
        };
        _recordStart = new("action.recording.start", "Record", "Start Recording…", "⏺", handlers.StartRecording)
        {
            PaletteTitle = "Start Recording…", Category = "Session", ColorKey = RecordingActiveColor,
        };
        _recordStop = new("action.recording.stop", "Stop", "Stop Recording", "⏹", handlers.StopRecording)
        {
            PaletteTitle = "Stop Recording", Category = "Session",
        };
        // The palette has one entry for pausing and resuming; it sits on this action.
        _recordPause = new("action.recording.pause", "Pause", "Pause Recording", "⏸", handlers.ToggleRecordingPause)
        {
            PaletteTitle = "Pause/Resume Recording", Category = "Session",
        };
        _recordResume = new("action.recording.resume", "Resume", "Resume Recording", "⏵", handlers.ToggleRecordingPause)
        {
            ColorKey = RecordingActiveColor,
        };
        // One button for the start of a recording and its pauses. It looks like whichever of Record, Pause and
        // Resume applies, and runs that one. Stopping stays a separate action. The built-in layout already has
        // Record, Pause and Resume take each other's place, so the dialog doesn't offer this as a second Record.
        _recordToggle = new("action.recording.toggle", "Record", "Start Recording…", "⏺",
            () => RecordingStep().Execute())
        {
            OfferedOnToolbar = false,
        };
        _broadcast = new("action.broadcast.toggle", "Broadcast", "Toggle Broadcast Mode", "📢", handlers.ToggleBroadcast)
        {
            PaletteTitle = "Toggle Broadcast Mode", Category = "Session",
        };
        _ctrlAltDelete = new("action.session.ctrlAltDelete", "Ctrl+Alt+Del", "Send Ctrl+Alt+Delete", "⌨",
            handlers.SendCtrlAltDelete)
        {
            PaletteTitle = "Send Ctrl+Alt+Delete", Category = "Session", PaletteOnlyWhenEnabled = true,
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

        Actions =
        [
            new("action.connection.new", "New", "New SSH Connection…", "➕", handlers.NewConnection)
            {
                PaletteTitle = "New Connection…", Category = "Session", AutomationId = "NewConnectionButton",
            },
            new("action.connection.quick", "Quick", "Quick Connect (Ctrl+Shift+K)", "⚡", handlers.QuickConnect)
            {
                PaletteTitle = "Quick Connect…", Category = "Session", Shortcut = "Ctrl+Shift+K",
                AutomationId = "QuickConnectButton",
            },
            new("action.shell.new", "Shell", "New Local Shell", "🐚", handlers.NewLocalShell)
            {
                PaletteTitle = "New Local Shell", Category = "Session", AutomationId = "NewLocalShellButton",
            },
            _sftp,
            _recordStart,
            _recordStop,
            _recordPause,
            _recordResume,
            _recordToggle,
            new("action.macros.manage", "Macros", "Manage Macros", "📜", handlers.ManageMacros)
            {
                PaletteTitle = "Manage Macros…", Category = "Session",
            },
            new("action.folder.new", "Folder", "New Folder…", "🗂", handlers.NewFolder)
            {
                PaletteTitle = "New Folder…", Category = "Connections",
            },
            new("action.import.mremoteng", "mRemoteNG", "Import mRemoteNG…", "📥", handlers.ImportMRemoteNg)
            {
                PaletteTitle = "Import mRemoteNG…", Category = "Import",
            },
            new("action.import.mobaxterm", "MobaXterm", "Import MobaXterm…", "📥", handlers.ImportMobaXterm)
            {
                PaletteTitle = "Import MobaXterm…", Category = "Import",
            },
            _themeDark,
            _themeLight,
            _themeSystem,
            new("action.mcp.policyPrompt", "MCP Prompt", "MCP Approval Policy: Prompt", "❓", handlers.McpPolicyPrompt)
            {
                PaletteTitle = "MCP Approval Policy: Prompt", Category = "MCP", OfferedOnToolbar = false,
            },
            new("action.mcp.policyAllow", "MCP Allow", "MCP Approval Policy: Allow", "✅", handlers.McpPolicyAllow)
            {
                PaletteTitle = "MCP Approval Policy: Allow", Category = "MCP", OfferedOnToolbar = false,
            },
            new("action.mcp.policyDeny", "MCP Deny", "MCP Approval Policy: Deny", "⛔", handlers.McpPolicyDeny)
            {
                PaletteTitle = "MCP Approval Policy: Deny", Category = "MCP", OfferedOnToolbar = false,
            },
            new("action.mcp.rateLimit", "Rate Limit", "MCP Rate Limit…", "⏱", handlers.McpRateLimit)
            {
                PaletteTitle = "MCP Rate Limit…", Category = "MCP", OfferedOnToolbar = false,
            },
            new("action.tree.toggle", "Tree", "Toggle Connection Tree", "🌳", handlers.ToggleConnectionTree)
            {
                PaletteTitle = "Toggle Connection Tree", Category = "View",
            },
            _broadcast,
            new("action.tab.close", "Close Tab", "Close Active Tab", "✖", handlers.CloseActiveTab)
            {
                PaletteTitle = "Close Active Tab", Category = "Session", OfferedOnToolbar = false, // every tab has its own close button
            },
            _ctrlAltDelete,
            new("action.app.exit", "Exit", "Exit", "🚪", handlers.Exit),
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

    /// <summary>Stops following the view model. The actions keep their last state.</summary>
    public void Detach()
    {
        _viewModel.PropertyChanged -= OnViewModelPropertyChanged;
        if (_tab is not null) _tab.PropertyChanged -= OnTabPropertyChanged;
        _tab = null;
    }

    private void OnViewModelPropertyChanged(object? sender, PropertyChangedEventArgs e)
    {
        if (e.PropertyName == nameof(MainViewModel.ActiveTab))
            WatchActiveTab();
        else if (e.PropertyName != nameof(MainViewModel.BroadcastEnabled))
            return;
        UpdateState();
    }

    private void OnTabPropertyChanged(object? sender, PropertyChangedEventArgs e)
    {
        // A tab also raises changes such as its title, often and for nothing here.
        if (e.PropertyName is nameof(SessionTabViewModel.IsRecording)
            or nameof(SessionTabViewModel.IsRecordingPaused)
            or nameof(SessionTabViewModel.IsRecordingActive)
            or nameof(SessionTabViewModel.CanOpenSftp)
            or nameof(SessionTabViewModel.SftpToolTip))
            UpdateState();
    }

    private void WatchActiveTab()
    {
        if (_tab is not null) _tab.PropertyChanged -= OnTabPropertyChanged;
        _tab = _viewModel.ActiveTab;
        if (_tab is not null) _tab.PropertyChanged += OnTabPropertyChanged;
    }

    /// <summary>The action the one-button recording toggle currently stands in for.</summary>
    private UiAction RecordingStep() => _tab switch
    {
        { IsRecordingActive: true } => _recordPause,
        { IsRecordingPaused: true } => _recordResume,
        _                           => _recordStart,
    };

    private void UpdateState()
    {
        _sftp.IsEnabled = _tab?.CanOpenSftp == true;
        _sftp.ToolTip   = _tab?.SftpToolTip ?? SftpDefaultToolTip;

        _recordStart.IsEnabled  = _tab is not null;
        _recordStart.IsVisible  = _tab?.IsRecording != true;
        _recordPause.IsVisible  = _tab?.IsRecordingActive == true;
        _recordResume.IsVisible = _tab?.IsRecordingPaused == true;
        _recordStop.IsVisible   = _tab?.IsRecording == true;

        var step = RecordingStep();
        _recordToggle.IsEnabled = _tab is not null;
        _recordToggle.Label     = step.Label;
        _recordToggle.ToolTip   = step.ToolTip;
        _recordToggle.Glyph     = step.Glyph;
        _recordToggle.IconId    = step.Id;
        _recordToggle.ColorKey  = step.ColorKey;

        _broadcast.IsChecked = _viewModel.BroadcastEnabled;

        _ctrlAltDelete.IsEnabled = _tab?.CanSendCtrlAltDelete == true;
    }
}
