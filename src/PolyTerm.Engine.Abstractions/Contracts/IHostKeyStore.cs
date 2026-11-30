namespace PolyTerm.Engine;

/// <summary>Persists known host keys for trust-on-first-use (TOFU) verification across sessions.</summary>
public interface IHostKeyStore
{
    /// <summary>
    /// Every record for a host:port, whatever its algorithm: SSH keys, and an RDP certificate if that
    /// port has served one.
    /// </summary>
    Task<IReadOnlyList<HostKeyRecord>> FindForHostAsync(string host, int port, CancellationToken ct = default);

    /// <summary>
    /// Records a host key as trusted. A record for the same host, port and algorithm takes its
    /// fingerprint and a new <see cref="HostKeyRecord.LastSeenAt"/>, and keeps <see cref="HostKeyRecord.FirstSeenAt"/>.
    /// </summary>
    Task TrustAsync(HostKeyInfo key, CancellationToken ct = default);

    /// <summary>
    /// Makes <paramref name="key"/> the only one trusted for its host:port among records of its kind: an
    /// SSH key replaces every SSH key, and leaves an RDP certificate alone, and the other way round.
    /// </summary>
    Task ReplaceAsync(HostKeyInfo key, CancellationToken ct = default);

    /// <summary>Lists every trusted host key record, for the host-key management UI.</summary>
    Task<IReadOnlyList<HostKeyRecord>> GetAllAsync(CancellationToken ct = default);

    /// <summary>Forgets a trusted key, e.g. after the user confirms a legitimate key rotation.</summary>
    Task RemoveAsync(string host, int port, CancellationToken ct = default);
}

/// <summary>A single trusted host key record, as persisted by <see cref="IHostKeyStore"/>.</summary>
public sealed class HostKeyRecord
{
    public required string Host { get; init; }
    public required int Port { get; init; }
    public required string Algorithm { get; init; }

    /// <summary>SHA-256, or MD5 in an SSH record from an earlier version (<see cref="HostKeyFingerprint.IsLegacyMd5"/>).</summary>
    public required string Fingerprint { get; init; }

    public required DateTimeOffset FirstSeenAt { get; init; }
    public DateTimeOffset LastSeenAt { get; set; }
}
