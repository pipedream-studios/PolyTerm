using Microsoft.Extensions.DependencyInjection;

namespace PolyTerm.App.Vault;

/// <summary>The vault apps PolyTerm offers (issue #504). The OS keychain is always on, so it isn't one.</summary>
internal static class VaultRegistry
{
    /// <summary>The saved choice for no external vault.</summary>
    public const string NoneId = "None";

    public static IReadOnlyList<VaultDefinition> All { get; } =
    [
        KeePassVault.Instance,
        KeePassXcVault.Instance,
        BitwardenVault.Instance,
    ];

    /// <summary>
    /// The vault with this ID, or null for none or one this build doesn't have. Case is ignored: settings saved
    /// before issue #644 hold "KeePass" and "Bitwarden".
    /// </summary>
    public static VaultDefinition? Find(string? id) =>
        All.FirstOrDefault(v => string.Equals(v.Id, id, StringComparison.OrdinalIgnoreCase));

    /// <summary>Registers every vault's own services, and the chosen vault's provider.</summary>
    public static void AddServices(IServiceCollection services, AppSettings settings, string databasePath)
    {
        foreach (var vault in All) vault.AddServices(services, databasePath);
        Find(settings.VaultProvider)?.AddProvider(services, settings);
    }
}
