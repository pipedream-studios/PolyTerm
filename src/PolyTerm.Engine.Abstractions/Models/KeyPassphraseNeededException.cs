namespace PolyTerm.Engine;

/// <summary>
/// A connect that can't go on without the passphrase of an SSH key file (issue #858). The connection tree asks for it
/// and tries again. An AI agent or the CLI only gets <see cref="Exception.Message"/>, which says what to do instead.
/// </summary>
/// <param name="keyPath">The locked key file.</param>
/// <param name="reason">Why it's being asked for, naming the key file, written to be shown to the user.</param>
/// <param name="innerException">The error behind it, kept for the log.</param>
public sealed class KeyPassphraseNeededException(string keyPath, string reason, Exception? innerException = null)
    : Exception($"{reason} Load the key in your SSH agent, or open the connection from PolyTerm's connection list to type the passphrase.",
        innerException)
{
    public string KeyPath { get; } = keyPath;

    /// <summary><see cref="Exception.Message"/> without the advice, for the dialog that asks.</summary>
    public string Reason { get; } = reason;
}
