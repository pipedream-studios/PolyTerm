using System.Collections.ObjectModel;
using System.Text.Json;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using PolyTerm.App.Serial;
using PolyTerm.Engine;
using PolyTerm.Engine.Credentials;
using PolyTerm.Protocols.Serial;

namespace PolyTerm.App.ViewModels;

/// <summary>
/// Tracks connections opened together as a folder's tab group (issues #726, #822), so newly opened sessions land
/// directly in the folder's group in the folder's order and sibling successes don't clear errors from sibling failures.
/// </summary>
internal interface IFolderTabGroupScope
{
    IDisposable Track(Guid profileId, int order);
    void MarkFailure();
}

/// <summary>
/// Backs the connection list/tree panel: loads <see cref="ConnectionProfile"/> entries (and folders)
/// from the profile store into a hierarchy of <see cref="ConnectionNodeViewModel"/> nodes, and opens
/// sessions via <see cref="ISessionManager"/> when the user connects. Also appends dynamic,
/// never-persisted nodes for detected USB COM ports at the bottom of the tree (issue #33) — see
/// <see cref="BuildDetectedPortNodes"/>.
/// </summary>
public sealed partial class ConnectionTreeViewModel : ViewModelBase
{
    /// <summary>Above this many detected ports, group them under one folder node instead of listing them flat.</summary>
    private const int InlineDetectedPortLimit = 4;

    /// <summary>Above this many direct connections, ask for confirmation before opening a whole folder (issue #726).</summary>
    internal const int ConfirmOpenFolderThreshold = 5;

    private readonly IProfileStore _store;
    private readonly ISessionManager _sessions;
    private readonly IProtocolRegistry _registry;
    private readonly IComPortWatcher _portWatcher;
    private readonly ICredentialWriter? _credentialWriter;

    [ObservableProperty]
    private ObservableCollection<ConnectionNodeViewModel> _rootNodes = [];

    [ObservableProperty]
    private ConnectionNodeViewModel? _selectedNode;

    /// <summary>Raised when the user chooses Edit from a node's context menu.</summary>
    public event EventHandler<ConnectionProfile>? EditRequested;

    /// <summary>Raised when the user chooses Rename from a node's context menu.</summary>
    public event EventHandler<ConnectionProfile>? RenameRequested;

    /// <summary>Raised when a connection attempt fails — carries the error message.</summary>
    public event EventHandler<string>? ErrorOccurred;

    /// <summary>Reports a node's connection as in progress (set by <see cref="MainViewModel"/> to drive the status bar); the result is disposed when the attempt finishes.</summary>
    public Func<string, IDisposable>? BeginConnecting { get; set; }

    /// <summary>
    /// Optional pre-connect check (for example, warning on Linux when the system's FreeRDP is older than
    /// recommended, issue #811). Given the profile's protocol ID; returning false cancels the connect
    /// without reporting an error. Runs under the same prompt queue as <see cref="AskForLogin"/> so
    /// concurrent connects don't stack dialogs. Set by <see cref="Views.MainWindow"/>.
    /// </summary>
    public Func<string, Task<bool>>? ConfirmBeforeConnect { get; set; }

    /// <summary>
    /// Asks the user for a login after a connect they started from the tree was missing one or had it rejected
    /// (issue #412); null from it means they cancelled. Set by <see cref="Views.MainWindow"/>. Only the tree asks:
    /// MCP and the CLI open sessions through <see cref="ISessionManager"/> themselves, so they can't.
    /// </summary>
    public Func<LoginPromptRequest, Task<LoginPromptResult?>>? AskForLogin { get; set; }

    /// <summary>
    /// Asks the user for the passphrase of an SSH key file that a connect they started from the tree can't do without
    /// (issue #858); null from it means they cancelled. Set by <see cref="Views.MainWindow"/>. Only the tree asks, as
    /// with <see cref="AskForLogin"/>.
    /// </summary>
    public Func<KeyPassphraseRequest, Task<KeyPassphraseAnswer?>>? AskForKeyPassphrase { get; set; }

    /// <summary>
    /// Offers to fix the vault after a connect the user started from the tree couldn't get its credential from it
    /// (issue #490), in whatever way the vault does that: unlock, log in, pair, or start the app. True means the vault
    /// should work now, so the connect is tried again; false means the user cancelled. It should answer true without
    /// asking if the vault was fixed meanwhile, for example by another connect's prompt. Set by
    /// <see cref="Views.MainWindow"/>. Only the tree asks, as with <see cref="AskForLogin"/>.
    /// </summary>
    public Func<VaultUnavailableException, Task<bool>>? FixVault { get; set; }

