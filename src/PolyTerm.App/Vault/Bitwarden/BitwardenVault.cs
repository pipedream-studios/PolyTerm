using System.Runtime.InteropServices;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using PolyTerm.Engine;
using PolyTerm.Engine.Credentials;

namespace PolyTerm.App.Vault;

/// <summary>Bitwarden or Vaultwarden, through the server's own API (issue #78).</summary>
internal sealed class BitwardenVault : VaultDefinition
{
    public const string VaultId = "bitwarden";

    /// <summary>The server's base URL.</summary>
    public static VaultSetting<string> BaseUrl { get; } = new(VaultId, "baseUrl", () => "https://vault.bitwarden.com")
    {
        Label = "Vault Server URL",
        LegacyName = "bitwardenBaseUrl",
    };

    /// <summary>
    /// Sent on every login, generated once per installation, so the server doesn't treat every PolyTerm launch as a
    /// new device.
    /// </summary>
    public static VaultSetting<string> DeviceId { get; } = new(VaultId, "deviceId", () => Guid.NewGuid().ToString())
    {
        LegacyName = "bitwardenDeviceId",
        KeepsDefault = true,
    };

    /// <summary>
    /// The account of the last successful login (not a secret): the login dialog fills it in, and start-up uses it
    /// to look for a "Remember this device" keychain entry. Empty before the first login.
    /// </summary>
    public static VaultSetting<string> LastEmail { get; } = new(VaultId, "lastEmail", () => "")
    {
        LegacyName = "bitwardenLastEmail",
    };

    public static BitwardenVault Instance { get; } = new();

    public override string Id => VaultId;

    public override string DisplayName => "Bitwarden";

    public override IReadOnlyList<OSPlatform> Platforms { get; } = [OSPlatform.Windows, OSPlatform.OSX, OSPlatform.Linux];

    public override string SetupNote =>
        "PolyTerm talks to your Bitwarden or Vaultwarden server directly. Enter its address, then log in.";

    public override IReadOnlyList<VaultSetting> Settings { get; } = [BaseUrl, DeviceId, LastEmail];

    public override void AddProvider(IServiceCollection services, AppSettings settings) =>
        services.AddPolyTermBitwarden(new BitwardenProviderOptions
        {
            BaseUrl = settings.Get(BaseUrl),
            DeviceIdentifier = settings.Get(DeviceId),
        });

    public override ActiveVault Activate(IServiceProvider services, AppSettings settings) =>
        new BitwardenActiveVault(
            services.GetRequiredService<BitwardenApiClient>(),
            () => settings.Get(LastEmail),
            services.GetRequiredService<ILogger<BitwardenActiveVault>>());
}
