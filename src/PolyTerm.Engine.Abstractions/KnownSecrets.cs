using System.Runtime.InteropServices;
using System.Security.Cryptography;
using System.Text;

namespace PolyTerm.Engine;

/// <summary>
/// Secrets PolyTerm has come across, to recognise them in text about to be logged (issue #831). It keeps only their
/// length and a hash under a key made for this object, so that it holds no password in memory. Thread-safe.
/// </summary>
public sealed class KnownSecrets
{
    /// <summary>Shorter ones aren't kept: they would match ordinary text, such as "root".</summary>
    public const int MinLength = 6;

    private readonly byte[] _key = RandomNumberGenerator.GetBytes(32);
    private readonly Dictionary<int, HashSet<UInt128>> _byLength = [];
    private readonly object _lock = new();

    public void Add(ReadOnlySpan<char> secret)
    {
        if (secret.Length < MinLength || secret.IsWhiteSpace()) return;
        var hash = Hash(secret);
        lock (_lock)
        {
            if (!_byLength.TryGetValue(secret.Length, out var hashes))
                _byLength[secret.Length] = hashes = [];
            hashes.Add(hash);
        }
    }

    /// <summary>Adds a secret held as UTF-8, as <see cref="CredentialMaterial.Secret"/> is.</summary>
    public void AddUtf8(ReadOnlySpan<byte> secret)
    {
        var chars = new char[Encoding.UTF8.GetCharCount(secret)];
        Encoding.UTF8.GetChars(secret, chars);
        Add(chars);
        Array.Clear(chars);
    }

    /// <summary>Where known secrets are in <paramref name="text"/>. They can overlap.</summary>
    public IReadOnlyList<(int Start, int Length)> Find(string text)
    {
        KeyValuePair<int, UInt128[]>[] known;
        lock (_lock) { known = [.. _byLength.Select(l => KeyValuePair.Create(l.Key, l.Value.ToArray()))]; }

        var found = new List<(int, int)>();
        foreach (var (length, hashes) in known)
            for (var i = 0; i + length <= text.Length; i++)
                if (Array.IndexOf(hashes, Hash(text.AsSpan(i, length))) >= 0)
                    found.Add((i, length));
        return found;
    }

    private UInt128 Hash(ReadOnlySpan<char> text)
    {
        Span<byte> hash = stackalloc byte[HMACSHA256.HashSizeInBytes];
        HMACSHA256.HashData(_key, MemoryMarshal.AsBytes(text), hash);
        return MemoryMarshal.Read<UInt128>(hash);
    }
}
