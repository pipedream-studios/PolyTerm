using System.Collections.ObjectModel;
using System.Text.Json;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using PolyTerm.App.Surfaces.Terminal;
using PolyTerm.Engine;

namespace PolyTerm.App.ViewModels;

/// <summary>Outcome of <see cref="MainViewModel.ConfirmCloseAsync"/>'s "On Close = Ask" prompt (issue #77 Phase 1).</summary>
public enum CloseSessionChoice { Close, Detach, Cancel }

/// <summary>A detached-but-still-live session, shown in the reattach picker (issue #77 Phase 1).</summary>
public sealed record DetachedSessionItem(Guid SessionId, string DisplayName)
{
    /// <summary>The tab group its tab was in, which it goes back to (issue #723).</summary>
    internal TabGroup? Group { get; init; }

    public override string ToString() => DisplayName;
}

/// <summary>
/// The main window's view model: owns the open session tabs, the connection tree, input broadcast
/// across tabs, and transient banners for connection errors and import results.
/// </summary>
public sealed partial class MainViewModel : ViewModelBase
{
    private readonly ISessionManager _sessions;

    [ObservableProperty] private ObservableCollection<SessionTabViewModel> _tabs = [];
    [ObservableProperty] private SessionTabViewModel? _activeTab;

    /// <summary>
    /// Sessions that survived their tab closing (issue #77 Phase 1 — "On Close" = Detach) and can be
    /// reopened as a tab again via <see cref="ReattachAsync"/>. Maintained explicitly alongside
    /// <see cref="Tabs"/>, not recomputed from <see cref="ISessionManager.ActiveSessions"/> on every
    /// access — same "own the collection, update it at the specific points it changes" convention
    /// already used for <see cref="Tabs"/> itself.
    /// </summary>
    [ObservableProperty] private ObservableCollection<DetachedSessionItem> _detachedSessions = [];

    /// <summary>
    /// Opens <see cref="Views.CloseSessionDialog"/> and returns the user's choice - set by
    /// <c>MainWindow.OnDataContextChanged</c>, since the ViewModel itself can't own a Window reference
    /// (same pattern as <see cref="NewConnectionViewModel.OpenCredentialPickerAsync"/>). Null in
    /// contexts with no view wired up (e.g. headless tests) - treated as "Cancel" by
    /// <see cref="CloseTabAsync"/> rather than crashing.
    /// </summary>
    public Func<string, Task<CloseSessionChoice>>? ConfirmCloseAsync { get; set; }

    /// <summary>Opens a picker over <see cref="DetachedSessions"/> and returns the chosen one, or null if cancelled/empty. Same View-wiring pattern as <see cref="ConfirmCloseAsync"/>.</summary>
    public Func<IReadOnlyList<DetachedSessionItem>, Task<DetachedSessionItem?>>? PickDetachedSessionAsync { get; set; }

    /// <summary>
    /// Keeps a terminal tab open, read-only, when its session ends on its own (View → Keep Ended Sessions Open, issue
    /// #351): with its output, why it ended, and Reconnect and Close buttons. A session the user closes (the tab's ✕, an
    /// MCP close) still takes its tab with it, as do graphical and web sessions, which have no scrollback to keep. Set by
    /// the main window from the saved setting. Off, tabs close as they always did.
    /// </summary>
    [ObservableProperty] private bool _keepEndedTabsOpen;

    /// <summary>
    /// How many sessions quitting would end (issue #701). Detached ones count, as they end just the same, and so does
    /// one that is reconnecting. One still connecting for the first time, or already closing, doesn't.
    /// </summary>
    public int OpenSessionCount =>
        _sessions.ActiveSessions.Count(s => s.State is SessionState.Connected or SessionState.Reconnecting);

    // Whether each open session came from a saved profile, so a tab can reconnect the right way (issue #351).
    private readonly System.Collections.Concurrent.ConcurrentDictionary<Guid, bool> _sessionIsSaved = new();

    // Pending tab-group overrides for connections being opened via "Open All in Tab Group" (issue #726), keyed by
    // profile id. OnSessionOpened dequeues the oldest entry synchronously before posting to the UI thread, so tabs
    // join the folder's group directly without ever touching their saved default group.
    private readonly object _pendingGroupLock = new();
    private readonly Dictionary<Guid, LinkedList<PendingTabGroup>> _pendingTabGroups = [];

