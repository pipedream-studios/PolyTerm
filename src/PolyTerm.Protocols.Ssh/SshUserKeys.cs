using System.Formats.Asn1;
using System.Text;
using Microsoft.Extensions.Logging;
using PolyTerm.Engine;
using Renci.SshNet;
using Renci.SshNet.Common;
using Renci.SshNet.Security;

namespace PolyTerm.Protocols.Ssh;

/// <summary>
/// The user's own SSH keys, for a connection that has no key or password set (issue #194): those in the SSH agent,
/// then the default key files, as <c>ssh</c> does.
/// </summary>
internal sealed class SshUserKeys(SshAgentClient? agent, string keyDirectory)
{
    private static readonly string[] DefaultKeyFiles = ["id_ed25519", "id_ecdsa", "id_rsa"];

    // RFC 8332: which hash an RSA key signs with. The agent protocol asks for it with a flag.
    private const string RsaCertificate = "ssh-rsa-cert-v01@openssh.com";
    private const uint RsaSha256Flag = 2;
    private const uint RsaSha512Flag = 4;

    public static SshUserKeys ForCurrentUser() => new(SshAgentClient.ForCurrentUser(), Path.Combine(HomeDirectory, ".ssh"));

    private static string HomeDirectory => Environment.GetFolderPath(Environment.SpecialFolder.UserProfile);

