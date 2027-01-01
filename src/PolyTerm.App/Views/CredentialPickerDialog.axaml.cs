using System.ComponentModel;
using Avalonia.Automation;
using Avalonia.Controls;
using Avalonia.Input;
using Avalonia.Interactivity;
using PolyTerm.App.Vault;
using PolyTerm.App.ViewModels;
using PolyTerm.Engine;

namespace PolyTerm.App.Views;

/// <summary>What the credential picker needs to show the vault's state and act on it (issue #491).</summary>
/// <param name="Monitor">The status bar's vault monitor: the state, and which provider it's about.</param>
/// <param name="RunAction">
/// Runs a vault action with its dialog over the given window, then reads the vault again; true if it went ahead.
/// Never throws.
/// </param>
public sealed record CredentialPickerVault(VaultStatusMonitor Monitor, Func<VaultAction, Window, Task<bool>> RunAction);

/// <summary>
/// Lets the user browse every registered <see cref="ICredentialProvider"/> (OS keychain, and KeePass/
/// Bitwarden if enabled) and pick an existing vault entry for a connection profile, instead of typing a
/// password by hand — the "Browse…" picker <c>ICredentialProvider.BrowseAsync</c> was always meant to
/// back (issue #73's remaining scope item). Closes with a <see cref="CredentialPickResult"/>, or
/// <c>null</c> if cancelled.
/// </summary>
public sealed partial class CredentialPickerDialog : Window
{
    private readonly IReadOnlyList<ICredentialProvider> _providers = [];

    /// <summary>The provider's full, unfiltered result from its last <see cref="ICredentialProvider.BrowseAsync"/> call — <see cref="ItemsList"/>'s source is always a filtered view over this, never re-queried per keystroke.</summary>
    private IReadOnlyList<CredentialSummary> _allItems = [];

    /// <summary>
    /// Non-null while there's no item list to filter: loading, provider unavailable, or the load failed.
    /// <see cref="ApplySearchFilter"/> shows this instead of "No entries found.", since clearing the search
    /// box on a provider switch raises TextChanged through the dispatcher and can run the filter after
    /// the load has already finished.
    /// </summary>
    private string? _loadStatus;

    /// <summary>Whether <see cref="CredentialKind.SshKey"/> entries are listed — only SSH connections can use them (issue #283).</summary>
    private readonly bool _includeSshKeys;

    /// <summary>The vault this run uses, whose state shows above the list while its provider is selected (issue #491); null for none.</summary>
    private readonly CredentialPickerVault? _vault;

    /// <summary>The connection's address, for a provider that can't list its entries (issue #646); null for none.</summary>
    private readonly string? _address;

    /// <summary>The address the entries shown were looked up for, or null when they're the provider's whole list.</summary>
    private string? _lookedUp;

    /// <summary>What <see cref="VaultActionButton"/> does now; null while it's hidden.</summary>
    private VaultAction? _vaultAction;

    /// <summary>The vault state last shown (its text), or null for none: the list is loaded again when it changes.</summary>
    private string? _shownVaultState;

    /// <summary>Counts loads, so a load that a newer one overtook (a provider switch, or the vault unlocking) drops its result.</summary>
    private int _loadGeneration;

    /// <summary>
    /// The load that's checking the vault alongside asking the provider, or 0. What that check finds doesn't load the
    /// list again: both ask KeePass at the same time, so they agree.
    /// </summary>
    private int _loadCheckingVault;

    public CredentialPickerDialog() => InitializeComponent();

    /// <param name="providers">Providers to browse.</param>
    /// <param name="includeSshKeys">List SSH key entries as well as passwords; pass true only for an SSH connection (issue #283).</param>
    /// <param name="vault">The vault this run uses, to show its state and the action that fits it (issue #491); null for none.</param>
    /// <param name="address">
    /// The connection's address, such as <c>ssh://host:22</c>, for a provider that can't list its entries; null for a
    /// folder, or with no host yet.
    /// </param>
    public CredentialPickerDialog(IReadOnlyList<ICredentialProvider> providers, bool includeSshKeys = false,
        CredentialPickerVault? vault = null, string? address = null) : this()
    {
        _address = address;
        _providers = providers;
        _includeSshKeys = includeSshKeys;
        _vault = vault;
        if (vault is not null)
        {
            vault.Monitor.PropertyChanged += OnVaultChanged;
            Closed += (_, _) => vault.Monitor.PropertyChanged -= OnVaultChanged;
        }

        ProviderCombo.ItemsSource = providers.Select(p => p.DisplayName).ToList();
        if (providers.Count > 0) ProviderCombo.SelectedIndex = 0;
    }

