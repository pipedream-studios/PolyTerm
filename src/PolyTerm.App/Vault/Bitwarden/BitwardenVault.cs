using System.Net.Http;
using System.Net.Http.Json;
using System.Runtime.InteropServices;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using PolyTerm.App.Views;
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
        Help = "The Bitwarden cloud vault (https://vault.bitwarden.com) or your own self-hosted Vaultwarden server.",
        LegacyName = "bitwardenBaseUrl",
        Parser = (string text, out string url) =>
        {
            url = text.Trim();
            return url.Length > 0;
        },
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
        "PolyTerm talks to your Bitwarden or Vaultwarden server directly. Enter its address, save and restart PolyTerm, then log in.";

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

    /// <summary>
    /// Log in and forget, only while Bitwarden is the saved choice: its client isn't registered until it's saved and
    /// PolyTerm restarted.
    /// </summary>
    public override IReadOnlyList<VaultWindowAction> WindowActions(VaultWindowContext context) => !context.IsChosen
        ? []
        :
        [
            new("bitwarden.logIn", "Log In / Unlock…", () => LogInAsync(context)),
            new("bitwarden.forgetDevice", "Forget This Device", () => ForgetDeviceAsync(context))
            {
                Failure = "Couldn't forget this device",
            },
        ];

    private static async Task<VaultReport?> LogInAsync(VaultWindowContext context)
    {
        if (context.Services?.GetService<BitwardenApiClient>() is not { } client)
            return new(false, "Bitwarden isn't active in this running instance — save and restart first.");

        var status = await client.CheckStatusAsync().ConfigureAwait(true);
        // Opens even when already unlocked: logging in again is the way out of a session that's missing something,
        // e.g. organization keys (issue #384). Cancelling keeps the current session.
        var loggedIn = await new BitwardenLoginDialog(client, status).ShowDialog<bool>(context.Owner).ConfigureAwait(true);
        return loggedIn ? new(true, "Logged in — the vault is unlocked.") : null;
    }

    /// <summary>Removes the "Remember this device" keychain entry for the last account, if there is one.</summary>
    private static async Task<VaultReport?> ForgetDeviceAsync(VaultWindowContext context)
    {
        if (context.Services?.GetService<BitwardenApiClient>() is not { } client
            || context.Settings.Get(LastEmail) is not { Length: > 0 } email)
            return new(false, "Nothing to forget — no remembered account for this instance.");

        await client.ForgetDeviceAsync(email).ConfigureAwait(true);
        return new(true, "This device has been forgotten — the master password will be required next launch.");
    }

    /// <summary>
    /// With Bitwarden active, its real session state (issue #78), verified with the server when asked (issue #500).
    /// Otherwise whether the typed server answers: <c>prelogin</c> answers 200 whether or not an account exists, so
    /// it's a harmless probe for "is this a vault server".
    /// </summary>
    public override async Task<VaultReport> CheckWindowAsync(VaultWindowContext context, bool verify)
    {
        if (context.Services?.GetService<BitwardenApiClient>() is { } client)
            return await DescribeClientAsync(client, verify).ConfigureAwait(false);

        if (!context.TryRead(BaseUrl, out var baseUrl)) return new(false, "Enter a base URL first.");

        try
        {
            using var http = new HttpClient { Timeout = TimeSpan.FromSeconds(3) };
            var response = await http.PostAsJsonAsync(
                $"{baseUrl.TrimEnd('/')}/identity/accounts/prelogin",
                new { email = "polyterm-reachability-check@example.invalid" }).ConfigureAwait(false);
            return response.IsSuccessStatusCode
                ? new(true, "Server is reachable. Save and restart, then use Log In / Unlock to sign in.")
                : new(false, $"Server responded with {(int)response.StatusCode} — check the URL.");
        }
        catch (Exception ex) when (ex is HttpRequestException or TaskCanceledException)
        {
            return new(false, "Not reachable — check the URL.");
        }
    }

    /// <summary>Describes an active client's state, optionally verifying an unlocked session with the server.</summary>
    internal static async Task<VaultReport> DescribeClientAsync(
        BitwardenApiClient client, bool verify, CancellationToken ct = default)
    {
        var check = verify
            ? await client.VerifySessionAsync(ct).ConfigureAwait(false)
            : new BitwardenSessionCheck(client.CheckStatus());

        if (check.Error is not null) return new(false, check.Error);

        return check.Status switch
        {
            BitwardenAuthStatus.Unlocked => new(true, "Logged in — the vault is unlocked."),
            BitwardenAuthStatus.Locked => new(false, "Logged in earlier this session, but locked — use Log In / Unlock to re-enter your master password."),
            _ => new(false, "Not logged in yet — use Log In / Unlock."),
        };
    }
}