    private sealed class FolderGroupBatch(string folderName)
    {
        public string FolderName { get; } = folderName;
        // UI thread only once accessed from OnSessionOpened's UI post.
        public TabGroup? Group { get; set; }
        public Dictionary<SessionTabViewModel, int> PlacedOrders { get; } = [];
        public SessionTabViewModel? ActivatedTab { get; set; }
        public int ActivatedOrder { get; set; } = int.MaxValue;
        private int _hasFailure;
        public bool HasFailure => Volatile.Read(ref _hasFailure) != 0;
        public void MarkFailure() => Interlocked.Exchange(ref _hasFailure, 1);
    }

    private sealed class PendingTabGroup(FolderGroupBatch batch, int order)
    {
        public FolderGroupBatch Batch { get; } = batch;
        public int Order { get; } = order;
    }

    private sealed class FolderTabGroupScope(MainViewModel owner, FolderGroupBatch batch) : IFolderTabGroupScope
    {
        public IDisposable Track(Guid profileId, int order) => owner.TrackFolderTabGroup(profileId, batch, order);
        public void MarkFailure() => batch.MarkFailure();
    }

    private IDisposable TrackFolderTabGroup(Guid profileId, FolderGroupBatch batch, int order)
    {
        var entry = new LinkedListNode<PendingTabGroup>(new PendingTabGroup(batch, order));
        lock (_pendingGroupLock)
        {
            if (!_pendingTabGroups.TryGetValue(profileId, out var list))
            {
                list = new LinkedList<PendingTabGroup>();
                _pendingTabGroups[profileId] = list;
            }
            list.AddLast(entry);
        }
        return new ConnectingToken(() => RemovePendingTabGroup(profileId, entry));
    }

    private void RemovePendingTabGroup(Guid profileId, LinkedListNode<PendingTabGroup> entry)
    {
        lock (_pendingGroupLock)
        {
            if (entry.List is { } list)
            {
                list.Remove(entry);
                if (list.Count == 0) _pendingTabGroups.Remove(profileId);
            }
        }
    }

    private PendingTabGroup? DequeuePendingTabGroup(Guid profileId)
    {
        lock (_pendingGroupLock)
        {
            if (!_pendingTabGroups.TryGetValue(profileId, out var list) || list.First is not { } first)
                return null;
            list.RemoveFirst();
            if (list.Count == 0) _pendingTabGroups.Remove(profileId);
            return first.Value;
        }
    }

    private TabGroup ResolveBatchGroup(FolderGroupBatch batch)
    {
        if (batch.Group is null)
            return batch.Group = Groups.GetOrCreate(batch.FolderName);
        return Groups.All.Contains(batch.Group) ? batch.Group : batch.Group = Groups.Restore(batch.Group);
    }

    private SessionTabViewModel? FindBatchInsertBefore(FolderGroupBatch batch, TabGroup group, int order)
    {
        foreach (var existing in Tabs)
        {
            if (existing.Group == group
                && !existing.MovedByHand
                && batch.PlacedOrders.TryGetValue(existing, out var existingOrder)
                && existingOrder > order)
            {
                return existing;
            }
        }
        return null;
    }

    private bool ShouldActivateBatchTab(FolderGroupBatch batch, int order)
    {
        if (batch.ActivatedTab is null || ActiveTab is null) return true;
        return ReferenceEquals(ActiveTab, batch.ActivatedTab) && order < batch.ActivatedOrder;
    }

    /// <summary>When true, the broadcast bar is shown and <see cref="BroadcastAsync"/> sends the submitted text to <see cref="BroadcastTarget"/>.</summary>
    [ObservableProperty] private bool _broadcastEnabled;

    /// <summary>Where broadcasts go (issue #725): starts as the active tab's group, or every terminal if it has none.</summary>
    public BroadcastTarget BroadcastTarget { get; }

    /// <summary>Several terminals on show at once (issue #607).</summary>
    public Multiview Multiview { get; }

    partial void OnActiveTabChanged(SessionTabViewModel? value)
    {
        Multiview.OnActiveTabChanged();
        if (WindowIsActive) value?.Status.MarkSeen();
    }

    /// <summary>
    /// Whether the main window is in front, which it keeps up to date. A program's result that arrives while another
    /// app is in front hasn't been seen yet, even in the active tab (issue #869).
    /// </summary>
    [ObservableProperty] private bool _windowIsActive;

