using Avalonia.Controls;
using Avalonia.Headless.XUnit;
using Avalonia.Interactivity;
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
