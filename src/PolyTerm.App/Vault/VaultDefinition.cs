using System.Runtime.InteropServices;
using Microsoft.Extensions.DependencyInjection;

namespace PolyTerm.App.Vault;

/// <summary>
/// One vault app PolyTerm can read credentials from (issue #504). A definition lives in the app, so it can open its
/// own dialogs; the vault's client and <see cref="Engine.ICredentialProvider"/> live in <c>PolyTerm.Engine</c>.
/// Add an instance to <see cref="VaultRegistry.All"/> to offer it.
/// </summary>
internal abstract class VaultDefinition
{
    /// <summary>
    /// Kept in settings and in <see cref="Engine.CredentialReference.ProviderId"/>, so it never changes. The
    /// provider this registers must use it.
    /// </summary>
    public abstract string Id { get; }

    public abstract string DisplayName { get; }

    /// <summary>The platforms it's offered on.</summary>
    public abstract IReadOnlyList<OSPlatform> Platforms { get; }

    /// <param name="isPlatform">Says which platform this is; null for the one PolyTerm is running on.</param>
    public bool IsOffered(Func<OSPlatform, bool>? isPlatform = null) =>
        Platforms.Any(isPlatform ?? RuntimeInformation.IsOSPlatform);

    /// <summary><see cref="Platforms"/> in words, such as "Windows".</summary>
    public string PlatformNames =>
        string.Join(" and ", Platforms.Select(p => p == OSPlatform.OSX ? "macOS" : p == OSPlatform.Windows ? "Windows" : "Linux"));

    /// <summary>
    /// The vault Vault Provider selects when this one is the saved choice on a platform it isn't offered on, or null.
    /// </summary>
    public virtual string? ReplacementId => null;

    /// <summary>What has to be set up outside PolyTerm.</summary>
    public abstract string SetupNote { get; }

    /// <summary>Its page in the repository, or null when it has none.</summary>
    public virtual string? DocsPage => null;

    /// <summary>Everything it keeps in settings, under <see cref="Id"/>.</summary>
    public abstract IReadOnlyList<VaultSetting> Settings { get; }

    /// <summary>
    /// Services it needs whether or not it's the chosen vault, such as a pairing store: Vault Provider can pair
    /// before the restart that makes a newly chosen vault active.
    /// </summary>
    public virtual void AddServices(IServiceCollection services, string databasePath) { }

    /// <summary>Registers its <see cref="Engine.ICredentialProvider"/>, made from its settings. Only called for the chosen vault.</summary>
    public abstract void AddProvider(IServiceCollection services, AppSettings settings);

    /// <summary>
    /// Makes the live part: its status, notices, actions and unlock at connect (issue #645). Only called for the
    /// chosen vault, with the services its <see cref="AddServices"/> and <see cref="AddProvider"/> registered.
    /// </summary>
    public abstract ActiveVault Activate(IServiceProvider services, AppSettings settings);

    /// <summary>The buttons Vault Provider shows under its settings, asked for when the window opens (issue #646).</summary>
    public virtual IReadOnlyList<VaultWindowAction> WindowActions(VaultWindowContext context) => [];

    /// <summary>
    /// Says in Vault Provider whether it's usable, from what's typed there, which may not be saved yet.
    /// </summary>
    /// <param name="context">The window.</param>
    /// <param name="verify">The user asked, so ask the server; false for the window's regular poll.</param>
    public abstract Task<VaultReport> CheckWindowAsync(VaultWindowContext context, bool verify);
}
