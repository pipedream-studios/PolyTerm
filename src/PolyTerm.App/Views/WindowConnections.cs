using Avalonia.Controls;
using Avalonia.Input;
using Avalonia.Threading;
using Microsoft.Extensions.DependencyInjection;
using PolyTerm.App.McpBridge;
using PolyTerm.App.ViewModels;
using PolyTerm.Engine;
using PolyTerm.Protocols.Ssh.X11;

namespace PolyTerm.App.Views;

/// <summary>
/// The main window's dialogs for connections (new, edit, rename, new folder, quick connect, and the warning about an
/// old FreeRDP before one opens), the quick-connect box, and the new local shell.
/// </summary>
/// <param name="window">The main window, which every dialog here opens over.</param>
/// <param name="vault">What the credential picker in the connection dialogs shows of the vault.</param>
internal sealed class WindowConnections(Window window, WindowVault vault)
{
    /// <summary>Shows the quick-connect dialog and, if confirmed, opens the parsed profile directly (no vault save).</summary>
    internal async Task ShowQuickConnectAsync()
    {
        if (window.DataContext is not MainViewModel vm) return;
        var dlgVm  = new QuickConnectViewModel();
        var dialog = new QuickConnectWindow { DataContext = dlgVm };
        await dialog.ShowDialog(window);

        if (!dlgVm.Confirmed || dlgVm.ParsedProfile is null) return;

        try
        {
            await vm.ConnectionTree.ConnectDirectAsync(dlgVm.ParsedProfile);
        }
        catch (Exception ex)
        {
            vm.ConnectionError = ex.Message;
        }
    }

    /// <summary>
    /// Inline quick-connect box above the connection tree: on Enter, parses the same
    /// <c>[user@]host[:port]</c>/<c>scheme://…</c> syntax as the Quick Connect dialog and opens
    /// the session directly (no vault save), clearing the box on success.
    /// </summary>
    internal async Task QuickConnectFromBoxAsync(object? sender, KeyEventArgs e)
    {
        if (e.Key != Key.Enter) return;
        if (window.DataContext is not MainViewModel vm || sender is not TextBox box) return;

        var raw = box.Text?.Trim() ?? "";
        if (string.IsNullOrEmpty(raw)) return;

        var parsed = QuickConnectViewModel.Parse(raw);
        if (!parsed.IsSuccess)
        {
            e.Handled = true;
            vm.ConnectionError = parsed.Error ?? "Could not parse a host from that input.";
            return;
        }

        e.Handled = true;
        try
        {
            await vm.ConnectionTree.ConnectDirectAsync(parsed.Profile!);
            box.Text = "";
        }
        catch (Exception ex)
        {
            vm.ConnectionError = ex.Message;
        }
    }

    /// <summary>Prompts for a name and creates a new folder profile at the vault root.</summary>
    internal async Task NewFolderAsync()
    {
        var name = await new InputDialog("New Folder", "").ShowDialog<string?>(window);
        if (string.IsNullOrWhiteSpace(name)) return;

        var store = App.Services.GetRequiredService<IProfileStore>();
        await store.SaveAsync(new ConnectionProfile
        {
            Name       = name.Trim(),
            IsFolder   = true,
            ProtocolId = "",
        });

        if (window.DataContext is MainViewModel vm)
            await vm.ConnectionTree.LoadCommand.ExecuteAsync(null);
    }

    /// <summary>
    /// Opens the New Connection dialog for creating a fresh profile, optionally pre-selecting
    /// <paramref name="protocolId"/> (used by File &gt; New Connection &gt; &lt;protocol&gt;).
    /// </summary>
    internal async Task OpenNewConnectionAsync(string? protocolId)
    {
        if (NewConnectionDialog(protocolId, draft: null) is { } dialog)
            await dialog.ShowDialog(window);
    }

