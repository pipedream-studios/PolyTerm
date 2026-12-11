using System.Buffers.Binary;
using System.IO.Compression;
using System.Text;
using PolyTerm.App.Icons;

namespace PolyTerm.ThemeCheck;

/// <summary>
/// Whether a PNG file really is a picture (issue #575). The app only reads a PNG's header when it loads a theme, and a
/// file that passes that but doesn't decode shows the icon's fallback, with a line in the log. The checker has no
/// graphics to decode with, so this reads the file's structure instead: every chunk and its checksum, the order the
/// chunks come in, and that the pixel data unpacks to as many bytes as the picture needs. It unpacks no more than
/// that, so a small file can't be made to fill memory.
/// </summary>
internal static class PngCheck
{
    private static readonly uint[] s_crcTable = BuildCrcTable();

    /// <summary>Chunks that change how a picture is drawn, and that PolyTerm's decoder (Skia) understands.</summary>
    private static readonly HashSet<string> s_knownCritical = ["IHDR", "PLTE", "IDAT", "IEND"];

    /// <summary>Why <paramref name="bytes"/> isn't a PNG file that decodes, or null if it is one.</summary>
    public static string? WhyNot(byte[] bytes)
    {
        if (bytes.Length < 8 || !bytes.AsSpan(0, 8).SequenceEqual((ReadOnlySpan<byte>)[0x89, (byte)'P', (byte)'N', (byte)'G', 0x0D, 0x0A, 0x1A, 0x0A]))
            return "isn't a PNG file";

        // After the signature come chunks: length (4), type (4), data, and a CRC (4) of the type and data.
        var position = 8;
        var pixels = new MemoryStream();
        Header? header = null;
        string previous = "";
        var sawPalette = false;
        var sawPixels = false;
        var sawEnd = false;
        while (position < bytes.Length)
        {
            if (sawEnd) return "has something after its end";
            if (bytes.Length - position < 12) return "is cut short";
            var length = BinaryPrimitives.ReadUInt32BigEndian(bytes.AsSpan(position));
            if (length > bytes.Length - position - 12) return "is cut short";
            var size = (int)length;
            var typeBytes = bytes.AsSpan(position + 4, 4);
            if (!typeBytes.ToArray().All(b => b is >= (byte)'A' and <= (byte)'Z' or >= (byte)'a' and <= (byte)'z'))
                return "has a part with a name that isn't valid";
            var type = Encoding.ASCII.GetString(typeBytes);
            if (Crc(bytes.AsSpan(position + 4, 4 + size)) != BinaryPrimitives.ReadUInt32BigEndian(bytes.AsSpan(position + 8 + size)))
                return $"has a damaged {type} part";
            var chunk = bytes.AsSpan(position + 8, size);
            position += 12 + size;

            if (header is null)
            {
                if (type != "IHDR" || size != 13) return "doesn't start with its header";
                header = ReadHeader(chunk);
                if (header is null) return "has a header that isn't valid";
                if (header.Width > IconImageReader.MaxSide || header.Height > IconImageReader.MaxSide)
                    return $"is {header.Width} by {header.Height} pixels, and the most is {IconImageReader.MaxSide} by {IconImageReader.MaxSide}";
            }
            else
            {
                switch (type)
                {
                    case "IHDR":
                        return "has two headers";
                    case "PLTE":
                        if (sawPixels || sawPalette || size == 0 || size % 3 != 0 || size > 3 * 256) return "has a palette that isn't valid";
                        sawPalette = true;
                        break;
                    case "IDAT":
                        if (header.ColourType == 3 && !sawPalette) return "has no palette for its colours";
                        // One picture's pixels are in one run of these chunks.
                        if (sawPixels && previous != "IDAT") return "has its pixel data in pieces";
                        sawPixels = true;
                        pixels.Write(chunk);
                        break;
                    case "IEND":
                        if (size != 0) return "has an end that isn't valid";
                        sawEnd = true;
                        break;
                    default:
                        // A capital first letter means a decoder has to understand the part to draw the picture.
                        if (char.IsAsciiLetterUpper(type[0]) && !s_knownCritical.Contains(type))
                            return $"has a {type} part, which a decoder has to understand and PolyTerm's doesn't";
                        break;
                }
            }
            previous = type;
        }

        if (header is null) return "has nothing in it";
        if (!sawPixels) return "has no pixels";
        if (!sawEnd) return "is cut short";

        // The pixel data is zlib, which tells if it is damaged. It has to unpack to every row, and no more than that is
        // read, so a small file that unpacks into gigabytes costs nothing.
        var expected = header.UnpackedBytes;
        pixels.Position = 0;
        try
        {
            using var inflate = new ZLibStream(pixels, CompressionMode.Decompress);
            var buffer = new byte[8192];
            long total = 0;
            while (total < expected)
            {
                var read = inflate.Read(buffer, 0, (int)Math.Min(buffer.Length, expected - total));
                if (read == 0) break;
                total += read;
            }
            if (total < expected) return "has fewer pixels than its header says";
        }
        catch (InvalidDataException)
        {
            return "has pixel data that is damaged";
        }
        return null;
    }

