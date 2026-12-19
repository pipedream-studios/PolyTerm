using System.Globalization;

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
/// Something a status bar item can do: its click runs one, its menu lists several (issue #487). A vault defines its
/// own (issue #645) and runs them in <see cref="ActiveVault.RunAsync"/>; these are the ones no vault owns.
/// </summary>
/// <param name="Id">Tells actions apart, such as <c>vault.refresh</c>.</param>
/// <param name="Label">The menu text.</param>
public sealed record VaultAction(string Id, string Label)
{
    /// <summary>Reads the state again, checking with the vault.</summary>
    public static VaultAction Refresh { get; } = new("vault.refresh", "Refresh Status");

    public static VaultAction OpenVaultProvider { get; } = new("vault.provider", "Vault Provider…");

    /// <summary>For the keyring item (issue #489).</summary>
    public static VaultAction KeyringUnlock { get; } = new("keyring.unlock", "Unlock Keyring…");

    /// <summary>For the keyring item (issue #489).</summary>
    public static VaultAction KeyringHelp { get; } = new("keyring.help", "What to Do…");
}

/// <summary>What a status bar vault item shows, and what it offers (issues #487 and #489).</summary>
/// <param name="Text">The short state, such as "Bitwarden: Locked".</param>
/// <param name="Severity">The colour.</param>
/// <param name="IconId">The icon, from the active icon set.</param>
/// <param name="Tooltip">The detail: server or port, account or database, and when it was last checked.</param>
/// <param name="PrimaryAction">
/// What a click does: <see cref="VaultAction.OpenVaultProvider"/>, or the vault's own action that fixes this state.
/// </param>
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
    public string AccessibleName => $"{Subject}, {Text}. Click: {PrimaryAction.Label}";
}

/// <summary>What a status bar vault item binds to: the vault's monitor, or the keyring's (issue #489).</summary>
public interface IVaultStatusSource : System.ComponentModel.INotifyPropertyChanged
{
    /// <summary>What the item shows; null hides it.</summary>
    VaultStatus? Status { get; }

    bool HasStatus { get; }
}

/// <summary>
/// What every vault's status shares. Each vault describes its own states; this adds the one that's about settings, a
/// change waiting for a restart. Pure, so each state can be tested.
/// </summary>
public static class VaultStatusDescriber
{
    public const string UnlockedIcon = "vault.unlocked";
    public const string LockedIcon = "vault.locked";
    public const string ProblemIcon = "vault.problem";

    /// <summary>What the item shows while the vault chosen in settings isn't the one this run uses.</summary>
    /// <param name="active">The name of the vault this run uses, or null for none.</param>
    /// <param name="saved">The name of the vault chosen now, or null for none. Not the same vault as <paramref name="active"/>.</param>
    public static VaultStatus PendingRestart(string? active, string? saved)
    {
        var inUse = active is null ? "only the OS keychain is in use" : $"{active} is still in use";
        return saved is null
            ? new VaultStatus($"{active}: restart to turn off", VaultSeverity.Neutral, LockedIcon,
                $"{active} was turned off in Vault Provider. It stops being used when PolyTerm restarts; until then {inUse}.",
                VaultAction.OpenVaultProvider, [VaultAction.OpenVaultProvider])
            : new VaultStatus($"{saved}: restart to use", VaultSeverity.Neutral, LockedIcon,
                $"{saved} was chosen in Vault Provider. PolyTerm uses it after a restart; until then {inUse}.",
                VaultAction.OpenVaultProvider, [VaultAction.OpenVaultProvider]);
    }

    /// <summary>
    /// The button the credential picker shows next to the vault's state (issue #491), or null for none: the item's
    /// own action that fixes it, such as Unlock or Pair, or <see cref="VaultAction.Refresh"/> (labelled
    /// <see cref="PickerLabel"/>) for a problem that's fixed outside PolyTerm, such as KeePass not running.
    /// </summary>
    public static VaultAction? PickerAction(VaultStatus status) =>
        status.PrimaryAction != VaultAction.OpenVaultProvider ? status.PrimaryAction
        : status.Severity is VaultSeverity.Warning or VaultSeverity.Danger ? VaultAction.Refresh
        : null;

    /// <summary>The credential picker's text for <paramref name="action"/>: the menu's, but "Check Again" for Refresh.</summary>
    public static string PickerLabel(VaultAction action) => action == VaultAction.Refresh ? "Check Again" : action.Label;

    /// <summary>A tooltip's lines, ending with when the state was last read, if it has been.</summary>
    internal static string Tooltip(List<string> lines, DateTimeOffset? checkedAt)
    {
        if (checkedAt is { } at)
            lines.Add($"Last checked {at.ToLocalTime().ToString("T", CultureInfo.CurrentCulture)}");
        return string.Join(Environment.NewLine, lines);
    }
}
