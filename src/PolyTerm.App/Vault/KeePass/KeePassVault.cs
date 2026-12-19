using System.Runtime.InteropServices;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using PolyTerm.Engine;
using PolyTerm.Engine.Credentials;
using PolyTerm.Engine.Storage;

namespace PolyTerm.App.Vault;

/// <summary>KeePass 2, through the KeePassRPC plugin.</summary>
internal sealed class KeePassVault : VaultDefinition
{
    public const string VaultId = "keepass";

    /// <summary>KeePassRPC's default port.</summary>
    internal const int DefaultPort = 12546;

    /// <summary>
    /// What the port defaulted to until issue #495: KeePassHttp's, an older plugin PolyTerm doesn't speak. Settings
    /// are saved whole, so most saved files hold it without anyone having chosen it.
    /// </summary>
    internal const int OldDefaultPort = 19455;

    /// <summary>The local TCP port KeePassRPC's WebSocket endpoint listens on.</summary>
    public static VaultSetting<int> Port { get; } = new(VaultId, "port", () => DefaultPort)
    {
        Label = "KeePassRPC Port",
        LegacyName = "keePassRpcPort",
        Upgrade = port => port == OldDefaultPort ? DefaultPort : port,
    };

    public static KeePassVault Instance { get; } = new();

    public override string Id => VaultId;

    public override string DisplayName => "KeePass";

    public override IReadOnlyList<OSPlatform> Platforms { get; } = [OSPlatform.Windows, OSPlatform.OSX, OSPlatform.Linux];

    public override string SetupNote =>
        "KeePass needs the KeePassRPC plugin, and a one-off change to KeePass.config.xml before PolyTerm can pair.";

    public override string? DocsPage => "docs/keepass.md";

    public override IReadOnlyList<VaultSetting> Settings { get; } = [Port];

    public override void AddServices(IServiceCollection services, string databasePath) =>
        services.AddPolyTermKeePassPairing(databasePath);

    public override void AddProvider(IServiceCollection services, AppSettings settings) =>
        services.AddPolyTermKeePass(new KeePassProviderOptions { KeePassRpcPort = settings.Get(Port) });

    public override ActiveVault Activate(IServiceProvider services, AppSettings settings)
    {
        var port = settings.Get(Port);
        var checker = services.GetRequiredService<KeePassStatusChecker>();
        return new KeePassActiveVault(port, ct => checker.CheckAsync(port, ct),
            services.GetRequiredService<KeePassPairingStore>(),
            services.GetRequiredService<ILogger<KeePassRpcClient>>());
    }
}
