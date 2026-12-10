using System.Buffers.Binary;
using PolyTerm.App.Icons.Svg;

namespace PolyTerm.App.Icons;

/// <summary>
/// Reads the image files of one icon set (issue #572). The files are untrusted: a name can only be a plain
/// file name directly in <c>icons/</c>, a file is read up to a limit, and a PNG's header is checked, so nothing
/// is decoded here and a small file can't unpack into a huge picture. An SVG file (issue #602) is read by
/// <see cref="SvgReader"/>, whose limits keep it small, and is refused if it uses anything it can't draw. Every problem throws
/// <see cref="InvalidDataException"/> with a reason. One instance per set, which also keeps the set's totals.
/// </summary>
/// <param name="open">Opens the file with the given name (<c>icons/new.png</c>), or returns null if there is none. Null if this set can't have files.</param>
internal sealed class IconImageReader(Func<string, Stream?>? open)
{
    /// <summary>The folder, beside the set's JSON file, that image files are in.</summary>
    public const string Folder = "icons/";

    /// <summary>Bytes in one file. A 256 pixel PNG icon is usually well under 50 KiB.</summary>
    public const int MaxFileBytes = 128 * 1024;

    /// <summary>Width and height in pixels, at most.</summary>
    public const int MaxSide = 256;

    /// <summary>The characters in a file's name, with its extension.</summary>
    public const int MaxNameLength = 64;

    /// <summary>The bytes of all of a set's different files together.</summary>
    public const int MaxBytesPerSet = 1024 * 1024;

    /// <summary>The pixels of all of a set's different files together, which bounds the memory they take once decoded (16 MiB).</summary>
    public const long MaxPixelsPerSet = 4L * 1024 * 1024;

    private static readonly byte[] s_pngSignature = [0x89, (byte)'P', (byte)'N', (byte)'G', 0x0D, 0x0A, 0x1A, 0x0A];

    private readonly Dictionary<string, IconImageFile> _files = new(StringComparer.Ordinal);
    private readonly Dictionary<string, string> _namesIgnoringCase = new(StringComparer.OrdinalIgnoreCase);
    private long _bytes;
    private long _pixels;

    /// <summary>The checked file called <paramref name="name"/>, read once however many icons use it.</summary>
    public IconImageFile Read(string name)
    {
        if (WhyNotAName(name) is { } why) throw new InvalidDataException($"\"{name}\" {why}");
        if (_files.TryGetValue(name, out var known)) return known;
        // macOS and Windows treat names that differ only in case as one file, so a theme using both is broken there.
        if (_namesIgnoringCase.TryGetValue(name, out var other))
            throw new InvalidDataException($"\"{name}\" and \"{other}\" differ only in case, which macOS and Windows treat as one file");
        if (open is null) throw new InvalidDataException($"\"{name}\" can't be read, because this set isn't in a theme's folder");

        byte[] bytes;
        try
        {
            using var stream = open(name) ?? throw new InvalidDataException("it isn't there");
            bytes = DataFile.ReadCapped(stream, MaxFileBytes).ToArray();
        }
        catch (InvalidDataException ex)
        {
            throw new InvalidDataException($"\"{name}\": {ex.Message}");
        }

        IconImageFile file;
        if (IsSvg(name))
        {
            // Reading is the check: a file the reader refuses can't be drawn, and the reason names the element. An
            // SVG is drawn as a vector, so there is no picture size to count.
            _bytes += bytes.Length;
            if (_bytes > MaxBytesPerSet) throw new InvalidDataException($"its images are larger than {MaxBytesPerSet} bytes together");
            try
            {
                file = new IconImageFile(name, SvgReader.Read(name, bytes));
            }
            catch (SvgRefusedException ex)
            {
                // The reason already starts with the file's name.
                throw new InvalidDataException(ex.Message, ex);
            }
        }
        else
        {
            var (width, height) = Header(name, bytes);
            _bytes += bytes.Length;
            _pixels += (long)width * height;
            if (_bytes > MaxBytesPerSet) throw new InvalidDataException($"its images are larger than {MaxBytesPerSet} bytes together");
            if (_pixels > MaxPixelsPerSet) throw new InvalidDataException($"its images have more than {MaxPixelsPerSet} pixels together");
            file = new IconImageFile(name, bytes, width, height);
        }
        _files[name] = file;
        _namesIgnoringCase[name] = name;
        return file;
    }

    /// <summary>Whether <paramref name="name"/> (already checked by <see cref="WhyNotAName"/>) is an SVG file rather than a PNG.</summary>
    private static bool IsSvg(string name) => name.EndsWith(".svg", StringComparison.OrdinalIgnoreCase);

    /// <summary>
    /// Why <paramref name="name"/> isn't allowed, or null: <c>icons/</c> and then 1 to 64 letters, digits, hyphens,
    /// underscores and dots, not starting with a dot, ending <c>.png</c> or <c>.svg</c>, and not a name Windows
    /// reserves for a device.
    /// </summary>
    internal static string? WhyNotAName(string name)
    {
        if (!name.StartsWith(Folder, StringComparison.Ordinal))
            return $"must be written {Folder}<name>.png or {Folder}<name>.svg: images go directly in the {Folder} folder";
        var file = name[Folder.Length..];
        if (file.Length > MaxNameLength) return $"has a file name longer than {MaxNameLength} characters";
        if (!(file.EndsWith(".png", StringComparison.OrdinalIgnoreCase) || file.EndsWith(".svg", StringComparison.OrdinalIgnoreCase))
            || file.Length == ".png".Length)
            return "must end .png or .svg, after a name";
        if (file.Any(c => !(char.IsAsciiLetterOrDigit(c) || c is '-' or '_' or '.')))
            return "may only use letters, digits, hyphens, underscores and dots in its file name";
        if (file[0] == '.') return "has a file name that starts with a dot";
        return IsReservedOnWindows(file[..file.IndexOf('.')]) ? "has a file name that Windows keeps for a device" : null;
    }

    private static bool IsReservedOnWindows(string stem) =>
        stem.ToUpperInvariant() is "CON" or "PRN" or "AUX" or "NUL"
            or "COM0" or "COM1" or "COM2" or "COM3" or "COM4" or "COM5" or "COM6" or "COM7" or "COM8" or "COM9"
            or "LPT0" or "LPT1" or "LPT2" or "LPT3" or "LPT4" or "LPT5" or "LPT6" or "LPT7" or "LPT8" or "LPT9";

    /// <summary>The size in the PNG's header. Checks the signature and that the first chunk is the header, and the size against the limit.</summary>
    private static (int Width, int Height) Header(string name, byte[] bytes)
    {
        // Signature (8), then the IHDR chunk: length (4), type (4), width (4), height (4).
        if (bytes.Length < 24 || !bytes.AsSpan(0, 8).SequenceEqual(s_pngSignature)
            || BinaryPrimitives.ReadUInt32BigEndian(bytes.AsSpan(8)) != 13
            || !bytes.AsSpan(12, 4).SequenceEqual("IHDR"u8))
            throw new InvalidDataException($"\"{name}\" isn't a PNG file");
        var width = BinaryPrimitives.ReadUInt32BigEndian(bytes.AsSpan(16));
        var height = BinaryPrimitives.ReadUInt32BigEndian(bytes.AsSpan(20));
        if (width is 0 || height is 0 || width > MaxSide || height > MaxSide)
            throw new InvalidDataException($"\"{name}\" is {width} by {height} pixels, and the most is {MaxSide} by {MaxSide}");
        return ((int)width, (int)height);
    }
}
