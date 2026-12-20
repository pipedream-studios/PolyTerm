using System.Text;
using Avalonia.Controls;
using Avalonia.Headless.XUnit;
using AwesomeAssertions;
using Microsoft.Extensions.DependencyInjection;
using PolyTerm.App.Vault;
using PolyTerm.Engine;
using Xunit;

namespace PolyTerm.App.Tests;

/// <summary>
/// What every vault must do (issue #647), run against a fake of its app through the same parts PolyTerm uses: the
/// definition's services and provider, its <see cref="ActiveVault"/>, the status monitor and Vault Provider's check.
/// A vault adds one subclass with its fake and gets these tests; <see cref="VaultContractCoverageTests"/> fails until
/// it does. See docs/vault-clients.md.
/// </summary>
public abstract class VaultContractTests : IDisposable
{
    /// <summary>The username of the one entry each fake holds.</summary>
    private protected const string Username = "root";

    /// <summary>That entry's password.</summary>
    private protected const string Password = "hunter2";

    private readonly AppSettings _settings = new();
    private readonly string _databasePath = Path.Combine(Path.GetTempPath(), $"polyterm-vault-{Guid.NewGuid():N}.db");
    private ServiceProvider? _services;
    private ActiveVault? _active;
    private VaultStatusMonitor? _monitor;
    private Window? _owner;

    internal abstract VaultDefinition Vault { get; }

    /// <summary>A saved reference to the fake's entry.</summary>
    private protected abstract CredentialReference Entry { get; }

    /// <summary>Points the vault's settings at the fake.</summary>
    private protected abstract void Configure(AppSettings settings);

    /// <summary>Pairs or logs in, the first time or again, as the user does.</summary>
    private protected abstract Task SetUpAsync();

    /// <summary>The vault locks: in its app, or in PolyTerm for a vault PolyTerm locks itself.</summary>
    private protected abstract void Lock();

    private protected abstract Task UnlockAsync();

    /// <summary>The app stops trusting PolyTerm, so it has to pair or log in again.</summary>
    private protected abstract void Revoke();

    /// <summary>The app stops running.</summary>
    private protected abstract void Stop();

    /// <summary>Stops the fake.</summary>
    private protected abstract void DisposeFake();

    /// <summary>
    /// What resolving reports while the app isn't running. Null for a vault where that's an ordinary connection
    /// error, with nothing to offer a retry for.
    /// </summary>
    private protected virtual VaultProblem? NotRunningProblem => VaultProblem.NotRunning;

    private protected IServiceProvider Services => _services!;

    private protected ActiveVault Active => _active!;

    /// <summary>The window the vault's dialogs open over.</summary>
    private protected Window Owner => _owner!;

    private static CancellationToken Cancel => TestContext.Current.CancellationToken;

    private ICredentialProvider Credentials =>
        Services.GetServices<ICredentialProvider>().Single(p => p.ProviderId == Vault.Id);

    [AvaloniaFact]
    public async Task BeforeSetUp_NothingResolves_AndTheStatusSaysSo()
    {
        Start();

        Active.Definition.Should().BeSameAs(Vault);
        (await StatusAsync()).IsSuccess.Should().BeFalse();
        (await CheckWindowAsync()).Ok.Should().BeFalse();
        (await Credentials.IsAvailableAsync(Cancel)).Should().BeFalse();
        (await UnavailableAsync()).Problem.Should().BeOneOf(VaultProblem.NotPaired, VaultProblem.LoggedOut);
    }

    [AvaloniaFact]
    public async Task OnceSetUp_TheEntryIsFoundAndResolves()
    {
        Start();

        await SetUpAsync();

        (await StatusAsync()).IsSuccess.Should().BeTrue();
        (await CheckWindowAsync()).Ok.Should().BeTrue();
        (await Credentials.IsAvailableAsync(Cancel)).Should().BeTrue();
        (await CredentialEntries.FindAsync(Credentials, Entry)).Should().NotBeNull("the edit dialogs name it");
        await ShouldResolveAsync();
    }

    [AvaloniaFact]
    public async Task WhenTheAppStopsTrustingPolyTerm_SettingUpAgainWorks()
    {
        Start();
        await SetUpAsync();

        Revoke();

        await UnavailableAsync();
        (await StatusAsync()).IsSuccess.Should().BeFalse();

        await SetUpAsync();

        (await StatusAsync()).IsSuccess.Should().BeTrue();
        await ShouldResolveAsync();
    }

    [AvaloniaFact]
    public async Task WhileLocked_ResolvingSaysSo_AndWorksAgainOnceUnlocked()
    {
        Start();
        await SetUpAsync();

        Lock();

        (await UnavailableAsync()).Problem.Should().Be(VaultProblem.Locked);
        (await StatusAsync()).Severity.Should().Be(VaultSeverity.Warning);

        await UnlockAsync();

        (await StatusAsync()).IsSuccess.Should().BeTrue();
        await ShouldResolveAsync();
    }