    /// <summary>
    /// Asks the user to confirm opening a folder that holds more than <see cref="ConfirmOpenFolderThreshold"/>
    /// direct connections (issue #726). Given the folder's name and connection count; returning false cancels
    /// without opening anything. Set by <see cref="Views.MainWindow"/>.
    /// </summary>
    public Func<string, int, Task<bool>>? ConfirmOpenFolder { get; set; }

    /// <summary>
    /// Starts a folder-open tab-group scope (set by <see cref="MainViewModel"/>) so connections opened in the batch
    /// join a group named after the folder instead of their own saved defaults (issue #726).
    /// </summary>
    internal Func<string, IFolderTabGroupScope>? BeginFolderTabGroup { get; set; }

    // So that connections failing together don't stack their dialogs (login, vault, pre-connect, host key) on top of each other.
    private readonly ConnectPromptQueue _promptQueue;

    /// <summary>Raises <see cref="ErrorOccurred"/>; called by child <see cref="ConnectionNodeViewModel"/> commands that can't raise it directly.</summary>
    internal void NotifyError(string message) =>
        ErrorOccurred?.Invoke(this, message);

    /// <param name="credentialWriter">Saves a login typed into the login dialog (issue #413). Without one, the dialog doesn't offer to.</param>
    /// <param name="promptQueue">Shared prompt queue with <see cref="HostKeyChangePromptService"/> so connect-time dialogs never stack.</param>
    public ConnectionTreeViewModel(IProfileStore store, ISessionManager sessions, IProtocolRegistry registry, IComPortWatcher portWatcher,
                                   ICredentialWriter? credentialWriter = null, ConnectPromptQueue? promptQueue = null)
    {
        _store            = store;
        _sessions         = sessions;
        _registry         = registry;
        _portWatcher      = portWatcher;
        _credentialWriter = credentialWriter;
        _promptQueue      = promptQueue ?? new ConnectPromptQueue();

        // Raised on a background thread (ComPortWatcherService's poll timer) - LoadCommand.ExecuteAsync
        // is safe to fire-and-forget from there since LoadAsync's own RootNodes assignment already
        // marshals to the UI thread (Dispatcher.UIThread.Post below).
        _portWatcher.PortsChanged += (_, _) => _ = LoadCommand.ExecuteAsync(null);
    }

    /// <summary>
    /// Whether <paramref name="protocolId"/>'s module is usable in this environment (e.g. RDP's
    /// native control is Windows-only). An unregistered protocol id is treated as available so the
    /// connect attempt itself surfaces the real "unknown protocol" error, rather than this gate.
    /// </summary>
    internal bool IsProtocolAvailable(string protocolId, out string? reason)
    {
        var descriptor = _registry.Find(protocolId);
        if (descriptor is null)
        {
            reason = null;
            return true;
        }
        return descriptor.IsAvailable(out reason);
    }

    /// <summary>
    /// The icon for connections of this protocol (issues #35, #451), on tree nodes and tabs. An
    /// unregistered protocol id gets a generic one, matching <see cref="IsProtocolAvailable"/>'s own
    /// treat-unknown-permissively precedent.
    /// </summary>
    internal ProtocolIcon GetProtocolIcon(string protocolId) => ProtocolIcon.For(protocolId, _registry.Find(protocolId));

    /// <summary>Reloads all profiles from the store and rebuilds <see cref="RootNodes"/> as a folder/connection hierarchy, with detected USB COM ports appended at the bottom (issue #33).</summary>
    [RelayCommand]
    public async Task LoadAsync()
    {
        var all   = await _store.GetAllAsync().ConfigureAwait(false);
        var roots = BuildTree(all, parentId: null).Concat(BuildDetectedPortNodes()).ToList();
        Avalonia.Threading.Dispatcher.UIThread.Post(() =>
        {
            // Carry expanded folders and the selection across the rebuild so a reload (edit, delete,
            // COM port change...) doesn't collapse the tree back to root level.
            var expanded   = new HashSet<Guid>(Flatten(RootNodes).Where(n => n is { IsFolder: true, IsAdHoc: false, IsExpanded: true }).Select(n => n.Profile.Id));
            var selectedId = SelectedNode is { IsAdHoc: false } sel ? sel.Profile.Id : (Guid?)null;

            var flat = Flatten(roots).Where(n => !n.IsAdHoc).ToList();
            foreach (var node in flat.Where(n => n.IsFolder && expanded.Contains(n.Profile.Id)))
                node.IsExpanded = true;

            RootNodes    = [.. roots];
            SelectedNode = selectedId is { } id ? flat.FirstOrDefault(n => n.Profile.Id == id) : null;
        });
    }

