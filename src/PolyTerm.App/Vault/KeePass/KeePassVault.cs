using System.Runtime.InteropServices;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Logging.Abstractions;
using PolyTerm.App.Views;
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
        Parser = (string text, out int port) => int.TryParse(text, out port) && port > 0,
    };

    public static KeePassVault Instance { get; } = new();

    public override string Id => VaultId;

    public override string DisplayName => "KeePass";

    /// <summary>Elsewhere KeePass runs under Mono, so KeePassXC is offered instead (issue #503).</summary>
    public override IReadOnlyList<OSPlatform> Platforms { get; } = [OSPlatform.Windows];

    public override string? ReplacementId => KeePassXcVault.VaultId;

    public override string SetupNote =>
        "KeePass needs the KeePassRPC plugin, and a one-off change to KeePass.config.xml before PolyTerm can pair. " +
        "If KeePass refuses PolyTerm, the pairing dialog shows the steps.";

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

    private const string InvalidPort = "Enter a valid port number first.";
    private const string NoPairing = "KeePass pairing isn't available in this running instance.";

    /// <summary>Both work before KeePass is the saved choice: the pairing store is always registered.</summary>
    public override IReadOnlyList<VaultWindowAction> WindowActions(VaultWindowContext context) =>
    [
        new(KeePassActiveVault.Pair.Id, KeePassActiveVault.Pair.Label, () => PairAsync(context)),
        new(KeePassActiveVault.ForgetPairing.Id, KeePassActiveVault.ForgetPairing.Label, () => ForgetPairingAsync(context))
        {
            Failure = "Couldn't forget the pairing",
        },
    ];

    private static async Task<VaultReport?> PairAsync(VaultWindowContext context)
    {
        if (!context.TryRead(Port, out var port)) return new(false, InvalidPort);
        if (context.Services?.GetService<KeePassPairingStore>() is not { } pairingStore) return new(false, NoPairing);

        var logger = context.Services.GetService<ILogger<KeePassRpcClient>>() ?? NullLogger<KeePassRpcClient>.Instance;
        var paired = await new KeePassPairingDialog(port, pairingStore, logger)
            .ShowDialog<bool>(context.Owner).ConfigureAwait(true);
        return paired ? new(true, "Paired successfully.") : null;
    }

    private static async Task<VaultReport?> ForgetPairingAsync(VaultWindowContext context)
    {
        if (context.Services?.GetService<KeePassPairingStore>() is not { } pairingStore)
            return new(false, $"Nothing to forget — {NoPairing}");

        await pairingStore.RemoveAsync().ConfigureAwait(true);
        return new(true, "Pairing forgotten — use Pair with KeePass… again to reconnect.");
    }

    /// <summary>Checks the typed port with the same check the status bar's vault item uses (issue #487).</summary>
    public override async Task<VaultReport> CheckWindowAsync(VaultWindowContext context, bool verify)
    {
        if (!context.TryRead(Port, out var port)) return new(false, InvalidPort);
        if (context.Services?.GetService<KeePassStatusChecker>() is not { } checker) return new(false, NoPairing);

        var status = await checker.CheckAsync(port).ConfigureAwait(false);
        return status.State switch
        {
            KeePassConnectionState.Connected => new(true, $"Paired and reachable, with the database {status.DatabaseName} open."),
            KeePassConnectionState.DatabaseLocked => new(false, "Paired and reachable, but no database is open in KeePass, or it's locked."),
            KeePassConnectionState.NotPaired => new(false, "Not paired yet — use Pair with KeePass…"),
            KeePassConnectionState.PairingRejected => new(false, "Paired, but KeePass rejected re-authentication — the pairing may have been revoked. Try Pair with KeePass… again."),
            _ => new(false, $"Not reachable — is KeePass running with the RPC plugin on port {port}? ({status.Error})"),
        };
    }
}
