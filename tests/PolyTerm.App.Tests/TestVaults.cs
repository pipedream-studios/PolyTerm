using Microsoft.Extensions.Logging.Abstractions;
using PolyTerm.App.Vault;
using PolyTerm.Engine.Credentials;

namespace PolyTerm.App.Tests;

/// <summary>Status monitors for tests, run on the test's own thread.</summary>
internal static class TestVaults
{
    /// <summary>A monitor for <paramref name="vault"/>, chosen in settings unless <paramref name="saved"/> says otherwise.</summary>
    public static VaultStatusMonitor Monitor(ActiveVault? vault, Func<string>? saved = null, Func<DateTimeOffset>? now = null) =>
        new(vault, saved ?? (() => vault?.Definition.Id ?? VaultRegistry.NoneId), now ?? (() => DateTimeOffset.Now), action => action());

    public static VaultStatusMonitor KeePass(
        Func<CancellationToken, Task<KeePassStatus>> check, Func<string>? saved = null, Func<DateTimeOffset>? now = null) =>
        Monitor(new KeePassActiveVault(12546, check), saved, now);

    /// <summary>A Bitwarden client that isn't logged in.</summary>
    public static BitwardenApiClient BitwardenClient(string baseUrl = "https://vault.example.com") => new(
        new BitwardenProviderOptions { BaseUrl = baseUrl },
        new OsKeychainProvider(NullLogger<OsKeychainProvider>.Instance),
        NullLogger<BitwardenApiClient>.Instance);
}

/// <summary>A vault that only does what a test tells it to. It stands in for Bitwarden's definition.</summary>
internal sealed class FakeActiveVault : ActiveVault
{
    public string Text { get; set; } = "Bitwarden: As made";
    public Func<Task<string?>> StartUp { get; init; } = () => Task.FromResult<string?>(null);
    public bool Disposed { get; private set; }

    public override VaultDefinition Definition => BitwardenVault.Instance;

    public override VaultStatus Describe(DateTimeOffset now) => new(Text, VaultSeverity.Neutral,
        VaultStatusDescriber.LockedIcon, "", VaultAction.OpenVaultProvider, [VaultAction.OpenVaultProvider]);

    public override Task<string?> StartUpAsync() => StartUp();

    public void SayChanged() => RaiseChanged();

    public override void Dispose()
    {
        Disposed = true;
        base.Dispose();
    }
}
