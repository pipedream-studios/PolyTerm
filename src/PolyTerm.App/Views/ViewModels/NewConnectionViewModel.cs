using System.Collections.ObjectModel;
using System.Collections.Specialized;
using System.Globalization;
using System.IO;
using System.Runtime.InteropServices;
using System.Text.Json;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using PolyTerm.App.McpBridge;
using PolyTerm.App.Vault;
using PolyTerm.Engine;
using PolyTerm.Protocols.Ssh.X11;

namespace PolyTerm.App.ViewModels;

/// <summary>A folder choice in the "Save to folder" picker; <paramref name="Id"/> is null for the root/no-folder option.</summary>
public sealed record FolderItem(Guid? Id, string DisplayName)
{
    public override string ToString() => DisplayName;
}

/// <summary>A jump-host choice in the "Connect via" picker; <paramref name="Id"/> is null for the no-jump-host option.</summary>
public sealed record JumpHostItem(Guid? Id, string DisplayName)
{
    public override string ToString() => DisplayName;
}

/// <summary>A protocol choice in the "Protocol" picker at the top of the dialog.</summary>
public sealed record ProtocolItem(string Id, string DisplayName, int DefaultPort, bool IsAvailable, string? UnavailableReason)
{
    /// <summary>Screen-reader name for a protocol choice, including why an unavailable protocol can't be used (issue #660).</summary>
    public string AccessibleName => IsAvailable
        ? DisplayName
        : !string.IsNullOrWhiteSpace(UnavailableReason)
            ? $"{DisplayName}, Unavailable: {UnavailableReason}"
            : $"{DisplayName} (unavailable)";

    public override string ToString() => AccessibleName;
}

/// <summary>Selected entry from the credential vault picker: the raw provider metadata plus the provider's display name, so the caller doesn't need to re-look-up the provider just to label its choice.</summary>
public sealed record CredentialPickResult(CredentialSummary Summary, string ProviderDisplayName);

/// <summary>A serial "Flow Control" choice: the <see cref="System.IO.Ports.Handshake"/> name stored on the profile, and the label shown for it.</summary>
public sealed record FlowControlItem(string Value, string DisplayName)
{
    public override string ToString() => DisplayName;
}

/// <summary>An RDP "Keyboard Mode" choice (issue #402): the setting value stored on the profile, and the label shown for it.</summary>
public sealed record KeyboardModeItem(string Value, string DisplayName)
{
    public override string ToString() => DisplayName;
}

/// <summary>An RDP "Keyboard Layout" choice (issue #447): the layout ID stored on the profile, empty for none, and the label shown for it.</summary>
public sealed record KeyboardLayoutItem(string Value, string DisplayName)
{
    public override string ToString() => DisplayName;
}

/// <summary>
/// One row in the RDP "Shared Folders" list: a local folder the remote session sees as a drive named
/// <see cref="Name"/> (FreeRDP's <c>/drive:&lt;Name&gt;,&lt;Path&gt;</c>, shown remotely as "Name on &lt;client&gt;").
/// </summary>
public sealed partial class RdpDriveShareItem : ObservableObject
{
    private readonly Action<RdpDriveShareItem> _remove;

    [ObservableProperty] private string _name;
    [ObservableProperty] private string _path;

    public RdpDriveShareItem(string name, string path, Action<RdpDriveShareItem> remove)
    {
        _name = name;
        _path = path;
        _remove = remove;
    }

    [RelayCommand]
    private void Remove() => _remove(this);
}

/// <summary>An entry in the connection dialog's Tab Group list. <paramref name="Name"/> is the group's, or null for the fixed entries.</summary>
public sealed record TabGroupChoice(string Label, string? Name)
{
    public static TabGroupChoice None { get; } = new("None", null);
    public static TabGroupChoice New { get; } = new("New Group…", null);
    public static TabGroupChoice Named(string name) => new(name, name);
    public override string ToString() => Label;
}

/// <summary>Backs the New/Edit Connection dialog: edits a <see cref="ConnectionProfile"/>'s fields and persists it via <see cref="IProfileStore"/>. Field visibility and <see cref="SaveAsync"/>'s settings branch on <see cref="SelectedProtocol"/>.</summary>
public sealed partial class NewConnectionViewModel : ViewModelBase
{
    private readonly IProfileStore _store;
    private readonly ConnectionTreeViewModel _tree;
    private readonly ConnectionProfile? _existing;
    private readonly NewConnectionDraft? _draft;
    private readonly ICredentialWriter? _credWriter;
    private readonly IBundledX11ServerProvider _bundledX11Server;

    private IReadOnlyDictionary<Guid, ConnectionProfile> _profilesById = new Dictionary<Guid, ConnectionProfile>();
    private InheritedValues _inheritedFromAncestors = new(null, null, null, null);
    private int _inheritedCredentialResolutionVersion;
    private string? _inheritedCredentialLabel;
    private CredentialKind? _inheritedCredentialKind;
    private string? _inheritedCredentialUsername;

    /// <summary>A credential explicitly picked via <see cref="BrowseCredentialAsync"/> — takes priority over <see cref="Password"/> and any existing stored credential in <see cref="SaveAsync"/>.</summary>
    private CredentialReference? _pickedCredential;

    /// <summary>
    /// True once <see cref="ClearCredential"/> has been invoked while editing an existing vault-bound
    /// profile (issue #82) — distinct from <see cref="_pickedCredential"/> being null, which just means
    /// "nothing new picked this session," not "the user wants the existing binding gone." Reset by
    /// <see cref="BrowseCredentialAsync"/> since picking a fresh credential supersedes an earlier clear.
    /// </summary>
    private bool _credentialCleared;

