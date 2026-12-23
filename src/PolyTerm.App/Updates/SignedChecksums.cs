using System.IO;
using System.Text;
using System.Text.RegularExpressions;
using Org.BouncyCastle.Crypto.Parameters;
using Org.BouncyCastle.Math.EC.Rfc8032;
using Org.BouncyCastle.OpenSsl;

namespace PolyTerm.App.Updates;

/// <summary>
/// A release's <c>SHA256SUMS</c>, once its signature has been checked (issue #690). See docs/releasing.md for how it's
/// signed. There's no way to get one that isn't signed with a trusted key.
/// </summary>
internal sealed partial class SignedChecksums
{
    public const string FileName = "SHA256SUMS";
    public const string SignatureFileName = "SHA256SUMS.sig";

    // As sha256sum writes it: two spaces, or a space and a star, then the name.
    [GeneratedRegex(@"\A([0-9a-f]{64}) [ *]([0-9A-Za-z._-]+)\z")]
    private static partial Regex Line { get; }

    private readonly Dictionary<string, string> _hashes;

    private SignedChecksums(Dictionary<string, string> hashes) => _hashes = hashes;

    /// <summary>The public keys built into PolyTerm, from <c>packaging/release-keys</c>: the main one and the spare.</summary>
    public static IReadOnlyList<Ed25519PublicKeyParameters> TrustedKeys { get; } =
        [ReadKey("release-key-main.pem"), ReadKey("release-key-spare.pem")];

    /// <summary>The SHA-256 of the file with this name, in lower-case hex, or null if it isn't listed.</summary>
    public string? HashOf(string name) => _hashes.GetValueOrDefault(name);

    /// <summary>Checks the signature, then reads the list.</summary>
    /// <param name="keys">A signature by any one of them is enough.</param>
    /// <exception cref="InvalidDataException">None of the keys signed it, or it can't be read.</exception>
    public static SignedChecksums Verify(byte[] list, byte[] signature, IReadOnlyList<Ed25519PublicKeyParameters> keys)
    {
        if (signature.Length != Ed25519PrivateKeyParameters.SignatureSize
            || !keys.Any(key => key.Verify(Ed25519.Algorithm.Ed25519, null, list, 0, list.Length, signature, 0)))
            throw new InvalidDataException("The release's list of checksums isn't signed with a key PolyTerm trusts.");

        var hashes = new Dictionary<string, string>(StringComparer.Ordinal);
        foreach (var line in Encoding.UTF8.GetString(list).TrimEnd('\n').Split('\n'))
        {
            if (Line.Match(line) is not { Success: true } match || !hashes.TryAdd(match.Groups[2].Value, match.Groups[1].Value))
                throw new InvalidDataException("The release's list of checksums can't be read.");
        }
        return new SignedChecksums(hashes);
    }

    private static Ed25519PublicKeyParameters ReadKey(string resource)
    {
        using var stream = typeof(SignedChecksums).Assembly.GetManifestResourceStream(resource)
            ?? throw new InvalidOperationException($"{resource} isn't built in.");
        using var reader = new PemReader(new StreamReader(stream));
        return (Ed25519PublicKeyParameters)reader.ReadObject();
    }
}
