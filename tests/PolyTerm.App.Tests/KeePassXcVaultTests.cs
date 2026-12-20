using Avalonia.Controls;
using Avalonia.Headless.XUnit;
using Avalonia.Interactivity;
using Avalonia.Threading;
using AwesomeAssertions;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging.Abstractions;
using PolyTerm.App.Vault;
using PolyTerm.App.ViewModels;
using PolyTerm.App.Views;
using PolyTerm.Engine;
using PolyTerm.Engine.Credentials;
using PolyTerm.Engine.Storage;
using PolyTerm.TestSupport;
using Xunit;

namespace PolyTerm.App.Tests;

/// <summary>
/// What's particular to KeePassXC in the app (issue #655): naming a saved entry, and what the pairing dialog says when
/// pairing fails. What every vault must do is in <see cref="VaultContractTests"/>.
/// </summary>
public sealed class KeePassXcVaultTests : IDisposable
{
    private readonly FakeKeePassXcServer _keePassXc = new();
    private readonly string _databasePath = Path.Combine(Path.GetTempPath(), $"polyterm-kx-{Guid.NewGuid():N}.db");
    private readonly KeePassXcPairingStore _pairings;

    public KeePassXcVaultTests() => _pairings = new(_databasePath, NullLogger<KeePassXcPairingStore>.Instance);

    public void Dispose()
    {
        _keePassXc.Dispose();
        File.Delete(_databasePath);
    }

    private static CancellationToken Cancel => TestContext.Current.CancellationToken;

    [Fact]
    public async Task ASavedEntry_IsNamedFromTheFullList_WhicheverWayItWasPicked()
    {
        var entry = _keePassXc.Add("web server", "web");
        _keePassXc.AllowListing = true;
        await using (var client = await KeePassXcClient.ConnectAsync(
                         _keePassXc.Endpoint, NullLogger<KeePassXcClient>.Instance, Cancel))
        {
            await _pairings.SaveAsync(_keePassXc.Current.Hash, await client.AssociateAsync(Cancel), Cancel);
        }

        var services = new ServiceCollection().AddLogging();
        services.AddPolyTermKeePassXcPairing(_databasePath);
        services.AddPolyTermKeePassXc(_keePassXc.Endpoint);
        await using var built = services.BuildServiceProvider();

        // Picked from a lookup, so saved with the address looked up, not the entry's own URL.
        var found = await CredentialEntries.FindAsync(built.GetRequiredService<ICredentialProvider>(),
            new CredentialReference(KeePassXcVault.VaultId, $"{entry.Uuid} ssh://web:22"));

        NewConnectionViewModel.BuildCredentialLabel("KeePassXC", found!).Should().Be("KeePassXC: web server");
    }

    private async Task<(KeePassXcPairingDialog Dialog, Task<bool> Closed)> OpenDialogAsync()
    {
        var owner = new Window();
        owner.Show();
        var dialog = new KeePassXcPairingDialog(_keePassXc.Endpoint, _pairings, NullLogger<KeePassXcClient>.Instance);
        var closed = dialog.ShowDialog<bool>(owner);
        await Task.Yield();
        return (dialog, closed);
    }

    private static async Task<string> FailureAsync(KeePassXcPairingDialog dialog)
    {
        var retry = dialog.FindControl<Button>("RetryButton")!;
        var deadline = DateTime.UtcNow + TimeSpan.FromSeconds(10);
        while (!retry.IsVisible && DateTime.UtcNow < deadline) await Task.Delay(20, Cancel);
        retry.IsVisible.Should().BeTrue();
        return dialog.FindControl<TextBlock>("StatusText")!.Text!;
    }

    [AvaloniaFact]
    public async Task Pairing_CancelledInKeePassXc_SaysSo_AndTryAgainPairs()
    {
        _keePassXc.AnswerAssociation = () => Task.FromResult<string?>(null);
        var (dialog, closed) = await OpenDialogAsync();

        (await FailureAsync(dialog)).Should().Be("Pairing was cancelled in KeePassXC.");

        _keePassXc.AnswerAssociation = () => Task.FromResult<string?>("PolyTerm");
        dialog.FindControl<Button>("RetryButton")!.RaiseEvent(new RoutedEventArgs(Button.ClickEvent));

        (await closed.WaitAsync(TimeSpan.FromSeconds(10), Cancel)).Should().BeTrue();
        (await _pairings.FindAsync(_keePassXc.Current.Hash, Cancel))!.Id.Should().Be("PolyTerm");
    }

    [AvaloniaFact]
    public async Task Pairing_WithALockedDatabase_SaysToUnlockIt()
    {
        await _keePassXc.LockAsync();
        var (dialog, _) = await OpenDialogAsync();

        (await FailureAsync(dialog)).Should().Be("KeePassXC's database is locked.");
        dialog.Close(false);
    }

    [AvaloniaFact]
    public async Task Pairing_WithKeePassXcNotRunning_SaysSo()
    {
        _keePassXc.Dispose();
        var (dialog, _) = await OpenDialogAsync();

        (await FailureAsync(dialog)).Should().Be("Could not reach KeePassXC.");
        dialog.Close(false);
    }

