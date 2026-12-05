using System.Globalization;
using PolyTerm.Engine.Credentials;

namespace PolyTerm.App.Vault;

/// <summary>Which of the <c>PolyTerm.Status.*</c> colours the vault item uses.</summary>
public enum VaultSeverity
{
    Neutral,
    Success,
    Warning,
    Danger,
}

/// <summary>
/// Something a vault item can do: its click runs one, its menu lists several (issue #487). The keyring item
/// (issue #489) uses the Keyring actions and Refresh.
/// </summary>
public enum VaultAction
{
    BitwardenUnlock,
    BitwardenLogIn,
    BitwardenLock,
    KeePassPair,
    KeePassForgetPairing,
    Refresh,
    OpenVaultProvider,
    KeyringUnlock,
    KeyringHelp,
}

/// <summary>What a status bar vault item shows, and what it offers (issues #487 and #489).</summary>
/// <param name="Text">The short state, such as "Bitwarden: Locked".</param>
/// <param name="Severity">The colour.</param>
/// <param name="IconId">The icon, from the active icon set.</param>
/// <param name="Tooltip">The detail: server or port, account or database, and when it was last checked.</param>
/// <param name="PrimaryAction">What a click does.</param>
/// <param name="MenuActions">What the right-click menu lists, in order.</param>
/// <param name="Subject">What the item is about, for screen readers.</param>
public sealed record VaultStatus(
    string Text,
    VaultSeverity Severity,
    string IconId,
    string Tooltip,
    VaultAction PrimaryAction,
    IReadOnlyList<VaultAction> MenuActions,
    string Subject = "Credential vault")
{
    public bool IsSuccess => Severity == VaultSeverity.Success;
    public bool IsWarning => Severity == VaultSeverity.Warning;
    public bool IsDanger => Severity == VaultSeverity.Danger;

    /// <summary>For screen readers: the state, and what a click does.</summary>
    public string AccessibleName => $"{Subject}, {Text}. Click: {VaultStatusDescriber.Label(PrimaryAction)}";
}

/// <summary>What a status bar vault item binds to: the vault's monitor, or the keyring's (issue #489).</summary>
public interface IVaultStatusSource : System.ComponentModel.INotifyPropertyChanged
{
    /// <summary>What the item shows; null hides it.</summary>
    VaultStatus? Status { get; }

    bool HasStatus { get; }
}

/// <summary>What the vault item needs to know to describe the vault.</summary>
/// <param name="ActiveProvider">The provider this run uses, set at start-up: "None", "KeePass" or "Bitwarden".</param>
/// <param name="SavedProvider">The provider in settings now. When it differs from <paramref name="ActiveProvider"/>, a restart is pending.</param>
/// <param name="Bitwarden">Bitwarden's state, when it's the active provider.</param>
/// <param name="BitwardenAccount">The account logged in this run, locked or not.</param>
/// <param name="BitwardenServer">The vault server.</param>
/// <param name="KeePass">The last KeePass check, when KeePass is the active provider; null until the first one finishes.</param>
/// <param name="KeePassPort">The KeePassRPC port this run uses.</param>
/// <param name="CheckedAt">When the state was last read or checked.</param>
public sealed record VaultStatusInput(
    string ActiveProvider,
    string SavedProvider,
    BitwardenAuthStatus? Bitwarden = null,
    string? BitwardenAccount = null,
    string? BitwardenServer = null,
    KeePassStatus? KeePass = null,
    int KeePassPort = 0,
    DateTimeOffset? CheckedAt = null);

/// <summary>Turns a <see cref="VaultStatusInput"/> into what the vault item shows. Pure, so each state can be tested.</summary>
public static class VaultStatusDescriber
{
    public const string BitwardenName = "Bitwarden";
    public const string KeePassName = "KeePass";

    public const string UnlockedIcon = "vault.unlocked";
    public const string LockedIcon = "vault.locked";
    public const string ProblemIcon = "vault.problem";

    /// <summary>The menu text for <paramref name="action"/>.</summary>
    public static string Label(VaultAction action) => action switch
    {
        VaultAction.BitwardenUnlock      => "Unlock…",
        VaultAction.BitwardenLogIn       => "Log In…",
        VaultAction.BitwardenLock        => "Lock",
        VaultAction.KeePassPair          => "Pair with KeePass…",
        VaultAction.KeePassForgetPairing => "Forget Pairing",
        VaultAction.Refresh              => "Refresh Status",
        VaultAction.OpenVaultProvider    => "Vault Provider…",
        VaultAction.KeyringUnlock        => "Unlock Keyring…",
        VaultAction.KeyringHelp          => "What to Do…",
        _ => action.ToString(),
    };

    /// <summary>What the vault item shows, or null when it should be hidden: no external vault, and no change waiting for a restart.</summary>
    public static VaultStatus? Describe(VaultStatusInput input)
    {
        var active = Normalise(input.ActiveProvider);
        var saved = Normalise(input.SavedProvider);

        if (active != saved) return PendingRestart(active, saved);

        return active switch
        {
            BitwardenName => DescribeBitwarden(input),
            KeePassName => DescribeKeePass(input),
            _ => null,
        };
    }

