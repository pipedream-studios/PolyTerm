using System.Runtime.InteropServices;
using AwesomeAssertions;
using Microsoft.Extensions.DependencyInjection;
using PolyTerm.App.Vault;
using PolyTerm.Engine;
using PolyTerm.Engine.Credentials;
using PolyTerm.Engine.Storage;
using PolyTerm.Protocols.Telnet;
using Xunit;

namespace PolyTerm.App.Tests;

/// <summary>The vault definitions and their registry (issue #644).</summary>
public sealed class VaultRegistryTests : IDisposable
{
    private readonly string _directory = Directory.CreateTempSubdirectory("polyterm-vaults-").FullName;

    public void Dispose()
    {
        try { Directory.Delete(_directory, recursive: true); }
        catch (IOException) { } // SQLite can hold the file a moment longer on Windows.
    }

    private static bool OnWindows(OSPlatform platform) => platform == OSPlatform.Windows;

    private static bool OnLinux(OSPlatform platform) => platform == OSPlatform.Linux;

    /// <param name="vaultProvider">The saved choice.</param>
    /// <param name="isPlatform">The platform to build for. Windows, which offers every vault, when null.</param>
    private ServiceProvider Build(string vaultProvider, Func<OSPlatform, bool>? isPlatform = null)
    {
        var databasePath = Path.Combine(_directory, "PolyTerm.db");
        var services = new ServiceCollection();
        services.AddLogging();
        services.AddPolyTermEngine(new EngineOptions { DatabasePath = databasePath });
        VaultRegistry.AddServices(services, new AppSettings { VaultProvider = vaultProvider }, databasePath,
            isPlatform ?? OnWindows);
        return services.BuildServiceProvider();
    }

    /// <summary>Issue #503: KeePass or KeePassXC on Windows, KeePassXC elsewhere.</summary>
    [Theory]
    [InlineData("WINDOWS", new[] { "keepass", "keepassxc", "bitwarden" })]
    [InlineData("OSX", new[] { "keepassxc", "bitwarden" })]
    [InlineData("LINUX", new[] { "keepassxc", "bitwarden" })]
    public void EachPlatform_OffersItsOwnVaults(string platform, string[] expected)
    {
        VaultRegistry.All.Where(v => v.IsOffered(p => p == OSPlatform.Create(platform))).Select(v => v.Id)
            .Should().Equal(expected);
    }

    [Fact]
    public async Task AKeePassChoiceSavedWhereItIsNotOffered_CountsAsNoVault()
    {
        VaultRegistry.FindOffered("keepass", OnLinux).Should().BeNull();
        VaultRegistry.FindOffered("keepass", OnWindows).Should().BeSameAs(KeePassVault.Instance);

        await using var provider = Build("keepass", OnLinux);

        ProviderIds(provider).Should().Equal("os-keychain");
        provider.GetServices<UnavailableCredentialProvider>().Should().Equal(new UnavailableCredentialProvider(
            "keepass", "KeePass is only available on Windows. Choose this connection's credential again."));
    }

    /// <summary>Through the app's own registrations, so the reason reaches a real connect.</summary>
    [Fact]
    public async Task ConnectingWithAKeePassEntry_WhereKeePassIsNotOffered_SaysSo()
    {
        var databasePath = Path.Combine(_directory, "PolyTerm.db");
        var services = new ServiceCollection().AddLogging();
        services.AddPolyTermEngine(new EngineOptions { DatabasePath = databasePath });
        services.AddPolyTermTelnet();
        VaultRegistry.AddServices(services, new AppSettings { VaultProvider = "keepass" }, databasePath, OnLinux);
        await using var provider = services.BuildServiceProvider();
        var profile = new ConnectionProfile
        {
            Name = "old",
            ProtocolId = "telnet",
            Host = "host.invalid",
            Credential = new CredentialReference("keepass", "uuid-1"),
        };

        var act = () => provider.GetRequiredService<ISessionManager>().OpenDirectAsync(profile);

        await act.Should().ThrowAsync<InvalidOperationException>()
            .WithMessage("KeePass is only available on Windows. Choose this connection's credential again.");
    }

