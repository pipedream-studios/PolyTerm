using System.Runtime.InteropServices;
using Microsoft.Extensions.DependencyInjection;
using PolyTerm.Engine;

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

    /// <summary>
    /// <see cref="Find"/>, but null too for a vault this platform doesn't offer, so a choice saved there counts as
    /// no vault (issue #503).
    /// </summary>
    /// <param name="id">The saved ID.</param>
    /// <param name="isPlatform">Says which platform this is; null for the one PolyTerm is running on.</param>
    public static VaultDefinition? FindOffered(string? id, Func<OSPlatform, bool>? isPlatform = null) =>
        Find(id) is { } vault && vault.IsOffered(isPlatform) ? vault : null;

    /// <summary>What to call a saved credential that has no provider.</summary>
    /// <param name="providerId">The provider saved on it.</param>
    /// <param name="isPlatform">Says which platform this is; null for the one PolyTerm is running on.</param>
    public static string MissingProviderLabel(string providerId, Func<OSPlatform, bool>? isPlatform = null) =>
        Find(providerId) is { } vault && !vault.IsOffered(isPlatform)
            ? $"{vault.DisplayName}: (only available on {vault.PlatformNames})"
            : $"(unknown provider '{providerId}')";

    /// <summary>Registers every vault's own services, and the chosen vault's provider.</summary>
    /// <param name="services">Where to register them.</param>
    /// <param name="settings">Holds the chosen vault and each vault's settings.</param>
    /// <param name="databasePath">PolyTerm's database, for pairing stores.</param>
    /// <param name="isPlatform">Says which platform this is; null for the one PolyTerm is running on.</param>
    public static void AddServices(IServiceCollection services, AppSettings settings, string databasePath,
        Func<OSPlatform, bool>? isPlatform = null)
    {
        foreach (var vault in All)
        {
            vault.AddServices(services, databasePath);
            if (!vault.IsOffered(isPlatform))
            {
                services.AddSingleton(new UnavailableCredentialProvider(vault.Id,
                    $"{vault.DisplayName} is only available on {vault.PlatformNames}. Choose this connection's credential again."));
            }
        }

        FindOffered(settings.VaultProvider, isPlatform)?.AddProvider(services, settings);
    }
}
