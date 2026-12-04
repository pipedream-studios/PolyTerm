using Avalonia.Automation;
using Avalonia.Controls;
using Avalonia.Interactivity;
using PolyTerm.App.Vault;

namespace PolyTerm.App.Views;

/// <summary>
/// A status bar vault item: the vault's (issue #487) or the Linux keyring's (issue #489), whichever
/// <see cref="IVaultStatusSource"/> it's given. It only shows and offers; <see cref="ActionRequested"/> asks the
/// window to run an action, because the actions open dialogs over it.
/// </summary>
public sealed partial class VaultStatusItem : UserControl
{
    public VaultStatusItem() => InitializeComponent();

    /// <summary>Raised when a click or a menu entry asks for an action.</summary>
    public event EventHandler<VaultAction>? ActionRequested;

    private VaultStatus? Status => (DataContext as IVaultStatusSource)?.Status;

    /// <summary>The automation ID of the item's button: "VaultStatus" unless set, so each item can have its own.</summary>
    public string ItemAutomationId
    {
        get => AutomationProperties.GetAutomationId(ItemButton) ?? "";
        set => AutomationProperties.SetAutomationId(ItemButton, value);
    }

    private void Item_Click(object? sender, RoutedEventArgs e)
    {
        if (Status is { } status) ActionRequested?.Invoke(this, status.PrimaryAction);
    }

    /// <summary>Fills the menu from the state as it is when the menu opens.</summary>
    private void ItemMenu_Opening(object? sender, System.ComponentModel.CancelEventArgs e) => e.Cancel = !FillMenu();

    /// <summary>Fills the right-click menu for the current state; false, leaving it empty, when there's none. Tests call it, since a headless test can't open a popup.</summary>
    internal bool FillMenu()
    {
        ItemMenu.Items.Clear();
        if (Status is not { } status) return false;

        foreach (var action in status.MenuActions)
        {
            var item = new MenuItem { Header = VaultStatusDescriber.Label(action) };
            item.Click += (_, _) => ActionRequested?.Invoke(this, action);
            ItemMenu.Items.Add(item);
        }
        return true;
    }
}
