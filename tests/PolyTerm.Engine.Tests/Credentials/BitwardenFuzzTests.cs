using System.Security.Cryptography;
using System.Text;
using AwesomeAssertions;
using PolyTerm.Engine.Credentials;
using PolyTerm.Tests.Fuzzing;
using Xunit;

namespace PolyTerm.Engine.Tests.Credentials;

/// <summary>
/// Damaged encrypted values from a Bitwarden server (issue #770). Reading one ends in a <see cref="FormatException"/> or
/// <see cref="NotSupportedException"/>, and a changed one that can still be read is refused by its MAC.
/// </summary>
public sealed class BitwardenFuzzTests(ITestOutputHelper output)
{
    [Fact]
    public void Encrypted_values()
    {
        var key = Enumerable.Range(0, 64).Select(i => (byte)i).ToArray();
        var iv = new byte[16];
        using var aes = Aes.Create();
        aes.Key = key[..32];
        var data = aes.EncryptCbc("a password"u8, iv);
        var mac = HMACSHA256.HashData(key[32..], (byte[])[.. iv, .. data]);
        var good = $"2.{Convert.ToBase64String(iv)}|{Convert.ToBase64String(data)}|{Convert.ToBase64String(mac)}";
        BitwardenCrypto.DecryptSymmetricString(BitwardenEncString.Parse(good), key).Should().Be("a password");

        Fuzzer.Run("Bitwarden values", [Encoding.UTF8.GetBytes(good), Encoding.UTF8.GetBytes("4." + Convert.ToBase64String(mac))], 8000, bytes =>
        {
            BitwardenEncString value;
            try
            {
                value = BitwardenEncString.Parse(Encoding.UTF8.GetString(bytes));
            }
            catch (Exception ex) when (ex is FormatException or NotSupportedException)
            {
                return false;
            }

            if (value.Type != 2) return true;
            try
            {
                Encoding.UTF8.GetString(BitwardenCrypto.DecryptSymmetric(value, key)).Should().Be("a password", "only what the key's owner wrote passes the MAC");
            }
            catch (CryptographicException)
            {
                // Refused, as it should be.
            }
            return true;
        }, output, ["|", ".", "0.", "2.", "3.", "7.", "-1.", "=", "==", "AAAA", " "]);
    }
}
