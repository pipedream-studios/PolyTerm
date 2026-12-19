using AwesomeAssertions;
using Microsoft.Extensions.DependencyInjection;
using PolyTerm.App.Vault;
using PolyTerm.Engine;
using PolyTerm.Engine.Credentials;
using PolyTerm.TestSupport;
using Xunit;

namespace PolyTerm.App.Tests;

/// <summary>The shared vault tests against a fake Vaultwarden.</summary>
public sealed class BitwardenContractTests : VaultContractTests
{
    private const string Email = "me@example.com";
    private const string MasterPassword = "test-master-password";
    private const string ItemId = "cipher-1";

    private readonly FakeVaultwardenServer _server = new();

    public BitwardenContractTests()
    {
        var key = _server.AddAccount(Email, MasterPassword);
        _server.SyncResponseBody = $$"""
            {
              "profile": { "organizations": [] },
              "ciphers": [
                { "id": "{{ItemId}}", "type": 1, "name": "{{FakeVaultwardenServer.Encrypt("prod-server", key)}}",
                  "login": { "username": "{{FakeVaultwardenServer.Encrypt(Username, key)}}", "password": "{{FakeVaultwardenServer.Encrypt(Password, key)}}" } }
              ]
            }
            """;
    }

    internal override VaultDefinition Vault => BitwardenVault.Instance;

    private protected override CredentialReference Entry => new(BitwardenVault.VaultId, ItemId);

    /// <summary>A server that's down is an ordinary connection error: there's nothing to start and retry.</summary>
    private protected override VaultProblem? NotRunningProblem => null;

    private BitwardenApiClient Client => Services.GetRequiredService<BitwardenApiClient>();

    private protected override void Configure(AppSettings settings) => settings.Set(BitwardenVault.BaseUrl, _server.BaseUrl);

    /// <summary>
    /// What the login dialog does. The dialog isn't driven here because it saves the real settings file;
    /// <see cref="BitwardenLoginDialogTests"/> covers it.
    /// </summary>
    private protected override async Task SetUpAsync() =>
        (await Client.LoginAsync(Email, MasterPassword, null, TestContext.Current.CancellationToken)).Success.Should().BeTrue();

    private protected override void Lock() => Client.Lock();

    private protected override async Task UnlockAsync() =>
        (await Client.UnlockAsync(MasterPassword, null, TestContext.Current.CancellationToken)).Success.Should().BeTrue();

    private protected override void Revoke() => _server.Deauthorise();

    private protected override void Stop() => _server.Dispose();

    private protected override void DisposeFake() => _server.Dispose();
}
