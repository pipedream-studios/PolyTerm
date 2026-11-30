namespace PolyTerm.Engine;

/// <summary>
/// Asks the user what to do when a host presents a key that differs from the one on record. Implemented by
/// interactive front ends (the GUI); headless hosts (CLI, MCP) register nothing, so a changed key is rejected.
/// </summary>
public interface IHostKeyChangePrompt
{
    /// <summary>
    /// Shows <paramref name="info"/> to the user and returns their decision. Must fail closed
    /// (<see cref="HostKeyChangeChoice.Disconnect"/>) if no UI is available, and when <paramref name="ct"/>
    /// is cancelled, which means the connect has been given up and nobody is waiting for an answer.
    /// </summary>
    Task<HostKeyChangeChoice> AskAsync(HostKeyChangeInfo info, CancellationToken ct = default);
}

/// <summary>A recorded key and the newly presented key for a host whose key has changed.</summary>
/// <param name="Host">The host.</param>
/// <param name="Port">Its port.</param>
/// <param name="Algorithm">The presented key's <see cref="HostKeyInfo.Algorithm"/>.</param>
/// <param name="KnownAlgorithm">
/// The recorded key's, as recorded. It's of another type than <paramref name="Algorithm"/> when nothing
/// of the presented type is on record. With several keys on record, this is one of them.
/// </param>
/// <param name="KnownFingerprint">
/// The recorded fingerprint: SHA-256, or MD5 for an SSH key saved by an earlier version.
/// </param>
/// <param name="KnownFirstSeenAt">When the recorded key was first seen.</param>
/// <param name="NewFingerprintSha256">The presented key's fingerprint.</param>
public sealed record HostKeyChangeInfo(
    string Host,
    int Port,
    string Algorithm,
    string KnownAlgorithm,
    string KnownFingerprint,
    DateTimeOffset KnownFirstSeenAt,
    string NewFingerprintSha256);

/// <summary>The user's answer to an <see cref="IHostKeyChangePrompt"/>.</summary>
public enum HostKeyChangeChoice
{
    /// <summary>Abort the connection and keep the recorded key.</summary>
    Disconnect,
    /// <summary>Connect this time only; the recorded key is left unchanged.</summary>
    TrustOnce,
    /// <summary>Connect and replace what's recorded for the host and port with the new key.</summary>
    TrustPermanently,
}