    private static IEnumerable<ConnectionNodeViewModel> Flatten(IEnumerable<ConnectionNodeViewModel> nodes) =>
        nodes.SelectMany(n => new[] { n }.Concat(Flatten(n.Children)));

    /// <summary>Recursively builds the node tree for children of <paramref name="parentId"/> (null selects root-level entries), folders first, then alphabetically.</summary>
    private IEnumerable<ConnectionNodeViewModel> BuildTree(
        IReadOnlyList<ConnectionProfile> all, Guid? parentId)
    {
        return all
            .Where(p => p.ParentId == parentId)
            .OrderByDescending(p => p.IsFolder)
            .ThenBy(p => p.Name, StringComparer.OrdinalIgnoreCase)
            .Select(p =>
            {
                var node = new ConnectionNodeViewModel(p, this);
                foreach (var child in BuildTree(all, p.Id))
                    node.Children.Add(child);
                return node;
            });
    }

    /// <summary>
    /// Builds dynamic, never-persisted nodes for <see cref="IComPortWatcher.CurrentPorts"/> — nothing
    /// at all when no ports are detected; each port as its own flat node when there are
    /// <see cref="InlineDetectedPortLimit"/> or fewer; otherwise all of them nested under a single
    /// "Detected COM Ports" folder node, to keep the tree from getting cluttered (issue #33). Always
    /// appended after the real profile tree, so these stay at the bottom regardless of alphabetical
    /// sorting elsewhere in <see cref="BuildTree"/>.
    /// </summary>
    private IReadOnlyList<ConnectionNodeViewModel> BuildDetectedPortNodes()
    {
        var ports = _portWatcher.CurrentPorts;
        if (ports.Count == 0) return [];

        var portNodes = ports
            .OrderBy(p => p.PortName, StringComparer.OrdinalIgnoreCase)
            .Select(p => new ConnectionNodeViewModel(BuildAdHocSerialProfile(p), this, isAdHoc: true))
            .ToList();

        if (portNodes.Count <= InlineDetectedPortLimit)
            return portNodes;

        var folder = new ConnectionNodeViewModel(
            new ConnectionProfile { Name = $"Detected COM Ports ({portNodes.Count})", IsFolder = true },
            this, isAdHoc: true);
        foreach (var node in portNodes)
            folder.Children.Add(node);
        return [folder];
    }

    /// <summary>
    /// An in-memory-only Serial profile for a detected port — never passed to <see cref="IProfileStore.SaveAsync"/>.
    /// Only <c>portName</c> is set; baud rate/data bits/parity/stop bits are left absent so
    /// <c>SerialSession.ConnectAsync</c>'s own defaults (9600/8/None/One) apply, the same defaults
    /// <c>NewConnectionViewModel</c> pre-fills for a brand-new Serial profile.
    /// </summary>
    private static ConnectionProfile BuildAdHocSerialProfile(DetectedComPort port) => new()
    {
        Name       = port.FriendlyName,
        ProtocolId = "serial",
        Host       = port.PortName,
        Settings   = new Dictionary<string, JsonElement>
        {
            ["portName"] = JsonSerializer.SerializeToElement(port.PortName),
        },
    };

    /// <summary>Opens a session for <see cref="SelectedNode"/> if it's a connection (not a folder).</summary>
    [RelayCommand]
    public async Task ConnectSelectedAsync()
    {
        if (SelectedNode is not { IsFolder: false } node) return;
        await ConnectNodeAsync(node).ConfigureAwait(false);
    }

    // ── Called by ConnectionNodeViewModel commands ───────────────────────────

    /// <summary>
    /// Opens a session for <paramref name="node"/>. Ad-hoc nodes (detected USB COM ports — issue #33)
    /// were never saved to the profile store, so they connect via <see cref="ISessionManager.OpenDirectAsync"/>
    /// with the node's own in-memory <see cref="ConnectionProfile"/> instead of resolving by id.
    /// <para/>
    /// A login that's missing or rejected is asked for through <see cref="AskForLogin"/> and tried again. Every
    /// attempt takes an answer from the user, so nothing here can lock an account by retrying on its own.
    /// Cancelling throws the last attempt's error.
    /// <para/>
    /// If the user asked for the login to be saved, it is once an attempt with it has connected (issue #413).
    /// <para/>
    /// A vault that couldn't supply a credential is offered for fixing through <see cref="FixVault"/>, and the connect
    /// tried again (issue #490). Each kind of vault problem is offered once per connect, so one that persists after
    /// the user said it was fixed fails the connect instead of asking again. Jump hosts' credentials are resolved
    /// with the connection's, so one unlock covers the whole chain.
    /// </summary>
    internal Task ConnectNodeAsync(ConnectionNodeViewModel node) => ConnectCoreAsync(
        node.Name,
        node.Profile.ProtocolId,
        (login, passphrases) => node.IsAdHoc ? OpenTransientAsync(node.Profile, login, passphrases) : OpenSavedAsync(node.Profile.Id, login, passphrases),
        savedProfileId: node.IsAdHoc ? null : node.Profile.Id);

