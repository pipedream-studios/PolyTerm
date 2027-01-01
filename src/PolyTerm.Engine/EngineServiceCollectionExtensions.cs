using Microsoft.Extensions.DependencyInjection;
using PolyTerm.Engine.Credentials;
using PolyTerm.Engine.HostKeyPolicy;
using PolyTerm.Engine.Storage;

namespace PolyTerm.Engine;

public static class EngineServiceCollectionExtensions
{
    /// <summary>
    /// Registers all core engine services. Call protocol-specific AddPolyTermXxx() extensions after this.
    /// </summary>
    public static IServiceCollection AddPolyTermEngine(
        this IServiceCollection services,
        EngineOptions? options = null)
    {
        options ??= new EngineOptions();
        // The default is worked out when a store is first needed, so what needs no data (the command line's --help and
        // attach) works where the data folder can't be created (issue #751).
        string DbPath() => options.DatabasePath ?? Path.Combine(DataFolder.Open(), "PolyTerm.db");

        services.AddSingleton<IProfileStore>(sp =>
            new ProfileStore(DbPath(), sp.GetRequiredService<Microsoft.Extensions.Logging.ILogger<ProfileStore>>()));

        services.AddSingleton<IHostKeyStore>(sp =>
            new HostKeyStore(DbPath(), sp.GetRequiredService<Microsoft.Extensions.Logging.ILogger<HostKeyStore>>()));

        services.AddSingleton<IHostKeyPolicy, TofuHostKeyPolicy>();
        services.AddSingleton<IProtocolRegistry, ProtocolRegistry>();
        services.AddSingleton<KnownSecrets>();
        services.AddSingleton<ISessionManager, SessionManager>();

        // OS keychain — single instance registered under both interfaces
        services.AddSingleton<OsKeychainProvider>();
        services.AddSingleton<ICredentialProvider>(sp => sp.GetRequiredService<OsKeychainProvider>());
        services.AddSingleton<ICredentialWriter>(sp => sp.GetRequiredService<OsKeychainProvider>());

        return services;
    }

    /// <summary>
    /// What pairing with KeePass and checking its state need. Separate from <see cref="AddPolyTermKeePass"/> so
    /// PolyTerm can pair before KeePass is the chosen vault.
    /// </summary>
    public static IServiceCollection AddPolyTermKeePassPairing(this IServiceCollection services, string databasePath)
    {
        services.AddSingleton(sp =>
            new KeePassPairingStore(databasePath, sp.GetRequiredService<Microsoft.Extensions.Logging.ILogger<KeePassPairingStore>>()));
        services.AddSingleton<KeePassStatusChecker>();
        return services;
    }

    /// <summary>Adds the KeePass (KeePassRPC) credential provider. Needs <see cref="AddPolyTermKeePassPairing"/>.</summary>
    public static IServiceCollection AddPolyTermKeePass(this IServiceCollection services, KeePassProviderOptions options)
    {
        services.AddSingleton(options);
        services.AddSingleton<ICredentialProvider, KeePassProvider>();
        return services;
    }

    /// <summary>
    /// What pairing with KeePassXC and checking its state need. Separate from <see cref="AddPolyTermKeePassXc"/> so
    /// PolyTerm can pair before KeePassXC is the chosen vault.
    /// </summary>
    public static IServiceCollection AddPolyTermKeePassXcPairing(this IServiceCollection services, string databasePath)
    {
        services.AddSingleton(sp =>
            new KeePassXcPairingStore(databasePath, sp.GetRequiredService<Microsoft.Extensions.Logging.ILogger<KeePassXcPairingStore>>()));
        services.AddSingleton<KeePassXcStatusChecker>();
        return services;
    }

    /// <summary>Adds the KeePassXC credential provider. Needs <see cref="AddPolyTermKeePassXcPairing"/>.</summary>
    /// <param name="services">The services.</param>
    /// <param name="endpoint">Where KeePassXC listens.</param>
    public static IServiceCollection AddPolyTermKeePassXc(this IServiceCollection services, KeePassXcEndpoint endpoint)
    {
        services.AddSingleton<ICredentialProvider>(sp => new KeePassXcProvider(endpoint,
            sp.GetRequiredService<KeePassXcPairingStore>(),
            sp.GetRequiredService<Microsoft.Extensions.Logging.ILogger<KeePassXcProvider>>(),
            sp.GetRequiredService<Microsoft.Extensions.Logging.ILogger<KeePassXcClient>>()));
        return services;
    }

    /// <summary>Adds the Bitwarden/Vaultwarden credential provider. Needs <see cref="AddPolyTermEngine"/>.</summary>
    public static IServiceCollection AddPolyTermBitwarden(this IServiceCollection services, BitwardenProviderOptions options)
    {
        services.AddSingleton(options);
        services.AddSingleton<BitwardenApiClient>();
        services.AddSingleton<ICredentialProvider, BitwardenProvider>();
        return services;
    }
}

/// <summary>
/// Configuration for <see cref="EngineServiceCollectionExtensions.AddPolyTermEngine"/>. It registers the OS
/// keychain provider only; an external vault is added with its own extension, such as
/// <see cref="EngineServiceCollectionExtensions.AddPolyTermBitwarden"/>.
/// </summary>
public sealed class EngineOptions
{
    /// <summary>Path to the SQLite database file. Defaults to one in <see cref="DataFolder"/> if unset.</summary>
    public string? DatabasePath { get; set; }
}
