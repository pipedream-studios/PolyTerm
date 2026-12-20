using Avalonia.Controls;
using AwesomeAssertions;
using PolyTerm.App.Vault;
using PolyTerm.Engine;
using PolyTerm.TestSupport;
using Xunit;

namespace PolyTerm.App.Tests;

/// <summary>The shared vault tests against a fake KeePassXC (issue #655).</summary>
public sealed class KeePassXcContractTests : VaultContractTests
{
    private readonly FakeKeePassXcServer _keePassXc = new();
    private readonly FakeKeePassXcServer.Entry _entry;

    public KeePassXcContractTests() => _entry = _keePassXc.Add("prod-server", "ssh://prod:22", Username, Password);

    internal override VaultDefinition Vault => KeePassXcVault.Instance;

    private protected override CredentialReference Entry => new(KeePassXcVault.VaultId, $"{_entry.Uuid} {_entry.Url}");

    private protected override void Configure(AppSettings settings) => settings.Set(KeePassXcVault.Address,
        _keePassXc.Endpoint.PipeName ?? _keePassXc.Endpoint.SocketPaths[0]);

    /// <summary>Through the pairing dialog, with the connection named in KeePassXC.</summary>
    private protected override async Task SetUpAsync()
    {
        var pairing = Active.RunAsync(KeePassXcActiveVault.Pair, Owner, _ => { });
        (await pairing.WaitAsync(TimeSpan.FromSeconds(10), TestContext.Current.CancellationToken)).Should().BeTrue();
    }

    // Locked is set before the first await, and nothing here holds a connection open to be told.
    private protected override void Lock() => _ = _keePassXc.LockAsync();

    private protected override Task UnlockAsync() => _keePassXc.UnlockAsync();

    private protected override void Revoke() => _keePassXc.ForgetClients();

    private protected override void Stop() => _keePassXc.Dispose();

    private protected override void DisposeFake() => _keePassXc.Dispose();
}