    private Task OpenSavedAsync(Guid profileId, TypedLogin? login, TypedKeyPassphrases? passphrases) => (login, passphrases) switch
    {
        (_, not null)    => _sessions.OpenWithKeyPassphrasesAsync(profileId, passphrases, login),
        (not null, null) => _sessions.OpenWithLoginAsync(profileId, login),
        _                => _sessions.OpenAsync(profileId),
    };

    private Task OpenTransientAsync(ConnectionProfile profile, TypedLogin? login, TypedKeyPassphrases? passphrases) => (login, passphrases) switch
    {
        (_, not null)    => _sessions.OpenDirectWithKeyPassphrasesAsync(profile, passphrases, login),
        (not null, null) => _sessions.OpenDirectWithLoginAsync(profile, login),
        _                => _sessions.OpenDirectAsync(profile),
    };

    /// <summary>
    /// Opens a transient (unsaved) profile — such as from Quick Connect (issues #555, #556) — sharing
    /// the status-bar progress and connect-time login prompt flow with <see cref="ConnectNodeAsync"/>,
    /// without offering to save the login since there is no stored profile to save it to.
    /// </summary>
    internal Task ConnectDirectAsync(ConnectionProfile profile) => ConnectCoreAsync(
        profile.Name,
        profile.ProtocolId,
        (login, passphrases) => OpenTransientAsync(profile, login, passphrases),
        savedProfileId: null);

    /// <summary>
    /// Opens a new session from the profile an ended tab had (issue #351), the way it was opened the first time: by
    /// id for a saved connection, so edits made since count and a missing login is asked for, or from the profile as
    /// it stands for a transient one. Shares <see cref="ConnectCoreAsync"/>'s status-bar progress and login prompts.
    /// </summary>
    internal Task ConnectAgainAsync(ConnectionProfile profile, bool isSaved) => !isSaved
        ? ConnectDirectAsync(profile)
        : ConnectCoreAsync(
            profile.Name,
            profile.ProtocolId,
            (login, passphrases) => OpenSavedAsync(profile.Id, login, passphrases),
            savedProfileId: profile.Id);

    /// <summary>
    /// Opens every direct, available connection in <paramref name="folder"/> in parallel and puts their tabs into
    /// a tab group named after the folder (issue #726). Subfolders are not opened, and connections with their own
    /// saved default group join the folder's group for these tabs without changing their saved settings.
    /// </summary>
    internal async Task OpenFolderInTabGroupAsync(ConnectionNodeViewModel folder)
    {
        if (!folder.CanOpenAllInTabGroup) return;
        var targets = folder.DirectConnectableChildren;
        if (targets.Count == 0) return;

        if (targets.Count > ConfirmOpenFolderThreshold
            && ConfirmOpenFolder is { } confirm
            && !await confirm(folder.Name, targets.Count).ConfigureAwait(false))
        {
            return;
        }

        var batch = new FolderOpenBatch(BeginFolderTabGroup?.Invoke(folder.Name));
        var outcomes = await Task.WhenAll(targets.Select((node, index) => ConnectFolderMemberAsync(node, index, batch)))
            .ConfigureAwait(false);

        var failures = outcomes.OfType<FolderConnectFailure>().ToList();
        if (failures.Count > 0)
            NotifyError(FormatFolderOpenErrors(folder.Name, targets.Count, failures));
    }

    private async Task<FolderConnectFailure?> ConnectFolderMemberAsync(ConnectionNodeViewModel node, int order, FolderOpenBatch batch)
    {
        using var _ = batch.Scope?.Track(node.Profile.Id, order);
        try
        {
            await ConnectCoreAsync(
                node.Name,
                node.Profile.ProtocolId,
                (login, passphrases) => node.IsAdHoc ? OpenTransientAsync(node.Profile, login, passphrases) : OpenSavedAsync(node.Profile.Id, login, passphrases),
                savedProfileId: node.IsAdHoc ? null : node.Profile.Id,
                batch: batch).ConfigureAwait(false);
            return null;
        }
        catch (Exception ex)
        {
            batch.Scope?.MarkFailure();
            return new FolderConnectFailure(node.Name, ex.Message);
        }
    }

