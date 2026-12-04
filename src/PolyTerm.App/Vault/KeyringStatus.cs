using System.Globalization;

namespace PolyTerm.App.Vault;

/// <summary>What's wrong with the Linux keyring, the OS keychain PolyTerm saves passwords in on Linux (issue #489).</summary>
public enum KeyringProblem
{
    /// <summary>Nothing to show: the default keyring is unlocked, or the keyring service isn't running yet but starts on first use.</summary>
    None,

    /// <summary><c>secret-tool</c>, which PolyTerm reads and saves passwords with, isn't on the PATH.</summary>
    SecretToolMissing,

    /// <summary>Nothing provides the Secret Service on the session bus, or the bus can't be reached.</summary>
    NoSecretService,

    /// <summary>There's no default keyring, so the first save asks to create one.</summary>
    NoDefaultKeyring,

    /// <summary>The default keyring is locked.</summary>
    Locked,
}

/// <summary>What a keyring check found.</summary>
/// <param name="Problem">What's wrong, if anything.</param>
/// <param name="KeyringName">The default keyring's name, such as "Login", when it's known.</param>
/// <param name="Error">What the system reported, when the check itself failed.</param>
public sealed record KeyringState(KeyringProblem Problem, string? KeyringName = null, string? Error = null);

/// <summary>
/// Turns a <see cref="KeyringState"/> into what the status bar's keyring item shows (issue #489). The item only
/// appears when there's a problem. Pure, so each state can be tested.
/// </summary>
public static class KeyringStatusDescriber
{
    public const string Subject = "Linux keyring";

    /// <summary>What the keyring item shows, or null when it should be hidden: not checked yet, or nothing wrong.</summary>
    public static VaultStatus? Describe(KeyringState? state, DateTimeOffset? checkedAt)
    {
        if (state is null || state.Problem == KeyringProblem.None) return null;

        var status = state.Problem switch
        {
            KeyringProblem.SecretToolMissing => new VaultStatus("Keyring: secret-tool missing", VaultSeverity.Danger,
                VaultStatusDescriber.ProblemIcon, "", VaultAction.KeyringHelp,
                [VaultAction.KeyringHelp, VaultAction.Refresh], Subject),
            KeyringProblem.NoSecretService => new VaultStatus("Keyring: Not available", VaultSeverity.Danger,
                VaultStatusDescriber.ProblemIcon, "", VaultAction.KeyringHelp,
                [VaultAction.KeyringHelp, VaultAction.Refresh], Subject),
            KeyringProblem.NoDefaultKeyring => new VaultStatus("Keyring: Not set up", VaultSeverity.Warning,
                VaultStatusDescriber.LockedIcon, "", VaultAction.KeyringHelp,
                [VaultAction.KeyringHelp, VaultAction.Refresh], Subject),
            _ => new VaultStatus("Keyring: Locked", VaultSeverity.Warning,
                VaultStatusDescriber.LockedIcon, "", VaultAction.KeyringUnlock,
                [VaultAction.KeyringUnlock, VaultAction.Refresh], Subject),
        };

        var lines = new List<string> { Summary(state) };
        if (checkedAt is { } at)
            lines.Add($"Last checked {at.ToLocalTime().ToString("T", CultureInfo.CurrentCulture)}");
        return status with { Tooltip = string.Join(Environment.NewLine, lines) };
    }

    /// <summary>What's wrong, in a sentence or two: the tooltip's first line.</summary>
    public static string Summary(KeyringState state)
    {
        var summary = state.Problem switch
        {
            KeyringProblem.SecretToolMissing =>
                "PolyTerm reads and saves passwords in the Linux keyring with secret-tool, which isn't installed.",
            KeyringProblem.NoSecretService =>
                "Nothing in this desktop session provides a keyring (the Secret Service), so PolyTerm can't read or save passwords.",
            KeyringProblem.NoDefaultKeyring =>
                "There's no default keyring yet. The first time PolyTerm saves a password, the desktop asks you to create one.",
            KeyringProblem.Locked =>
                $"The default keyring{Named(state)} is locked, so PolyTerm can't read saved passwords until it's unlocked. " +
                "The desktop asks for its password when one is needed; Unlock Keyring… asks now.",
            _ => "The Linux keyring is working.",
        };
        return state.Error is { Length: > 0 } error ? $"{summary} The system reported: {error}" : summary;
    }

    /// <summary>What the user can do about it: the What to Do… dialog's text.</summary>
    public static string Help(KeyringState state) => state.Problem switch
    {
        KeyringProblem.SecretToolMissing => Summary(state) + Environment.NewLine + Environment.NewLine +
            "Install it (the libsecret-tools package on Debian and Ubuntu), then choose Check Again.",
        KeyringProblem.NoSecretService => Summary(state) + Environment.NewLine + Environment.NewLine +
            "Install a keyring such as GNOME Keyring (the gnome-keyring package), then sign out and back in so it " +
            "starts with your session.",
        KeyringProblem.NoDefaultKeyring => Summary(state) + Environment.NewLine + Environment.NewLine +
            "This happens when the way you signed in doesn't set one up, for example over xrdp. Save a password and " +
            "follow the prompt, or create a keyring with an app such as Passwords and Keys. Give it a password: " +
            "a keyring with a blank password is stored unencrypted.",
        KeyringProblem.Locked => Summary(state),
        _ => Summary(state),
    };

    private static string Named(KeyringState state) =>
        state.KeyringName is { Length: > 0 } name ? $", “{name}”," : "";
}