    private async Task<(KeePassXcUnlockDialog Dialog, Task<bool> Closed)> OpenUnlockDialogAsync()
    {
        var owner = new Window();
        owner.Show();
        var dialog = new KeePassXcUnlockDialog(_keePassXc.Endpoint, NullLogger<KeePassXcClient>.Instance);
        var closed = dialog.ShowDialog<bool>(owner);
        await Task.Yield();
        return (dialog, closed);
    }

    private static async Task UntilAsync(Func<bool> condition)
    {
        var deadline = DateTime.UtcNow + TimeSpan.FromSeconds(10);
        while (!condition() && DateTime.UtcNow < deadline) await Task.Delay(20, Cancel);
        condition().Should().BeTrue();
    }

    [AvaloniaFact]
    public async Task Unlocking_AsksKeePassXcToShowItsWindow_AndClosesOnceUnlocked()
    {
        await _keePassXc.LockAsync();
        var (_, closed) = await OpenUnlockDialogAsync();
        await UntilAsync(() => _keePassXc.UnlockRequests == 1);
        closed.IsCompleted.Should().BeFalse("the database is still locked");

        await _keePassXc.UnlockAsync();

        (await closed.WaitAsync(TimeSpan.FromSeconds(10), Cancel)).Should().BeTrue();
    }

    [AvaloniaFact]
    public async Task Unlocking_ADatabaseThatIsAlreadyOpen_ClosesAtOnce()
    {
        var (_, closed) = await OpenUnlockDialogAsync();

        (await closed.WaitAsync(TimeSpan.FromSeconds(10), Cancel)).Should().BeTrue();
        _keePassXc.UnlockRequests.Should().Be(0);
    }

    [AvaloniaFact]
    public async Task TheWaitToUnlock_CanBeCancelled()
    {
        await _keePassXc.LockAsync();
        var (dialog, closed) = await OpenUnlockDialogAsync();
        await UntilAsync(() => _keePassXc.UnlockRequests == 1);

        dialog.FindControl<Button>("CancelButton")!.RaiseEvent(new RoutedEventArgs(Button.ClickEvent));

        (await closed.WaitAsync(TimeSpan.FromSeconds(10), Cancel)).Should().BeFalse();
    }

    [AvaloniaFact]
    public async Task KeePassXcQuitting_DuringTheWaitToUnlock_IsSaid()
    {
        await _keePassXc.LockAsync();
        var (dialog, _) = await OpenUnlockDialogAsync();
        await UntilAsync(() => _keePassXc.UnlockRequests == 1);

        _keePassXc.Dispose();

        var retry = dialog.FindControl<Button>("RetryButton")!;
        await UntilAsync(() => retry.IsVisible);
        dialog.FindControl<TextBlock>("StatusText")!.Text.Should().Be("Could not reach KeePassXC.");
        dialog.Close(false);
    }

    /// <summary>With no focus or failed connection to prompt a check: KeePassXC's own messages do.</summary>
    [AvaloniaFact]
    public async Task TheStatusFollowsKeePassXcLockingUnlockingAndQuitting()
    {
        await using (var client = await KeePassXcClient.ConnectAsync(
                         _keePassXc.Endpoint, NullLogger<KeePassXcClient>.Instance, Cancel))
        {
            await _pairings.SaveAsync(_keePassXc.Current.Hash, await client.AssociateAsync(Cancel), Cancel);
        }

        var settings = new AppSettings { VaultProvider = KeePassXcVault.VaultId };
        settings.Set(KeePassXcVault.Address, _keePassXc.Endpoint.PipeName ?? _keePassXc.Endpoint.SocketPaths[0]);
        var services = new ServiceCollection().AddLogging();
        VaultRegistry.AddServices(services, settings, _databasePath);
        await using var built = services.BuildServiceProvider();
        using var monitor = new VaultStatusMonitor(KeePassXcVault.Instance.Activate(built, settings),
            () => KeePassXcVault.VaultId, () => DateTimeOffset.Now, action => Dispatcher.UIThread.Post(action));
        var notices = new List<string>();
        monitor.AttachNotices(notices.Add);
        await monitor.StartAsync();
        await UntilAsync(() => monitor.Status!.Text == "KeePassXC: Connected");

        await _keePassXc.LockAsync();
        await UntilAsync(() => monitor.Status!.Text == "KeePassXC: Locked");
        monitor.Status!.PrimaryAction.Should().Be(KeePassXcActiveVault.Unlock);

        await _keePassXc.UnlockAsync();
        await UntilAsync(() => monitor.Status!.Text == "KeePassXC: Connected");

        _keePassXc.Dispose();
        await UntilAsync(() => monitor.Status!.Text == "KeePassXC: Not running");

        notices.Should().Equal("KeePassXC database locked", "KeePassXC database unlocked", "KeePassXC stopped responding");
    }

    [AvaloniaFact]
    public async Task ClosingTheDialog_WhileKeePassXcIsAsking_SavesNothing()
    {
        var asked = new TaskCompletionSource();
        var answer = new TaskCompletionSource<string?>();
        _keePassXc.AnswerAssociation = () =>
        {
            asked.SetResult();
            return answer.Task;
        };
        var (dialog, closed) = await OpenDialogAsync();
        await asked.Task.WaitAsync(TimeSpan.FromSeconds(10), Cancel);

        dialog.Close(false);
        answer.SetResult("too late");

        (await closed.WaitAsync(TimeSpan.FromSeconds(10), Cancel)).Should().BeFalse();
        (await _pairings.AnyAsync(Cancel)).Should().BeFalse();
    }
}