    private ICredentialProvider? SelectedProvider =>
        ProviderCombo.SelectedIndex >= 0 && ProviderCombo.SelectedIndex < _providers.Count ? _providers[ProviderCombo.SelectedIndex] : null;

    /// <summary>The vault's state, while the selected provider is the vault this run uses; null otherwise.</summary>
    private VaultStatus? SelectedVaultStatus =>
        _vault is { } vault && SelectedProvider?.ProviderId is { } id && id == vault.Monitor.ProviderId
            ? vault.Monitor.ProviderStatus
            : null;

    private async void ProviderCombo_SelectionChanged(object? sender, SelectionChangedEventArgs e)
    {
        SearchBox.Text = "";
        await LoadItemsAsync(checkVault: true);
    }

    /// <param name="checkVault">Read the vault's state again as well (a KeePass check), unless an action just did.</param>
    private async Task LoadItemsAsync(bool checkVault)
    {
        var generation = ++_loadGeneration;
        _allItems = [];
        ItemsList.ItemsSource = null;
        SelectButton.IsEnabled = false;
        NoticeText.IsVisible = false;
        ShowVaultState();

        if (SelectedProvider is not { } provider)
        {
            SetLoadStatus("");
            return;
        }

        SetLoadStatus("Loading…");

        // KeePass's state is only known by checking; what the check finds arrives through OnVaultChanged.
        // Bitwarden's BrowseAsync below already verifies/refreshes the session against the server (issue #500).
        var vaultCheck = Task.CompletedTask;
        if (checkVault && SelectedVaultStatus is not null)
        {
            _loadCheckingVault = generation;
            vaultCheck = _vault!.Monitor.RefreshAsync(verify: false);
        }

        // This runs from an async void event handler, so anything that escapes here reaches the UI
        // thread unhandled and terminates the app (issue #200: one undecryptable Bitwarden item did
        // exactly that). Show the failure in the dialog instead.
        string? status = null;
        IReadOnlyList<CredentialSummary> loaded = [];
        string? lookedUp = null;
        try
        {
            if (!await provider.IsAvailableAsync().ConfigureAwait(true))
            {
                status = $"{provider.DisplayName} is not reachable or unlocked right now.";
            }
            else
            {
                IReadOnlyList<CredentialSummary> items = [];
                if (provider is not ICredentialLookup lookup || await lookup.CanListAsync().ConfigureAwait(true))
                {
                    items = await provider.BrowseAsync().ConfigureAwait(true);
                }
                else if (_address is null)
                {
                    status = $"{provider.DisplayName} can't list its entries, and there's no address to look up. {lookup.ListingHint}";
                }
                else
                {
                    items = await lookup.LookUpAsync(_address).ConfigureAwait(true);
                    lookedUp = _address;
                }

                // Trashed items are listed only for the edit dialog's label; never offer one (issue #485).
                loaded = items.Where(i => !i.InTrash && (_includeSshKeys || i.Kind != CredentialKind.SshKey)).ToList();
            }
        }
        catch (Exception ex)
        {
            status = $"Couldn't load entries from {provider.DisplayName}: {ex.Message}";
        }

        try
        {
            await vaultCheck.ConfigureAwait(true);
        }
        catch (Exception)
        {
            // The monitor never throws; a failed check only leaves the state as it was.
        }
        finally
        {
            if (_loadCheckingVault == generation) _loadCheckingVault = 0;
        }

        if (generation != _loadGeneration) return;

        if (status is not null)
        {
            SetLoadStatus(status);
            return;
        }

        _allItems = loaded;
        _lookedUp = lookedUp;
        NoticeText.Text = lookedUp is not null && loaded.Count > 0
            ? $"Showing the entries for {lookedUp}."
            : (provider as ICredentialBrowseNotice)?.BrowseNotice;
        NoticeText.IsVisible = !string.IsNullOrEmpty(NoticeText.Text);
        _loadStatus = null;
        ApplySearchFilter();
    }