    [AvaloniaFact]
    public async Task WhileTheAppIsNotRunning_NothingResolves()
    {
        Start();
        await SetUpAsync();

        Stop();

        if (NotRunningProblem is { } problem)
        {
            (await UnavailableAsync()).Problem.Should().Be(problem);
            (await StatusAsync()).IsSuccess.Should().BeFalse();
        }
        else
        {
            await FluentActions.Awaiting(ResolveAsync).Should().ThrowAsync<Exception>();
        }

        (await CheckWindowAsync()).Ok.Should().BeFalse();
    }

    [AvaloniaFact]
    public async Task CancellingTheOfferToSetUp_DoesNotRetry_AndChangesNothing()
    {
        Start();

        await CancelTheFixAsync();
    }

    [AvaloniaFact]
    public async Task CancellingTheOfferToUnlock_DoesNotRetry_AndChangesNothing()
    {
        Start();
        await SetUpAsync();
        Lock();

        await CancelTheFixAsync();
    }

    [AvaloniaFact]
    public async Task AProblemAlreadyFixed_RetriesWithoutAsking()
    {
        Start();
        await SetUpAsync();
        Lock();
        var problem = await UnavailableAsync();

        await UnlockAsync();

        var retry = await Active.FixAsync(problem,
            _ => throw new InvalidOperationException("No action was needed."),
            _ => throw new InvalidOperationException("No question was needed."));
        retry.Should().BeTrue();
    }

    public void Dispose()
    {
        _monitor?.Dispose();
        _services?.Dispose();
        DisposeFake();
        File.Delete(_databasePath);
        GC.SuppressFinalize(this);
    }

    /// <summary>Composes PolyTerm's vault services as it does at start-up, with this vault chosen.</summary>
    private void Start()
    {
        _settings.VaultProvider = Vault.Id;
        Configure(_settings);

        var services = new ServiceCollection().AddLogging();
        services.AddPolyTermEngine(new EngineOptions { DatabasePath = _databasePath });
        // As on a platform that offers the vault, so each one is tested wherever the tests run (issue #503).
        VaultRegistry.AddServices(services, _settings, _databasePath, Vault.Platforms.Contains);
        _services = services.BuildServiceProvider();

        _active = Vault.Activate(_services, _settings);
        _monitor = TestVaults.Monitor(_active);
        _owner = new Window();
        _owner.Show();
    }

    /// <summary>What the status bar shows after Refresh Status.</summary>
    private async Task<VaultStatus> StatusAsync()
    {
        await _monitor!.RefreshAsync();
        return _monitor.Status!;
    }

    private Task<VaultReport> CheckWindowAsync() => Vault.CheckWindowAsync(
        new VaultWindowContext(Owner, Services, _settings, Vault, setting => setting.Format(_settings)), verify: true);

    private async Task<(string? Username, string Password)> ResolveAsync()
    {
        using var material = await Credentials.ResolveAsync(Entry, Cancel);
        return (material.Username, Encoding.UTF8.GetString(material.Secret!));
    }

    private async Task ShouldResolveAsync() => (await ResolveAsync()).Should().Be((Username, Password));

    private async Task<VaultUnavailableException> UnavailableAsync() =>
        (await FluentActions.Awaiting(ResolveAsync).Should().ThrowAsync<VaultUnavailableException>()).Which;

    /// <summary>
    /// What a connect does when the credential can't be had, with the user closing the dialog or choosing Cancel.
    /// </summary>
    private async Task CancelTheFixAsync()
    {
        var problem = await UnavailableAsync();
        var offers = 0;

        var retry = await Active.FixAsync(problem,
            async action =>
            {
                offers++;
                var running = Active.RunAsync(action, Owner, _ => { });
                Owner.OwnedWindows.Should().ContainSingle("the action asks the user").Which.Close(false);
                return await running;
            },
            _ =>
            {
                offers++;
                return Task.FromResult(false);
            });

        retry.Should().BeFalse();
        offers.Should().Be(1, "the user is asked once");
        (await UnavailableAsync()).Problem.Should().Be(problem.Problem);
    }
}

/// <summary>A vault can't be registered without running the shared tests.</summary>
public sealed class VaultContractCoverageTests
{
    [Fact]
    public void EveryRegisteredVault_RunsTheSharedTests()
    {
        var tested = typeof(VaultContractTests).Assembly.GetTypes()
            .Where(t => t.IsSubclassOf(typeof(VaultContractTests)) && !t.IsAbstract)
            .Select(t =>
            {
                using var tests = (VaultContractTests)Activator.CreateInstance(t)!;
                return tests.Vault.Id;
            })
            .ToList();

        tested.Should().BeEquivalentTo(VaultRegistry.All.Select(v => v.Id));
    }
}
