using Avalonia.Controls;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using PolyTerm.App.Vault;
using PolyTerm.App.ViewModels;
using PolyTerm.Engine;

namespace PolyTerm.App.Views;

/// <summary>
/// The main window's part in the vault and the Linux keyring: what their status bar items, the menu and the credential
/// picker run, and offering to fix the vault when a connect fails.
/// </summary>
/// <param name="window">The main window, which every dialog here opens over, except a vault action started from another window.</param>
internal sealed class WindowVault(Window window)
{
    /// <summary>
    /// Runs one of the keyring item's actions (issue #489), then checks the keyring again. Never throws, since its
    /// caller is async void.
    /// </summary>
    internal async Task RunKeyringActionAsync(VaultAction action)
    {
        var vm = window.DataContext as MainViewModel;
        var monitor = vm?.Keyring;
        try
        {
            if (action == VaultAction.KeyringUnlock && monitor?.Keyring is { } keyring)
            {
                // The keyring shows its own prompt; nothing to say if it was cancelled, the item still shows Locked.
                if (await keyring.UnlockAsync().ConfigureAwait(true)) vm?.ShowStatusNotice("Keyring unlocked");
            }
            else if (action == VaultAction.KeyringHelp && monitor?.State is { } state)
            {
                var checkAgain = await new ConfirmDialog("Linux Keyring", KeyringStatusDescriber.Help(state),
                    "Check Again", destructive: false).ShowDialog<bool>(window).ConfigureAwait(true);
                if (!checkAgain) return;
            }

            if (monitor is not null) await monitor.RefreshAsync().ConfigureAwait(true);
        }
        catch (Exception ex)
        {
            App.Services.GetService<ILogger<MainWindow>>()?.LogWarning(ex, "Keyring action {Action} failed.", action.Id);
            vm?.ShowStatusNotice($"{action.Label.TrimEnd('…')} failed: {ex.Message}");
        }
    }

    /// <summary>
    /// Runs one of the vault item's actions (issue #487), then has the item read the vault again: some vaults are
    /// only known by checking. Never throws, since its callers are async void.
    /// </summary>
    /// <param name="action">The action.</param>
    /// <param name="owner">The window its dialog opens over: the main one unless given, such as the credential picker (issue #491).</param>
    /// <returns>Whether the action went ahead: false if its dialog was cancelled, it failed, or it didn't apply.</returns>
    internal async Task<bool> RunVaultActionAsync(VaultAction action, Window? owner = null)
    {
        var vm = window.DataContext as MainViewModel;
        var monitor = vm?.Vault;
        owner ??= window;
        try
        {
            var done = true;
            if (action == VaultAction.OpenVaultProvider)
                await new VaultSettingsWindow().ShowDialog(owner).ConfigureAwait(true);
            else if (action != VaultAction.Refresh) // for Refresh, the refresh below is the action
                done = monitor?.Active is { } vault
                    && await vault.RunAsync(action, owner, notice => vm?.ShowStatusNotice(notice)).ConfigureAwait(true);

            if (monitor is not null) await monitor.RefreshAsync(verify: action == VaultAction.Refresh).ConfigureAwait(true);
            return done;
        }
        catch (Exception ex)
        {
            App.Services.GetService<ILogger<MainWindow>>()?.LogWarning(ex, "Vault action {Action} failed.", action.Id);
            vm?.ShowStatusNotice($"{action.Label.TrimEnd('…')} failed: {ex.Message}");
            return false;
        }
    }

    /// <summary>
    /// The vault state and actions the connection dialog's credential picker shows (issue #491), or null when this run
    /// uses no external vault.
    /// </summary>
    internal CredentialPickerVault? PickerVault() =>
        (window.DataContext as MainViewModel)?.Vault is { ProviderId: not null } monitor
            ? new CredentialPickerVault(monitor, (action, owner) => RunVaultActionAsync(action, owner))
            : null;

    /// <summary>
    /// Offers to fix a vault that a connect from the tree couldn't get its credential from (issue #490): the vault
    /// does that itself (<see cref="ActiveVault.FixAsync"/>), with its own dialog where PolyTerm can fix the problem
    /// and Retry where it can't. Never throws: a failure counts as cancelled, and the connect shows its own error.
    /// </summary>
    /// <returns>True to try the connect again.</returns>
    internal async Task<bool> FixVaultAsync(VaultUnavailableException problem)
    {
        var monitor = (window.DataContext as MainViewModel)?.Vault;
        if (monitor?.Active is not { } vault) return false;
        try
        {
            return await vault.FixAsync(problem, action => RunVaultActionAsync(action), async message =>
            {
                var retry = await new ConfirmDialog(vault.Definition.DisplayName, message, "Retry", destructive: false)
                    .ShowDialog<bool>(window).ConfigureAwait(true);
                if (retry) await monitor.RefreshAsync().ConfigureAwait(true);
                return retry;
            }).ConfigureAwait(true);
        }
        catch (Exception ex)
        {
            App.Services.GetService<ILogger<MainWindow>>()?.LogWarning(ex, "Offering to fix the vault ({Problem}) failed.", problem.Problem);
            return false;
        }
    }

    /// <summary>The menu bar's vault login: the vault's own, without going through the status bar item.</summary>
    internal async Task VaultLogInAsync()
    {
        if ((window.DataContext as MainViewModel)?.Vault?.Active?.LogInAction is { } logIn)
            await RunVaultActionAsync(logIn).ConfigureAwait(true);
    }
}
