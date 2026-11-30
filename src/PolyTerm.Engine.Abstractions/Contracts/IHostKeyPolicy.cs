namespace PolyTerm.Engine;

/// <summary>Decides whether to trust a host key presented during connection (e.g. trust-on-first-use).</summary>
public interface IHostKeyPolicy
{
    /// <summary>
    /// Called before authentication begins. Throw <see cref="HostKeyRejectedException"/>
    /// to abort the connection if the host key should not be trusted.
    /// </summary>
    Task<HostKeyDecision> EvaluateAsync(HostKeyInfo key, CancellationToken ct = default);

    /// <summary>
    /// The algorithm names of the keys already trusted for a host:port. A protocol that negotiates which
    /// of its keys the server presents should ask for these types first, so a server with several keeps
    /// presenting a trusted one. They're as recorded; see <see cref="HostKeyInfo.SshKeyType"/>.
    /// </summary>
    Task<IReadOnlyList<string>> GetTrustedAlgorithmsAsync(string host, int port, CancellationToken ct = default) =>
        Task.FromResult<IReadOnlyList<string>>([]);
}

/// <summary>A host key as presented by the server during connection, plus what the host-key store already knows about it.</summary>
public sealed class HostKeyInfo
{
    /// <summary>
    /// <see cref="Algorithm"/> for a TLS server certificate (RDP). The fingerprint is then of the whole
    /// certificate, so it changes when the certificate is replaced, even if the new one has the same key.
    /// </summary>
    public const string TlsCertificateAlgorithm = "x509-certificate";

    public required string Host { get; init; }
    public required int Port { get; init; }

    /// <summary>For SSH the key's type (<see cref="SshKeyType"/>), e.g. "ssh-ed25519".</summary>
    public required string Algorithm { get; init; }

    /// <summary>
    /// The type of key behind an SSH host key algorithm name. A name can also say how the key signs
    /// (<c>rsa-sha2-256</c> and <c>rsa-sha2-512</c> are both an <c>ssh-rsa</c> key) or that it came with a
    /// certificate, and neither makes it a different key.
    /// </summary>
    public static string SshKeyType(string algorithm)
    {
        const string certificateSuffix = "-cert-v01@openssh.com";
        if (algorithm.EndsWith(certificateSuffix, StringComparison.Ordinal))
            algorithm = algorithm[..^certificateSuffix.Length];

        return algorithm is "rsa-sha2-256" or "rsa-sha2-512" ? "ssh-rsa" : algorithm;
    }

    /// <summary>
    /// Base64-encoded SHA-256 fingerprint of the key. An SSH one has no padding, as <c>ssh</c> prints it;
    /// <see cref="HostKeyFingerprint.Format"/> shows either kind.
    /// </summary>
    public required string FingerprintSha256 { get; init; }
    public required byte[] KeyBytes { get; init; }

    /// <summary>True if no record for this host:port exists in the store yet.</summary>
    public bool IsFirstSeen { get; init; }

    /// <summary>True if a record exists but its fingerprint differs from this presentation — a possible MITM signal.</summary>
    public bool HasChanged { get; init; }
    public DateTimeOffset? FirstSeenAt { get; init; }

    /// <summary>
    /// True if the OS's own trust store vouches for this key for <see cref="Host"/>, as with a certificate
    /// from a public or company CA that names it. The protocol module checks that; a policy can then trust
    /// the key even where it differs from the recorded one.
    /// </summary>
    public bool IsSystemTrusted { get; init; }
}

/// <summary>Outcome of <see cref="IHostKeyPolicy.EvaluateAsync"/>.</summary>
public enum HostKeyDecision
{
    /// <summary>Proceed with authentication.</summary>
    Trust,
    /// <summary>Abort the connection.</summary>
    Reject,
    /// <summary>Ask the user before deciding (policy implementations that support interactive prompts).</summary>
    Prompt,
}

/// <summary>Thrown by an <see cref="IHostKeyPolicy"/> implementation to abort a connection whose host key is not trusted.</summary>
public sealed class HostKeyRejectedException : Exception
{
    public HostKeyRejectedException() : base("Host key rejected.") { }
    public HostKeyRejectedException(string host) : base($"Host key rejected for {host}") { }
    public HostKeyRejectedException(string message, Exception innerException) : base(message, innerException) { }
}