    [Fact]
    public async Task WhereEveryVaultIsOffered_NoneIsSaidToBeUnavailable()
    {
        await using var provider = Build("None", OnWindows);

        provider.GetServices<UnavailableCredentialProvider>().Should().BeEmpty();
    }

    [Fact]
    public void ACredentialWithNoProvider_SaysWhyWhereItsVaultIsNotOffered()
    {
        VaultRegistry.MissingProviderLabel("keepass", OnLinux).Should().Be("KeePass: (only available on Windows)");
        VaultRegistry.MissingProviderLabel("keepass", OnWindows).Should().Be("(unknown provider 'keepass')");
        VaultRegistry.MissingProviderLabel("a-newer-vault", OnLinux).Should().Be("(unknown provider 'a-newer-vault')");
    }

    private static IEnumerable<string> ProviderIds(ServiceProvider provider) =>
        provider.GetServices<ICredentialProvider>().Select(p => p.ProviderId);

    /// <summary>Saved connections and settings both hold these, so they never change.</summary>
    [Fact]
    public void TheIds_AreTheOnesSavedConnectionsHold()
    {
        VaultRegistry.All.Select(v => v.Id).Should().Equal("keepass", "keepassxc", "bitwarden");
    }

    [Fact]
    public async Task EachVault_RegistersAProviderWithItsOwnId()
    {
        foreach (var vault in VaultRegistry.All)
        {
            await using var provider = Build(vault.Id);

            ProviderIds(provider).Should().Equal("os-keychain", vault.Id);
            (provider.GetService<BitwardenApiClient>() is not null).Should().Be(vault.Id == "bitwarden");
        }
    }

    [Fact]
    public async Task EachVault_Activates_FromTheServicesItRegistered()
    {
        foreach (var definition in VaultRegistry.All)
        {
            await using var provider = Build(definition.Id);

            using var vault = definition.Activate(provider, new AppSettings { VaultProvider = definition.Id });

            vault.Definition.Should().BeSameAs(definition);
            vault.Describe(DateTimeOffset.Now).Text.Should().StartWith($"{definition.DisplayName}: ");
        }
    }

    [Theory]
    [InlineData("None")]
    [InlineData("a-newer-vault")]
    public async Task WithNoVaultChosen_OnlyTheKeychainIsRegistered_ButPairingStillWorks(string vaultProvider)
    {
        await using var provider = Build(vaultProvider);

        ProviderIds(provider).Should().Equal("os-keychain");
        provider.GetService<KeePassPairingStore>().Should().NotBeNull();
        provider.GetService<KeePassStatusChecker>().Should().NotBeNull();
        provider.GetService<KeePassXcPairingStore>().Should().NotBeNull();
        provider.GetService<KeePassXcStatusChecker>().Should().NotBeNull();
    }

    [Fact]
    public void EverySetting_IsKeptUnderItsOwnVaultsId()
    {
        foreach (var vault in VaultRegistry.All)
        {
            vault.Settings.Should().OnlyContain(s => s.VaultId == vault.Id);
            vault.Settings.Select(s => s.Key).Should().OnlyHaveUniqueItems();
        }
    }

    [Fact]
    public void ADefinitionsDocsPage_Exists()
    {
        var root = new DirectoryInfo(AppContext.BaseDirectory);
        while (root is not null && !File.Exists(Path.Combine(root.FullName, "PolyTerm.slnx")))
            root = root.Parent;
        root.Should().NotBeNull();

        foreach (var page in VaultRegistry.All.Select(v => v.DocsPage).OfType<string>())
            File.Exists(Path.Combine(root!.FullName, page)).Should().BeTrue(page);
    }
}