    /// <summary>
    /// The <c>ProviderId</c> of the credential provider that <paramref name="activeProvider"/> ("KeePass" or
    /// "Bitwarden") registers, or null for none: how the credential picker knows which of its providers the vault
    /// state is about (issue #491). The IDs are the engine's internal <c>BitwardenProvider.Id</c> and
    /// <c>KeePassProvider.Id</c>, which saved connections store, so they never change.
    /// </summary>
    public static string? ProviderIdFor(string? activeProvider) => Normalise(activeProvider) switch
    {
        BitwardenName => "bitwarden",
        KeePassName => "keepass",
        _ => null,
    };

    /// <summary>
    /// The button the credential picker shows next to the vault's state (issue #491), or null for none: the item's
    /// own Unlock, Log In or Pair, or <see cref="VaultAction.Refresh"/> (labelled <see cref="PickerLabel"/>) for a
    /// problem that's fixed outside PolyTerm, such as KeePass not running or its database locked.
    /// </summary>
    public static VaultAction? PickerAction(VaultStatus status) => status.PrimaryAction switch
    {
        VaultAction.BitwardenUnlock or VaultAction.BitwardenLogIn or VaultAction.KeePassPair => status.PrimaryAction,
        _ => status.Severity is VaultSeverity.Warning or VaultSeverity.Danger ? VaultAction.Refresh : null,
    };

    /// <summary>The credential picker's text for <paramref name="action"/>: the menu's, but "Check Again" for Refresh.</summary>
    public static string PickerLabel(VaultAction action) => action == VaultAction.Refresh ? "Check Again" : Label(action);

    private static string Normalise(string? provider) => provider switch
    {
        BitwardenName => BitwardenName,
        KeePassName => KeePassName,
        _ => "None",
    };

    private static VaultStatus PendingRestart(string active, string saved)
    {
        var inUse = active == "None" ? "only the OS keychain is in use" : $"{active} is still in use";
        return saved == "None"
            ? new VaultStatus($"{active}: restart to turn off", VaultSeverity.Neutral, LockedIcon,
                $"{active} was turned off in Vault Provider. It stops being used when PolyTerm restarts; until then {inUse}.",
                VaultAction.OpenVaultProvider, [VaultAction.OpenVaultProvider])
            : new VaultStatus($"{saved}: restart to use", VaultSeverity.Neutral, LockedIcon,
                $"{saved} was chosen in Vault Provider. PolyTerm uses it after a restart; until then {inUse}.",
                VaultAction.OpenVaultProvider, [VaultAction.OpenVaultProvider]);
    }

    private static VaultStatus DescribeBitwarden(VaultStatusInput input)
    {
        var lines = new List<string> { $"Bitwarden vault at {input.BitwardenServer ?? "an unknown server"}" };
        VaultStatus status;
        switch (input.Bitwarden)
        {
            case BitwardenAuthStatus.Unlocked:
                lines.Add($"Unlocked, as {input.BitwardenAccount}.");
                status = new VaultStatus("Bitwarden: Unlocked", VaultSeverity.Success, UnlockedIcon, "",
                    VaultAction.OpenVaultProvider,
                    [VaultAction.BitwardenLock, VaultAction.Refresh, VaultAction.OpenVaultProvider]);
                break;
            case BitwardenAuthStatus.Locked:
                lines.Add($"Locked. Logged in earlier as {input.BitwardenAccount}: unlock with the master password.");
                status = new VaultStatus("Bitwarden: Locked", VaultSeverity.Warning, LockedIcon, "",
                    VaultAction.BitwardenUnlock,
                    [VaultAction.BitwardenUnlock, VaultAction.Refresh, VaultAction.OpenVaultProvider]);
                break;
            default:
                lines.Add("Not logged in. Connections can't use Bitwarden credentials until you log in.");
                status = new VaultStatus("Bitwarden: Logged out", VaultSeverity.Warning, LockedIcon, "",
                    VaultAction.BitwardenLogIn,
                    [VaultAction.BitwardenLogIn, VaultAction.Refresh, VaultAction.OpenVaultProvider]);
                break;
        }

        return status with { Tooltip = Finish(lines, input.CheckedAt) };
    }

