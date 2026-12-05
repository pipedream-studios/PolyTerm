using Avalonia.Automation;
using Avalonia.Controls;
using Avalonia.Headless.XUnit;
using Avalonia.Interactivity;
using Avalonia.Threading;
using AwesomeAssertions;
using PolyTerm.App.Vault;
using PolyTerm.App.Views;
using PolyTerm.Engine.Credentials;
using Xunit;

namespace PolyTerm.App.Tests;

/// <summary>The status bar's vault item (issue #487): what it shows, and what its click and menu ask for.</summary>
public sealed class VaultStatusItemTests
{
    private static async Task<VaultStatusMonitor> KeePassMonitor(KeePassConnectionState state)
    {
        var monitor = new VaultStatusMonitor("KeePass", () => "KeePass", null,
            _ => Task.FromResult(new KeePassStatus(state, 12546)), 12546, () => DateTimeOffset.Now, action => action());
        await monitor.StartAsync();
        return monitor;
    }

    private static (Window Window, VaultStatusItem Item, Button Button, List<VaultAction> Requested) Show(IVaultStatusSource? monitor)
    {
        var item = new VaultStatusItem { DataContext = monitor };
        var requested = new List<VaultAction>();
        item.ActionRequested += (_, action) => requested.Add(action);
        var window = new Window { Content = item };
        window.Show();
        Dispatcher.UIThread.RunJobs();
        return (window, item, item.FindControl<Button>("ItemButton")!, requested);
    }

    [AvaloniaFact]
    public async Task ShowsTheState_InTheStatesColour_WithAnAccessibleName()
    {
        using var monitor = await KeePassMonitor(KeePassConnectionState.NotPaired);
        var (window, item, button, _) = Show(monitor);

        item.IsVisible.Should().BeTrue();
        item.FindControl<TextBlock>("ItemText")!.Text.Should().Be("KeePass: Not paired");
        button.Classes.Should().Contain("warning").And.NotContain("success").And.NotContain("danger");
        AutomationProperties.GetName(button).Should().Be("Credential vault, KeePass: Not paired. Click: Pair with KeePass…");
        window.Close();
    }

    [AvaloniaFact]
    public async Task Click_AsksForTheStatesAction()
    {
        using var monitor = await KeePassMonitor(KeePassConnectionState.PairingRejected);
        var (window, _, button, requested) = Show(monitor);

        button.RaiseEvent(new RoutedEventArgs(Button.ClickEvent));

        requested.Should().Equal(VaultAction.KeePassPair);
        window.Close();
    }

    [AvaloniaFact]
    public async Task RightClickMenu_ListsEveryAction_ForTheStateItOpensIn()
    {
        using var monitor = await KeePassMonitor(KeePassConnectionState.Connected);
        var (window, item, button, requested) = Show(monitor);
        var menu = button.ContextMenu!;

        item.FillMenu().Should().BeTrue(); // what opening the menu does; headless tests can't open a popup

        menu.Items.OfType<MenuItem>().Select(m => m.Header).Should().Equal("Forget Pairing", "Refresh Status", "Vault Provider…");
        menu.Items.OfType<MenuItem>().ElementAt(1).RaiseEvent(new RoutedEventArgs(MenuItem.ClickEvent));
        requested.Should().Equal(VaultAction.Refresh);
        window.Close();
    }

    [AvaloniaFact]
    public async Task Tooltip_OpensAboveTheItem_NotAtThePointer()
    {
        // Issue #511: at the pointer (Avalonia's default) the tooltip covered the item at the window's bottom edge.
        // Headless tests can't open a popup, so this checks the settings that place it.
        using var monitor = await KeePassMonitor(KeePassConnectionState.Connected);
        var (window, _, button, _) = Show(monitor);

        ToolTip.GetTip(button).Should().NotBe("");
        ToolTip.GetPlacement(button).Should().Be(PlacementMode.TopEdgeAlignedRight);
        ToolTip.GetVerticalOffset(button).Should().BeNegative("Avalonia adds the offset, so a positive one pushes the tooltip down over the item");
        window.Close();
    }

    [AvaloniaFact]
    public void IsHidden_WithNoVault_AndWithNoMonitor()
    {
        using var none = new VaultStatusMonitor("None", () => "None", null, null, 0, () => DateTimeOffset.Now, action => action());
        var (window, item, _, _) = Show(none);
        item.IsVisible.Should().BeFalse();
        window.Close();

        var (window2, item2, _, _) = Show(null);
        item2.IsVisible.Should().BeFalse();
        window2.Close();
    }

    private sealed class LockedKeyring : IKeyringService
    {
        public Task<KeyringState> CheckAsync(CancellationToken ct = default) =>
            Task.FromResult(new KeyringState(KeyringProblem.Locked, "Login"));

        public Task<bool> UnlockAsync(CancellationToken ct = default) => Task.FromResult(true);
    }

    [AvaloniaFact]
    public async Task ShowsTheKeyring_WithItsOwnAutomationId_AndAsksForUnlock()
    {
        using var monitor = new KeyringStatusMonitor(new LockedKeyring(), () => DateTimeOffset.Now, action => action());
        await monitor.StartAsync();
        var (window, item, button, requested) = Show(monitor);
        item.ItemAutomationId = "KeyringStatus";

        item.IsVisible.Should().BeTrue();
        item.FindControl<TextBlock>("ItemText")!.Text.Should().Be("Keyring: Locked");
        button.Classes.Should().Contain("warning");
        AutomationProperties.GetAutomationId(button).Should().Be("KeyringStatus");
        AutomationProperties.GetName(button).Should().Be("Linux keyring, Keyring: Locked. Click: Unlock Keyring…");

        button.RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
        requested.Should().Equal(VaultAction.KeyringUnlock);
        window.Close();
    }
}