    /// <summary>Expands a leading <c>~</c>, which only a shell would do otherwise.</summary>
    public static string ExpandHome(string path)
    {
        if (path == "~") return HomeDirectory;
        return path.StartsWith("~/", StringComparison.Ordinal) || (OperatingSystem.IsWindows() && path.StartsWith(@"~\", StringComparison.Ordinal))
            ? Path.Combine(HomeDirectory, path[2..])
            : path;
    }

    /// <summary>
    /// Finds the keys to offer. Never fails for want of an agent or a usable file: those are logged and left out.
    /// </summary>
    /// <param name="passphrases">What the user typed for key files. One that's unlocked is offered before all others.</param>
    /// <exception cref="KeyPassphraseNeededException">A typed passphrase didn't unlock its key file.</exception>
    /// <param name="ct">Also stops a signature that's waiting for the user, so it has to last as long as the login does.</param>
    public async Task<Offer> FindAsync(ILogger logger, CancellationToken ct, TypedKeyPassphrases? passphrases = null)
    {
        var offer = new Offer();
        // Rank 1 and 2 are the second and third way to use an RSA key. Each one a server refuses uses up one of its
        // login attempts (OpenSSH allows six), so every key gets its best chance before any gets another.
        var ranked = new List<(int Rank, HostAlgorithm Algorithm)>();
        var known = new HashSet<string>();

        var files = DefaultKeyFiles.Select(name => Path.Combine(keyDirectory, name)).Where(File.Exists).ToList();

        // The user has just unlocked these, so they go first: the agent's keys have already been refused, and trying
        // them again could have the server hang up before it gets to this one.
        foreach (var file in files)
            if (passphrases is not null && passphrases.TryGet(file, out var passphrase) && passphrase is not null)
                AddKeyFile(Unlock(file, passphrase, logger), rankOffset: -10);

        foreach (var key in await ListAgentKeysAsync(logger, ct).ConfigureAwait(false))
        {
            if (!known.Add(Convert.ToBase64String(key.Blob))) continue;
            offer.KeyCount++;
            foreach (var (name, flags, rank) in AgentAlgorithms(key.Type))
                ranked.Add((rank, new OfferedKey(offer, name, key.Blob, data => SignWithAgent(key, name, flags, data, logger, ct))));
        }

        foreach (var file in files)
        {
            string? typed = null;
            var answered = passphrases is not null && passphrases.TryGet(file, out typed);
            if (typed is not null) continue; // unlocked and added above
            var (keyFile, isLocked) = LoadKeyFile(file, logger);
            if (isLocked && !(PublicKeyOf(file) is { } publicKey && known.Contains(Convert.ToBase64String(publicKey))))
                (answered ? offer.SkippedFiles : offer.LockedFiles).Add(file);
            if (keyFile is not null) AddKeyFile(keyFile, rankOffset: 0);
        }

        offer.Sources = [.. ranked.OrderBy(r => r.Rank).Select(r => new KeySource(r.Algorithm))]; // a stable sort
        return offer;

        void AddKeyFile(PrivateKeyFile keyFile, int rankOffset)
        {
            var algorithms = keyFile.HostKeyAlgorithms.ToList();
            if (algorithms.Count == 0 || !known.Add(Convert.ToBase64String(algorithms[0].Data))) return;
            offer.KeyCount++;
            foreach (var algorithm in algorithms)
                ranked.Add((Rank(algorithm.Name) + rankOffset, new OfferedKey(offer, algorithm.Name, algorithm.Data, algorithm.Sign)));
        }
    }

    /// <summary>
    /// The agent's copy of the key in <paramref name="keyPath"/>, as <c>ssh</c> looks for when the file is locked, or
    /// null if there's no agent or it doesn't have it (issue #858).
    /// </summary>
    public async Task<IReadOnlyList<IPrivateKeySource>?> FindInAgentAsync(string keyPath, ILogger logger, CancellationToken ct)
    {
        if (agent is null || PublicKeyOf(keyPath) is not { } publicKey) return null;
        var key = (await ListAgentKeysAsync(logger, ct).ConfigureAwait(false)).FirstOrDefault(k => k.Blob.AsSpan().SequenceEqual(publicKey));
        if (key is null) return null;
        var offer = new Offer();
        return [.. AgentAlgorithms(key.Type).Select(a => new KeySource(
            new OfferedKey(offer, a.Name, key.Blob, data => SignWithAgent(key, a.Name, a.Flags, data, logger, ct))))];
    }

    /// <summary>Opens a locked key file with a passphrase the user typed.</summary>
    /// <exception cref="KeyPassphraseNeededException">The passphrase didn't unlock it.</exception>
    public static PrivateKeyFile Unlock(string path, string passphrase, ILogger logger)
    {
        try
        {
            return new PrivateKeyFile(path, passphrase);
        }
        catch (Exception ex)
        {
            logger.LogInformation("The typed passphrase didn't unlock '{KeyPath}': {Error}", path, ex.Message);
            // SSH.NET can't read every PKCS#8 key, and then the right passphrase fails too, but not in the same way.
            throw new KeyPassphraseNeededException(path, ex is AsnContentException or NotSupportedException
                ? $"PolyTerm couldn't read {path} with that passphrase. It may be a kind of key file PolyTerm doesn't support."
                : $"That passphrase didn't unlock {path}.", ex);
        }
    }

    /// <summary>
    /// Whether <paramref name="ex"/>, from opening <paramref name="path"/> without a passphrase, means it needs one.
    /// SSH.NET doesn't say so for an encrypted PKCS#8 file: it fails to decrypt it.
    /// </summary>
    public static bool NeedsPassphrase(string path, Exception ex)
    {
        if (ex is SshPassPhraseNullOrEmptyException) return true;
        try { return File.ReadLines(path).Take(1).Any(line => line.Contains("BEGIN ENCRYPTED PRIVATE KEY", StringComparison.Ordinal)); }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException) { return false; }
    }

    private async Task<IReadOnlyList<SshAgentKey>> ListAgentKeysAsync(ILogger logger, CancellationToken ct)
    {
        if (agent is null) return [];
        try
        {
            return await agent.ListKeysAsync(ct).ConfigureAwait(false);
        }
        catch (Exception ex) when (!ct.IsCancellationRequested)
        {
            // Quite normal: on Windows the agent is off by default.
            logger.LogInformation("No keys from an SSH agent: {Error}", ex.Message);
            return [];
        }
    }

    private static (PrivateKeyFile? Key, bool IsLocked) LoadKeyFile(string path, ILogger logger)
    {
        try
        {
            return (new PrivateKeyFile(path), false);
        }
        catch (Exception ex) when (NeedsPassphrase(path, ex))
        {
            logger.LogInformation("Not trying '{KeyPath}': it needs a passphrase.", path);
            return (null, true);
        }
        catch (Exception ex)
        {
            logger.LogWarning("Not trying '{KeyPath}': {Error}", path, ex.Message);
            return (null, false);
        }
    }

    /// <summary>
    /// The public key of a key file that's locked, or null if it can't be told. It shows whether the agent already
    /// holds the key. OpenSSH's own format has it in the clear; for others it takes the <c>.pub</c> file next to it.
    /// </summary>
    internal static byte[]? PublicKeyOf(string path)
    {
        try
        {
            var lines = File.ReadAllLines(path);
            if (lines.Length > 0 && lines[0].Contains("BEGIN OPENSSH PRIVATE KEY", StringComparison.Ordinal))
            {
                var data = Convert.FromBase64String(string.Concat(lines.Where(l => !l.StartsWith("-----", StringComparison.Ordinal))));
                var reader = new SshAgentClient.WireReader(data["openssh-key-v1\0".Length..]);
                reader.ReadString(); // cipher
                reader.ReadString(); // key derivation
                reader.ReadString(); // its options
                return reader.ReadUInt32() == 0 ? null : reader.ReadString();
            }
            return File.ReadAllText(path + ".pub").Split((char[]?)null, StringSplitOptions.RemoveEmptyEntries) is [_, var key, ..]
                ? Convert.FromBase64String(key)
                : null;
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or FormatException or ArgumentException)
        {
            return null;
        }
    }

    private static int Rank(string algorithm) => algorithm switch
    {
        "rsa-sha2-256" or "rsa-sha2-256-cert-v01@openssh.com" => 1,
        "ssh-rsa" or RsaCertificate => 2, // SHA-1: only old servers still take it
        _ => 0,
    };

    private static IEnumerable<(string Name, uint Flags, int Rank)> AgentAlgorithms(string keyType)
    {
        (string Name, uint Flags)[] algorithms = keyType switch
        {
            "ssh-rsa" => [("rsa-sha2-512", RsaSha512Flag), ("rsa-sha2-256", RsaSha256Flag), (keyType, 0)],
            RsaCertificate =>
            [
                ("rsa-sha2-512-cert-v01@openssh.com", RsaSha512Flag),
                ("rsa-sha2-256-cert-v01@openssh.com", RsaSha256Flag),
                (keyType, 0),
            ],
            _ => [(keyType, 0)],
        };
        return algorithms.Select(a => (a.Name, a.Flags, Rank(a.Name)));
    }

    /// <summary>
    /// SSH.NET asks for a signature synchronously, while signing in, off the UI thread. If the agent refuses (the user
    /// said no, or a hardware key isn't plugged in), an empty signature has the server turn this key down, so the
    /// next one still gets its turn. An exception would end the whole login.
    /// </summary>
    private byte[] SignWithAgent(SshAgentKey key, string algorithm, uint flags, byte[] data, ILogger logger, CancellationToken ct)
    {
        try
        {
            return agent!.SignAsync(key.Blob, data, flags, ct).GetAwaiter().GetResult();
        }
        catch (Exception ex) when (!ct.IsCancellationRequested)
        {
            logger.LogWarning("The SSH agent didn't sign with a {KeyType} key: {Error}", key.Type, ex.Message);
            var empty = new MemoryStream();
            SshAgentClient.WriteString(empty, Encoding.ASCII.GetBytes(algorithm));
            SshAgentClient.WriteString(empty, []);
            return empty.ToArray();
        }
    }

    /// <summary>The keys found for one login, and whether the server got as far as being offered any.</summary>
    internal sealed class Offer
    {
        public IReadOnlyList<IPrivateKeySource> Sources { get; set; } = [];
        public int KeyCount { get; set; }

        /// <summary>
        /// Default key files left out because they need a passphrase the user hasn't been asked for, unless the agent
        /// has the same key.
        /// </summary>
        public List<string> LockedFiles { get; } = [];

        /// <summary>Locked default key files the user chose to go on without.</summary>
        public List<string> SkippedFiles { get; } = [];

        private volatile bool _started;
        public bool Started { get => _started; set => _started = value; }
    }

    private sealed class KeySource(HostAlgorithm algorithm) : IPrivateKeySource
    {
        public IReadOnlyCollection<HostAlgorithm> HostKeyAlgorithms { get; } = [algorithm];
    }

    private sealed class OfferedKey(Offer offer, string name, byte[] blob, Func<byte[], byte[]> sign) : HostAlgorithm(name)
    {
        /// <summary>SSH.NET reads this when it offers the key.</summary>
        public override byte[] Data
        {
            get
            {
                offer.Started = true;
                return blob;
            }
        }

        public override byte[] Sign(byte[] data) => sign(data);

        public override bool VerifySignature(byte[] data, byte[] signature) =>
            throw new NotSupportedException("These keys sign in to servers. They never check a server's signature.");
    }
}