    internal static string FormatFolderOpenErrors(string folderName, int totalCount, IReadOnlyList<FolderConnectFailure> failures)
    {
        if (failures.Count == 1)
            return $"Couldn't open {failures[0].Name} in {folderName}: {failures[0].Message}";

        var allSameMessage = failures.All(f => string.Equals(f.Message, failures[0].Message, StringComparison.Ordinal));
        if (allSameMessage)
            return $"Couldn't open {failures.Count} of {totalCount} connections in {folderName} ({string.Join(", ", failures.Select(f => f.Name))}): {failures[0].Message}";

        return $"Couldn't open {failures.Count} of {totalCount} connections in {folderName}: {string.Join("; ", failures.Select(f => $"{f.Name} ({f.Message})"))}";
    }

    internal sealed record FolderConnectFailure(string Name, string Message);

    private sealed class FolderOpenBatch(IFolderTabGroupScope? scope)
    {
        public IFolderTabGroupScope? Scope { get; } = scope;

        // Both collections are only accessed inside _promptQueue.RunAsync, so no extra lock is needed.
        public Dictionary<string, bool> PreConnectDecisions { get; } = new(StringComparer.OrdinalIgnoreCase);
        public HashSet<VaultProblem> DeclinedVaultProblems { get; } = [];
    }

    private async Task ConnectCoreAsync(
        string name,
        string protocolId,
        Func<TypedLogin?, TypedKeyPassphrases?, Task> connect,
        Guid? savedProfileId,
        FolderOpenBatch? batch = null)
    {
        if (ConfirmBeforeConnect is { } confirm)
        {
            var allowed = await OneAtATimeAsync(async () =>
            {
                if (batch is not null && batch.PreConnectDecisions.TryGetValue(protocolId, out var decided))
                    return decided;
                var result = await confirm(protocolId).ConfigureAwait(false);
                if (batch is not null)
                    batch.PreConnectDecisions[protocolId] = result;
                return result;
            }).ConfigureAwait(false);
            if (!allowed) return;
        }

        LoginPromptResult? answer = null;
        TypedKeyPassphrases? passphrases = null;
        var lastPasswordOnly = false;
        var lastShowDomain = true;
        var vaultProblemsOffered = new HashSet<VaultProblem>();
        while (true)
        {
            try
            {
                // Disposed on the way out of this block, so nothing shows as connecting while the dialog is up.
                using var _ = BeginConnecting?.Invoke(name);
                await connect(answer?.Login, passphrases).ConfigureAwait(false);
                break;
            }
            catch (KeyPassphraseNeededException ex) when (AskForKeyPassphrase is { } askForPassphrase)
            {
                var typed = await OneAtATimeAsync(() => askForPassphrase(new KeyPassphraseRequest(name, ex.Reason))).ConfigureAwait(false);
                if (typed is null)
                {
                    if (batch is not null) return;
                    throw;
                }
                (passphrases ??= new TypedKeyPassphrases()).Set(ex.KeyPath, typed.Passphrase);
            }
            // The other account failures aren't asked about: typing the same account's password again can't fix them.
            catch (CredentialFailureException ex) when (AskForLogin is { } ask
                && ex.Failure is CredentialFailure.Missing or CredentialFailure.Rejected)
            {
                lastPasswordOnly = ex.PasswordOnly;
                lastShowDomain   = !ex.PasswordOnly && ex.SupportsDomain;
                var canSave = savedProfileId is { } id && await CanSaveLoginAsync(id).ConfigureAwait(false);
                var request = new LoginPromptRequest(name, ex.Message, ex.Username, ex.Domain,
                    CanSave: canSave,
                    Save: canSave && answer?.Save == true,
                    PasswordOnly: lastPasswordOnly,
                    ShowDomain: lastShowDomain);
                answer = await OneAtATimeAsync(() => ask(request)).ConfigureAwait(false);
                if (answer is null)
                {
                    if (batch is not null) return;
                    throw;
                }
            }
            catch (VaultUnavailableException ex) when (savedProfileId is not null && FixVault is { } fix && vaultProblemsOffered.Add(ex.Problem))
            {
                var fixedVault = await OneAtATimeAsync(async () =>
                {
                    if (batch is not null && batch.DeclinedVaultProblems.Contains(ex.Problem))
                        return false;
                    var result = await fix(ex).ConfigureAwait(false);
                    if (batch is not null && !result)
                        batch.DeclinedVaultProblems.Add(ex.Problem);
                    return result;
                }).ConfigureAwait(false);
                if (!fixedVault)
                    throw;
            }
        }

        if (savedProfileId is { } profileId && answer is { Save: true })
            await SaveLoginAsync(profileId, name, answer.Login, lastPasswordOnly, lastShowDomain).ConfigureAwait(false);
    }