    partial void OnWindowIsActiveChanged(bool value) { if (value) ActiveTab?.Status.MarkSeen(); }

    /// <summary>What screen readers are told about a tab the user isn't looking at (issue #869). Nothing shows it.</summary>
    [ObservableProperty] private string _statusAnnouncement = "";

    private readonly TabStatusAnnouncer _announcer;

    // A screen reader speaks each time the text changes, so the same words again end in a space that can't be heard.
    // Clearing the text in between is a change too, and Windows then spoke most of them twice.
    internal void AnnounceStatus(string text) => StatusAnnouncement = StatusAnnouncement == text ? text + "\u00A0" : text;

    partial void OnBroadcastEnabledChanged(bool value)
    {
        if (!value)
        {
            BroadcastTarget.Stop();
            return;
        }
        BroadcastLostTarget = false;
        BroadcastTarget.Start(ActiveTab?.Group);
    }

    /// <summary>Broadcast is off because its target group went, not because the user turned it off.</summary>
    internal bool BroadcastLostTarget { get; private set; }

    // Broadcast never moves to other sessions by itself. What was being typed was meant for the group, so it goes too:
    // left in the box, it would be sent to whatever is picked next.
    private void OnBroadcastTargetLost(object? sender, TabGroup group)
    {
        BroadcastText       = "";
        BroadcastLostTarget = true;
        BroadcastEnabled    = false;
        ShowStatusNotice($"Broadcast turned off: group {group.Name} is no longer open");
    }

    /// <summary>The broadcast bar's command box.</summary>
    [ObservableProperty] private string? _broadcastText;

    /// <summary>Whether <see cref="SendBroadcastTextAsync"/> follows the text with Enter ("\r"), so each session runs it. Not persisted: on again at each launch.</summary>
    [ObservableProperty] private bool _broadcastAppendEnter = true;

    /// <summary>Gates the connection tree sidebar's visibility — View &gt; Connection Tree (issue #74). Not persisted: resets to visible on each launch, matching this being a quick show/hide toggle rather than a saved layout preference.</summary>
    [ObservableProperty] private bool _connectionTreeVisible = true;

    [ObservableProperty] [NotifyPropertyChangedFor(nameof(HasConnectionError))]
    private string? _connectionError;
    public bool HasConnectionError => ConnectionError is not null;

    // True while the banner shows an MCP failure, which a later successful connection doesn't clear: an agent's
    // next attempt could otherwise wipe it before anyone had seen it (issue #358). Any new value resets it.
    private bool _keepConnectionError;

    partial void OnConnectionErrorChanged(string? value) => _keepConnectionError = false;

    [ObservableProperty] [NotifyPropertyChangedFor(nameof(HasImportResult))]
    private string? _importResult;
    public bool HasImportResult => ImportResult is not null;

    // Labels of connections currently in progress ("Connecting to Tengen", "Starting local shell"), oldest
    // first. Every connect path registers here via BeginConnecting so progress shows in one place - the
    // status bar - instead of inline in a tree row (cut off unless the sidebar was dragged wide) plus a
    // separate banner for quick connect.
    private readonly List<string> _connecting = [];

    /// <summary>Status-bar progress text, or null when nothing is connecting.</summary>
    public string? ConnectingStatus
    {
        get
        {
            lock (_connecting)
                return _connecting.Count switch
                {
                    0 => null,
                    1 => $"{_connecting[0]}…",
                    _ => $"{_connecting[0]}… (+{_connecting.Count - 1} more)",
                };
        }
    }

    public bool HasConnectingStatus => ConnectingStatus is not null;

    /// <summary>
    /// Registers an in-progress connection for the status bar; dispose the result when it finishes
    /// (successfully or not). Safe to dispose from any thread.
    /// </summary>
    public IDisposable BeginConnecting(string label)
    {
        lock (_connecting) _connecting.Add(label);
        NotifyConnectingChanged();
        return new ConnectingToken(() =>
        {
            lock (_connecting) _connecting.Remove(label);
            NotifyConnectingChanged();
        });
    }

    private void NotifyConnectingChanged() => OnUiThread(() =>
    {
        OnPropertyChanged(nameof(ConnectingStatus));
        OnPropertyChanged(nameof(HasConnectingStatus));
    });