    /// <summary>Shows the vault's state above the list while the vault's provider is selected, and hides it otherwise.</summary>
    private void ShowVaultState()
    {
        var status = SelectedVaultStatus;
        VaultStrip.IsVisible = status is not null;
        _shownVaultState = status?.Text;
        _vaultAction = status is null ? null : VaultStatusDescriber.PickerAction(status);
        if (status is null) return;

        VaultText.Text = status.Text;
        VaultIcon.IconId = status.IconId;
        VaultState.Classes.Set("success", status.IsSuccess);
        VaultState.Classes.Set("warning", status.IsWarning);
        VaultState.Classes.Set("danger", status.IsDanger);
        ToolTip.SetTip(VaultState, status.Tooltip);
        AutomationProperties.SetName(VaultState, $"{status.Subject}, {status.Text}");

        VaultActionButton.IsVisible = _vaultAction is not null;
        VaultActionButton.Content = _vaultAction is { } action ? VaultStatusDescriber.PickerLabel(action) : null;
    }

    /// <summary>
    /// The vault changed while the picker is open: an action from the picker, a check, or Bitwarden unlocking or locking
    /// on its own. Shows the new state and, when the state itself changed (not only when it was last checked), lists the
    /// entries again: a vault that became usable fills the list, and the line under the list follows the state.
    /// </summary>
    private async void OnVaultChanged(object? sender, PropertyChangedEventArgs e)
    {
        if (e.PropertyName != nameof(VaultStatusMonitor.ProviderStatus)) return;
        var before = _shownVaultState;
        ShowVaultState();
        if (_shownVaultState is not null && _shownVaultState != before && _loadCheckingVault != _loadGeneration)
            await LoadItemsAsync(checkVault: false);
    }

    /// <summary>Runs the vault's action with its dialog over the picker (issue #491).</summary>
    private async void VaultAction_Click(object? sender, RoutedEventArgs e)
    {
        if (_vault is null || _vaultAction is not { } action) return;

        VaultActionButton.IsEnabled = false;
        try
        {
            await _vault.RunAction(action, this).ConfigureAwait(true);
        }
        catch (Exception)
        {
            // RunAction never throws, but this is async void, so make sure: the state shown stays as it was.
        }
        finally
        {
            VaultActionButton.IsEnabled = true;
        }

        // A state the action changed has already loaded the list again, through OnVaultChanged.
        ShowVaultState();
    }

    private void SetLoadStatus(string status)
    {
        _loadStatus = status;
        StatusText.Text = status;
    }

    /// <summary>
    /// Filters the already-loaded <see cref="_allItems"/> by <see cref="SearchBox"/>'s text (a plain
    /// case-insensitive substring match against display name, username, location and key fingerprint) - a client-side filter over
    /// data already fetched, not a re-query per keystroke, since <see cref="ICredentialProvider.BrowseAsync"/>
    /// can mean a real network round-trip (KeePassRPC, Bitwarden) that a growing vault makes worth
    /// avoiding on every keypress.
    /// </summary>
    private void SearchBox_TextChanged(object? sender, Avalonia.Controls.TextChangedEventArgs e) => ApplySearchFilter();

    private void ApplySearchFilter()
    {
        if (_loadStatus is not null)
        {
            StatusText.Text = _loadStatus;
            return;
        }

        var query = SearchBox.Text?.Trim();
        var filtered = string.IsNullOrEmpty(query)
            ? _allItems
            : _allItems.Where(i =>
                i.DisplayName.Contains(query, StringComparison.OrdinalIgnoreCase) ||
                (i.Username?.Contains(query, StringComparison.OrdinalIgnoreCase) ?? false) ||
                (i.Location?.Contains(query, StringComparison.OrdinalIgnoreCase) ?? false) ||
                (i.KeyFingerprint?.Contains(query, StringComparison.OrdinalIgnoreCase) ?? false)).ToList();

        ItemsList.ItemsSource = filtered;
        StatusText.Text = _allItems.Count == 0
            ? _lookedUp is null ? "No entries found." : $"No entries found for {_lookedUp}."
            : filtered.Count == 0
                ? "No entries match your search."
                : "";
    }

    private void ItemsList_SelectionChanged(object? sender, SelectionChangedEventArgs e) =>
        SelectButton.IsEnabled = ItemsList.SelectedItem is CredentialSummary { CanPick: true };

    private void ItemsList_DoubleTapped(object? sender, TappedEventArgs e) => CloseWithSelection();

    private void Select_Click(object? sender, RoutedEventArgs e) => CloseWithSelection();

    private void CloseWithSelection()
    {
        if (ItemsList.SelectedItem is not CredentialSummary { CanPick: true } summary || ProviderCombo.SelectedIndex < 0) return;
        var provider = _providers[ProviderCombo.SelectedIndex];
        Close(new CredentialPickResult(summary, provider.DisplayName));
    }

    private void Cancel_Click(object? sender, RoutedEventArgs e) => Close(null);
}