    /// <summary>
    /// Whether a login can be saved to the connection: it has no credential, or one in the OS keychain, which is
    /// the only place PolyTerm can write. One from another provider (KeePass, Bitwarden) is left in charge, so
    /// the login has to be fixed there or in Edit Connection. A credential inherited from a folder counts.
    /// </summary>
    private async Task<bool> CanSaveLoginAsync(Guid profileId)
    {
        if (_credentialWriter is null) return false;
        var profile = await _store.ResolveAsync(profileId).ConfigureAwait(false);
        return profile.Credential is null or { ProviderId: OsKeychainProvider.Id };
    }

    /// <summary>
    /// Saves a login that has just connected: the password to the connection's own keychain entry, and the
    /// username and domain to its settings (when those fields apply), because the username setting wins over
    /// the credential's and the domain is only a setting. Clears <see cref="InheritanceMask.Credential"/> (and
    /// <see cref="InheritanceMask.Settings"/> when saving a username) so the profile no longer claims to inherit
    /// fields that now hold an explicit per-connection login (issue #591). A failure is reported rather than
    /// thrown, since the connection itself is open.
    /// </summary>
    private async Task SaveLoginAsync(Guid profileId, string connectionName, TypedLogin login, bool passwordOnly, bool saveDomain)
    {
        try
        {
            // The connection can be edited while it's connecting.
            if (!await CanSaveLoginAsync(profileId).ConfigureAwait(false))
                throw new InvalidOperationException("The connection now uses a vault entry.");

            var credential = await _credentialWriter!.WriteAsync($"PolyTerm/{profileId}", login.Username, login.Password)
                .ConfigureAwait(false);

            // Read after the write, which can wait on an OS prompt, so that edits made meanwhile are kept. Not
            // resolved: values inherited from a folder mustn't be copied into the connection.
            var profile = await _store.GetByIdAsync(profileId).ConfigureAwait(false)
                ?? throw new InvalidOperationException("The connection has been deleted.");
            profile.Credential = credential;
            profile.Inherit &= ~InheritanceMask.Credential;
            if (!passwordOnly)
            {
                profile.Settings[ProfileInheritance.UsernameSettingKey] = JsonSerializer.SerializeToElement(login.Username);
                profile.Inherit &= ~InheritanceMask.Settings;
            }
            if (saveDomain)
            {
                if (login.Domain is null) profile.Settings.Remove("domain");
                else profile.Settings["domain"] = JsonSerializer.SerializeToElement(login.Domain);
            }
            await _store.SaveAsync(profile).ConfigureAwait(false);

            // The nodes hold the profiles Edit Connection opens, so they have to be read again.
            await LoadAsync().ConfigureAwait(false);
        }
        catch (Exception ex)
        {
            NotifyError($"Connected to {connectionName}, but couldn't save the login: {ex.Message}");
        }
    }

    private Task<T> OneAtATimeAsync<T>(Func<Task<T>> ask) => _promptQueue.RunAsync(ask);

    /// <summary>
    /// Deletes the node's profile from the store, and its password from the OS keychain unless another profile
    /// still refers to it (issue #617), then reloads the tree. A no-op for ad-hoc nodes (issue #33) — they were
    /// never saved, so there's nothing to delete.
    /// </summary>
    internal async Task DeleteNodeAsync(ConnectionNodeViewModel node)
    {
        if (node.IsAdHoc) return;

        // As stored: the node's own copy can be out of date.
        var credential = (await _store.GetByIdAsync(node.Profile.Id).ConfigureAwait(false))?.Credential
            ?? node.Profile.Credential;
        await _store.DeleteAsync(node.Profile.Id).ConfigureAwait(false);
        await OsKeychainCleanup.ReleaseAsync(_credentialWriter, _store, credential).ConfigureAwait(false);
        await LoadAsync().ConfigureAwait(false);
    }