    private sealed class ConnectingToken(Action release) : IDisposable
    {
        private Action? _release = release;
        public void Dispose() => Interlocked.Exchange(ref _release, null)?.Invoke();
    }

    /// <summary>A short-lived status-bar message ("Copied 12 characters to clipboard"), or null.</summary>
    [ObservableProperty] [NotifyPropertyChangedFor(nameof(HasStatusNotice))]
    private string? _statusNotice;
    public bool HasStatusNotice => StatusNotice is not null;

    private Avalonia.Threading.DispatcherTimer? _noticeTimer;

    /// <summary>How long a <see cref="StatusNotice"/> stays up. Settable so tests don't have to wait this long.</summary>
    internal TimeSpan StatusNoticeDuration { get; set; } = TimeSpan.FromSeconds(4);

    /// <summary>Says in the status bar that text (from a terminal, or an error message) reached the clipboard. UI thread only.</summary>
    public void ShowCopiedNotice(int characterCount) => ShowStatusNotice(
        characterCount == 1 ? "Copied 1 character to clipboard" : $"Copied {characterCount:N0} characters to clipboard");

    /// <summary>Shows <paramref name="notice"/> in the status bar for a few seconds. A newer notice replaces the old one and gets the full duration. UI thread only.</summary>
    internal void ShowStatusNotice(string notice)
    {
        _noticeTimer?.Stop();
        StatusNotice = notice;
        _noticeTimer = new Avalonia.Threading.DispatcherTimer { Interval = StatusNoticeDuration };
        _noticeTimer.Tick += (sender, _) =>
        {
            ((Avalonia.Threading.DispatcherTimer)sender!).Stop();
            StatusNotice = null;
        };
        _noticeTimer.Start();
    }

    /// <summary>Number of open tabs whose session is currently connected.</summary>
    public int ActiveConnectionCount => Tabs.Count(t => t.IsConnected);

    public bool HasActiveConnections => ActiveConnectionCount > 0;

    /// <summary>Status-bar text for <see cref="ActiveConnectionCount"/>.</summary>
    public string ActiveConnectionsText => ActiveConnectionCount switch
    {
        0 => "No active connections",
        1 => "1 active connection",
        var n => $"{n} active connections",
    };

    private void NotifyActiveConnectionsChanged()
    {
        OnPropertyChanged(nameof(ActiveConnectionCount));
        OnPropertyChanged(nameof(HasActiveConnections));
        OnPropertyChanged(nameof(ActiveConnectionsText));
    }

    private void OnTabsCollectionChanged(object? sender, System.Collections.Specialized.NotifyCollectionChangedEventArgs e)
    {
        foreach (var tab in e.OldItems?.OfType<SessionTabViewModel>() ?? [])
            tab.PropertyChanged -= OnTabPropertyChanged;
        foreach (var tab in e.NewItems?.OfType<SessionTabViewModel>() ?? [])
            tab.PropertyChanged += OnTabPropertyChanged;
        NotifyActiveConnectionsChanged();
    }

    private void OnTabPropertyChanged(object? sender, System.ComponentModel.PropertyChangedEventArgs e)
    {
        if (e.PropertyName == nameof(SessionTabViewModel.IsConnected))
            NotifyActiveConnectionsChanged();
    }

    private static void OnUiThread(Action action)
    {
        if (Avalonia.Threading.Dispatcher.UIThread.CheckAccess()) action();
        else Avalonia.Threading.Dispatcher.UIThread.Post(action);
    }

    public ConnectionTreeViewModel ConnectionTree { get; }

    /// <summary>The tab groups (issue #723). Every tab is added, and put in or out of a group, through here.</summary>
    public TabGroups Groups { get; }

    /// <summary>Keeps <see cref="Groups"/> in settings and in the saved connections (issue #724).</summary>
    internal SavedTabGroups SavedGroups { get; }

    /// <summary>The status bar's vault item (issue #487); null where nothing provides one, such as most tests.</summary>
    public Vault.VaultStatusMonitor? Vault { get; }

    /// <summary>The status bar's keyring item (issue #489); null where nothing provides one, such as most tests.</summary>
    public Vault.KeyringStatusMonitor? Keyring { get; }

