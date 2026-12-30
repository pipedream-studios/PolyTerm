using Avalonia.Controls;
using Avalonia.Platform.Storage;
using Avalonia.Threading;
using PolyTerm.App.ViewModels;
using PolyTerm.Engine;

namespace PolyTerm.App.Views;

/// <summary>New/edit connection profile dialog code-behind. Wires the view model's close, tunnels-editor, credential-picker and folder-picker delegates.</summary>
public sealed partial class NewConnectionWindow : Window
{
    public NewConnectionWindow()
    {
        InitializeComponent();
        DataContextChanged += OnDataContextChanged;

        // Only for a choice from the open list: going through them with the arrow keys mustn't move the focus away.
        object? before = null;
        ShellPresetCombo.DropDownOpened += (_, _) => before = ShellPresetCombo.SelectedItem;
        ShellPresetCombo.DropDownClosed += (_, _) =>
        {
            // Later, as the list gives the focus back to the box when it closes.
            if (ShellPresetCombo.SelectedItem != before) Dispatcher.UIThread.Post(SelectServerPlaceholder, DispatcherPriority.Background);
        };
    }

    /// <summary>Selects the server's name to be replaced in the arguments, if there is one, to be typed over (issue #868).</summary>
    private void SelectServerPlaceholder()
    {
        var at = ShellArgumentsInput.Text?.IndexOf(ShellPreset.Server, StringComparison.Ordinal) ?? -1;
        if (at < 0) return;
        ShellArgumentsInput.Focus();
        ShellArgumentsInput.SelectionStart = at;
        ShellArgumentsInput.SelectionEnd = at + ShellPreset.Server.Length;
    }

    /// <summary>The vault state and actions the credential picker shows (issue #491); null for none.</summary>
    public CredentialPickerVault? PickerVault { get; init; }

    /// <summary>
    /// Binds <see cref="NewConnectionViewModel.RequestClose"/> to close this window, and
    /// <see cref="NewConnectionViewModel.OpenTunnelsEditorAsync"/> to launch <see cref="TunnelsWindow"/> as a
    /// modal child, returning the edited tunnel list (or <c>null</c> if cancelled).
    /// </summary>
    private void OnDataContextChanged(object? sender, EventArgs e)
    {
        if (DataContext is not NewConnectionViewModel vm) return;

        vm.RequestClose += (_, _) => Close();
        vm.OpenTunnelsEditorAsync = async defs =>
            await new TunnelsWindow { DataContext = new TunnelsViewModel(defs) }.ShowDialog<List<TunnelDefinition>?>(this);
        vm.OpenCredentialPickerAsync = async () =>
            await new CredentialPickerDialog(vm.CredentialProviders, includeSshKeys: vm.IsSshSelected, vault: PickerVault,
                    address: vm.CredentialLookupAddress)
                .ShowDialog<CredentialPickResult?>(this);
        vm.PickFolderAsync = async () =>
        {
            var folders = await StorageProvider.OpenFolderPickerAsync(new FolderPickerOpenOptions
            {
                Title = "Choose a folder to share",
                AllowMultiple = false,
            });
            return folders.Count > 0 ? folders[0].TryGetLocalPath() : null;
        };
    }

    private void Cancel_Click(object? sender, Avalonia.Interactivity.RoutedEventArgs e) =>
        Close();
}
