using Avalonia.Controls;
using Avalonia.Interactivity;
using PolyTerm.App.ViewModels;

namespace PolyTerm.App.Views;

/// <summary>Edit dialog for a folder: name, parent folder, and optional inheritable defaults.</summary>
public sealed partial class EditFolderWindow : Window
{
    public EditFolderWindow()
    {
        InitializeComponent();
        DataContextChanged += OnDataContextChanged;
    }

    /// <summary>The vault state and actions the credential picker shows (issue #491); null for none.</summary>
    public CredentialPickerVault? PickerVault { get; init; }

    /// <summary>
    /// Binds <see cref="EditFolderViewModel.RequestClose"/> to close this window and wires
    /// <see cref="EditFolderViewModel.OpenCredentialPickerAsync"/> to open <see cref="CredentialPickerDialog"/>
    /// (including SSH keys, since a folder can hold SSH connections).
    /// </summary>
    private void OnDataContextChanged(object? sender, EventArgs e)
    {
        if (DataContext is not EditFolderViewModel vm) return;

        vm.RequestClose += (_, _) => Close();
        vm.OpenCredentialPickerAsync = async () =>
            await new CredentialPickerDialog(vm.CredentialProviders, includeSshKeys: true, vault: PickerVault)
                .ShowDialog<CredentialPickResult?>(this);
    }

    private void Cancel_Click(object? sender, RoutedEventArgs e) => Close();
}
