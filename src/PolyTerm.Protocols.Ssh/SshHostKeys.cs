using Renci.SshNet;
using Renci.SshNet.Common;
using Renci.SshNet.Security;
using PolyTerm.Engine;

namespace PolyTerm.Protocols.Ssh;

/// <summary>How SSH.NET's host keys are described to <see cref="IHostKeyPolicy"/>, and which are asked for first.</summary>
internal static class SshHostKeys
{
    /// <summary>
    /// What the policy decides on. The fingerprint is <see cref="HostKeyEventArgs.FingerPrintSHA256"/>:
    /// <see cref="HostKeyEventArgs.FingerPrint"/> is MD5 (issue #431). With a host certificate, SSH.NET's
    /// key is the certified one, so both are the same as without it.
    /// </summary>
    public static HostKeyInfo Describe(HostKeyEventArgs e, string host, int port) => new()
    {
        Host              = host,
        Port              = port,
        Algorithm         = HostKeyInfo.SshKeyType(e.HostKeyName),
        FingerprintSha256 = e.FingerPrintSHA256,
        KeyBytes          = e.HostKey,
    };

    /// <summary>
    /// Moves the algorithms for already trusted key types to the front, keeping their order otherwise, as
    /// OpenSSH does. The first one in this list that the server also has is the key it presents, so without
    /// this a server that gained a key of a type listed earlier would start presenting it, and look changed.
    /// The rest stay on offer: a server with none of the trusted types is then asked about, not unreachable.
    /// </summary>
    public static void PreferTrusted(IOrderedDictionary<string, Func<byte[], KeyHostAlgorithm>> offered,
        IEnumerable<string> trustedAlgorithms)
    {
        var types = trustedAlgorithms.Select(HostKeyInfo.SshKeyType).ToHashSet(StringComparer.Ordinal);
        var preferred = offered.Keys.Where(name => types.Contains(HostKeyInfo.SshKeyType(name))).ToList();
        for (var i = 0; i < preferred.Count; i++)
            offered.SetPosition(preferred[i], i);
    }
}