    public MainViewModel(ISessionManager sessions, ConnectionTreeViewModel tree, McpBridge.McpConnectionReporter? mcp = null,
        Vault.VaultStatusMonitor? vault = null, Vault.KeyringStatusMonitor? keyring = null, TabGroupStore? groupStore = null)
    {
        Vault = vault;
        Keyring = keyring;
        // The vault's own changes, such as auto-unlock at start-up or KeePass stopping, show as notices (issue #488).
        vault?.AttachNotices(ShowStatusNotice);
        if (mcp is not null)
        {
            mcp.BeginConnecting = name => BeginConnecting($"Connecting to {name}");
            mcp.ConnectionFailed += OnMcpConnectionFailed;
        }

        _sessions      = sessions;
        ConnectionTree = tree;
        Groups         = new TabGroups(Tabs, () => ActiveTab);
        SavedGroups    = new SavedTabGroups(Groups, tree, groupStore);
        BroadcastTarget = new BroadcastTarget(Tabs, Groups, sessions);
        BroadcastTarget.Lost += OnBroadcastTargetLost;
        _announcer = new TabStatusAnnouncer(AnnounceStatus, settle: TimeSpan.FromSeconds(1), gap: TimeSpan.FromSeconds(5));
        Multiview = new Multiview(Tabs, Groups, _sessions, () => ActiveTab, tab => ActiveTab = tab);
        Multiview.LiveLost += (_, _) => ShowStatusNotice("Typing in all tiles turned off: there are no tiles left");

        _sessions.SessionOpened += OnSessionOpened;
        _sessions.SessionClosed += OnSessionClosed;
        ConnectionTree.ErrorOccurred += OnConnectionError;
        ConnectionTree.BeginConnecting = name => BeginConnecting($"Connecting to {name}");
        ConnectionTree.BeginFolderTabGroup = folderName => new FolderTabGroupScope(this, new FolderGroupBatch(folderName));
        Tabs.CollectionChanged += OnTabsCollectionChanged;

        _ = ConnectionTree.LoadCommand.ExecuteAsync(null);
    }

    // A failed connection may have needed the vault or the keyring, so their items check again (issues #487, #489).
    private void OnConnectionError(object? sender, string message) =>
        Avalonia.Threading.Dispatcher.UIThread.Post(() =>
        {
            ConnectionError = message;
            _ = Vault?.OnConnectionFailedAsync();
            _ = Keyring?.OnConnectionFailedAsync();
        });

    private void OnMcpConnectionFailed(object? sender, string message) =>
        Avalonia.Threading.Dispatcher.UIThread.Post(() =>
        {
            ConnectionError = message;
            _keepConnectionError = true;
            _ = Vault?.OnConnectionFailedAsync();
            _ = Keyring?.OnConnectionFailedAsync();
        });

    /// <summary>
    /// Closes or detaches <paramref name="tab"/>'s session per its profile's "On Close" setting
    /// (issue #77 Phase 1): "Close" disconnects (today's only behavior before this - removal from
    /// <see cref="Tabs"/> happens via the resulting <see cref="ISessionManager.SessionClosed"/> event,
    /// unchanged); "Detach" leaves the session running and just removes the tab; "Ask" shows
    /// <see cref="ConfirmCloseAsync"/>'s dialog first and acts on the result (Cancel does nothing).
    /// </summary>
    [RelayCommand]
    private Task CloseTabAsync(SessionTabViewModel tab) => TryCloseTabAsync(tab);

    /// <summary>
    /// Closes every tab in <paramref name="group"/> in turn, each by its own "On Close" setting. Cancelling one of the
    /// questions stops there and leaves the rest open. UI thread.
    /// </summary>
    public async Task CloseGroupAsync(TabGroup group)
    {
        foreach (var tab in Groups.TabsIn(group))
        {
            // It may have closed, or left the group, while an earlier one was asking or disconnecting.
            if (!Tabs.Contains(tab) || tab.Group != group) continue;
            if (!await TryCloseTabAsync(tab).ConfigureAwait(true)) return;
        }
    }