    private static VaultStatus DescribeKeePass(VaultStatusInput input)
    {
        var port = input.KeePass?.Port ?? input.KeePassPort;
        var lines = new List<string> { $"KeePass through KeePassRPC on port {port.ToString(CultureInfo.InvariantCulture)}" };
        VaultStatus status;
        switch (input.KeePass?.State)
        {
            case null:
                lines.Add("Checking whether KeePass is running…");
                status = new VaultStatus("KeePass: Checking…", VaultSeverity.Neutral, LockedIcon, "",
                    VaultAction.OpenVaultProvider, [VaultAction.Refresh, VaultAction.OpenVaultProvider]);
                break;
            case KeePassConnectionState.NotPaired:
                lines.Add("PolyTerm isn't paired with KeePass yet. Pairing needs KeePass running, and shows a code there.");
                status = new VaultStatus("KeePass: Not paired", VaultSeverity.Warning, LockedIcon, "",
                    VaultAction.KeePassPair,
                    [VaultAction.KeePassPair, VaultAction.Refresh, VaultAction.OpenVaultProvider]);
                break;
            case KeePassConnectionState.NotRunning:
                lines.Add("Nothing answered. Is KeePass running, with the KeePassRPC plugin on this port?");
                if (input.KeePass.Error is { Length: > 0 } error) lines.Add(error);
                status = new VaultStatus("KeePass: Not running", VaultSeverity.Danger, ProblemIcon, "",
                    VaultAction.OpenVaultProvider,
                    [VaultAction.KeePassForgetPairing, VaultAction.Refresh, VaultAction.OpenVaultProvider]);
                break;
            case KeePassConnectionState.PairingRejected:
                lines.Add("KeePass rejected PolyTerm's pairing; it may have been revoked in KeePass. Pair again.");
                status = new VaultStatus("KeePass: Pairing rejected", VaultSeverity.Danger, ProblemIcon, "",
                    VaultAction.KeePassPair,
                    [VaultAction.KeePassPair, VaultAction.KeePassForgetPairing, VaultAction.Refresh, VaultAction.OpenVaultProvider]);
                break;
            case KeePassConnectionState.DatabaseLocked:
                lines.Add("KeePass is running, but no database is open, or it's locked. Unlock it in KeePass.");
                status = new VaultStatus("KeePass: Locked", VaultSeverity.Warning, LockedIcon, "",
                    VaultAction.OpenVaultProvider,
                    [VaultAction.KeePassForgetPairing, VaultAction.Refresh, VaultAction.OpenVaultProvider]);
                break;
            default:
                lines.Add($"Connected to the database {input.KeePass.DatabaseName}.");
                status = new VaultStatus("KeePass: Connected", VaultSeverity.Success, UnlockedIcon, "",
                    VaultAction.OpenVaultProvider,
                    [VaultAction.KeePassForgetPairing, VaultAction.Refresh, VaultAction.OpenVaultProvider]);
                break;
        }

        return status with { Tooltip = Finish(lines, input.KeePass is null ? null : input.CheckedAt) };
    }

    /// <summary>
    /// The status-bar notice for how Bitwarden's start-up auto-unlock went (issue #488), or null when there's
    /// nothing to say: no saved login to try, or the user unlocked it first.
    /// </summary>
    public static string? AutoUnlockNotice(BitwardenAutoUnlockResult result) => result switch
    {
        BitwardenAutoUnlockResult.Unlocked => "Bitwarden unlocked automatically",
        BitwardenAutoUnlockResult.ServerUnavailable => "Bitwarden couldn't unlock automatically: the vault server isn't available",
        BitwardenAutoUnlockResult.Refused => "Bitwarden couldn't unlock automatically: the saved login has expired. Log in again.",
        BitwardenAutoUnlockResult.Unreadable => "Bitwarden couldn't unlock automatically: the saved login is unreadable. Log in again.",
        _ => null,
    };

    /// <summary>
    /// What a connect asks when KeePass can't supply its credential and PolyTerm can't fix that itself (issue #490):
    /// KeePass isn't running, or has no open database. Null for the other states, which have their own dialog or none.
    /// </summary>
    public static string? KeePassRetryPrompt(KeePassConnectionState state, int port) => state switch
    {
        KeePassConnectionState.NotRunning =>
            $"KeePass isn't answering on port {port}. Start KeePass, with the KeePassRPC plugin installed, and unlock its database. Then choose Retry.",
        KeePassConnectionState.DatabaseLocked =>
            "KeePass has no open database. Open or unlock it in KeePass, then choose Retry.",
        _ => null,
    };

    /// <summary>
    /// The status-bar notice for a KeePass change an automatic check found (issue #488), or null when the state
    /// didn't change. Changes to or from <see cref="KeePassConnectionState.NotPaired"/> get none: pairing is
    /// PolyTerm's own setting, so only the user changes it.
    /// </summary>
    public static string? KeePassChangeNotice(KeePassConnectionState before, KeePassConnectionState after)
    {
        if (before == after || before == KeePassConnectionState.NotPaired || after == KeePassConnectionState.NotPaired)
            return null;

        return after switch
        {
            KeePassConnectionState.NotRunning => "KeePass stopped responding",
            KeePassConnectionState.PairingRejected => "KeePass rejected PolyTerm's pairing. Pair again to use KeePass.",
            KeePassConnectionState.DatabaseLocked => before == KeePassConnectionState.NotRunning
                ? "KeePass is responding again, but its database is locked"
                : "KeePass database locked",
            _ => before switch
            {
                KeePassConnectionState.NotRunning => "KeePass is responding again",
                KeePassConnectionState.DatabaseLocked => "KeePass database unlocked",
                _ => "KeePass connected",
            },
        };
    }

    private static string Finish(List<string> lines, DateTimeOffset? checkedAt)
    {
        if (checkedAt is { } at)
            lines.Add($"Last checked {at.ToLocalTime().ToString("T", CultureInfo.CurrentCulture)}");
        return string.Join(Environment.NewLine, lines);
    }
}