    private sealed record Header(int Width, int Height, int ColourType, int BitDepth, bool Interlaced)
    {
        /// <summary>The bytes the pixel data unpacks to: each row has a filter byte, and an interlaced picture is seven smaller ones.</summary>
        public long UnpackedBytes
        {
            get
            {
                var bitsPerPixel = ColourType switch { 0 => 1, 2 => 3, 3 => 1, 4 => 2, _ => 4 } * BitDepth;
                if (!Interlaced) return Rows(Width, Height);

                // Adam7: each of seven passes takes every nth pixel of every nth row, from an offset.
                int[] startX = [0, 4, 0, 2, 0, 1, 0], startY = [0, 0, 4, 0, 2, 0, 1];
                int[] stepX = [8, 8, 4, 4, 2, 2, 1], stepY = [8, 8, 8, 4, 4, 2, 2];
                long total = 0;
                for (var pass = 0; pass < 7; pass++)
                {
                    var width = (Width - startX[pass] + stepX[pass] - 1) / stepX[pass];
                    var height = (Height - startY[pass] + stepY[pass] - 1) / stepY[pass];
                    if (width > 0 && height > 0) total += Rows(width, height);
                }
                return total;

                long Rows(int width, int height) => (long)height * (1 + (((long)width * bitsPerPixel) + 7) / 8);
            }
        }
    }

    /// <summary>The header's 13 bytes, or null if a value isn't one the PNG standard allows.</summary>
    private static Header? ReadHeader(ReadOnlySpan<byte> chunk)
    {
        var width = BinaryPrimitives.ReadUInt32BigEndian(chunk);
        var height = BinaryPrimitives.ReadUInt32BigEndian(chunk[4..]);
        int depth = chunk[8], colour = chunk[9];
        var allowed = colour switch
        {
            0 => depth is 1 or 2 or 4 or 8 or 16,
            2 or 4 or 6 => depth is 8 or 16,
            3 => depth is 1 or 2 or 4 or 8,
            _ => false,
        };
        // Method 0 is the only compression and filter there is, and 0 and 1 the interlace methods.
        if (width is 0 or > int.MaxValue || height is 0 or > int.MaxValue || !allowed || chunk[10] != 0 || chunk[11] != 0 || chunk[12] > 1)
            return null;
        return new Header((int)width, (int)height, colour, depth, chunk[12] == 1);
    }

    /// <summary>The CRC-32 that PNG uses.</summary>
    internal static uint Crc(ReadOnlySpan<byte> bytes)
    {
        var crc = 0xFFFFFFFFu;
        foreach (var b in bytes) crc = s_crcTable[(crc ^ b) & 0xFF] ^ (crc >> 8);
        return crc ^ 0xFFFFFFFFu;
    }

    private static uint[] BuildCrcTable()
    {
        var table = new uint[256];
        for (uint n = 0; n < 256; n++)
        {
            var c = n;
            for (var k = 0; k < 8; k++) c = (c & 1) != 0 ? 0xEDB88320u ^ (c >> 1) : c >> 1;
            table[n] = c;
        }
        return table;
    }
}