    [ObservableProperty] private IReadOnlyList<ProtocolItem> _protocols = [];

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(WindowTitle))]
    [NotifyPropertyChangedFor(nameof(IsSshSelected))]
    [NotifyPropertyChangedFor(nameof(IsRdpSelected))]
    [NotifyPropertyChangedFor(nameof(IsWebSelected))]
    [NotifyPropertyChangedFor(nameof(IsSerialSelected))]
    [NotifyPropertyChangedFor(nameof(IsLocalShellSelected))]
    [NotifyPropertyChangedFor(nameof(HasHost))]
    [NotifyPropertyChangedFor(nameof(IsVncSelected))]
    [NotifyPropertyChangedFor(nameof(SupportsShareClipboard))]
    [NotifyPropertyChangedFor(nameof(ShowCredentialWarning))]
    [NotifyPropertyChangedFor(nameof(CredentialWarningText))]
    [NotifyPropertyChangedFor(nameof(ShowX11ServerWarning))]
    [NotifyPropertyChangedFor(nameof(UsernamePlaceholder))]
    [NotifyCanExecuteChangedFor(nameof(SaveCommand))]
    private ProtocolItem? _selectedProtocol;

    [ObservableProperty] [NotifyCanExecuteChangedFor(nameof(SaveCommand))]
    private string _name = "";

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(HostInputText))]
    [NotifyCanExecuteChangedFor(nameof(SaveCommand))]
    private string _host = "";

    [ObservableProperty] private bool _inheritHost;
    [ObservableProperty] private bool _inheritPort;
    [ObservableProperty] private bool _inheritUsername;
    [ObservableProperty] private bool _inheritCredential;

    /// <summary>Why the last Save attempt failed (shown above the dialog's buttons), or null.</summary>
    [ObservableProperty] private string? _saveError;

    /// <summary>Raw text for the port field; parsed (falling back to the selected protocol's default if invalid) in <see cref="SaveAsync"/>.</summary>
    [ObservableProperty] [NotifyPropertyChangedFor(nameof(PortInputText))]
    private string _portText = "22";

    [ObservableProperty] [NotifyPropertyChangedFor(nameof(UsernameInputText))]
    private string _username = "";

    [ObservableProperty] [NotifyPropertyChangedFor(nameof(ShowCredentialWarning))]
    private string _privateKeyPath = "";

    /// <summary>RDP-only: the Windows domain to authenticate against, if any.</summary>
    [ObservableProperty] private string _domain = "";

    /// <summary>
    /// RDP and VNC: whether text can be copied and pasted between this computer and the remote session
    /// (issues #390, #393). On by default; only "off" is saved, as <c>shareClipboard: false</c>.
    /// </summary>
    [ObservableProperty] private bool _shareClipboard = true;

    /// <summary>
    /// RDP-only: how typed keys are sent to the remote desktop (issue #402). Defaults to Unicode; only
    /// "scancode" is saved, as <c>keyboardMode: "scancode"</c>.
    /// </summary>
    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(IsScancodeSelected))]
    private KeyboardModeItem _selectedKeyboardMode = KeyboardModeChoices[0];

    public IReadOnlyList<KeyboardModeItem> KeyboardModeOptions { get; } = KeyboardModeChoices;

    private static readonly KeyboardModeItem[] KeyboardModeChoices =
    [
        new("unicode", "Unicode (characters)"),
        new("scancode", "Scancode (physical keys)"),
    ];

    /// <summary>Whether the keyboard layout choice applies: nothing else uses the announced layout.</summary>
    public bool IsScancodeSelected => SelectedKeyboardMode.Value == "scancode";

    /// <summary>
    /// RDP in Scancode mode only: the layout announced to the server (issue #447). None by default; any
    /// other is saved as its Windows layout ID, such as <c>keyboardLayout: "0x0807"</c>.
    /// </summary>
    [ObservableProperty] private KeyboardLayoutItem _selectedKeyboardLayout = KeyboardLayoutChoices[0];

    public IReadOnlyList<KeyboardLayoutItem> KeyboardLayoutOptions { get; } = KeyboardLayoutChoices;

    // Only layouts in xrdp's own list (default_rdp_layouts in its xrdp_keyboard.ini, checked in 0.9.24):
    // it treats any other as US. Japanese and Korean are left out: they need more than a layout ID.
    private static readonly KeyboardLayoutItem[] KeyboardLayoutChoices =
    [
        new("", "None (server's default)"),
        new("0x0813", "Belgian"),
        new("0x0406", "Danish"),
        new("0x0809", "English (UK)"),
        new("0x0409", "English (US)"),
        new("0x00010409", "English (US, Dvorak)"),
        new("0x040B", "Finnish"),
        new("0x040C", "French"),
        new("0x0407", "German"),
        new("0x0410", "Italian"),
        new("0x0414", "Norwegian"),
        new("0x0415", "Polish"),
        new("0x0816", "Portuguese"),
        new("0x0416", "Portuguese (Brazil)"),
        new("0x0419", "Russian"),
        new("0x040A", "Spanish"),
        new("0x080A", "Spanish (Latin America)"),
        new("0x041D", "Swedish"),
        new("0x100C", "Swiss French"),
        new("0x0807", "Swiss German"),
    ];

    /// <summary>HTTP/S-only: opens the connection in the OS default browser instead of an embedded WebView tab.</summary>
    [ObservableProperty] private bool _openExternally;

    /// <summary>Plaintext password entered by the user; only ever held in memory here and written to the OS keychain by <see cref="SaveAsync"/>, never persisted directly on the profile.</summary>
    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(PasswordInputText))]
    [NotifyPropertyChangedFor(nameof(ShowCredentialWarning))]
    [NotifyPropertyChangedFor(nameof(UsernamePlaceholder))]
    private string _password = "";

    /// <summary>Label for whatever <see cref="_pickedCredential"/> currently holds (e.g. "Bitwarden: prod-server (root)"), or null if nothing's been picked via Browse yet.</summary>
    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(ShowCredentialWarning))]
    [NotifyPropertyChangedFor(nameof(UsernamePlaceholder))]
    [NotifyPropertyChangedFor(nameof(ShowOwnCredentialLabel))]
    private string? _selectedCredentialLabel;

    /// <summary>The bound credential's own username, if it has one and could be looked up. Set alongside <see cref="SelectedCredentialLabel"/>.</summary>
    [ObservableProperty] [NotifyPropertyChangedFor(nameof(UsernamePlaceholder))]
    private string? _credentialUsername;

    /// <summary>
    /// Greyed text for an empty <see cref="Username"/> field: the username the bound (or inherited)
    /// credential will supply at connect time (issue #347). It isn't copied into the field, because the
    /// profile's username wins over the credential's and would stay behind after picking a different one.
    /// Null for protocols that don't use it, when username itself is inherited from a folder, and once a
    /// typed password is about to replace the bound credential.
    /// </summary>
    public string? UsernamePlaceholder
    {
        get
        {
            if (IsUsernameInherited || !(IsSshSelected || IsRdpSelected || SelectedProtocol?.Id == "rlogin"))
                return null;

            var username = IsCredentialInherited
                ? _inheritedCredentialUsername
                : (_pickedCredential is null && Password.Length > 0 ? null : CredentialUsername);

            return string.IsNullOrWhiteSpace(username)
                ? null
                : $"{username} (from the credential)";
        }
    }

    /// <summary>
    /// What the bound vault entry resolves to (issue #283): set by a Browse pick, or once
    /// <see cref="ResolveExistingCredentialLabelAsync"/> finds an existing binding's entry; null when nothing is
    /// bound or the entry couldn't be looked up. Drives the "SSH key on a non-SSH connection" warning.
    /// </summary>
    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(ShowCredentialWarning))]
    [NotifyPropertyChangedFor(nameof(CredentialWarningText))]
    private CredentialKind? _selectedCredentialKind;

    // Serial-only fields — a serial connection addresses a COM port + line settings, not a Host/Port.
    [ObservableProperty] [NotifyCanExecuteChangedFor(nameof(SaveCommand))]
    private string _serialPortName = "";
    [ObservableProperty] private string _baudRateText = "9600";
    [ObservableProperty] private string _dataBitsText = "8";
    [ObservableProperty] private string _selectedParity = "None";
    [ObservableProperty] private string _selectedStopBits = "One";
    [ObservableProperty] private FlowControlItem _selectedFlowControl = FlowControlChoices[0];

    // Local shell only: a program on this computer, so no host, port or login. All optional.
    [ObservableProperty] private string _shellProgram = "";
    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(HasShellPlaceholder))]
    [NotifyPropertyChangedFor(nameof(IsRemotePowerShell))]
    [NotifyCanExecuteChangedFor(nameof(SaveCommand))]
    private string _shellArguments = "";
    [ObservableProperty] private string _shellWorkingDirectory = "";

    /// <summary>What the fields can be filled in with (issue #868).</summary>
    public IReadOnlyList<ShellPreset> ShellPresets { get; } = ShellPreset.Find();

    /// <summary>The one chosen last. Null for a saved connection, whose fields only change if one is chosen.</summary>
    [ObservableProperty] private ShellPreset? _selectedShellPreset;

    partial void OnSelectedShellPresetChanged(ShellPreset? value)
    {
        if (value is null) return;
        ShellProgram   = value.Program;
        ShellArguments = value.Arguments;
    }

    /// <summary>Whether the arguments still have a name in them that the user is to replace. It can't be saved then.</summary>
    public bool HasShellPlaceholder => ShellPreset.HasPlaceholder(ShellArguments);

    public string ShellPlaceholderNote { get; } =
        $"Replace {ShellPreset.Server} and {ShellPreset.User} in the arguments with your own.";

    /// <summary>Whether the arguments open a PowerShell on another computer, which has needs of its own.</summary>
    public bool IsRemotePowerShell =>
        ShellArguments.Contains(OperatingSystem.IsWindows() ? "Enter-PSSession" : "Enter-WinRMSession", StringComparison.OrdinalIgnoreCase);

    public string RemotePowerShellNote { get; } = OperatingSystem.IsWindows()
        ? "The server needs PowerShell remoting turned on."
        : "Needs PSWSMan, a PowerShell module made by a third party. The server needs PowerShell remoting turned on.";

    public Uri RemotePowerShellGuide { get; } = new("https://github.com/pipedream-studios/PolyTerm/blob/main/docs/powershell-remoting.md#"
        + (OperatingSystem.IsWindows() ? "from-windows" : "from-macos-and-linux"));

    /// <summary>Greyed text for an empty <see cref="ShellProgram"/>: what is opened then.</summary>
    public string ShellProgramPlaceholder { get; } =
        OperatingSystem.IsWindows() ? "(optional — Windows PowerShell)" : "(optional — your usual shell)";

    public IReadOnlyList<string> ParityOptions { get; } = ["None", "Odd", "Even", "Mark", "Space"];
    public IReadOnlyList<string> StopBitsOptions { get; } = ["One", "OnePointFive", "Two"];
    public IReadOnlyList<FlowControlItem> FlowControlOptions { get; } = FlowControlChoices;

    private static readonly FlowControlItem[] FlowControlChoices =
    [
        new("None", "None"),
        new("XOnXOff", "XON/XOFF"),
        new("RequestToSend", "RTS/CTS"),
        new("RequestToSendXOnXOff", "RTS/CTS + XON/XOFF"),
    ];

    // Tab selection (issue #68) — three plain bools rather than a real TabControl. All three panels'
    // fields stay in the visual tree at all times (just IsVisible-gated, the same pattern already used
    // for every protocol-conditional panel below), so a real TabControl's single-content-presenter
    // behavior never hides a non-selected tab's fields from UI Automation - the existing FlaUI suite
    // finds fields by AutomationId regardless of which tab is currently selected, provided it clicks
    // that tab's header button first.
    [ObservableProperty] private bool _connectionTabSelected = true;
    [ObservableProperty] private bool _advancedTabSelected;
    [ObservableProperty] private bool _organizationTabSelected;

    [RelayCommand]
    private void SelectConnectionTab() => SetSelectedTab(connection: true);
    [RelayCommand]
    private void SelectAdvancedTab() => SetSelectedTab(advanced: true);
    [RelayCommand]
    private void SelectOrganizationTab() => SetSelectedTab(organization: true);

    private void SetSelectedTab(bool connection = false, bool advanced = false, bool organization = false)
    {
        ConnectionTabSelected   = connection;
        AdvancedTabSelected     = advanced;
        OrganizationTabSelected = organization;
    }

    /// <summary>MCP approval-policy override for this connection — "Inherit" defers to the global default (see the app's MCP menu). Universal, not protocol-gated: every connection has a policy, whether or not it sets one explicitly.</summary>
    [ObservableProperty] private string _selectedMcpPolicy = "Inherit";
    public IReadOnlyList<string> McpPolicyOptions { get; } = ["Inherit", "Prompt", "Allow", "Deny"];

    /// <summary>
    /// What happens when this connection's tab is closed (issue #77 Phase 1 — session detach/reattach):
    /// "Ask" each time, always "Close" (disconnect, today's only behavior before this), or always
    /// "Detach" (keep the session alive in the background, reopenable later). Universal, not
    /// protocol-gated, same treatment as <see cref="SelectedMcpPolicy"/>.
    /// </summary>
    [ObservableProperty] private string _selectedOnClose = "Ask";
    public IReadOnlyList<string> OnCloseOptions { get; } = ["Ask", "Close", "Detach"];

    /// <summary>
    /// Terminal colour scheme for this connection's tabs - "Inherit" uses the app-wide one (View → Terminal
    /// Appearance). Universal, same treatment as <see cref="SelectedMcpPolicy"/>; e.g. a red-tinted scheme for production.
    /// </summary>
    [ObservableProperty] private string _selectedColorScheme = InheritColorSchemeNow();

    /// <summary>
    /// "Inherit" with what it gives (issue #681), the built-in schemes, then the installed ones (issue #673), and a saved
    /// scheme that isn't installed.
    /// </summary>
    public IReadOnlyList<string> ColorSchemeOptions { get; private set; } =
        [InheritColorSchemeNow(), .. App.TerminalSchemes.All.Select(s => s.Name)];

    /// <summary>How "Inherit" is listed: with the app-wide scheme it gives now, such as <c>Inherit (Prism Dark)</c>.</summary>
    public string InheritColorSchemeLabel => ColorSchemeOptions[0];

    private static string InheritColorSchemeNow() =>
        $"Inherit {Themes.SchemeInUse.Describe(App.Settings.TerminalColorScheme, App.Themes?.SuggestedTerminalScheme, App.TerminalSchemes)}";

    /// <summary>Whether <paramref name="choice"/> is "Inherit", as listed or as plain text.</summary>
    private bool IsInheritColorScheme(string choice) => choice == "Inherit" || choice == InheritColorSchemeLabel;

    /// <summary>
    /// The connection's saved scheme, if it isn't installed (issue #673): it is listed and saved again as it was,
    /// so it comes back once it is installed.
    /// </summary>
    private string? _missingColorScheme;

    private string MissingColorSchemeLabel => Views.TerminalAppearanceWindow.MissingLabel(_missingColorScheme!);

    /// <summary>Default tab header colour for this connection's tabs ("None" = theme default). Each tab can still change its own.</summary>
    [ObservableProperty] private string _selectedTabColor = "None";
    public IReadOnlyList<string> TabColorOptions { get; } = ["None", .. TabColors.All];

    /// <summary>The tab group this connection's tabs open in (issue #724): none, a known group, or a new one.</summary>
    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(IsNewTabGroup))]
    private TabGroupChoice _selectedTabGroup = TabGroupChoice.None;

    public IReadOnlyList<TabGroupChoice> TabGroupOptions { get; }

    public bool IsNewTabGroup => SelectedTabGroup == TabGroupChoice.New;

    /// <summary>The new group's name. Left empty, the connection gets no group.</summary>
    [ObservableProperty] private string _newTabGroupName = "";

    private readonly TabGroups? _tabGroups;

    [ObservableProperty] private IReadOnlyList<FolderItem> _folders = [];
    [ObservableProperty] private FolderItem? _selectedFolder;

    [ObservableProperty] private IReadOnlyList<JumpHostItem> _jumpHosts = [];
    [ObservableProperty] private JumpHostItem? _selectedJumpHost;

    /// <summary>
    /// RDP-only: local folders shared with the remote session, saved as <c>driveShares: [{name, path}]</c>
    /// (issue #270). FreeRDP shares named folders rather than drive letters, so this replaces the old
    /// mstsc-style drive checklist, which on macOS/Linux listed every mount point.
    /// </summary>
    public ObservableCollection<RdpDriveShareItem> RdpDriveShares { get; } = [];

    public bool HasNoRdpDriveShares => RdpDriveShares.Count == 0;

    /// <summary>Opens a folder picker and returns the chosen local path, or null if cancelled. Set by <c>NewConnectionWindow</c>.</summary>
    public Func<Task<string?>>? PickFolderAsync { get; set; }

    private List<TunnelDefinition> _tunnels = [];

    /// <summary>SSH-only: forwards X11 so remote graphical apps display on the local X server.</summary>
    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(ShowX11ServerWarning))]
    private bool _x11Forwarding;

    /// <summary>
    /// Set asynchronously by <see cref="CheckX11ServerReachabilityAsync"/> — never computed inline in a
    /// property getter, since the reachability check is a real (if brief) socket connect and shouldn't
    /// block the UI thread just to read a property.
    /// </summary>
    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(ShowX11ServerWarning))]
    private bool _x11ServerUnreachable;

    public bool ShowX11ServerWarning => IsSshSelected && X11Forwarding && X11ServerUnreachable;

    public string X11ServerWarningMessage { get; } = X11ServerGuidance.BuildUnreachableMessage(
        RuntimeInformation.IsOSPlatform(OSPlatform.Windows), RuntimeInformation.IsOSPlatform(OSPlatform.OSX));

    // Set by NewConnectionWindow.OnDataContextChanged to avoid pulling Window into the VM
    /// <summary>Opens the tunnel list editor for the current tunnel set and returns the edited list, or null if cancelled.</summary>
    public Func<List<TunnelDefinition>, Task<List<TunnelDefinition>?>>? OpenTunnelsEditorAsync { get; set; }

    /// <summary>Opens the credential vault picker dialog and returns the chosen entry, or null if cancelled.</summary>
    public Func<Task<CredentialPickResult?>>? OpenCredentialPickerAsync { get; set; }

    public string WindowTitle =>
        (_existing is null ? "New " : "Edit ") + (SelectedProtocol?.DisplayName ?? "Connection");

    public bool IsSshSelected => SelectedProtocol?.Id == "ssh";
    public bool IsRdpSelected => SelectedProtocol?.Id == "rdp";
    public bool IsWebSelected => SelectedProtocol?.Id is "http" or "https";
    public bool IsSerialSelected => SelectedProtocol?.Id == "serial";
    public bool IsVncSelected => SelectedProtocol?.Id == "vnc";
    public bool IsLocalShellSelected => SelectedProtocol?.Id == "local-shell";

    /// <summary>Whether the selected protocol connects to a host, rather than to something on this computer.</summary>
    public bool HasHost => !IsSerialSelected && !IsLocalShellSelected;
    public bool SupportsShareClipboard => IsRdpSelected || IsVncSelected;

    private Guid? EffectiveParentId =>
        SelectedFolder?.Id ?? (Folders.Count == 0 ? _existing?.ParentId ?? _draft?.FolderId : null);

    /// <summary>True when this connection is placed inside a folder (as opposed to the root).</summary>
    public bool IsInFolder => EffectiveParentId is not null;

    /// <summary>Whether the selected protocol stores a <c>username</c> setting.</summary>
    public bool SupportsUsername => HasHost && !IsWebSelected && !IsVncSelected;

    /// <summary>Whether the selected protocol supports a stored credential.</summary>
    public bool SupportsCredential => HasHost && !IsWebSelected;

    /// <summary>Whether the per-field "Inherit from folder" toggle is available for each field.</summary>
    public bool CanInheritHost => IsInFolder && HasHost;
    public bool CanInheritPort => IsInFolder && HasHost;
    public bool CanInheritUsername => IsInFolder && SupportsUsername;
    public bool CanInheritCredential => IsInFolder && SupportsCredential;

    /// <summary>Whether inheritance is currently active for each field (available and toggled on).</summary>
    public bool IsHostInherited => CanInheritHost && InheritHost;
    public bool IsPortInherited => CanInheritPort && InheritPort;
    public bool IsUsernameInherited => CanInheritUsername && InheritUsername;
    public bool IsCredentialInherited => CanInheritCredential && InheritCredential;

    /// <summary>Text shown in the Host input: blank while inheriting so the disabled box does not show a stale value above the preview, restoring <see cref="Host"/> when unticked.</summary>
    public string HostInputText
    {
        get => IsHostInherited ? "" : Host;
        set
        {
            if (!IsHostInherited)
                Host = value;
        }
    }

    /// <summary>Text shown in the Port input: blank while inheriting so the disabled box does not show a stale or default port above the preview, restoring <see cref="PortText"/> when unticked.</summary>
    public string PortInputText
    {
        get => IsPortInherited ? "" : PortText;
        set
        {
            if (!IsPortInherited)
                PortText = value;
        }
    }

    /// <summary>Text shown in the Username input: blank while inheriting so the disabled box does not show a stale value above the preview, restoring <see cref="Username"/> when unticked.</summary>
    public string UsernameInputText
    {
        get => IsUsernameInherited ? "" : Username;
        set
        {
            if (!IsUsernameInherited)
                Username = value;
        }
    }

    /// <summary>Text shown in the Password input: blank while inheriting so the disabled box does not show password dots above the inherited credential preview, restoring <see cref="Password"/> when unticked.</summary>
    public string PasswordInputText
    {
        get => IsCredentialInherited ? "" : Password;
        set
        {
            if (!IsCredentialInherited)
                Password = value;
        }
    }

    /// <summary>Placeholder for the Password input; hidden while inheriting so it does not contradict the inherited credential preview.</summary>
    public string? PasswordPlaceholder =>
        IsCredentialInherited
            ? null
            : "Leave blank to keep existing password";

    /// <summary>True when the field is set to inherit from its folder chain, but no ancestor defines a value.</summary>
    public bool IsHostInheritanceMissing => IsHostInherited && _inheritedFromAncestors.Host is null;
    public bool IsPortInheritanceMissing => IsPortInherited && _inheritedFromAncestors.Port is null;
    public bool IsUsernameInheritanceMissing => IsUsernameInherited && _inheritedFromAncestors.Username is null;
    public bool IsCredentialInheritanceMissing => IsCredentialInherited && _inheritedFromAncestors.Credential is null;

    /// <summary>Live preview of the inherited host and source folder, or a notice if no ancestor sets one.</summary>
    public string? InheritedHostPreview => !IsHostInherited
        ? null
        : _inheritedFromAncestors.Host is { } h
            ? $"{h.Value} (from {h.Source.Name})"
            : "No parent folder sets a host";

    /// <summary>Live preview of the inherited port and source folder, or a notice if no ancestor sets one.</summary>
    public string? InheritedPortPreview => !IsPortInherited
        ? null
        : _inheritedFromAncestors.Port is { } p
            ? $"{p.Value} (from {p.Source.Name})"
            : "No parent folder sets a port";

    /// <summary>Live preview of the inherited username and source folder, or a notice if no ancestor sets one.</summary>
    public string? InheritedUsernamePreview => !IsUsernameInherited
        ? null
        : _inheritedFromAncestors.Username is { } u
            ? $"{u.Value} (from {u.Source.Name})"
            : "No parent folder sets a username";

    /// <summary>Live preview of the inherited credential and source folder, or a notice if no ancestor sets one.</summary>
    public string? InheritedCredentialPreview => !IsCredentialInherited
        ? null
        : _inheritedFromAncestors.Credential is { } c
            ? $"{_inheritedCredentialLabel ?? c.Value.ProviderId} (from {c.Source.Name})"
            : "No parent folder sets a credential";

    public bool HasExistingCredential => _existing?.Credential is not null;

    /// <summary>Whether at least one credential provider is registered (always true — the OS keychain is always registered — but kept explicit so the Browse button can be disabled if that ever changes).</summary>
    public bool HasCredentialProviders => CredentialProviders.Count > 0;

    /// <summary>Whether the "Browse Vault…" button is enabled (at least one provider exists and credential is not inherited).</summary>
    public bool CanBrowseCredential => HasCredentialProviders && !IsCredentialInherited;

    /// <summary>Whether to show the connection's own credential label and Clear button (hidden while inheriting from a folder).</summary>
    public bool ShowOwnCredentialLabel => !IsCredentialInherited && !string.IsNullOrEmpty(SelectedCredentialLabel);

    /// <summary>Credential providers available to <see cref="BrowseCredentialAsync"/>, resolved once at construction time.</summary>
    public IReadOnlyList<ICredentialProvider> CredentialProviders { get; }

    private bool HasActiveCredential =>
        IsCredentialInherited
            ? _inheritedFromAncestors.Credential is not null
            : (_pickedCredential is not null
               || !string.IsNullOrWhiteSpace(Password)
               || (HasExistingCredential && !_credentialCleared));

    /// <summary>
    /// True when no password, key path, existing stored credential, vault-browsed credential, or inherited
    /// folder credential is present for a protocol that authenticates with the stored credential (SSH, RDP, VNC).
    /// Never shown for the others (issue #271): Web and Serial have no credential, and Telnet/rlogin log in
    /// interactively in the terminal, so a missing stored password doesn't make the connection fail.
    /// Also shown, for any protocol other than SSH, when the bound or inherited vault entry is an SSH key
    /// (issue #283), since only SSH can use one: the picker hides key entries for other protocols, but the
    /// protocol or folder can change after.
    /// </summary>
    public bool ShowCredentialWarning =>
        IsSshKeyBoundToNonSsh ||
        ((IsSshSelected || IsRdpSelected || IsVncSelected) &&
         !HasActiveCredential &&
         string.IsNullOrWhiteSpace(PrivateKeyPath));

    private bool IsSshKeyBoundToNonSsh =>
        !IsSshSelected && !IsLocalShellSelected && (IsCredentialInherited ? _inheritedCredentialKind : SelectedCredentialKind) == CredentialKind.SshKey;

    /// <summary>
    /// Text for the <see cref="ShowCredentialWarning"/> banner. SSH, RDP and VNC all prompt at connect time
    /// when credentials are missing (issues #412, #555, #556), so the banner notes that PolyTerm will ask.
    /// </summary>
    public string CredentialWarningText => IsSshKeyBoundToNonSsh
        ? IsCredentialInherited
            ? "The inherited vault entry is an SSH key, which only SSH connections can use. Turn off credential inheritance or pick a password entry on the folder."
            : "The selected vault entry is an SSH key, which only SSH connections can use. Pick a password entry or clear it."
        : IsSshSelected
        ? "No password or key path set — PolyTerm will try your SSH agent and the default keys in ~/.ssh, then ask for a login."
        : "No password set — PolyTerm will ask for one when connecting if the server requires it.";

    /// <summary>True once <see cref="SaveAsync"/> has committed the profile; checked by the view's close handler.</summary>
    public bool Saved { get; private set; }

    /// <summary>The connection as <see cref="SaveAsync"/> stored it, or null if it hasn't.</summary>
    internal ConnectionProfile? SavedProfile { get; private set; }

    /// <summary>Whether an agent filled the dialog in (issue #196).</summary>
    public bool IsAgentDraft => _draft is not null;

    /// <summary>Tells the user that an agent filled the dialog in, and which fields.</summary>
    public string? AgentDraftNote => _draft is null ? null
        : $"An AI agent filled this in: {_draft.Summary}. Check it before you save. Nothing is saved until you do.";

    public event EventHandler? RequestClose;

    /// <param name="existing">Pass an existing profile to open in edit mode; null creates a new one.</param>
    /// <param name="credWriter">Optional writer for persisting passwords to the OS keychain.</param>
    /// <param name="initialProtocolId">Pre-selects this protocol for a brand-new connection (e.g. from File &gt; New Connection &gt; RDP); ignored when <paramref name="existing"/> is set, and falls back to the default "ssh" selection if the id doesn't match any registered protocol.</param>
    /// <param name="credentialProviders">Providers available to the "Browse Vault…" picker (issue #73) — the OS keychain, plus KeePass/Bitwarden if enabled. Defaults to none.</param>
    /// <param name="bundledX11Server">PolyTerm's own vendored fallback X server (issue #76, Windows only). Defaults to the no-op used everywhere else if not supplied.</param>
    /// <param name="tabGroups">The tab groups to offer. A new one named here is added to them on saving.</param>
    /// <param name="draft">An agent's suggestion to fill a new connection in with; ignored when <paramref name="existing"/> is set.</param>
    public NewConnectionViewModel(IProfileStore store, ConnectionTreeViewModel tree, IProtocolRegistry registry,
                                   ConnectionProfile? existing = null, ICredentialWriter? credWriter = null,
                                   string? initialProtocolId = null,
                                   IReadOnlyList<ICredentialProvider>? credentialProviders = null,
                                   IBundledX11ServerProvider? bundledX11Server = null,
                                   TabGroups? tabGroups = null,
                                   NewConnectionDraft? draft = null)
    {
        _tabGroups  = tabGroups;
        _store      = store;
        _tree       = tree;
        _existing   = existing;
        _draft      = existing is null ? draft : null;
        _credWriter = credWriter;
        _bundledX11Server = bundledX11Server ?? NullBundledX11ServerProvider.Instance;
        CredentialProviders = credentialProviders ?? [];
        RdpDriveShares.CollectionChanged += OnRdpDriveSharesChanged;

        _protocols = registry.All
            .OrderBy(d => d.DisplayName, StringComparer.OrdinalIgnoreCase)
            .Select(d => new ProtocolItem(d.Id, d.DisplayName, d.DefaultPort, d.IsAvailable(out var reason), reason))
            .ToList();

        var groupNames = tabGroups?.All.Select(g => g.Name).ToList() ?? [];
        if (existing?.Settings.GetTabGroup() is { } groupName)
        {
            groupName = tabGroups?.FindByAnyName(groupName)?.Name ?? groupName;
            if (!groupNames.Contains(groupName)) groupNames.Add(groupName);
            _selectedTabGroup = TabGroupChoice.Named(groupName);
        }
        TabGroupOptions = [TabGroupChoice.None,
            .. groupNames.Order(StringComparer.CurrentCultureIgnoreCase).Select(TabGroupChoice.Named), TabGroupChoice.New];

        if (existing is not null)
        {
            _selectedProtocol  = _protocols.FirstOrDefault(p => p.Id == existing.ProtocolId) ?? FirstProtocolOrDefault();
            var defaultPort    = _selectedProtocol?.DefaultPort is > 0 ? _selectedProtocol.DefaultPort : 22;
            _inheritHost       = existing.Inherit.HasFlag(InheritanceMask.Host);
            _inheritPort       = existing.Inherit.HasFlag(InheritanceMask.Port);
            _inheritCredential = existing.Inherit.HasFlag(InheritanceMask.Credential);
            _inheritUsername   = existing.Inherit.HasFlag(InheritanceMask.Settings);
            _name              = existing.Name;
            _host              = existing.Host ?? "";
            _portText          = existing.Port?.ToString(CultureInfo.InvariantCulture)
                                 ?? (_inheritPort ? "" : defaultPort.ToString(CultureInfo.InvariantCulture));
            _username          = GetSetting(existing.Settings, ProfileInheritance.UsernameSettingKey) ?? "";
            _privateKeyPath = GetSetting(existing.Settings, "privateKeyPath") ?? "";
            _domain         = GetSetting(existing.Settings, "domain") ?? "";
            // Anything but an explicit false means on, matching how the RDP module reads it at connect time.
            _shareClipboard = !(existing.Settings.TryGetValue("shareClipboard", out var share)
                                && share.ValueKind == JsonValueKind.False);
            var keyboardMode = GetSetting(existing.Settings, "keyboardMode");
            _selectedKeyboardMode = KeyboardModeChoices.FirstOrDefault(c => string.Equals(c.Value, keyboardMode, StringComparison.OrdinalIgnoreCase))
                                    ?? KeyboardModeChoices[0];
            var keyboardLayout = GetSetting(existing.Settings, "keyboardLayout");
            _selectedKeyboardLayout = KeyboardLayoutChoices.FirstOrDefault(c => string.Equals(c.Value, keyboardLayout, StringComparison.OrdinalIgnoreCase))
                                      ?? KeyboardLayoutChoices[0];
            _tunnels        = existing.Settings.GetTunnels();
            _serialPortName = GetSetting(existing.Settings, "portName") ?? existing.Host ?? "";
            _baudRateText   = GetNumberSetting(existing.Settings, "baudRate")?.ToString(CultureInfo.InvariantCulture) ?? "9600";
            _dataBitsText   = GetNumberSetting(existing.Settings, "dataBits")?.ToString(CultureInfo.InvariantCulture) ?? "8";
            _selectedParity = GetSetting(existing.Settings, "parity") ?? "None";
            _selectedStopBits = GetSetting(existing.Settings, "stopBits") ?? "One";
            var flowControl = GetSetting(existing.Settings, "flowControl");
            _selectedFlowControl = FlowControlChoices.FirstOrDefault(c => string.Equals(c.Value, flowControl, StringComparison.OrdinalIgnoreCase))
                                   ?? FlowControlChoices[0];
            _shellProgram          = GetSetting(existing.Settings, "shell") ?? "";
            _shellArguments        = GetSetting(existing.Settings, "arguments") ?? "";
            _shellWorkingDirectory = GetSetting(existing.Settings, "workingDir") ?? "";
            _selectedMcpPolicy = GetSetting(existing.Settings, "mcpPolicy") ?? "Inherit";
            _selectedOnClose = GetSetting(existing.Settings, "onClose") ?? "Ask";
            var scheme = GetSetting(existing.Settings, "colorScheme");
            if (string.IsNullOrWhiteSpace(scheme))
            {
                _selectedColorScheme = InheritColorSchemeLabel;
            }
            else if (App.TerminalSchemes.Get(scheme) is { } knownScheme)
            {
                _selectedColorScheme = knownScheme.Name;
            }
            else
            {
                _missingColorScheme = scheme;
                ColorSchemeOptions = [.. ColorSchemeOptions, MissingColorSchemeLabel];
                _selectedColorScheme = MissingColorSchemeLabel;
            }
            _selectedTabColor = TabColors.Normalize(GetSetting(existing.Settings, "tabColor")) ?? "None";
            _x11Forwarding  = GetBoolSetting(existing.Settings, "x11Forwarding");
            _openExternally = GetBoolSetting(existing.Settings, "openExternally");
            foreach (var (shareName, sharePath) in ReadRdpDriveShares(existing.Settings))
                RdpDriveShares.Add(new RdpDriveShareItem(shareName, sharePath, RemoveRdpDriveShare));
        }
        else
        {
            // Deliberately "ssh" specifically, not "whatever's first in Protocols" (that list is sorted
            // alphabetically by DisplayName, so index 0 is actually "HTTP") - SSH is the protocol this
            // app manages most, so a brand-new connection should default to it rather than to wherever
            // it happens to sort. Worth knowing before assuming the picker starts at the top of its own
            // dropdown - see issue #26, filed after this exact assumption silently overshot the intended
            // selection in a test. initialProtocolId overrides this when the caller already knows which
            // protocol the user wants (e.g. File > New Connection > RDP), so that path doesn't require an
            // extra manual ComboBox switch after opening.
            _selectedProtocol = _protocols.FirstOrDefault(p => p.Id == (_draft?.ProtocolId ?? initialProtocolId))
                ?? _protocols.FirstOrDefault(p => p.Id == "ssh")
                ?? FirstProtocolOrDefault();
            _selectedShellPreset = ShellPreset.Usual;
            if (_selectedProtocol is { DefaultPort: > 0 } proto)
                _portText = proto.DefaultPort.ToString(CultureInfo.InvariantCulture);

            if (_draft is not null)
            {
                _name = _draft.Name;
                if (IsSerialSelected) _serialPortName = _draft.Host;
                else _host = _draft.Host;
                if (_draft.Port is { } draftPort) _portText = draftPort.ToString(CultureInfo.InvariantCulture);
                _username       = _draft.Username ?? "";
                _privateKeyPath = _draft.PrivateKeyPath ?? "";
            }
        }

        _ = LoadFoldersAsync();
        if (_x11Forwarding)
            _ = CheckX11ServerReachabilityAsync();
        if (HasExistingCredential)
            _ = ResolveExistingCredentialLabelAsync();
    }

    /// <summary>Re-checked whenever the user toggles X11 forwarding on, so the warning (if any) appears immediately rather than only at connect time.</summary>
    partial void OnX11ForwardingChanged(bool value)
    {
        if (value) _ = CheckX11ServerReachabilityAsync();
        else X11ServerUnreachable = false;
    }

    /// <summary>
    /// A plain TCP/Unix-socket connect attempt against the resolved DISPLAY, off the UI thread — see
    /// <see cref="X11DisplayEndpoint.IsReachable"/>. Best-effort: any resolution failure (a malformed
    /// DISPLAY value, say) is treated the same as "unreachable" rather than surfaced as a separate
    /// error, since the point of this check is just deciding whether to show install guidance.
    /// </summary>
    /// <summary>
    /// If nothing's reachable, tries PolyTerm's own bundled X server (issue #76, Windows only via
    /// <see cref="_bundledX11Server"/> — a no-op everywhere else) before falling back to the warning
    /// banner, so the common case is "it just works" rather than "go install VcXsrv yourself". A
    /// failed bundled-server start is swallowed the same way an unreachable DISPLAY already is, not
    /// surfaced as a separate error.
    /// </summary>
    private async Task CheckX11ServerReachabilityAsync()
    {
        var reachable = await Task.Run(() =>
        {
            try { return X11DisplayEndpoint.ResolveFromEnvironment().IsReachable(TimeSpan.FromMilliseconds(300)); }
            catch { return false; }
        }).ConfigureAwait(true);

        if (!reachable && _bundledX11Server.IsAvailable(out _))
        {
            try
            {
                await _bundledX11Server.EnsureRunningAsync().ConfigureAwait(true);
                reachable = true;
            }
            catch { /* fall through to the normal "install guidance" warning below */ }
        }

        X11ServerUnreachable = !reachable;
    }

    private ProtocolItem? FirstProtocolOrDefault() => Protocols.Count > 0 ? Protocols[0] : null;

    /// <summary>Prefills the port field with the newly selected protocol's default — only for a new (unsaved) connection that is not inheriting port, so switching protocols while editing an existing one never clobbers its stored port.</summary>
    partial void OnSelectedProtocolChanged(ProtocolItem? value)
    {
        if (_existing is null && !IsPortInherited && value is { DefaultPort: > 0 })
            PortText = value.DefaultPort.ToString(CultureInfo.InvariantCulture);
        NotifyInheritancePropertiesChanged();
    }

    partial void OnSelectedFolderChanged(FolderItem? value) => UpdateInheritedFromAncestors();

    partial void OnInheritHostChanged(bool value) => NotifyInheritancePropertiesChanged();

    partial void OnInheritPortChanged(bool value)
    {
        if (!value && string.IsNullOrWhiteSpace(PortText) && SelectedProtocol is { DefaultPort: > 0 } proto)
            PortText = proto.DefaultPort.ToString(CultureInfo.InvariantCulture);
        NotifyInheritancePropertiesChanged();
    }

    partial void OnInheritUsernameChanged(bool value) => NotifyInheritancePropertiesChanged();

    partial void OnInheritCredentialChanged(bool value) => NotifyInheritancePropertiesChanged();

    private void UpdateInheritedFromAncestors()
    {
        var ancestors = ProfileInheritance.GetAncestors(EffectiveParentId, _profilesById, _existing?.Id);
        _inheritedFromAncestors = ProfileInheritance.ResolveFromAncestors(ancestors);
        var version = ++_inheritedCredentialResolutionVersion;
        _inheritedCredentialLabel = null;
        _inheritedCredentialKind = null;
        _inheritedCredentialUsername = null;

        if (_inheritedFromAncestors.Credential is { } inheritedCred)
            ResolveInheritedCredentialLabel(inheritedCred.Value, version);

        NotifyInheritancePropertiesChanged();
    }

    private void ResolveInheritedCredentialLabel(CredentialReference reference, int version)
    {
        var provider = CredentialProviders.FirstOrDefault(p => p.ProviderId == reference.ProviderId);
        if (provider is null)
        {
            _inheritedCredentialLabel = VaultRegistry.MissingProviderLabel(reference.ProviderId);
            return;
        }

        if (provider is ICredentialDescriber describer)
        {
            try
            {
                var match = describer.Describe(reference);
                _inheritedCredentialKind = match?.Kind;
                _inheritedCredentialUsername = match?.Username;
                _inheritedCredentialLabel = match is null
                    ? $"{provider.DisplayName}: (item not found)"
                    : BuildCredentialLabel(provider.DisplayName, match);
            }
            catch
            {
                _inheritedCredentialLabel = $"{provider.DisplayName}: (unable to resolve)";
            }
            return;
        }

        _inheritedCredentialLabel = $"{provider.DisplayName} credential";
        _ = ResolveInheritedCredentialAsync(provider, reference, version);
    }

    private async Task ResolveInheritedCredentialAsync(ICredentialProvider provider, CredentialReference reference, int version)
    {
        CredentialSummary? match = null;
        var failed = false;
        try
        {
            match = await CredentialEntries.FindAsync(provider, reference).ConfigureAwait(false);
        }
        catch
        {
            failed = true;
        }

        await Avalonia.Threading.Dispatcher.UIThread.InvokeAsync(() =>
        {
            if (version != _inheritedCredentialResolutionVersion) return;

            if (failed)
            {
                _inheritedCredentialLabel = $"{provider.DisplayName}: (unable to resolve)";
                _inheritedCredentialKind = null;
                _inheritedCredentialUsername = null;
            }
            else
            {
                _inheritedCredentialKind = match?.Kind;
                _inheritedCredentialUsername = match?.Username;
                _inheritedCredentialLabel = match is null
                    ? $"{provider.DisplayName}: (item not found)"
                    : BuildCredentialLabel(provider.DisplayName, match);
            }

            OnPropertyChanged(nameof(InheritedCredentialPreview));
            OnPropertyChanged(nameof(ShowCredentialWarning));
            OnPropertyChanged(nameof(CredentialWarningText));
            OnPropertyChanged(nameof(UsernamePlaceholder));
        });
    }

    private void NotifyInheritancePropertiesChanged()
    {
        OnPropertyChanged(nameof(IsInFolder));
        OnPropertyChanged(nameof(SupportsUsername));
        OnPropertyChanged(nameof(SupportsCredential));
        OnPropertyChanged(nameof(CanInheritHost));
        OnPropertyChanged(nameof(CanInheritPort));
        OnPropertyChanged(nameof(CanInheritUsername));
        OnPropertyChanged(nameof(CanInheritCredential));
        OnPropertyChanged(nameof(IsHostInherited));
        OnPropertyChanged(nameof(IsPortInherited));
        OnPropertyChanged(nameof(IsUsernameInherited));
        OnPropertyChanged(nameof(IsCredentialInherited));
        OnPropertyChanged(nameof(HostInputText));
        OnPropertyChanged(nameof(PortInputText));
        OnPropertyChanged(nameof(UsernameInputText));
        OnPropertyChanged(nameof(PasswordInputText));
        OnPropertyChanged(nameof(PasswordPlaceholder));
        OnPropertyChanged(nameof(IsHostInheritanceMissing));
        OnPropertyChanged(nameof(IsPortInheritanceMissing));
        OnPropertyChanged(nameof(IsUsernameInheritanceMissing));
        OnPropertyChanged(nameof(IsCredentialInheritanceMissing));
        OnPropertyChanged(nameof(InheritedHostPreview));
        OnPropertyChanged(nameof(InheritedPortPreview));
        OnPropertyChanged(nameof(InheritedUsernamePreview));
        OnPropertyChanged(nameof(InheritedCredentialPreview));
        OnPropertyChanged(nameof(CanBrowseCredential));
        OnPropertyChanged(nameof(ShowOwnCredentialLabel));
        OnPropertyChanged(nameof(ShowCredentialWarning));
        OnPropertyChanged(nameof(CredentialWarningText));
        OnPropertyChanged(nameof(UsernamePlaceholder));
        SaveCommand.NotifyCanExecuteChanged();
    }

    /// <summary>Opens the tunnel list editor via <see cref="OpenTunnelsEditorAsync"/> and replaces the in-memory tunnel set if confirmed.</summary>
    [RelayCommand]
    private async Task EditTunnelsAsync()
    {
        if (OpenTunnelsEditorAsync is null) return;
        var result = await OpenTunnelsEditorAsync(_tunnels).ConfigureAwait(true);
        if (result is not null) _tunnels = result;
    }

    /// <summary>
    /// The connection's address as the dialog has it now, such as <c>ssh://host:22</c>, for a vault that can't list
    /// its entries to look them up by (issue #646). Null without a host.
    /// </summary>
    internal string? CredentialLookupAddress
    {
        get
        {
            var host = (IsHostInherited ? _inheritedFromAncestors.Host?.Value : Host)?.Trim();
            if (string.IsNullOrEmpty(host) || SelectedProtocol is not { } protocol) return null;

            var typed = IsPortInherited ? _inheritedFromAncestors.Port?.Value.ToString(CultureInfo.InvariantCulture) : PortText;
            var port = int.TryParse(typed, out var p) && p is > 0 and <= 65535 ? p : protocol.DefaultPort;
            if (host.Contains(':') && !host.StartsWith('[')) host = $"[{host}]";
            return port > 0 ? $"{protocol.Id}://{host}:{port}" : $"{protocol.Id}://{host}";
        }
    }

    /// <summary>
    /// Opens the credential vault picker via <see cref="OpenCredentialPickerAsync"/> and, if the user
    /// selected an entry, records it as <see cref="_pickedCredential"/> — takes priority over
    /// <see cref="Password"/> in <see cref="SaveAsync"/>. The entry's username is only shown, through
    /// <see cref="UsernamePlaceholder"/>.
    /// </summary>
    [RelayCommand]
    private async Task BrowseCredentialAsync()
    {
        if (OpenCredentialPickerAsync is null) return;
        var result = await OpenCredentialPickerAsync().ConfigureAwait(true);
        if (result is null) return;

        _pickedCredential = new CredentialReference(result.Summary.ProviderId, result.Summary.ItemRef);
        _credentialCleared = false;
        SelectedCredentialKind = result.Summary.Kind;
        SelectedCredentialLabel = BuildCredentialLabel(result.ProviderDisplayName, result.Summary);
        CredentialUsername = result.Summary.Username;
    }

    /// <summary>
    /// Discards a credential picked via <see cref="BrowseCredentialAsync"/>, reverting to whatever's
    /// typed in <see cref="Password"/> — or, when editing a profile with an existing vault-bound
    /// credential (issue #82), records that the user wants that binding removed on save rather than
    /// silently kept (see <see cref="_credentialCleared"/> and <see cref="SaveAsync"/>).
    /// </summary>
    [RelayCommand]
    private void ClearCredential()
    {
        _pickedCredential = null;
        _credentialCleared = true;
        SelectedCredentialLabel = null;
        SelectedCredentialKind = null;
        CredentialUsername = null;
    }

    /// <summary>
    /// E.g. <c>Bitwarden: prod-server (root)</c>, or <c>Bitwarden: deploy key (SSH key)</c> so a bound key is distinguishable
    /// from a password (issue #283). An entry in the store's trash gets <c> (in trash)</c> on the end (issue #485).
    /// </summary>
    internal static string BuildCredentialLabel(string providerDisplayName, CredentialSummary summary)
    {
        var label = summary.Kind == CredentialKind.SshKey
            ? $"{providerDisplayName}: {summary.DisplayName} (SSH key)"
            : string.IsNullOrEmpty(summary.Username)
                ? $"{providerDisplayName}: {summary.DisplayName}"
                : $"{providerDisplayName}: {summary.DisplayName} ({summary.Username})";
        return summary.InTrash ? label + " (in trash)" : label;
    }

    /// <summary>
    /// On load, resolves an already-saved profile's vault-bound credential (<see cref="CredentialReference.ProviderId"/>
    /// + <see cref="CredentialReference.ItemRef"/>, an opaque reference with no cached display name)
    /// back into a human-readable <see cref="SelectedCredentialLabel"/>, the same way a fresh Browse
    /// Vault pick already does (issue #82) — previously this only ever happened for credentials picked
    /// this session, so reopening Edit Connection for an existing vault-bound profile showed no
    /// indication at all of which vault entry it was bound to. Best-effort: if the matching provider
    /// can't be found or the item itself is gone from the vault (deleted externally), falls back to a
    /// label that still names the provider/reference rather than leaving the label blank, which is
    /// exactly the bug being fixed. Setting <see cref="SelectedCredentialLabel"/> also makes the
    /// existing "Clear" button appear (its IsVisible binding already keys off that same property in
    /// NewConnectionWindow.axaml) — no XAML changes needed for that half of the issue.
    /// <para/>
    /// A provider that's an <see cref="ICredentialDescriber"/> (the OS keychain, which can't be browsed) is asked
    /// about the reference instead (issue #405).
    /// </summary>
    private async Task ResolveExistingCredentialLabelAsync()
    {
        if (_existing?.Credential is not { } reference) return;

        var provider = CredentialProviders.FirstOrDefault(p => p.ProviderId == reference.ProviderId);
        if (provider is null)
        {
            SelectedCredentialLabel = VaultRegistry.MissingProviderLabel(reference.ProviderId);
            return;
        }

        try
        {
            var match = await CredentialEntries.FindAsync(provider, reference).ConfigureAwait(true);
            // Browsing can be slow; don't overwrite a pick or a Clear made while it ran.
            if (_pickedCredential is not null || _credentialCleared) return;
            SelectedCredentialKind = match?.Kind;
            CredentialUsername = match?.Username;
            SelectedCredentialLabel = match is null
                ? $"{provider.DisplayName}: (item not found)"
                : BuildCredentialLabel(provider.DisplayName, match);
        }
        catch
        {
            SelectedCredentialLabel = $"{provider.DisplayName}: (unable to resolve)";
        }
    }

    /// <summary>Loads all profiles from the store to populate the folder and jump-host pickers, preselecting the existing profile's folder/jump-host when editing.</summary>
    private async Task LoadFoldersAsync()
    {
        var all = await _store.GetAllAsync().ConfigureAwait(false);
        var byId = all.ToDictionary(p => p.Id);

        var root = new FolderItem(null, "— Root —");
        var items = new List<FolderItem> { root };

        items.AddRange(
            all.Where(p => p.IsFolder)
               .OrderBy(p => BuildFolderPath(p, byId))
               .Select(p => new FolderItem(p.Id, BuildFolderPath(p, byId))));

        var preselect = (_existing?.ParentId ?? _draft?.FolderId) is { } pid
            ? items.FirstOrDefault(f => f.Id == pid) ?? root
            : root;

        var noneJumpHost = new JumpHostItem(null, "— None —");
        var jumpItems = new List<JumpHostItem> { noneJumpHost };
        jumpItems.AddRange(
            all.Where(p => !p.IsFolder && p.ProtocolId == "ssh" && p.Id != _existing?.Id)
               .OrderBy(p => p.Name, StringComparer.OrdinalIgnoreCase)
               .Select(p => new JumpHostItem(p.Id, p.Name)));

        var jumpPreselect = _existing?.Settings.GetJumpHostProfileId() is { } jhId
            ? jumpItems.FirstOrDefault(j => j.Id == jhId) ?? noneJumpHost
            : noneJumpHost;

        await Avalonia.Threading.Dispatcher.UIThread.InvokeAsync(() =>
        {
            _profilesById    = byId;
            Folders          = items;
            SelectedFolder   = preselect;
            JumpHosts        = jumpItems;
            SelectedJumpHost = jumpPreselect;
            UpdateInheritedFromAncestors();
        });
    }

    /// <summary>
    /// Builds a <see cref="ConnectionProfile"/> from the form fields, writes a new password to the
    /// keychain via <see cref="ICredentialWriter"/> if one was entered (otherwise keeps the existing
    /// stored credential when editing), persists the profile, and reloads the connection tree.
    /// </summary>
    [RelayCommand(CanExecute = nameof(CanSave))]
    private async Task SaveAsync()
    {
        var protocolId = SelectedProtocol?.Id ?? "ssh";
        var defaultPort = SelectedProtocol?.DefaultPort is > 0 ? SelectedProtocol.DefaultPort : 22;
        var port = int.TryParse(PortText, out var p) && p is > 0 and <= 65535 ? p : defaultPort;

        var settings = new Dictionary<string, JsonElement>();
        if (!IsUsernameInherited && !string.IsNullOrWhiteSpace(Username) && SupportsUsername)
            settings[ProfileInheritance.UsernameSettingKey] = JsonSerializer.SerializeToElement(Username.Trim());

        if (SupportsShareClipboard && !ShareClipboard)
            settings["shareClipboard"] = JsonSerializer.SerializeToElement(false);

        if (IsRdpSelected)
        {
            if (!string.IsNullOrWhiteSpace(Domain))
                settings["domain"] = JsonSerializer.SerializeToElement(Domain.Trim());

            if (IsScancodeSelected)
            {
                settings["keyboardMode"] = JsonSerializer.SerializeToElement("scancode");
                if (SelectedKeyboardLayout.Value.Length > 0)
                    settings["keyboardLayout"] = JsonSerializer.SerializeToElement(SelectedKeyboardLayout.Value);
            }

            // Sharing at least one folder is what turns drive redirection on; there's no separate
            // master switch. The old redirectDrives/redirectedDrives keys aren't written back, so an
            // edited profile carries only the new shape.
            var shares = RdpDriveShares
                .Where(s => !string.IsNullOrWhiteSpace(s.Path))
                .Select(s => new DriveShareSetting(
                    string.IsNullOrWhiteSpace(s.Name) ? ShareNameFromPath(s.Path) : s.Name.Trim(),
                    s.Path.Trim()))
                .ToList();
            if (shares.Count > 0)
                settings["driveShares"] = JsonSerializer.SerializeToElement(shares, DriveShareJson);
        }
        else if (IsSshSelected)
        {
            if (!string.IsNullOrWhiteSpace(PrivateKeyPath))
                settings["privateKeyPath"] = JsonSerializer.SerializeToElement(PrivateKeyPath.Trim());
            settings.SetTunnels(_tunnels);
            settings.SetJumpHostProfileId(SelectedJumpHost?.Id);
            if (X11Forwarding)
                settings["x11Forwarding"] = JsonSerializer.SerializeToElement(true);
        }
        else if (IsSerialSelected)
        {
            settings["portName"] = JsonSerializer.SerializeToElement(SerialPortName.Trim());
            if (int.TryParse(BaudRateText, out var baud) && baud > 0)
                settings["baudRate"] = JsonSerializer.SerializeToElement(baud);
            if (int.TryParse(DataBitsText, out var dataBits) && dataBits is > 0 and <= 8)
                settings["dataBits"] = JsonSerializer.SerializeToElement(dataBits);
            settings["parity"]   = JsonSerializer.SerializeToElement(SelectedParity);
            settings["stopBits"] = JsonSerializer.SerializeToElement(SelectedStopBits);
            settings["flowControl"] = JsonSerializer.SerializeToElement(SelectedFlowControl.Value);
        }
        else if (IsLocalShellSelected)
        {
            foreach (var (key, value) in new[] { ("shell", ShellProgram), ("arguments", ShellArguments), ("workingDir", ShellWorkingDirectory) })
                if (!string.IsNullOrWhiteSpace(value))
                    settings[key] = JsonSerializer.SerializeToElement(value.Trim());
        }
        else if (IsWebSelected)
        {
            if (OpenExternally)
                settings["openExternally"] = JsonSerializer.SerializeToElement(true);
        }
        // Telnet/raw/rlogin (nothing beyond Host/Port/Username, already set above) fall through
        // here with no extra protocol-specific settings.

        // Universal, not protocol-gated — every connection can override the global MCP policy.
        // "Inherit" means no override, so it's simply omitted rather than stored as a marker value.
        if (SelectedMcpPolicy != "Inherit")
            settings["mcpPolicy"] = JsonSerializer.SerializeToElement(SelectedMcpPolicy);
        if (SelectedOnClose != "Ask")
            settings["onClose"] = JsonSerializer.SerializeToElement(SelectedOnClose);
        if (!IsInheritColorScheme(SelectedColorScheme))
            settings["colorScheme"] = JsonSerializer.SerializeToElement(
                _missingColorScheme is not null && SelectedColorScheme == MissingColorSchemeLabel ? _missingColorScheme : SelectedColorScheme);
        if (SelectedTabColor != "None")
            settings["tabColor"] = JsonSerializer.SerializeToElement(SelectedTabColor);
        settings.SetTabGroup(!IsNewTabGroup ? SelectedTabGroup.Name
            : string.IsNullOrWhiteSpace(NewTabGroupName) ? null
            // Named like a group there is already, it is that group.
            : _tabGroups?.Find(NewTabGroupName)?.Name ?? NewTabGroupName);

        var inherit = InheritanceMask.None;
        if (IsHostInherited)       inherit |= InheritanceMask.Host;
        if (IsPortInherited)       inherit |= InheritanceMask.Port;
        if (IsCredentialInherited) inherit |= InheritanceMask.Credential;
        if (IsUsernameInherited)   inherit |= InheritanceMask.Settings;

        // Read before the profile (which is the existing one, edited in place) takes on the new credential.
        var previousCredential = _existing?.Credential;

        var profile = _existing ?? new ConnectionProfile { Name = "", ProtocolId = protocolId };
        profile.ProtocolId = protocolId;
        profile.Name     = Name.Trim();
        profile.Host     = IsSerialSelected
            ? SerialPortName.Trim()
            : IsHostInherited || IsLocalShellSelected
                ? null
                : Host.Trim();
        profile.Port     = !HasHost || IsPortInherited ? null : port;
        profile.Settings = settings;
        profile.ParentId = EffectiveParentId;
        profile.Inherit  = inherit;

        if (IsCredentialInherited || IsLocalShellSelected)
        {
            profile.Credential = null;
        }
        else if (_pickedCredential is not null)
        {
            profile.Credential = _pickedCredential;
        }
        else if (!string.IsNullOrEmpty(Password) && _credWriter is not null)
        {
            var key = $"PolyTerm/{profile.Id}";
            try
            {
                var credUsername = IsUsernameInherited ? "" : Username.Trim();
                profile.Credential = await _credWriter.WriteAsync(key, credUsername, Password).ConfigureAwait(false);
            }
            catch (Exception ex)
            {
                // Keep the dialog open with the error rather than letting it escape the command - an
                // unhandled exception here terminates the whole app (e.g. a denied keychain prompt).
                await Avalonia.Threading.Dispatcher.UIThread.InvokeAsync(() =>
                    SaveError = $"Couldn't store the password in the OS keychain: {ex.Message}");
                return;
            }
        }
        else if (_credentialCleared)
        {
            // Issue #82: the user explicitly cleared an existing vault-bound credential and didn't
            // pick a new one or type a password - detach it rather than falling through to the
            // "keep existing" branch below, which would otherwise silently re-bind it.
            profile.Credential = null;
        }
        else if (_existing?.Credential is not null && string.IsNullOrEmpty(Password))
        {
            profile.Credential = _existing.Credential;
        }

        await _store.SaveAsync(profile).ConfigureAwait(false);
        SavedProfile = profile;

        // A password in the keychain that this save cleared, inherited over or replaced with a vault entry
        // (issue #617). Only after the save, so that a failed one keeps it.
        await OsKeychainCleanup.ReleaseAsync(_credWriter, _store, previousCredential).ConfigureAwait(false);

        // Saved/RequestClose (which triggers Window.Close()) must run on the UI thread - folded into
        // the same dispatcher call as the tree reload rather than left after it, since resuming after
        // an awaited Dispatcher.UIThread.InvokeAsync call doesn't itself guarantee landing back on the
        // UI thread once earlier awaits in this method (WriteAsync/SaveAsync above) have already
        // hopped off it via ConfigureAwait(false) - confirmed the hard way: this only ever surfaced
        // once a genuinely async ICredentialWriter (the Linux OS-keychain path, which shells out to
        // secret-tool) was exercised; the previous Windows-only implementation completed synchronously
        // and never actually left the UI thread, so the gap was latent until then.
        await Avalonia.Threading.Dispatcher.UIThread.InvokeAsync(async () =>
        {
            if (settings.GetTabGroup() is { } group) _tabGroups?.GetOrCreate(group);
            await _tree.LoadCommand.ExecuteAsync(null);
            Saved = true;
            RequestClose?.Invoke(this, EventArgs.Empty);
        });
    }

    private bool CanSave() =>
        !string.IsNullOrWhiteSpace(Name) &&
        (IsSerialSelected
            ? !string.IsNullOrWhiteSpace(SerialPortName)
            : IsLocalShellSelected
                ? !HasShellPlaceholder
                : (IsHostInherited || !string.IsNullOrWhiteSpace(Host))) &&
        SelectedProtocol is { IsAvailable: true };

    private sealed record DriveShareSetting(string Name, string Path);

    private static readonly JsonSerializerOptions DriveShareJson = new(JsonSerializerDefaults.Web);

    /// <summary>Adds a folder chosen in the folder picker, named after the folder.</summary>
    [RelayCommand]
    private async Task AddRdpDriveShareAsync()
    {
        if (PickFolderAsync is null) return;
        if (await PickFolderAsync() is { Length: > 0 } path)
            AddRdpDriveShare(path, ShareNameFromPath(path));
    }

    /// <summary>Shares the user's home folder as "Home", unless it's already in the list.</summary>
    [RelayCommand(CanExecute = nameof(CanShareHomeFolder))]
    private void ShareHomeFolder()
    {
        var home = HomeFolder;
        if (!string.IsNullOrEmpty(home))
            AddRdpDriveShare(home, "Home");
    }

    private bool CanShareHomeFolder() =>
        !string.IsNullOrEmpty(HomeFolder) && !RdpDriveShares.Any(s => SamePath(s.Path, HomeFolder));

    private static string HomeFolder => Environment.GetFolderPath(Environment.SpecialFolder.UserProfile);

    /// <summary>Adds a share unless that folder is already shared; the name gets a numeric suffix if another share already uses it, since two shares with one name would collide on the remote side.</summary>
    internal void AddRdpDriveShare(string path, string name)
    {
        if (RdpDriveShares.Any(s => SamePath(s.Path, path))) return;
        RdpDriveShares.Add(new RdpDriveShareItem(UniqueShareName(name), path, RemoveRdpDriveShare));
    }

    private void RemoveRdpDriveShare(RdpDriveShareItem item) => RdpDriveShares.Remove(item);

    private void OnRdpDriveSharesChanged(object? sender, NotifyCollectionChangedEventArgs e)
    {
        OnPropertyChanged(nameof(HasNoRdpDriveShares));
        ShareHomeFolderCommand.NotifyCanExecuteChanged();
    }

    private string UniqueShareName(string name)
    {
        var candidate = name;
        for (var n = 2; RdpDriveShares.Any(s => string.Equals(s.Name, candidate, StringComparison.OrdinalIgnoreCase)); n++)
            candidate = $"{name}{n}";
        return candidate;
    }

    private static bool SamePath(string a, string b) =>
        string.Equals(a.Trim().TrimEnd('/', '\\'), b.Trim().TrimEnd('/', '\\'),
            OperatingSystem.IsLinux() ? StringComparison.Ordinal : StringComparison.OrdinalIgnoreCase);

    /// <summary>
    /// The profile's shares: <c>driveShares</c> if present, otherwise the old checklist's
    /// <c>redirectedDrives</c> roots migrated to named shares (<c>C:\</c> → <c>C</c>), unless
    /// <c>redirectDrives</c> is explicitly false. Mirrors how <c>RdpDriveShares</c> in
    /// PolyTerm.Protocols.RdpFreerdp reads the same settings at connect time.
    /// </summary>
    internal static IReadOnlyList<(string Name, string Path)> ReadRdpDriveShares(Dictionary<string, JsonElement> settings)
    {
        var result = new List<(string Name, string Path)>();
        if (settings.TryGetValue("driveShares", out var shares) && shares.ValueKind == JsonValueKind.Array)
        {
            foreach (var item in shares.EnumerateArray())
            {
                if (item.ValueKind != JsonValueKind.Object) continue;
                var path = GetProperty(item, "path");
                if (string.IsNullOrWhiteSpace(path)) continue;
                var name = GetProperty(item, "name");
                result.Add((string.IsNullOrWhiteSpace(name) ? ShareNameFromPath(path) : name.Trim(), path));
            }
            return result;
        }

        if (settings.TryGetValue("redirectDrives", out var enabled) && enabled.ValueKind == JsonValueKind.False)
            return result;

        foreach (var drive in GetStringArraySetting(settings, "redirectedDrives"))
            result.Add((ShareNameFromPath(drive), drive));
        return result;

        static string? GetProperty(JsonElement obj, string name) =>
            obj.TryGetProperty(name, out var v) && v.ValueKind == JsonValueKind.String ? v.GetString() : null;
    }

    /// <summary>Default share name for a folder: the drive letter for a Windows drive root, "root" for <c>/</c>, otherwise the folder's own name.</summary>
    internal static string ShareNameFromPath(string path)
    {
        var trimmed = path.Trim();
        if (trimmed.Length >= 2 && char.IsAsciiLetter(trimmed[0]) && trimmed[1] == ':'
            && trimmed[2..].Trim('\\', '/').Length == 0)
            return char.ToUpperInvariant(trimmed[0]).ToString();

        var withoutTrailing = trimmed.TrimEnd('\\', '/');
        if (withoutTrailing.Length == 0)
            return "root";

        var lastSeparator = withoutTrailing.LastIndexOfAny(['\\', '/']);
        return lastSeparator < 0 ? withoutTrailing : withoutTrailing[(lastSeparator + 1)..];
    }

    private static string? GetSetting(Dictionary<string, JsonElement> s, string key) =>
        s.TryGetValue(key, out var v) && v.ValueKind == JsonValueKind.String ? v.GetString() : null;

    private static IReadOnlyList<string> GetStringArraySetting(Dictionary<string, JsonElement> s, string key)
    {
        if (!s.TryGetValue(key, out var v) || v.ValueKind != JsonValueKind.Array) return [];
        var result = new List<string>();
        foreach (var item in v.EnumerateArray())
            if (item.ValueKind == JsonValueKind.String && item.GetString() is { Length: > 0 } str)
                result.Add(str);
        return result;
    }

    private static int? GetNumberSetting(Dictionary<string, JsonElement> s, string key) =>
        s.TryGetValue(key, out var v) && v.ValueKind == JsonValueKind.Number ? v.GetInt32() : null;

    private static bool GetBoolSetting(Dictionary<string, JsonElement> s, string key) =>
        s.TryGetValue(key, out var v) && v.ValueKind is JsonValueKind.True or JsonValueKind.False && v.GetBoolean();

    private static string BuildFolderPath(ConnectionProfile folder,
                                          IReadOnlyDictionary<Guid, ConnectionProfile> byId)
    {
        var parts = new List<string>();
        var seen = new HashSet<Guid>();
        var current = folder;
        while (current is not null && seen.Add(current.Id))
        {
            parts.Insert(0, current.Name);
            current = current.ParentId.HasValue && byId.TryGetValue(current.ParentId.Value, out var p) ? p : null;
        }
        return string.Join(" / ", parts);
    }
}