    /// <summary>
    /// The New Connection dialog, filled in from <paramref name="draft"/> if an agent asked for it (issue #196).
    /// Null if the window has no view model yet.
    /// </summary>
    internal NewConnectionWindow? NewConnectionDialog(string? protocolId, NewConnectionDraft? draft)
    {
        if (window.DataContext is not MainViewModel vm) return null;
        var store      = App.Services.GetRequiredService<IProfileStore>();
        var registry   = App.Services.GetRequiredService<IProtocolRegistry>();
        var credWriter = App.Services.GetService<ICredentialWriter>();
        var credProviders = App.Services.GetServices<ICredentialProvider>().ToList();
        var bundledX11Server = App.Services.GetRequiredService<IBundledX11ServerProvider>();
        return new NewConnectionWindow
        {
            DataContext = new NewConnectionViewModel(store, vm.ConnectionTree, registry, credWriter: credWriter,
                initialProtocolId: protocolId, credentialProviders: credProviders, bundledX11Server: bundledX11Server, tabGroups: vm.Groups,
                draft: draft),
            PickerVault = vault.PickerVault(),
        };
    }

    /// <summary>Opens the Edit Folder or Edit Connection dialog pre-populated with an existing profile.</summary>
    internal async Task EditAsync(ConnectionProfile profile)
    {
        if (window.DataContext is not MainViewModel vm) return;
        var store         = App.Services.GetRequiredService<IProfileStore>();
        var credWriter    = App.Services.GetService<ICredentialWriter>();
        var credProviders = App.Services.GetServices<ICredentialProvider>().ToList();

        // Folders have no protocol, so they use the folder dialog rather than the connection dialog.
        if (profile.IsFolder)
        {
            var folderDialog = new EditFolderWindow
            {
                DataContext = new EditFolderViewModel(store, profile, vm.ConnectionTree, credWriter, credProviders),
                PickerVault = vault.PickerVault(),
            };
            await folderDialog.ShowDialog(window);
            return;
        }

        var registry   = App.Services.GetRequiredService<IProtocolRegistry>();
        var bundledX11Server = App.Services.GetRequiredService<IBundledX11ServerProvider>();
        var dialog = new NewConnectionWindow
        {
            DataContext = new NewConnectionViewModel(store, vm.ConnectionTree, registry, profile, credWriter,
                credentialProviders: credProviders, bundledX11Server: bundledX11Server, tabGroups: vm.Groups),
            PickerVault = vault.PickerVault(),
        };
        await dialog.ShowDialog(window);
    }

    /// <summary>Opens the rename dialog for a profile requested from the connection tree.</summary>
    internal async Task RenameAsync(ConnectionProfile profile)
    {
        if (window.DataContext is not MainViewModel vm) return;
        var store = App.Services.GetRequiredService<IProfileStore>();
        var dialog = new RenameWindow
        {
            DataContext = new RenameViewModel(store, profile, vm.ConnectionTree),
        };
        await dialog.ShowDialog(window);
    }

    /// <summary>Opens a new local shell session directly, without going through the vault.</summary>
    internal async Task OpenNewLocalShellAsync()
    {
        if (window.DataContext is not MainViewModel vm) return;
        var sessions = App.Services.GetRequiredService<ISessionManager>();
        var profile  = new PolyTerm.Engine.ConnectionProfile
        {
            Name       = "Local Shell",
            ProtocolId = "local-shell",
        };
        using var connecting = vm.BeginConnecting("Starting local shell");
        try
        {
            await sessions.OpenDirectAsync(profile);
        }
        catch (Exception ex)
        {
            vm.ConnectionError = ex.Message;
        }
    }

    /// <summary>
    /// Asks before a connect that would use an old FreeRDP (issue #811): only for RDP on Linux, and not once the user
    /// has dismissed the warning for good. Can be called from any thread.
    /// </summary>
    /// <returns>True to go on with the connect.</returns>
    internal Task<bool> ConfirmOldFreeRdpAsync(LinuxFreeRdpVersionCheck check, string protocolId)
    {
        if (check.GetVersionRequiringWarning(protocolId) is not { } version)
            return Task.FromResult(true);

        return Dispatcher.UIThread.InvokeAsync(async () =>
        {
            // Re-check on the UI thread in case another connect dismissed it while waiting.
            if (check.GetVersionRequiringWarning(protocolId) is not { } current)
                return true;

            var result = await new OldFreeRdpWarningDialog(current, LinuxFreeRdpVersionCheck.MinimumRecommended)
                .ShowDialog<OldFreeRdpWarningResult?>(window);
            if (result is not { Connect: true })
                return false;

            if (result.DismissForGood)
                check.DismissForGood();
            return true;
        });
    }
}