    /// <summary>What <see cref="CloseTabAsync"/> does. False if the user cancelled.</summary>
    private async Task<bool> TryCloseTabAsync(SessionTabViewModel tab)
    {
        // An ended tab has no session left to close or detach: ask nothing, just let it go.
        if (tab.IsEnded)
        {
            RemoveTab(tab);
            return true;
        }

        var onClose = GetSetting(tab.Profile.Settings, "onClose") ?? "Ask";
        if (onClose == "Ask")
        {
            // No dialog wired up (e.g. a headless test) - fall back to the pre-#77 always-close
            // behavior rather than silently doing nothing.
            var choice = ConfirmCloseAsync is null
                ? CloseSessionChoice.Close
                : await ConfirmCloseAsync(tab.Title).ConfigureAwait(true);
            onClose = choice switch
            {
                CloseSessionChoice.Close  => "Close",
                CloseSessionChoice.Detach => "Detach",
                _                         => "Cancel",
            };
        }

        switch (onClose)
        {
            case "Cancel":
                return false;
            case "Detach":
                DetachTab(tab);
                return true;
            default:
                // Not tab.CloseAsync() - that routes back through OnCloseRequested into this same
                // method, which would recurse. Go straight to the session manager instead; tab
                // removal still happens via the SessionClosed event this triggers, unchanged.
                await _sessions.CloseAsync(tab.SessionId).ConfigureAwait(false);
                return true;
        }
    }

    /// <summary>
    /// Removes <paramref name="tab"/> from <see cref="Tabs"/> and disposes it (unsubscribing from the
    /// session's events, same cleanup <see cref="OnSessionClosed"/> already does) without touching the
    /// underlying session at all - it stays exactly as-is in <see cref="ISessionManager.ActiveSessions"/>,
    /// which is the entire mechanism: nothing else forces disconnection on tab removal. Lists the
    /// session in <see cref="DetachedSessions"/> so <see cref="ReattachAsync"/> can find it again.
    /// </summary>
    private void DetachTab(SessionTabViewModel tab)
    {
        var sessionId = tab.SessionId;
        var displayName = tab.Title;
        TakeOut(tab);
        DetachedSessions.Add(new DetachedSessionItem(sessionId, displayName) { Group = tab.Group });
    }

    /// <summary>Opens the reattach picker over <see cref="DetachedSessions"/> and, if one was chosen, wraps its still-live <see cref="IProtocolSession"/> in a brand-new tab - reusing the existing session object, not opening a new connection.</summary>
    [RelayCommand]
    private async Task ReattachAsync()
    {
        if (PickDetachedSessionAsync is null || DetachedSessions.Count == 0) return;

        var picked = await PickDetachedSessionAsync(DetachedSessions).ConfigureAwait(true);
        if (picked is null) return;

        var session = _sessions.ActiveSessions.FirstOrDefault(s => s.SessionId == picked.SessionId);
        DetachedSessions.Remove(picked);
        if (session is null) return; // it disconnected on its own between listing and picking - OnSessionClosed already cleaned it up

        var tab = MakeTab(session);
        Groups.Add(tab, picked.Group is { } group ? Groups.Restore(group) : null);
        ActiveTab = tab;
    }

    [RelayCommand]
    private void DismissError() => ConnectionError = null;

    [RelayCommand]
    private void DismissImport() => ImportResult = null;

    [RelayCommand]
    private void ToggleBroadcast() => BroadcastEnabled = !BroadcastEnabled;

    /// <summary>Sends <paramref name="text"/> to the sessions <see cref="BroadcastTarget"/> covers at this moment, when <see cref="BroadcastEnabled"/> is on; otherwise a no-op. UI thread.</summary>
    [RelayCommand]
    private async Task BroadcastAsync(string text)
    {
        if (!BroadcastEnabled) return;
        var targets = BroadcastTarget.Sessions();
        if (targets.Count == 0) return;
        var data = System.Text.Encoding.UTF8.GetBytes(text);
        var terminals = Tabs.Where(t => targets.Contains(t.SessionId)).Select(t => t.Terminal).ToList();
        await _sessions.BroadcastInputAsync(data, targets).ConfigureAwait(false);
        foreach (var terminal in terminals)
            if (terminal is not null) TerminalInput.NoteSent(terminal, data);
    }

    /// <summary>
    /// The broadcast bar's Send: broadcasts <see cref="BroadcastText"/>, with Enter if
    /// <see cref="BroadcastAppendEnter"/>, then clears the box. An empty box sends nothing, so a second Enter
    /// can't answer a prompt in every session by accident, and with no session to send to the text stays. The Enter is added here rather than in
    /// <see cref="BroadcastAsync"/> because macros come through that too and add their own.
    /// </summary>
    [RelayCommand]
    private async Task SendBroadcastTextAsync()
    {
        var text = BroadcastText;
        if (!BroadcastEnabled || string.IsNullOrEmpty(text) || BroadcastTarget.Sessions().Count == 0) return;

        await BroadcastAsync(BroadcastAppendEnter ? text + "\r" : text).ConfigureAwait(true);

        // Only reached if the send worked. Leave anything typed while it was in flight.
        if (BroadcastText == text) BroadcastText = "";
    }

