using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using Microsoft.Extensions.Logging;
using PolyTerm.App.Recording;
using PolyTerm.App.Surfaces.Framebuffer;
using PolyTerm.Engine;

namespace PolyTerm.App.ViewModels;

/// <summary>
/// Represents one open session tab in the main window: wraps an <see cref="IProtocolSession"/>,
/// tracks its connection-state title and OSC title, hosts an optional SFTP panel, and manages
/// optional output recording.
/// </summary>
public sealed partial class SessionTabViewModel : ViewModelBase, IDisposable
{
    private readonly IProtocolSession _session;

    // Profile-name + connection-state label (e.g. "server (connecting…)")
    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(Title))]
    [NotifyPropertyChangedFor(nameof(AccessibleName))]
    private string _connectionTitle;

    // OSC 0/1/2 title received from the remote process via TerminalSurface.EmulatorTitle binding.
    // Overrides ConnectionTitle while non-empty; cleared when the session disconnects.
    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(Title))]
    [NotifyPropertyChangedFor(nameof(AccessibleName))]
    private string _oscTitle = "";

    [ObservableProperty] private bool _isActive;
    [ObservableProperty] private bool _isBusy;

    /// <summary>Whether the session is currently <see cref="SessionState.Connected"/> - counted in the status bar.</summary>
    [ObservableProperty] private bool _isConnected;

    /// <summary>
    /// Message from the most recent <see cref="IProtocolSession.ErrorOccurred"/>, or null if none has
    /// fired yet. Previously a Faulted session only changed the tab title to "✗" with no way to see
    /// why — this is shown as the tab's tooltip so the actual error is at least reachable by hovering.
    /// </summary>
    [ObservableProperty] private string? _lastErrorMessage;

    // The most recent terminal the session had, so one can be kept on show after the session lets go of it.
    private ITerminalChannel? _lastTerminal;
    private ITerminalChannel? _endedTerminal;

    /// <summary>
    /// True once the session ended on its own and the tab was kept open (issue #351). The tab then shows the last
    /// output read-only, with <see cref="EndedReason"/> and Reconnect and Close buttons.
    /// </summary>
    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(EndedReason))]
    [NotifyPropertyChangedFor(nameof(Terminal))]
    [NotifyPropertyChangedFor(nameof(DisplayTerminal))]
    [NotifyPropertyChangedFor(nameof(CanOpenSftp))]
    [NotifyPropertyChangedFor(nameof(SftpUnavailableReason))]
    [NotifyPropertyChangedFor(nameof(SftpToolTip))]
    private bool _isEnded;

    /// <summary>
    /// Why the session ended, for the bar over an ended tab: the error that ended it if there was one, otherwise
    /// that it ended. Empty while the session is still going.
    /// </summary>
    public string EndedReason =>
        !IsEnded ? "" :
        !string.IsNullOrEmpty(LastErrorMessage) ? LastErrorMessage :
        _session.State == SessionState.Faulted ? "The connection was lost." :
        "The session ended.";

    partial void OnLastErrorMessageChanged(string? value)
    {
        OnPropertyChanged(nameof(EndedReason));
        OnPropertyChanged(nameof(AccessibleName));
    }

    /// <summary>
    /// Whether reconnecting opens the profile by id (saved) or from the profile as it stands (opened
    /// directly, such as a local shell or Quick Connect). Set by the view model that made the tab.
    /// </summary>
    public bool IsSavedProfile { get; init; } = true;

    /// <summary>
    /// Set by <c>MainViewModel</c> when it makes the tab: opens a fresh session from the same profile and puts it where
    /// this tab was. Without it (a tab made in isolation by a test) Reconnect does nothing.
    /// </summary>
    public Func<SessionTabViewModel, Task>? OnReconnectRequested { get; set; }

    /// <summary>Opens a new session from this ended tab's profile, in its place. While it runs the button is disabled.</summary>
    [RelayCommand]
    private async Task ReconnectAsync()
    {
        if (OnReconnectRequested is not null)
            await OnReconnectRequested(this).ConfigureAwait(false);
    }

    /// <summary>
    /// Marks the session as ended and keeps this tab on show (issue #351). Called on the UI thread, by the view
    /// model, only for a terminal session that ended on its own.
    /// </summary>
    public void MarkEnded()
    {
        _endedTerminal ??= _session.Terminal ?? _lastTerminal;
        IsEnded = true;
        IsConnected = false;
        StopRecording();

        // Nothing to browse any more.
        SftpPanelOpen = false;
        if (_sftpBrowser is not null)
        {
            _sftpBrowser.Dispose();
            _sftpBrowser = null;
            OnPropertyChanged(nameof(SftpBrowser));
        }
    }

    /// <summary>
    /// True once a native-host session (RDP today) has confirmed the connected server doesn't
    /// support live resolution renegotiation — the desktop is letterboxed (scaled to fit, not
    /// actually resized) instead. Null/false-by-default until <see cref="INativeHostChannel.ResizeAsync"/>
    /// has actually been attempted at least once (i.e. the user has resized the tab), since there's no
    /// way to know ahead of time without trying — see docs/todos.md's RDP section.
    /// </summary>
    [ObservableProperty] private bool _liveResizeUnsupported;

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(IsRecordingActive))]
    [NotifyPropertyChangedFor(nameof(AccessibleName))]
    private bool _isRecording;

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(IsRecordingActive))]
    [NotifyPropertyChangedFor(nameof(AccessibleName))]
    private bool _isRecordingPaused;

    /// <summary>True while recording and not paused — i.e. when the "Pause Recording" action (as opposed to "Resume Recording") should be shown.</summary>
    public bool IsRecordingActive => IsRecording && !IsRecordingPaused;

    private ISessionRecorder? _recorder;

    /// <summary>What the program in the terminal says it is doing (issue #869).</summary>
    public TabStatus Status { get; }

    /// <summary>Set by <c>MainViewModel</c>: whether this tab is the active one, in a window that is in front.</summary>
    public Func<SessionTabViewModel, bool>? OnIsLookedAt { get; init; }

    internal bool IsLookedAt => OnIsLookedAt?.Invoke(this) == true;

    // Queued behind the tab's first layout, so that a tab that is shown straight away gets its emulator from its
    // surface, at the right size. One opened in the background gets it here, or its program's questions would wait
    // until the tab is shown.
    private void FollowStatus() => Avalonia.Threading.Dispatcher.UIThread.Post(() =>
    {
        if (!_disposed && Terminal is { } terminal) Status.Follow(terminal);
    }, Avalonia.Threading.DispatcherPriority.Background);

    private bool _disposed;

    /// <summary>
    /// Shown in the tab header and status bar. A name the user gave the tab wins; otherwise the OSC title
    /// when set, falling back to the connection-state label.
    /// </summary>
    public string Title =>
        !string.IsNullOrWhiteSpace(CustomTitle) ? CustomTitle :
        string.IsNullOrEmpty(OscTitle) ? ConnectionTitle : OscTitle;

    /// <summary>Screen-reader name for this session's tab (issue #660).</summary>
    public string AccessibleName
    {
        get
        {
            var parts = new List<string>(5) { Title };
            if (Status.Words is { } status) parts.Add(status);
            if (Group is { } group) parts.Add($"group {group.Name}");
            if (IsRecordingActive) parts.Add("recording");
            else if (IsRecordingPaused) parts.Add("recording paused");
            if (!string.IsNullOrWhiteSpace(LastErrorMessage)) parts.Add(LastErrorMessage);
            return string.Join(", ", parts);
        }
    }

    public override string ToString() => AccessibleName;

    /// <summary>Name the user gave this tab (right-click → Rename, or double-click the header); null/empty means automatic.</summary>
    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(Title))]
    [NotifyPropertyChangedFor(nameof(AccessibleName))]
    private string? _customTitle;

    /// <summary>
    /// <see cref="TabColors"/> name for the header text, or null for the theme default. Starts from the
    /// connection's "tabColor" setting; right-click the tab to change it for this tab only.
    /// </summary>
    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(TabColorKey))]
    [NotifyPropertyChangedFor(nameof(HasTabColor))]
    private string? _tabColor;

    /// <summary>The colour token for <see cref="TabColor"/>, or null for the theme default.</summary>
    public string? TabColorKey => TabColors.ResourceKey(TabColor);

    public bool HasTabColor => TabColorKey is not null;

    /// <summary>Sets <see cref="TabColor"/>; an unknown name or null resets to the theme default.</summary>
    [RelayCommand]
    private void SetTabColor(string? name) => TabColor = TabColors.Normalize(name);

    private TabGroup? _group;

    /// <summary>The tab group this tab is in, or null (issue #723). Set by <see cref="TabGroups"/>, which keeps a group's tabs together.</summary>
    public TabGroup? Group
    {
        get => _group;
        internal set
        {
            if (_group == value) return;
            if (_group is not null) _group.PropertyChanged -= OnGroupPropertyChanged;
            _group = value;
            if (_group is not null) _group.PropertyChanged += OnGroupPropertyChanged;
            OnPropertyChanged();
            OnPropertyChanged(nameof(AccessibleName));
        }
    }

    /// <summary>True on the first of its group's tabs, which shows the group's name. Kept by <see cref="TabGroups"/>.</summary>
    [ObservableProperty] private bool _isFirstInGroup;

    /// <summary>
    /// True once the user has moved or regrouped this tab by hand (<see cref="TabGroups.MoveTab"/> or
    /// <see cref="TabGroups.SetGroup"/>), so late-arriving tabs from an "Open All in Tab Group" batch leave it where
    /// it was put (issue #822).
    /// </summary>
    internal bool MovedByHand { get; set; }

    private void OnGroupPropertyChanged(object? sender, System.ComponentModel.PropertyChangedEventArgs e)
    {
        if (e.PropertyName == nameof(TabGroup.Name)) OnPropertyChanged(nameof(AccessibleName));
    }

    private SftpBrowserViewModel? _sftpBrowser;
    public SftpBrowserViewModel? SftpBrowser => _sftpBrowser;
    public bool CanOpenSftp => !IsEnded && _session.FileTransfer is not null;

    /// <summary>
    /// Why SFTP is unavailable for this session (the session's
    /// <see cref="IProtocolSession.FileTransferUnavailableReason"/>), or null when it is available or
    /// the protocol never offers it. Shown as the disabled SFTP controls' tooltip.
    /// </summary>
    public string? SftpUnavailableReason => CanOpenSftp ? null : _session.FileTransferUnavailableReason;

    /// <summary>Tooltip for the SFTP ribbon button: the reason it is disabled, if any, otherwise its label.</summary>
    public string SftpToolTip => SftpUnavailableReason ?? "Toggle SFTP Panel";

    /// <summary>True for graphical-desktop sessions (RDP/VNC) — the only kinds where Ctrl+Alt+Del is meaningful.</summary>
    public bool CanSendCtrlAltDelete => _session.Framebuffer is not null || _session.NativeHost is not null;

    /// <summary>
    /// Dispatches to whichever channel this session actually has — capability-scoped the same way
    /// <c>McpBridgeService</c>'s <c>FramebufferTools</c> already are (VNC first, then RDP), rather than
    /// needing the caller to know or care which kind of graphical session this tab holds.
    /// </summary>
    public async Task SendCtrlAltDeleteAsync()
    {
        if (_session.Framebuffer is { } framebuffer)
            await framebuffer.SendCtrlAltDeleteAsync().ConfigureAwait(false);
        else if (_session.NativeHost is { } nativeHost)
            await nativeHost.SendCtrlAltDeleteAsync().ConfigureAwait(false);
    }

    [ObservableProperty] private bool _sftpPanelOpen;

    /// <summary>Opens or closes the SFTP panel, lazily creating <see cref="SftpBrowser"/> on first open.</summary>
    public void ToggleSftpPanel()
    {
        if (!CanOpenSftp) return;
        if (!SftpPanelOpen)
        {
            if (_sftpBrowser is null)
            {
                _sftpBrowser = new SftpBrowserViewModel(_session.FileTransfer!);
                OnPropertyChanged(nameof(SftpBrowser));
            }
            SftpPanelOpen = true;
        }
        else
        {
            SftpPanelOpen = false;
        }
    }

    public Guid SessionId => _session.SessionId;
    public SurfaceKind Surface { get; }
    /// <summary>The terminal to send input to: null once the session has ended (see <see cref="DisplayTerminal"/>).</summary>
    public ITerminalChannel? Terminal => IsEnded ? null : _session.Terminal;

    /// <summary>
    /// The terminal the surface shows. Same as <see cref="Terminal"/> while the session lives; once it has ended
    /// (issue #351) it is the last channel the session had, kept so the screen and scrollback stay on show. Its
    /// emulator belongs to the channel, so holding the channel is all it takes.
    /// </summary>
    public ITerminalChannel? DisplayTerminal => IsEnded ? _endedTerminal : _session.Terminal;
    public INativeHostChannel? NativeHost => _session.NativeHost;
    public IFramebufferChannel? Framebuffer => _session.Framebuffer;
    public IWebChannel? Web => _session.Web;

    /// <summary>The profile this session was opened from — used e.g. by macro variable expansion.</summary>
    public ConnectionProfile Profile => _session.Profile;

    /// <summary>The username the session signed in with, if any — used by macro variable expansion.</summary>
    public string? LoginUsername => _session.LoginUsername;

    public SessionTabViewModel(IProtocolSession session)
    {
        _session        = session;
        _lastTerminal   = session.Terminal;
        _connectionTitle = session.Profile.Name;
        ProtocolIcon    = ProtocolIcon.For(session.Profile.ProtocolId);
        _isConnected     = session.State == SessionState.Connected;
        _tabColor        = session.Profile.Settings.TryGetValue("tabColor", out var tabColor)
                           && tabColor.ValueKind == System.Text.Json.JsonValueKind.String
            ? TabColors.Normalize(tabColor.GetString())
            : null;
        Surface         = session.NativeHost is not null ? SurfaceKind.NativeHost
            : session.Framebuffer is not null ? SurfaceKind.Framebuffer
            : session.Web is not null ? SurfaceKind.WebView
            : session.Terminal is not null ? SurfaceKind.Terminal
            : SurfaceKind.External;

        Status = new TabStatus(() => IsLookedAt);
        Status.PropertyChanged += (_, _) => OnPropertyChanged(nameof(AccessibleName));
        FollowStatus();

        session.StateChanged   += OnStateChanged;
        session.ErrorOccurred  += OnErrorOccurred;
        if (session.NativeHost is not null)
            session.NativeHost.SupportsLiveResizeChanged += OnSupportsLiveResizeChanged;

        if (session.Framebuffer is { SharesClipboard: true } framebuffer)
            ClipboardSync = new ClipboardSync(framebuffer,
                App.Services?.GetService(typeof(ILogger<ClipboardSync>)) as ILogger);
    }

    /// <summary>
    /// Text clipboard sync for this session (issue #391), or null if it doesn't share the clipboard. Kept
    /// here rather than on the view, which only exists while its tab is showing.
    /// </summary>
    public ClipboardSync? ClipboardSync { get; }

    private void OnErrorOccurred(object? sender, SessionErrorEventArgs e) =>
        Avalonia.Threading.Dispatcher.UIThread.Post(() => LastErrorMessage = e.Exception.Message);

    private void OnSupportsLiveResizeChanged(object? sender, EventArgs e) =>
        Avalonia.Threading.Dispatcher.UIThread.Post(() =>
            LiveResizeUnsupported = NativeHost?.SupportsLiveResize == false);

    /// <summary>
    /// The protocol's icon for the tab header, which only some icon sets show (issue #451). Set by
    /// <c>MainViewModel</c> from the protocol's descriptor; a tab made without one goes by the protocol ID.
    /// </summary>
    public ProtocolIcon ProtocolIcon { get; init; }

    /// <summary>
    /// Set by <c>MainViewModel</c> when this tab is created (issue #77 Phase 1) so the "✕" button
    /// routes through the On-Close (Ask/Close/Detach) decision instead of always disconnecting
    /// outright. Falls back to a direct disconnect if left unset - e.g. a <see cref="SessionTabViewModel"/>
    /// constructed in isolation by a test, where there's no owning <c>MainViewModel</c> to delegate to.
    /// </summary>
    public Func<SessionTabViewModel, Task>? OnCloseRequested { get; set; }

    /// <summary>Routes to <see cref="OnCloseRequested"/> if wired (the normal case); otherwise disconnects the underlying session directly. Either way, tab removal itself happens elsewhere - via <c>MainViewModel</c>'s own Close/Detach handling, not this method.</summary>
    [RelayCommand]
    public async Task CloseAsync()
    {
        if (OnCloseRequested is not null)
        {
            await OnCloseRequested(this).ConfigureAwait(false);
            return;
        }
        IsBusy = true;
        try { await _session.DisconnectAsync().ConfigureAwait(false); }
        finally { IsBusy = false; }
    }

    /// <summary>
    /// Updates <see cref="ConnectionTitle"/> for the new state and, on a reconnect cycle
    /// (transition into <see cref="SessionState.Reconnecting"/>, or out of it into
    /// <see cref="SessionState.Connected"/>), re-raises <see cref="ObservableObject.PropertyChanged"/>
    /// for <see cref="Terminal"/> and <see cref="CanOpenSftp"/>. This is necessary because the
    /// underlying <see cref="ITerminalChannel"/>/<see cref="IFileTransferChannel"/> instances are
    /// swapped out for fresh ones on reconnect, so bound views must be told to re-read them even
    /// though the properties' identity (not just value) changed. The SFTP browser is torn down when
    /// reconnecting starts and rebuilt (if the panel was open) once the session is connected again.
    /// An active recording is rebound to the fresh channel the same way, rather than being dropped.
    /// </summary>
    private void OnStateChanged(object? sender, SessionStateChangedEventArgs e)
    {
        // Taken here, on the thread that changed the state, because a session lets go of its terminal soon
        // after it faults (SSH does). An ended tab keeps showing the last one.
        if (_session.Terminal is { } live) _lastTerminal = live;
        if (e.Current is SessionState.Faulted or SessionState.Closed)
            _endedTerminal = _session.Terminal ?? _lastTerminal;

        Avalonia.Threading.Dispatcher.UIThread.Post(() =>
        {
            ConnectionTitle = e.Current switch
            {
                SessionState.Connecting   => $"{_session.Profile.Name} (connecting…)",
                SessionState.Reconnecting => $"{_session.Profile.Name} (reconnecting…)",
                SessionState.Faulted      => $"{_session.Profile.Name} ✗",
                SessionState.Closed       => $"{_session.Profile.Name} (closed)",
                _                         => _session.Profile.Name,
            };

            IsConnected = e.Current == SessionState.Connected;
            if (e.Current is SessionState.Faulted or SessionState.Closed or SessionState.Reconnecting) Status.SessionEnded();
            else FollowStatus();

            // Drop the OSC title when the session ends so the state label is visible
            if (e.Current is SessionState.Faulted or SessionState.Closed)
                OscTitle = "";

            // A prior error stops being relevant once the session is healthy again — a fresh connect
            // or a successful reconnect both mean whatever LastErrorMessage described is now resolved.
            if (e.Current == SessionState.Connected)
                LastErrorMessage = null;

            // Detach the UI from the dying channel immediately, and reattach to the fresh one
            // once reconnected — TerminalSurface.Reattach already tolerates a null Channel.
            if (e.Current == SessionState.Reconnecting ||
                (e.Previous == SessionState.Reconnecting && e.Current == SessionState.Connected))
            {
                OnPropertyChanged(nameof(Terminal));
                OnPropertyChanged(nameof(DisplayTerminal));
                OnPropertyChanged(nameof(CanOpenSftp));
                OnPropertyChanged(nameof(SftpUnavailableReason));
                OnPropertyChanged(nameof(SftpToolTip));

                if (e.Current == SessionState.Connected && SftpPanelOpen && _session.FileTransfer is not null)
                {
                    _sftpBrowser = new SftpBrowserViewModel(_session.FileTransfer);
                    OnPropertyChanged(nameof(SftpBrowser));
                }
                else if (e.Current == SessionState.Reconnecting)
                {
                    _sftpBrowser?.Dispose();
                    _sftpBrowser = null;
                    OnPropertyChanged(nameof(SftpBrowser));
                }

                // An active recording was tailing the old (now-dead) channel — point it at the
                // fresh one so it keeps going instead of silently going stale.
                if (e.Current == SessionState.Connected && IsRecording && _recorder is not null && Terminal is not null)
                    _recorder.Rebind(Terminal);
            }
        });
    }

    /// <summary>Starts writing terminal output to <paramref name="path"/>.</summary>
    /// <param name="asciicast">True for asciicast v2 (.cast), false for raw bytes (.log).</param>
    /// <param name="cols">Terminal width at recording start (used in asciicast header).</param>
    /// <param name="rows">Terminal height at recording start (used in asciicast header).</param>
    public void StartRecording(string path, bool asciicast, int cols = 80, int rows = 24)
    {
        if (IsRecording || Terminal is null) return;
        _recorder = asciicast
            ? new AsciicastRecorder(path, Terminal, cols, rows, ConnectionTitle)
            : new RawSessionRecorder(path, Terminal);
        IsRecording = true;
    }

    public void StopRecording()
    {
        _recorder?.Dispose();
        _recorder          = null;
        IsRecording        = false;
        IsRecordingPaused  = false;
    }

    /// <summary>Pauses an active recording — the output file stops receiving new data (e.g. before running a sensitive command) but keeps its position/timing so <see cref="ResumeRecording"/> continues rather than restarting.</summary>
    public void PauseRecording()
    {
        if (_recorder is null || IsRecordingPaused) return;
        _recorder.Pause();
        IsRecordingPaused = true;
    }

    /// <summary>Resumes a paused recording.</summary>
    public void ResumeRecording()
    {
        if (_recorder is null || !IsRecordingPaused) return;
        _recorder.Resume();
        IsRecordingPaused = false;
    }

    /// <summary>Stops any active recording, closes any open SFTP edit sessions, and unsubscribes from the session's state-change event.</summary>
    public void Dispose()
    {
        _disposed = true;
        Status.Dispose();
        StopRecording();
        if (_group is not null) _group.PropertyChanged -= OnGroupPropertyChanged;
        ClipboardSync?.Dispose();
        _sftpBrowser?.Dispose();
        _session.StateChanged  -= OnStateChanged;
        _session.ErrorOccurred -= OnErrorOccurred;
        if (_session.NativeHost is not null)
            _session.NativeHost.SupportsLiveResizeChanged -= OnSupportsLiveResizeChanged;
    }
}
