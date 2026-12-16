using System.Globalization;
using System.Text.Json;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using PolyTerm.Engine;

namespace PolyTerm.App.ViewModels;

/// <summary>
/// Backs the "Edit Folder" dialog: a folder's name, parent folder, and optional inheritable defaults
/// (<c>Host</c>, <c>Port</c>, <c>Username</c>, and <c>Credential</c>) that child connections can inherit.
/// </summary>
public sealed partial class EditFolderViewModel : ViewModelBase
{
    private readonly IProfileStore _store;
    private readonly ConnectionProfile _folder;
    private readonly ConnectionTreeViewModel _tree;
    private readonly ICredentialWriter? _credWriter;

    private IReadOnlyDictionary<Guid, ConnectionProfile> _profilesById = new Dictionary<Guid, ConnectionProfile>();
    private InheritedValues _inheritedFromAncestors = new(null, null, null, null);

    /// <summary>A credential explicitly picked via <see cref="BrowseCredentialAsync"/> — takes priority over <see cref="Password"/> and any existing stored credential in <see cref="SaveAsync"/>.</summary>
    private CredentialReference? _pickedCredential;

    /// <summary>
    /// True once <see cref="ClearCredential"/> has been invoked — records that the user wants an existing
    /// credential binding removed on save rather than silently kept. Reset by <see cref="BrowseCredentialAsync"/>.
    /// </summary>
    private bool _credentialCleared;

    [ObservableProperty] [NotifyCanExecuteChangedFor(nameof(SaveCommand))]
    private string _name;

    [ObservableProperty] private IReadOnlyList<FolderItem> _parents = [];
    [ObservableProperty] private FolderItem? _selectedParent;