    private SessionTabViewModel MakeTab(IProtocolSession session)
    {
        var tab = new SessionTabViewModel(session)
        {
            OnCloseRequested     = t => CloseTabAsync(t),
            OnReconnectRequested = t => ReconnectTabAsync(t),
            IsSavedProfile       = _sessionIsSaved.GetValueOrDefault(session.SessionId, true),
            ProtocolIcon         = ConnectionTree.GetProtocolIcon(session.Profile.ProtocolId),
            OnIsLookedAt         = t => WindowIsActive && t == ActiveTab,
        };
        tab.Status.PropertyChanged += (_, _) => _announcer.Changed(tab);
        return tab;
    }

    /// <summary>Removes <paramref name="tab"/>, whose session has gone, and disposes it. UI thread only.</summary>
    private void RemoveTab(SessionTabViewModel tab)
    {
        _sessionIsSaved.TryRemove(tab.SessionId, out _);
        TakeOut(tab);
    }

    /// <summary>
    /// Takes <paramref name="tab"/> out of the strip and disposes it. If it was the active tab, the one on its right
    /// becomes active, or the one on its left if it was the last; otherwise the active tab stays (issue #729). While the
    /// multiview shows, that goes by its tiles, so that closing one doesn't leave the rest for a tab without a tile.
    /// </summary>
    private void TakeOut(SessionTabViewModel tab)
    {
        // Before the removal: the TabControl picks a tab by itself if its selected one goes.
        if (tab == ActiveTab)
        {
            var at = Tabs.IndexOf(tab);
            var tile = Multiview.NextTile(tab);
            if (tile is null) Multiview.LoseLive();
            ActiveTab = tile ?? Tabs.ElementAtOrDefault(at + 1) ?? Tabs.ElementAtOrDefault(at - 1);
        }
        Tabs.Remove(tab);
        _announcer.Forget(tab);
        tab.Dispose();
    }

    /// <summary>
    /// Opens a new session from <paramref name="tab"/>'s profile, through the same connect flow as the connection tree
    /// (login prompts, vault fixes), and puts its tab where the ended one was, which goes. If the connect fails the
    /// ended tab stays, with the error in the banner (issue #351). UI thread, as the tab's command runs there.
    /// </summary>
    private async Task ReconnectTabAsync(SessionTabViewModel tab)
    {
        if (!Tabs.Contains(tab)) return;

        var known = Tabs.Select(t => t.SessionId).ToHashSet();
        try
        {
            await ConnectionTree.ConnectAgainAsync(tab.Profile, tab.IsSavedProfile).ConfigureAwait(false);
        }
        catch (Exception ex)
        {
            Avalonia.Threading.Dispatcher.UIThread.Post(() => ConnectionError = ex.Message);
            return;
        }

        // Queued after OnSessionOpened's own post, so the new tab is in Tabs by the time this runs.
        Avalonia.Threading.Dispatcher.UIThread.Post(() =>
        {
            var fresh = Tabs.FirstOrDefault(t => !known.Contains(t.SessionId) && t.Profile.Id == tab.Profile.Id);
            if (fresh is null || !Tabs.Contains(tab)) return;

            Groups.Replace(tab, fresh);
            _sessionIsSaved.TryRemove(tab.SessionId, out _);
            _announcer.Forget(tab);
            tab.Dispose();
            ActiveTab = fresh;
        });
    }