    /// <summary>
    /// Saves a copy of <paramref name="profile"/> (named "&lt;name&gt; (copy)", same folder) and reloads the tree.
    /// Everything but the id, name and timestamps is copied, including the vault credential reference (never
    /// the secret) and folder inheritance (issue #512). A test fails when <see cref="ConnectionProfile"/> gains
    /// a property, so a new one gets a decision here.
    /// </summary>
    internal async Task DuplicateNodeAsync(ConnectionProfile profile)
    {
        var copy = new ConnectionProfile
        {
            Name       = profile.Name + " (copy)",
            ProtocolId = profile.ProtocolId,
            Host       = profile.Host,
            Port       = profile.Port,
            Credential = profile.Credential,
            Settings   = new Dictionary<string, System.Text.Json.JsonElement>(profile.Settings),
            Inherit    = profile.Inherit,
            ParentId   = profile.ParentId,
        };
        await _store.SaveAsync(copy).ConfigureAwait(false);
        await LoadAsync().ConfigureAwait(false);
    }

    // ── Tab groups (issue #724) ──────────────────────────────────────────────

    /// <summary>Whether a connection in the tree has this tab group. UI thread.</summary>
    internal bool UsesTabGroup(string name) => Flatten(RootNodes).Any(n => n.Profile.IsInTabGroup(name));

    /// <summary>The tab groups the saved connections have, compared without case, or null if they can't be read.</summary>
    internal async Task<IReadOnlySet<string>?> TabGroupsInUseAsync()
    {
        try
        {
            var all = await _store.GetAllAsync().ConfigureAwait(false);
            return all.Where(p => !p.IsFolder).Select(p => p.Settings.GetTabGroup()).OfType<string>()
                .ToHashSet(StringComparer.OrdinalIgnoreCase);
        }
        catch (Exception)
        {
            return null;
        }
    }

    /// <summary>Renames a tab group in the tree's own copies of the connections, without saving. UI thread.</summary>
    internal void RenameTabGroupInNodes(string from, string to)
    {
        foreach (var node in Flatten(RootNodes).Where(n => n.Profile.IsInTabGroup(from)))
            node.Profile.Settings.SetTabGroup(to);
    }

    /// <summary>
    /// Renames a tab group in every saved connection that has it, then reloads the tree. One that can't be saved keeps
    /// the old name and doesn't stop the rest: the error banner names it. Never throws.
    /// </summary>
    /// <returns>False if a connection may still have the old name.</returns>
    internal async Task<bool> RenameTabGroupAsync(string from, string to)
    {
        var failed = new List<string>();
        var done = false;
        try
        {
            var affected = (await _store.GetAllAsync().ConfigureAwait(false)).Where(p => p.IsInTabGroup(from)).ToList();
            if (affected.Count == 0) return true;

            string? reason = null;
            foreach (var listed in affected)
            {
                try
                {
                    // Read again just before saving, so that an edit made meanwhile is kept.
                    if (await _store.GetByIdAsync(listed.Id).ConfigureAwait(false) is not { } profile || !profile.IsInTabGroup(from)) continue;
                    profile.Settings.SetTabGroup(to);
                    await _store.SaveAsync(profile).ConfigureAwait(false);
                }
                catch (Exception ex)
                {
                    failed.Add(listed.Name);
                    reason ??= ex.Message;
                }
            }
            done = failed.Count == 0;
            if (!done)
                NotifyError($"The tab group is now called {to}, but these connections still have {from}: {string.Join(", ", failed)}. {reason}");

            await LoadAsync().ConfigureAwait(false);
        }
        catch (Exception ex)
        {
            NotifyError($"The tab group is now called {to}, but its saved connections couldn't be updated: {ex.Message}");
        }
        return done;
    }

    internal void RequestEdit(ConnectionProfile profile) =>
        EditRequested?.Invoke(this, profile);

    internal void RequestRename(ConnectionProfile profile) =>
        RenameRequested?.Invoke(this, profile);
}

/// <summary>A single node (folder or connection) in <see cref="ConnectionTreeViewModel.RootNodes"/>, wrapping its <see cref="ConnectionProfile"/> and child nodes.</summary>
public sealed partial class ConnectionNodeViewModel : ViewModelBase
{
    private readonly ConnectionTreeViewModel _tree;

    public ConnectionProfile Profile { get; }
    public string Name    => Profile.Name;
    public bool IsFolder  => Profile.IsFolder;