    [ObservableProperty] private string _host;

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(PortError))]
    [NotifyCanExecuteChangedFor(nameof(SaveCommand))]
    private string _portText;

    [ObservableProperty] private string _username;

    /// <summary>Plaintext password entered by the user; written to the OS keychain by <see cref="SaveAsync"/>, never persisted directly on the folder.</summary>
    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(UsernamePlaceholder))]
    [NotifyPropertyChangedFor(nameof(InheritedCredentialHint))]
    private string _password = "";

    /// <summary>Human-readable label for the folder's bound vault/keychain credential, or null when none is bound.</summary>
    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(UsernamePlaceholder))]
    [NotifyPropertyChangedFor(nameof(PasswordPlaceholder))]
    [NotifyPropertyChangedFor(nameof(InheritedCredentialHint))]
    private string? _selectedCredentialLabel;

    /// <summary>The bound credential's own username, if known.</summary>
    [ObservableProperty] [NotifyPropertyChangedFor(nameof(UsernamePlaceholder))]
    private string? _credentialUsername;

    /// <summary>Why the last Save attempt failed (shown above the dialog's buttons), or null.</summary>
    [ObservableProperty] private string? _saveError;

    /// <summary>Credential providers available to <see cref="BrowseCredentialAsync"/>.</summary>
    public IReadOnlyList<ICredentialProvider> CredentialProviders { get; }

    /// <summary>Whether at least one credential provider is registered.</summary>
    public bool HasCredentialProviders => CredentialProviders.Count > 0;

    /// <summary>Whether the folder already had a stored credential when the dialog opened.</summary>
    public bool HasExistingCredential => _folder.Credential is not null;

    private bool HasActiveCredential =>
        _pickedCredential is not null
        || !string.IsNullOrEmpty(Password)
        || (HasExistingCredential && !_credentialCleared);

    /// <summary>Validation error for <see cref="PortText"/> when non-blank and outside 1–65535, or null when valid.</summary>
    public string? PortError =>
        TryParsePort(PortText, out _)
            ? null
            : "Port must be a number between 1 and 65535.";

    /// <summary>Placeholder for <see cref="Host"/>, showing the nearest ancestor folder's value when one is set.</summary>
    public string HostPlaceholder =>
        _inheritedFromAncestors.Host is { } inherited
            ? $"{inherited.Value} (from {inherited.Source.Name})"
            : "Leave blank to inherit from parent folder";

    /// <summary>Placeholder for <see cref="PortText"/>, showing the nearest ancestor folder's value when one is set.</summary>
    public string PortPlaceholder =>
        _inheritedFromAncestors.Port is { } inherited
            ? $"{inherited.Value} (from {inherited.Source.Name})"
            : "Optional";

    /// <summary>
    /// Placeholder for <see cref="Username"/>: shows an ancestor folder's username if set, else the folder's
    /// bound credential's username (unless a typed password would replace it), else an inheritance hint.
    /// </summary>
    public string UsernamePlaceholder
    {
        get
        {
            if (_inheritedFromAncestors.Username is { } inherited)
                return $"{inherited.Value} (from {inherited.Source.Name})";
            if (!string.IsNullOrWhiteSpace(CredentialUsername)
                && !(_pickedCredential is null && Password.Length > 0))
                return $"{CredentialUsername} (from the credential)";
            return "Leave blank to inherit from parent folder";
        }
    }

    /// <summary>Placeholder for <see cref="Password"/>, distinguishing an existing credential from an empty one.</summary>
    public string PasswordPlaceholder =>
        HasExistingCredential && !_credentialCleared && _pickedCredential is null
            ? "Leave blank to keep existing credential"
            : "Optional — saved to OS keychain";

    /// <summary>Hint shown below the credential row when this folder has no credential set and an ancestor folder supplies one.</summary>
    public string? InheritedCredentialHint =>
        !HasActiveCredential && _inheritedFromAncestors.Credential is { } inherited
            ? $"No credential set — child connections can inherit from {inherited.Source.Name}."
            : null;

    /// <summary>Opens the credential vault picker dialog and returns the chosen entry, or null if cancelled. Set by <c>EditFolderWindow</c>.</summary>
    public Func<Task<CredentialPickResult?>>? OpenCredentialPickerAsync { get; set; }

    /// <summary>True once <see cref="SaveAsync"/> has committed the change.</summary>
    public bool Saved { get; private set; }
    public event EventHandler? RequestClose;

    public EditFolderViewModel(
        IProfileStore store,
        ConnectionProfile folder,
        ConnectionTreeViewModel tree,
        ICredentialWriter? credWriter = null,
        IReadOnlyList<ICredentialProvider>? credentialProviders = null)
    {
        _store       = store;
        _folder      = folder;
        _tree        = tree;
        _credWriter  = credWriter;
        CredentialProviders = credentialProviders ?? [];

        _name     = folder.Name;
        _host     = folder.Host ?? "";
        _portText = folder.Port?.ToString(CultureInfo.InvariantCulture) ?? "";
        _username = ProfileInheritance.TryGetNonEmptyUsername(folder.Settings, out var existingUsername)
            ? existingUsername
            : "";

        _ = LoadParentsAsync();
        if (HasExistingCredential)
            _ = ResolveExistingCredentialLabelAsync();
    }

    partial void OnSelectedParentChanged(FolderItem? value) => UpdateInheritedFromAncestors();

    private void UpdateInheritedFromAncestors()
    {
        var ancestors = ProfileInheritance.GetAncestors(SelectedParent?.Id, _profilesById, _folder.Id);
        _inheritedFromAncestors = ProfileInheritance.ResolveFromAncestors(ancestors);
        OnPropertyChanged(nameof(HostPlaceholder));
        OnPropertyChanged(nameof(PortPlaceholder));
        OnPropertyChanged(nameof(UsernamePlaceholder));
        OnPropertyChanged(nameof(InheritedCredentialHint));
    }

    private async Task LoadParentsAsync()
    {
        var all = await _store.GetAllAsync().ConfigureAwait(false);
        var byId = all.ToDictionary(p => p.Id);
        var parents = BuildParentChoices(all, _folder);
        var selected = parents.FirstOrDefault(f => f.Id == _folder.ParentId) ?? parents[0];
        await Avalonia.Threading.Dispatcher.UIThread.InvokeAsync(() =>
        {
            _profilesById  = byId;
            Parents        = parents;
            SelectedParent = selected;
            UpdateInheritedFromAncestors();
        });
    }

    /// <summary>
    /// Root plus every folder the edited folder may be moved into: all folders except itself and its own
    /// descendants (moving a folder inside its own subtree would detach it from the tree).
    /// </summary>
    internal static IReadOnlyList<FolderItem> BuildParentChoices(IReadOnlyList<ConnectionProfile> all, ConnectionProfile folder)
    {
        var byId = all.ToDictionary(p => p.Id);
        var excluded = new HashSet<Guid> { folder.Id };
        bool grew;
        do
        {
            grew = false;
            foreach (var p in all)
                if (p.IsFolder && !excluded.Contains(p.Id) && p.ParentId is { } pid && excluded.Contains(pid))
                    grew |= excluded.Add(p.Id);
        } while (grew);

        var items = new List<FolderItem> { new(null, "— Root —") };
        items.AddRange(all.Where(p => p.IsFolder && !excluded.Contains(p.Id))
            .Select(p => new FolderItem(p.Id, Path(p, byId)))
            .OrderBy(f => f.DisplayName, StringComparer.OrdinalIgnoreCase));
        return items;
    }

    /// <summary>
    /// Parses an optional port string: blank or whitespace yields <c>null</c> and returns true;
    /// otherwise requires an integer in 1–65535.
    /// </summary>
    internal static bool TryParsePort(string? text, out int? port)
    {
        if (string.IsNullOrWhiteSpace(text))
        {
            port = null;
            return true;
        }

        if (int.TryParse(text.Trim(), NumberStyles.None, CultureInfo.InvariantCulture, out var parsed)
            && parsed is >= 1 and <= 65535)
        {
            port = parsed;
            return true;
        }

        port = null;
        return false;
    }

    private static string Path(ConnectionProfile folder, IReadOnlyDictionary<Guid, ConnectionProfile> byId)
    {
        var parts = new List<string>();
        var seen = new HashSet<Guid>();
        for (var current = folder; current is not null && seen.Add(current.Id);
             current = current.ParentId is { } pid && byId.TryGetValue(pid, out var p) ? p : null)
            parts.Insert(0, current.Name);
        return string.Join(" / ", parts);
    }

    /// <summary>
    /// Opens the credential vault picker via <see cref="OpenCredentialPickerAsync"/> and records any chosen
    /// entry as <see cref="_pickedCredential"/>, taking priority over <see cref="Password"/> on save.
    /// </summary>
    [RelayCommand]
    private async Task BrowseCredentialAsync()
    {
        if (OpenCredentialPickerAsync is null) return;
        var result = await OpenCredentialPickerAsync().ConfigureAwait(true);
        if (result is null) return;

        _pickedCredential = new CredentialReference(result.Summary.ProviderId, result.Summary.ItemRef);
        _credentialCleared = false;
        SelectedCredentialLabel = NewConnectionViewModel.BuildCredentialLabel(result.ProviderDisplayName, result.Summary);
        CredentialUsername = result.Summary.Username;
        OnPropertyChanged(nameof(PasswordPlaceholder));
        OnPropertyChanged(nameof(InheritedCredentialHint));
    }

    /// <summary>
    /// Clears a picked or existing credential binding so <see cref="SaveAsync"/> detaches it
    /// (unless a new password is typed or another vault entry is picked before saving).
    /// </summary>
    [RelayCommand]
    private void ClearCredential()
    {
        _pickedCredential = null;
        _credentialCleared = true;
        SelectedCredentialLabel = null;
        CredentialUsername = null;
        OnPropertyChanged(nameof(PasswordPlaceholder));
        OnPropertyChanged(nameof(InheritedCredentialHint));
    }

    private async Task ResolveExistingCredentialLabelAsync()
    {
        if (_folder.Credential is not { } reference) return;

        var provider = CredentialProviders.FirstOrDefault(p => p.ProviderId == reference.ProviderId);
        if (provider is null)
        {
            await Avalonia.Threading.Dispatcher.UIThread.InvokeAsync(() =>
            {
                if (_pickedCredential is not null || _credentialCleared) return;
                SelectedCredentialLabel = $"(unknown provider '{reference.ProviderId}')";
            });
            return;
        }

        try
        {
            var match = provider is ICredentialDescriber describer
                ? describer.Describe(reference)
                : (await provider.BrowseAsync().ConfigureAwait(false)).FirstOrDefault(i => i.ItemRef == reference.ItemRef);
            await Avalonia.Threading.Dispatcher.UIThread.InvokeAsync(() =>
            {
                if (_pickedCredential is not null || _credentialCleared) return;
                CredentialUsername = match?.Username;
                SelectedCredentialLabel = match is null
                    ? $"{provider.DisplayName}: (item not found)"
                    : NewConnectionViewModel.BuildCredentialLabel(provider.DisplayName, match);
            });
        }
        catch
        {
            await Avalonia.Threading.Dispatcher.UIThread.InvokeAsync(() =>
            {
                if (_pickedCredential is not null || _credentialCleared) return;
                SelectedCredentialLabel = $"{provider.DisplayName}: (unable to resolve)";
            });
        }
    }

    /// <summary>Persists the folder's name, parent, and optional inheritable defaults, then reloads the connection tree.</summary>
    [RelayCommand(CanExecute = nameof(CanSave))]
    private async Task SaveAsync()
    {
        if (!TryParsePort(PortText, out var parsedPort))
            return;

        SaveError = null;

        var previousCredential = _folder.Credential;
        CredentialReference? nextCredential = previousCredential;
        if (_pickedCredential is not null)
        {
            nextCredential = _pickedCredential;
        }
        else if (!string.IsNullOrEmpty(Password) && _credWriter is not null)
        {
            var key = $"PolyTerm/{_folder.Id}";
            try
            {
                nextCredential = await _credWriter.WriteAsync(key, Username.Trim(), Password).ConfigureAwait(false);
            }
            catch (Exception ex)
            {
                await Avalonia.Threading.Dispatcher.UIThread.InvokeAsync(() =>
                    SaveError = $"Couldn't store the password in the OS keychain: {ex.Message}");
                return;
            }
        }
        else if (_credentialCleared)
        {
            nextCredential = null;
        }

        var trimmedHost = Host.Trim();
        var trimmedUsername = Username.Trim();

        _folder.Name = Name.Trim();
        if (Parents.Count > 0)
            _folder.ParentId = SelectedParent?.Id;
        _folder.Host       = trimmedHost.Length > 0 ? trimmedHost : null;
        _folder.Port       = parsedPort;
        _folder.Credential = nextCredential;

        if (trimmedUsername.Length > 0)
            _folder.Settings[ProfileInheritance.UsernameSettingKey] = JsonSerializer.SerializeToElement(trimmedUsername);
        else
            _folder.Settings.Remove(ProfileInheritance.UsernameSettingKey);

        await _store.SaveAsync(_folder).ConfigureAwait(false);

        // A password in the keychain that this save cleared or replaced with a vault entry (issue #617).
        await OsKeychainCleanup.ReleaseAsync(_credWriter, _store, previousCredential).ConfigureAwait(false);

        await Avalonia.Threading.Dispatcher.UIThread.InvokeAsync(async () =>
        {
            await _tree.LoadCommand.ExecuteAsync(null);
            Saved = true;
            RequestClose?.Invoke(this, EventArgs.Empty);
        });
    }

    private bool CanSave() => !string.IsNullOrWhiteSpace(Name) && TryParsePort(PortText, out _);
}
