using System.Text;
using Microsoft.Extensions.Logging;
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
    /// <param name="ct">Also stops a signature that's waiting for the user, so it has to last as long as the login does.</param>
    public async Task<Offer> FindAsync(ILogger logger, CancellationToken ct)
    {
        var offer = new Offer();
        // Rank 1 and 2 are the second and third way to use an RSA key. Each one a server refuses uses up one of its
        // login attempts (OpenSSH allows six), so every key gets its best chance before any gets another.
        var ranked = new List<(int Rank, HostAlgorithm Algorithm)>();
        var known = new HashSet<string>();

        foreach (var key in await ListAgentKeysAsync(logger, ct).ConfigureAwait(false))
        {
            if (!known.Add(Convert.ToBase64String(key.Blob))) continue;
            offer.KeyCount++;
            foreach (var (name, flags, rank) in AgentAlgorithms(key.Type))
                ranked.Add((rank, new OfferedKey(offer, name, key.Blob, data => SignWithAgent(key, name, flags, data, logger, ct))));
        }

        foreach (var file in DefaultKeyFiles.Select(name => Path.Combine(keyDirectory, name)).Where(File.Exists))
        {
            var (keyFile, isLocked) = LoadKeyFile(file, logger);
            if (isLocked && !(PublicKeyBeside(file) is { } publicKey && known.Contains(publicKey)))
                offer.LockedFiles.Add(file);
            if (keyFile is null) continue;
            var algorithms = keyFile.HostKeyAlgorithms.ToList();
            if (algorithms.Count == 0 || !known.Add(Convert.ToBase64String(algorithms[0].Data))) continue;
            offer.KeyCount++;
            foreach (var algorithm in algorithms)
                ranked.Add((Rank(algorithm.Name), new OfferedKey(offer, algorithm.Name, algorithm.Data, algorithm.Sign)));
        }

        offer.Sources = [.. ranked.OrderBy(r => r.Rank).Select(r => new KeySource(r.Algorithm))]; // a stable sort
        return offer;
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
        catch (SshPassPhraseNullOrEmptyException)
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
    /// The public key in the <c>.pub</c> file next to a key file, in base64, or null. It tells whether the agent
    /// already holds a key whose own file is locked.
    /// </summary>
    private static string? PublicKeyBeside(string path)
    {
        try { return File.ReadAllText(path + ".pub").Split(' ', StringSplitOptions.RemoveEmptyEntries).ElementAtOrDefault(1)?.Trim(); }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { return null; }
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

        /// <summary>Default key files left out because they need a passphrase, unless the agent has the same key.</summary>
        public List<string> LockedFiles { get; } = [];

        /// <summary>What to tell the user about <see cref="LockedFiles"/>, or null if there are none.</summary>
        public string? LockedMessage => LockedFiles.Count switch
        {
            0 => null,
            1 => $"{LockedFiles[0]} needs a passphrase, so it wasn't tried. Load it in your SSH agent, or set it on the connection.",
            _ => $"{string.Join(" and ", LockedFiles)} need a passphrase, so they weren't tried. Load them in your SSH agent, or set one on the connection.",
        };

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
