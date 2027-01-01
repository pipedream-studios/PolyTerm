using System.Text.Json;

namespace PolyTerm.App.Icons;

/// <summary>Reading the data files a theme is made of, which are treated as untrusted.</summary>
internal static class DataFile
{
    /// <summary>
    /// The whole of <paramref name="stream"/> without any byte order mark. Throws
    /// <see cref="InvalidDataException"/> if it is larger than <paramref name="maxBytes"/>, having read no
    /// more than that.
    /// </summary>
    public static ReadOnlyMemory<byte> ReadCapped(Stream stream, int maxBytes)
    {
        var buffer = new byte[maxBytes + 1];
        var length = stream.ReadAtLeast(buffer, buffer.Length, throwOnEndOfStream: false);
        if (length > maxBytes) throw new InvalidDataException($"it is larger than {maxBytes} bytes");
        // A byte order mark, which some editors write, isn't JSON.
        var start = buffer.AsSpan(0, length).StartsWith((ReadOnlySpan<byte>)[0xEF, 0xBB, 0xBF]) ? 3 : 0;
        return buffer.AsMemory(start, length - start);
    }

    /// <summary>Throws <see cref="InvalidDataException"/> unless <paramref name="root"/> is an object whose <c>formatVersion</c> is <paramref name="version"/>.</summary>
    public static void RequireFormat(JsonElement root, int version)
    {
        if (root.ValueKind != JsonValueKind.Object) throw new InvalidDataException("it isn't a JSON object");
        if (!root.TryGetProperty("formatVersion", out var value)
            || value.ValueKind != JsonValueKind.Number || !value.TryGetInt32(out var number) || number != version)
            throw new InvalidDataException($"formatVersion must be {version}");
    }
}