    /// <summary>
    /// True for a dynamic, never-persisted node — a detected USB COM port, or the folder grouping
    /// more than 4 of them (issue #33). Never saved to <see cref="IProfileStore"/>, so Edit/Rename/
    /// Delete/Duplicate don't apply, and connecting goes through <see cref="ISessionManager.OpenDirectAsync"/>
    /// instead of resolving <see cref="Profile"/>'s id from the store.
    /// </summary>
    public bool IsAdHoc { get; }

    /// <summary>The node's ID in an icon set (issue #451).</summary>
    public string IconId => IsFolder ? "tree.folder" : IsAdHoc ? "tree.adhoc" : _tree.GetProtocolIcon(Profile.ProtocolId).IconId;

    /// <summary>The glyph to show if no icon set has <see cref="IconId"/>.</summary>
    public string Icon => IsFolder ? "🗂" : IsAdHoc ? "🔌" : _tree.GetProtocolIcon(Profile.ProtocolId).Glyph;
    public bool CanConnect   => !IsFolder && _tree.IsProtocolAvailable(Profile.ProtocolId, out _);
    public bool CanDuplicate => !IsFolder && !IsAdHoc;

    /// <summary>Direct child connections whose protocol is usable here, in tree order (issue #726).</summary>
    internal IReadOnlyList<ConnectionNodeViewModel> DirectConnectableChildren =>
        Children.Where(c => c.CanConnect).ToList();

    /// <summary>Whether "Open All in Tab Group" applies to this node: a saved folder with at least one direct available connection (issue #726).</summary>
    public bool CanOpenAllInTabGroup =>
        IsFolder && !IsAdHoc && !string.IsNullOrWhiteSpace(Name) && Children.Any(c => c.CanConnect);

    /// <summary>Whether the context menu shows a connect action ("Connect" or "Open All in Tab Group") above the first separator.</summary>
    public bool HasConnectAction => CanConnect || CanOpenAllInTabGroup;

    /// <summary>Whether Edit/Rename/Delete apply to this node — false for ad-hoc nodes (issue #33), which were never saved and have nothing to edit, rename, or delete.</summary>
    public bool CanModify => !IsAdHoc;

    /// <summary>Why <see cref="CanConnect"/> is false due to protocol unavailability (e.g. RDP on non-Windows), for a row tooltip. Null when connectable or when it's a folder.</summary>
    public string? UnavailableReason
    {
        get
        {
            if (IsFolder) return null;
            _tree.IsProtocolAvailable(Profile.ProtocolId, out var reason);
            return reason;
        }
    }

    /// <summary>Screen-reader name for a node in the connection tree (issue #660).</summary>
    public string AccessibleName =>
        !IsFolder && !string.IsNullOrWhiteSpace(UnavailableReason)
            ? $"{Name}, Unavailable: {UnavailableReason}"
            : Name;

    public override string ToString() => AccessibleName;

    public ObservableCollection<ConnectionNodeViewModel> Children { get; } = [];

    /// <summary>Whether this folder is expanded in the tree; two-way bound to the TreeViewItem so it survives <see cref="ConnectionTreeViewModel.LoadAsync"/> rebuilds.</summary>
    [ObservableProperty]
    private bool _isExpanded;

    public ConnectionNodeViewModel(ConnectionProfile profile, ConnectionTreeViewModel tree, bool isAdHoc = false)
    {
        Profile  = profile;
        _tree    = tree;
        IsAdHoc  = isAdHoc;
    }

    /// <summary>Opens a session for this node's profile; connection failures are reported via <see cref="ConnectionTreeViewModel.ErrorOccurred"/> rather than thrown.</summary>
    [RelayCommand]
    private async Task ConnectAsync()
    {
        try { await _tree.ConnectNodeAsync(this).ConfigureAwait(false); }
        catch (Exception ex) { _tree.NotifyError(ex.Message); }
    }

    /// <summary>Opens every direct available connection in this folder as a tab group named after the folder (issue #726).</summary>
    [RelayCommand]
    private Task OpenAllInTabGroupAsync() => CanOpenAllInTabGroup ? _tree.OpenFolderInTabGroupAsync(this) : Task.CompletedTask;

    [RelayCommand]
    private Task DeleteAsync() => CanModify ? _tree.DeleteNodeAsync(this) : Task.CompletedTask;

    [RelayCommand]
    private Task DuplicateAsync() => CanDuplicate ? _tree.DuplicateNodeAsync(Profile) : Task.CompletedTask;

    [RelayCommand]
    private void Edit()
    {
        if (CanModify) _tree.RequestEdit(Profile);
    }

    [RelayCommand]
    private void Rename()
    {
        if (CanModify) _tree.RequestRename(Profile);
    }
}
