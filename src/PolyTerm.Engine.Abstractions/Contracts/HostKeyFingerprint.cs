using System.Security.Cryptography;

namespace PolyTerm.Engine;

/// <summary>
/// The fingerprints the host-key store holds, as base64. All are SHA-256 except SSH records saved by
/// versions up to 1.0.4, which saved MD5 (issue #431). Those are upgraded as their hosts are connected to.
/// </summary>
public static class HostKeyFingerprint
{
    /// <summary>16 bytes in base64. A SHA-256 one is 43 characters, or 44 with its padding.</summary>
    private const int Md5Length = 24;

    /// <summary>Whether a saved SSH <paramref name="fingerprint"/> is an MD5 one from an earlier version.</summary>
    public static bool IsLegacyMd5(string fingerprint) => fingerprint.Length == Md5Length;

    /// <summary>The fingerprint an earlier version would have saved for <paramref name="keyBytes"/>, to recognise its records by.</summary>
#pragma warning disable CA5351 // Only to match a record already saved as MD5; nothing new is saved this way.
    public static string LegacyMd5(byte[] keyBytes) => Convert.ToBase64String(MD5.HashData(keyBytes));
#pragma warning restore CA5351

    /// <summary>
    /// A saved fingerprint as it's shown to people, in the form that compares with the server's: for an SSH
    /// key what <c>ssh-keygen -lf</c> prints (<c>-E md5</c> for a legacy one), for a certificate the hex that
    /// <c>openssl x509 -fingerprint -sha256</c> prints.
    /// </summary>
    public static string Format(string algorithm, string fingerprint)
    {
        if (algorithm == HostKeyInfo.TlsCertificateAlgorithm)
            return $"SHA256:{ColonHex(fingerprint)}";

        return IsLegacyMd5(fingerprint)
            ? $"MD5:{ColonHex(fingerprint).ToLowerInvariant()}"
            : $"SHA256:{fingerprint}";
    }

    private static string ColonHex(string base64) =>
        BitConverter.ToString(Convert.FromBase64String(base64)).Replace('-', ':');
}
