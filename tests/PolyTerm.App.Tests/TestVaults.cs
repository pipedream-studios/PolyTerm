using Avalonia.Controls;
using Microsoft.Extensions.Logging.Abstractions;
using PolyTerm.App.Vault;
using PolyTerm.Engine;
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
    public Func<VaultAction, Window, Action<string>, Task<bool>> Run { get; init; } = (_, _, _) => Task.FromResult(false);
    public Func<VaultUnavailableException, Func<VaultAction, Task<bool>>, Func<string, Task<bool>>, Task<bool>> Fix { get; init; } =
        (_, _, _) => Task.FromResult(false);
    public VaultAction Primary { get; init; } = VaultAction.OpenVaultProvider;
    public VaultAction? LogIn { get; init; }
    public bool Disposed { get; private set; }

    /// <summary>"check" and "verify", in the order the vault was asked.</summary>
    public List<string> Asked { get; } = [];

    public override VaultDefinition Definition => BitwardenVault.Instance;

    public override VaultStatus Describe(DateTimeOffset now) => new(Text, VaultSeverity.Neutral,
        VaultStatusDescriber.LockedIcon, "", Primary, [Primary]);

    public override Task<string?> StartUpAsync() => StartUp();

    public override VaultAction? LogInAction => LogIn;

    public override Task<VaultCheckResult>? CheckAsync(CancellationToken ct)
    {
        Asked.Add("check");
        return null;
    }

    public override Task VerifyAsync(CancellationToken ct)
    {
        Asked.Add("verify");
        return Task.CompletedTask;
    }

    public override Task<bool> RunAsync(VaultAction action, Window owner, Action<string> notice) => Run(action, owner, notice);

    public override Task<bool> FixAsync(
        VaultUnavailableException problem, Func<VaultAction, Task<bool>> run, Func<string, Task<bool>> askRetry) => Fix(problem, run, askRetry);

    public void SayChanged() => RaiseChanged();

    public override void Dispose()
    {
        Disposed = true;
        base.Dispose();
    }
}
