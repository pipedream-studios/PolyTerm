using System.Runtime.InteropServices;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Logging.Abstractions;
using PolyTerm.App.Views;
using PolyTerm.Engine;
using PolyTerm.Engine.Credentials;
using PolyTerm.Engine.Storage;

namespace PolyTerm.App.Vault;

/// <summary>KeePassXC, through its browser integration (issue #655).</summary>
internal sealed class KeePassXcVault : VaultDefinition
{
    public const string VaultId = "keepassxc";

    /// <summary>
    /// Where to find KeePassXC when it isn't in its usual place: a pipe name on Windows, a socket path elsewhere.
    /// Empty, the default, for the usual place. Not offered in Vault Provider.
    /// </summary>
    public static VaultSetting<string> Address { get; } = new(VaultId, "address", () => "");

    public static KeePassXcVault Instance { get; } = new();

    public override string Id => VaultId;

    public override string DisplayName => "KeePassXC";

    public override IReadOnlyList<OSPlatform> Platforms { get; } = [OSPlatform.Windows, OSPlatform.OSX, OSPlatform.Linux];

    public override string? DocsPage => "docs/keepassxc.md";

    public override string SetupNote =>
        $"In KeePassXC, turn on {KeePassXcEndpoint.SettingsMenu} → Browser Integration → Enable browser integration. " +
        "Then pair PolyTerm with your database, while it's unlocked: KeePassXC asks you to name the connection.";

    public override IReadOnlyList<VaultSetting> Settings { get; } = [Address];

    internal static KeePassXcEndpoint Endpoint(AppSettings settings)
    {
        var address = settings.Get(Address);
        if (address.Length == 0) return KeePassXcEndpoint.Default();
        return OperatingSystem.IsWindows() ? new(address, []) : new(null, [address]);
    }

    public override void AddServices(IServiceCollection services, string databasePath) =>
        services.AddPolyTermKeePassXcPairing(databasePath);

    public override void AddProvider(IServiceCollection services, AppSettings settings) =>
        services.AddPolyTermKeePassXc(Endpoint(settings));

    public override ActiveVault Activate(IServiceProvider services, AppSettings settings)
    {
        var endpoint = Endpoint(settings);
        var checker = services.GetRequiredService<KeePassXcStatusChecker>();
        var logger = services.GetRequiredService<ILogger<KeePassXcClient>>();
        return new KeePassXcActiveVault(endpoint, ct => checker.CheckAsync(endpoint, ct),
            services.GetRequiredService<KeePassXcPairingStore>(), logger, new KeePassXcWatcher(endpoint, logger));
    }

    private const string Unavailable = "KeePassXC pairing isn't available in this running instance.";

    /// <summary>Both work before KeePassXC is the saved choice: the pairing store is always registered.</summary>
    public override IReadOnlyList<VaultWindowAction> WindowActions(VaultWindowContext context) =>
    [
        new(KeePassXcActiveVault.Pair.Id, KeePassXcActiveVault.Pair.Label, () => PairAsync(context)),
        new(KeePassXcActiveVault.ForgetPairing.Id, KeePassXcActiveVault.ForgetPairing.Label, () => ForgetPairingAsync(context))
        {
            Failure = "Couldn't forget the pairing",
        },
    ];

    private static async Task<VaultReport?> PairAsync(VaultWindowContext context)
    {
        if (context.Services?.GetService<KeePassXcPairingStore>() is not { } pairings) return new(false, Unavailable);

        var logger = context.Services.GetService<ILogger<KeePassXcClient>>() ?? NullLogger<KeePassXcClient>.Instance;
        var paired = await new KeePassXcPairingDialog(Endpoint(context.Settings), pairings, logger)
            .ShowDialog<bool>(context.Owner).ConfigureAwait(true);
        return paired ? new(true, "Paired successfully.") : null;
    }

    private static async Task<VaultReport?> ForgetPairingAsync(VaultWindowContext context)
    {
        if (context.Services?.GetService<KeePassXcPairingStore>() is not { } pairings)
            return new(false, $"Nothing to forget — {Unavailable}");

        await pairings.RemoveAllAsync().ConfigureAwait(true);
        return new(true, "Pairing forgotten — use Pair with KeePassXC… again to reconnect.");
    }

    public override async Task<VaultReport> CheckWindowAsync(VaultWindowContext context, bool verify)
    {
        if (context.Services?.GetService<KeePassXcStatusChecker>() is not { } checker) return new(false, Unavailable);

        var status = await checker.CheckAsync(Endpoint(context.Settings)).ConfigureAwait(false);
        return status.State == KeePassXcConnectionState.Connected
            ? new(true, $"Paired and reachable, as {status.Pairing}.")
            : new(false, status.Detail ?? "KeePassXC isn't usable.");
    }
}
