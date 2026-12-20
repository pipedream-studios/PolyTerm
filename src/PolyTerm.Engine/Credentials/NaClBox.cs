using System.Buffers.Binary;
using System.Security.Cryptography;
using Org.BouncyCastle.Crypto.Engines;
using Org.BouncyCastle.Crypto.Macs;
using Org.BouncyCastle.Crypto.Parameters;
using Org.BouncyCastle.Math.EC.Rfc7748;

namespace PolyTerm.Engine.Credentials;

/// <summary>
/// NaCl's <c>crypto_box</c> (X25519, XSalsa20-Poly1305), which KeePassXC's browser protocol encrypts with. Built on
/// BouncyCastle, which has every part but HSalsa20, so no native library is needed.
/// </summary>
internal static class NaClBox
{
    public const int KeySize = 32;
    public const int NonceSize = 24;
    private const int TagSize = 16;

    public static byte[] NewSecretKey() => RandomNumberGenerator.GetBytes(KeySize);

    public static byte[] PublicKey(byte[] secretKey)
    {
        var publicKey = new byte[KeySize];
        X25519.GeneratePublicKey(secretKey, 0, publicKey, 0);
        return publicKey;
    }

    /// <summary>The key two sides share (<c>crypto_box_beforenm</c>).</summary>
    public static byte[] SharedKey(byte[] theirPublicKey, byte[] mySecretKey)
    {
        var shared = new byte[KeySize];
        if (!X25519.CalculateAgreement(mySecretKey, 0, theirPublicKey, 0, shared, 0))
            throw new CryptographicException("The other side's public key isn't usable.");
        var key = HSalsa20(shared, new byte[16]);
        CryptographicOperations.ZeroMemory(shared);
        return key;
    }

    /// <summary>Encrypts <paramref name="plain"/>: the 16-byte tag, then the ciphertext.</summary>
    public static byte[] Seal(byte[] key, byte[] nonce, byte[] plain)
    {
        var (cipher, mac) = Start(key, nonce);
        var box = new byte[TagSize + plain.Length];
        cipher.ProcessBytes(plain, 0, plain.Length, box, TagSize);
        mac.BlockUpdate(box, TagSize, plain.Length);
        mac.DoFinal(box, 0);
        return box;
    }

    /// <exception cref="CryptographicException">The box was made with another key or nonce, or has been changed.</exception>
    public static byte[] Open(byte[] key, byte[] nonce, byte[] box)
    {
        if (box.Length < TagSize) throw new CryptographicException("The encrypted message is too short.");
        var (cipher, mac) = Start(key, nonce);
        mac.BlockUpdate(box, TagSize, box.Length - TagSize);
        var tag = new byte[TagSize];
        mac.DoFinal(tag, 0);
        if (!CryptographicOperations.FixedTimeEquals(tag, box.AsSpan(0, TagSize)))
            throw new CryptographicException("The encrypted message failed its check.");

        var plain = new byte[box.Length - TagSize];
        cipher.ProcessBytes(box, TagSize, plain.Length, plain, 0);
        return plain;
    }

    // XSalsa20's first 32 bytes of key stream key Poly1305; the message uses the stream from there on.
    private static (XSalsa20Engine Cipher, Poly1305 Mac) Start(byte[] key, byte[] nonce)
    {
        var cipher = new XSalsa20Engine();
        cipher.Init(true, new ParametersWithIV(new KeyParameter(key), nonce));
        var macKey = new byte[KeySize];
        cipher.ProcessBytes(new byte[KeySize], 0, KeySize, macKey, 0);
        var mac = new Poly1305();
        mac.Init(new KeyParameter(macKey));
        return (cipher, mac);
    }

    private static byte[] HSalsa20(byte[] key, byte[] input)
    {
        Span<uint> x = stackalloc uint[16];
        ReadOnlySpan<byte> sigma = "expand 32-byte k"u8;
        for (var i = 0; i < 4; i++)
        {
            x[i * 5] = BinaryPrimitives.ReadUInt32LittleEndian(sigma[(i * 4)..]);
            x[1 + i] = BinaryPrimitives.ReadUInt32LittleEndian(key.AsSpan(i * 4));
            x[11 + i] = BinaryPrimitives.ReadUInt32LittleEndian(key.AsSpan(16 + i * 4));
            x[6 + i] = BinaryPrimitives.ReadUInt32LittleEndian(input.AsSpan(i * 4));
        }

        for (var round = 0; round < 10; round++)
        {
            Quarter(x, 0, 4, 8, 12);
            Quarter(x, 5, 9, 13, 1);
            Quarter(x, 10, 14, 2, 6);
            Quarter(x, 15, 3, 7, 11);
            Quarter(x, 0, 1, 2, 3);
            Quarter(x, 5, 6, 7, 4);
            Quarter(x, 10, 11, 8, 9);
            Quarter(x, 15, 12, 13, 14);
        }

        ReadOnlySpan<int> words = [0, 5, 10, 15, 6, 7, 8, 9];
        var output = new byte[KeySize];
        for (var i = 0; i < words.Length; i++)
            BinaryPrimitives.WriteUInt32LittleEndian(output.AsSpan(i * 4), x[words[i]]);
        return output;
    }

    private static void Quarter(Span<uint> x, int a, int b, int c, int d)
    {
        x[b] ^= uint.RotateLeft(x[a] + x[d], 7);
        x[c] ^= uint.RotateLeft(x[b] + x[a], 9);
        x[d] ^= uint.RotateLeft(x[c] + x[b], 13);
        x[a] ^= uint.RotateLeft(x[d] + x[c], 18);
    }
}
