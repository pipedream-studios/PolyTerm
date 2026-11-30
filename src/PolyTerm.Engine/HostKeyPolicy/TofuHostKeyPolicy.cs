using Microsoft.Extensions.Logging;

namespace PolyTerm.Engine.HostKeyPolicy;

/// <summary>
/// Trust On First Use: auto-trusts unknown hosts, blocks on changed keys.
/// Changed keys require explicit user action (not auto-accepted).
/// </summary>
internal sealed class TofuHostKeyPolicy : IHostKeyPolicy
{
    private readonly IHostKeyStore _store;
    private readonly ILogger<TofuHostKeyPolicy> _logger;

    private readonly IHostKeyChangePrompt? _prompt;

    /// <param name="prompt">Interactive front end's changed-key prompt; null for headless hosts, which reject changed keys.</param>
    public TofuHostKeyPolicy(IHostKeyStore store, ILogger<TofuHostKeyPolicy> logger, IHostKeyChangePrompt? prompt = null)
    {
        _store = store;
        _logger = logger;
        _prompt = prompt;
    }

    /// <summary>
    /// Trusts (and records) hosts seen for the first time, silently re-trusts a key that's on record, and
    /// returns <see cref="HostKeyDecision.Prompt"/> — never an automatic trust — when a host with keys on
    /// record presents none of them, whatever its type. SSH keys and RDP certificates are judged apart.
    /// The exception is a key the OS's trust store vouches for (<see cref="HostKeyInfo.IsSystemTrusted"/>),
    /// which is trusted and recorded whatever came before, as when a CA's certificate is renewed.
    /// </summary>
    public async Task<HostKeyDecision> EvaluateAsync(HostKeyInfo key, CancellationToken ct = default)
    {
        if (key.IsSystemTrusted)
        {
            // Recorded all the same: otherwise a later key that nothing vouches for would count as the
            // first one seen, and be trusted without a word.
            await _store.TrustAsync(key, ct).ConfigureAwait(false);
            return HostKeyDecision.Trust;
        }

        // Every record of this kind, not just the presented algorithm's (issue #432): a server chooses which
        // algorithm it offers, so a name that isn't on record says nothing about whether the host is new.
        var saved = (await _store.FindForHostAsync(key.Host, key.Port, ct).ConfigureAwait(false))
            .Where(r => IsCertificate(r.Algorithm) == IsCertificate(key.Algorithm))
            .ToList();

        if (saved.Count == 0)
        {
            // TOFU: first time, record and allow
            await _store.TrustAsync(key, ct).ConfigureAwait(false);
            _logger.LogInformation("TOFU: trusted new host key {Alg}/{Fp} for {Host}:{Port}",
                key.Algorithm, Format(key.Algorithm, key.FingerprintSha256), key.Host, key.Port);
            return HostKeyDecision.Trust;
        }

        var matches = saved.Where(r => IsRecordOf(r, key)).ToList();
        if (matches.Count > 0)
        {
            // Under the record's own algorithm name, which may be an older one for the same key (rsa-sha2-512).
            // That updates last_seen, and replaces an MD5 fingerprint with the SHA-256 (issue #431).
            foreach (var match in matches)
            {
                if (match.Fingerprint != key.FingerprintSha256)
                    _logger.LogInformation("Upgrading the MD5 fingerprint saved for {Host}:{Port} ({Alg}) to SHA-256",
                        key.Host, key.Port, match.Algorithm);
                await _store.TrustAsync(UnderAlgorithm(key, match.Algorithm), ct).ConfigureAwait(false);
            }
            return HostKeyDecision.Trust;
        }

        // Key has changed — never auto-accept. The front end owns the user-visible dialog; with none
        // registered (the CLI) we return Prompt, which a session treats as a rejection.
        // Of several recorded keys, the one to compare with is the presented type's, else the last one seen.
        var known = saved
            .OrderByDescending(r => HostKeyInfo.SshKeyType(r.Algorithm) == key.Algorithm)
            .ThenByDescending(r => r.LastSeenAt)
            .First();
        _logger.LogWarning(
            "Host key CHANGED for {Host}:{Port}! Old={OldAlg}/{Old}, New={NewAlg}/{New}",
            key.Host, key.Port, known.Algorithm, Format(known.Algorithm, known.Fingerprint),
            key.Algorithm, Format(key.Algorithm, key.FingerprintSha256));

        if (_prompt is null)
            return HostKeyDecision.Prompt;

        var choice = await _prompt.AskAsync(
            new HostKeyChangeInfo(key.Host, key.Port, key.Algorithm, known.Algorithm, known.Fingerprint,
                known.FirstSeenAt, key.FingerprintSha256),
            ct).ConfigureAwait(false);

        switch (choice)
        {
            case HostKeyChangeChoice.TrustPermanently:
                // The replaced keys must stop being accepted, those of other types included.
                await _store.ReplaceAsync(key, ct).ConfigureAwait(false);
                _logger.LogWarning("User permanently trusted changed host key for {Host}:{Port}", key.Host, key.Port);
                return HostKeyDecision.Trust;
            case HostKeyChangeChoice.TrustOnce:
                _logger.LogWarning("User trusted changed host key once for {Host}:{Port}", key.Host, key.Port);
                return HostKeyDecision.Trust;
            default:
                return HostKeyDecision.Reject;
        }
    }

    public async Task<IReadOnlyList<string>> GetTrustedAlgorithmsAsync(string host, int port, CancellationToken ct = default) =>
        [.. (await _store.FindForHostAsync(host, port, ct).ConfigureAwait(false)).Select(r => r.Algorithm)];

    /// <summary>
    /// Whether <paramref name="record"/> is of the presented key. A fingerprint covers the key's type, so the
    /// record's algorithm name doesn't come into it.
    /// </summary>
    private static bool IsRecordOf(HostKeyRecord record, HostKeyInfo key) =>
        record.Fingerprint == key.FingerprintSha256
        || (!IsCertificate(key.Algorithm)
            && HostKeyFingerprint.IsLegacyMd5(record.Fingerprint)
            && record.Fingerprint == HostKeyFingerprint.LegacyMd5(key.KeyBytes));

    private static bool IsCertificate(string algorithm) => algorithm == HostKeyInfo.TlsCertificateAlgorithm;

    private static string Format(string algorithm, string fingerprint) => HostKeyFingerprint.Format(algorithm, fingerprint);

    private static HostKeyInfo UnderAlgorithm(HostKeyInfo key, string algorithm) => new()
    {
        Host = key.Host, Port = key.Port, Algorithm = algorithm,
        FingerprintSha256 = key.FingerprintSha256, KeyBytes = key.KeyBytes,
    };
}
