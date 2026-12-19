using Avalonia.Controls;
using Avalonia.Interactivity;
using AwesomeAssertions;
using PolyTerm.App.Vault;
using PolyTerm.Engine;
using PolyTerm.TestSupport;
using Xunit;

namespace PolyTerm.App.Tests;

/// <summary>The shared vault tests against a fake KeePass with KeePassRPC.</summary>
public sealed class KeePassContractTests : VaultContractTests
{
    private const string PairingCode = "TESTCODE1234";
    private const string EntryId = "uuid-1";

    private readonly FakeKeePassRpcServer _keePass = new(PairingCode);

    public KeePassContractTests() => _keePass.Entries.Add((EntryId, "prod-server", Username, Password));

    internal override VaultDefinition Vault => KeePassVault.Instance;

    private protected override CredentialReference Entry => new(KeePassVault.VaultId, EntryId);

    private protected override void Configure(AppSettings settings) => settings.Set(KeePassVault.Port, _keePass.Port);

    /// <summary>Through the pairing dialog: KeePass shows a code, and the user types it in.</summary>
    private protected override async Task SetUpAsync()
    {
        var pairing = Active.RunAsync(KeePassActiveVault.Pair, Owner, _ => { });
        var dialog = Owner.OwnedWindows.Should().ContainSingle().Which;
        var codePanel = dialog.FindControl<StackPanel>("CodePanel")!;
        var deadline = DateTime.UtcNow + TimeSpan.FromSeconds(5);
        while (!codePanel.IsVisible && DateTime.UtcNow < deadline)
            await Task.Delay(20, TestContext.Current.CancellationToken);

        dialog.FindControl<TextBox>("CodeBox")!.Text = PairingCode;
        dialog.FindControl<Button>("ConfirmButton")!.RaiseEvent(new RoutedEventArgs(Button.ClickEvent));

        (await pairing.WaitAsync(TimeSpan.FromSeconds(5), TestContext.Current.CancellationToken)).Should().BeTrue();
    }

    private protected override void Lock() => _keePass.DatabaseName = "";

    private protected override Task UnlockAsync()
    {
        _keePass.DatabaseName = "Passwords";
        return Task.CompletedTask;
    }

    private protected override void Revoke() => _keePass.ForgetClients();

    private protected override void Stop() => _keePass.Dispose();

    private protected override void DisposeFake() => _keePass.Dispose();
}