    /// <summary>Wraps the newly opened session in a tab, adds it to <see cref="Tabs"/>, and makes it the <see cref="ActiveTab"/>.</summary>
    private void OnSessionOpened(object? sender, SessionEventArgs e)
    {
        // Consume any folder-open tab group override synchronously before returning or posting, so external-only
        // sessions don't leak the token to a later connect and tabs land directly in the folder's group.
        var pendingGroup = DequeuePendingTabGroup(e.Session.Profile.Id);

        // SurfaceKind.External sessions have no capability to render a tab for — this is now only
        // HTTP/S profiles with "openExternally" set (Process.Start already produced the session's
        // real "surface", the OS browser window) or any future genuinely surfaceless protocol.
        // There's nothing left for this app's own window to track. Close it immediately rather than
        // leaving it open forever in SessionManager with no UI ever able to close it.
        if (e.Session is { Terminal: null, FileTransfer: null, Framebuffer: null, NativeHost: null, Web: null })
        {
            _ = e.Session.DisposeAsync().AsTask();
            return;
        }

        // Surface post-connect session faults (e.g. RDP server disconnect, serial adapter pulled) in the
        // main error banner before OnSessionClosed removes the tab (issue #380). With Keep Ended Sessions Open on, a
        // terminal's tab stays and shows the reason too (issue #351).
        e.Session.ErrorOccurred += OnSessionErrorOccurred;
        _sessionIsSaved[e.Session.SessionId] = e.IsSaved;

        var tab = MakeTab(e.Session);
        Avalonia.Threading.Dispatcher.UIThread.Post(() =>
        {
            if (!_keepConnectionError && pendingGroup?.Batch.HasFailure != true) ConnectionError = null;
            if (pendingGroup is null)
            {
                Groups.Add(tab, Groups.ForConnection(e.Session.Profile.Settings.GetTabGroup()));
                ActiveTab = tab;
                return;
            }

            var batch = pendingGroup.Batch;
            var group = ResolveBatchGroup(batch);
            var before = FindBatchInsertBefore(batch, group, pendingGroup.Order);
            Groups.Add(tab, group, before);
            batch.PlacedOrders[tab] = pendingGroup.Order;

            if (ShouldActivateBatchTab(batch, pendingGroup.Order))
            {
                ActiveTab = tab;
                batch.ActivatedTab = tab;
                batch.ActivatedOrder = pendingGroup.Order;
            }
        });
    }

    private void OnSessionErrorOccurred(object? sender, SessionErrorEventArgs e)
    {
        var name = (sender as IProtocolSession)?.Profile.Name;
        var message = string.IsNullOrEmpty(name)
            ? e.Exception.Message
            : $"{name}: {e.Exception.Message}";
        Avalonia.Threading.Dispatcher.UIThread.Post(() => ConnectionError = message);
    }

    /// <summary>
    /// Removes the tab matching the closed session from <see cref="Tabs"/>, disposes it, and
    /// moves off it if it was the <see cref="ActiveTab"/> - or, if the session had no tab (detached), just removes it
    /// from <see cref="DetachedSessions"/> instead. A detached session can still genuinely disconnect
    /// on its own (the remote end drops it) with nothing watching it, so this has to handle both cases.
    /// With <see cref="KeepEndedTabsOpen"/> on, a terminal session that ended on its own isn't removed: its tab is
    /// marked ended and stays (issue #351).
    /// </summary>
    private void OnSessionClosed(object? sender, SessionEventArgs e)
    {
        var tab = Tabs.FirstOrDefault(t => t.SessionId == e.Session.SessionId);
        if (tab is not null)
        {
            Avalonia.Threading.Dispatcher.UIThread.Post(() =>
            {
                e.Session.ErrorOccurred -= OnSessionErrorOccurred;
                if (KeepEndedTabsOpen && !e.EndedByRequest && tab.Surface == SurfaceKind.Terminal)
                {
                    tab.MarkEnded();
                    return;
                }
                RemoveTab(tab);
            });
            return;
        }

        var detached = DetachedSessions.FirstOrDefault(d => d.SessionId == e.Session.SessionId);
        if (detached is not null)
        {
            Avalonia.Threading.Dispatcher.UIThread.Post(() =>
            {
                e.Session.ErrorOccurred -= OnSessionErrorOccurred;
                _sessionIsSaved.TryRemove(e.Session.SessionId, out _);
                DetachedSessions.Remove(detached);
            });
            return;
        }

        Avalonia.Threading.Dispatcher.UIThread.Post(() =>
        {
            e.Session.ErrorOccurred -= OnSessionErrorOccurred;
            _sessionIsSaved.TryRemove(e.Session.SessionId, out _);
        });
    }

    private static string? GetSetting(Dictionary<string, JsonElement> settings, string key) =>
        settings.TryGetValue(key, out var v) && v.ValueKind == JsonValueKind.String ? v.GetString() : null;
}
