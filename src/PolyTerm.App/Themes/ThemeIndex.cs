using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Text.RegularExpressions;
using PolyTerm.App.Icons;

namespace PolyTerm.App.Themes;

/// <summary>A file a theme installs, as the index describes it (issue #628).</summary>
/// <param name="Name">Where it goes in the theme's folder: <c>theme.json</c>, <c>icons.json</c>, <c>LICENSE.txt</c> or <c>icons/new.png</c>.</param>
/// <param name="Size">Its size in bytes.</param>
/// <param name="Sha256">The SHA-256 of its contents, as lower-case hexadecimal.</param>
internal sealed record IndexFile(string Name, long Size, string Sha256);

/// <summary>A theme's zip, as the index describes it: what <see cref="ThemePackage.Read(Stream, string, ThemeBase, Microsoft.Extensions.Logging.ILogger)"/> reads.</summary>
internal sealed record IndexZip(string Name, long Size, string Sha256);

/// <summary>A theme in the index.</summary>
/// <param name="Id">The theme's ID, which is also its folder's name.</param>
/// <param name="ThemeJson">The theme's <c>theme.json</c>, as it is: the list is read from it by the loader, as an installed theme is.</param>
/// <param name="OwnIcons">The theme has its own icon set, so its <c>icons.json</c> and images are needed to draw its icons.</param>
/// <param name="Zip">The theme's files in one zip.</param>
/// <param name="Files">Every file the theme installs, so that an installed copy can be compared without a download.</param>
internal sealed record IndexTheme(string Id, string ThemeJson, bool OwnIcons, IndexZip Zip, IReadOnlyList<IndexFile> Files);

/// <summary>A terminal colour scheme in the index (issue #675). A scheme's zip holds <c>scheme.json</c> and <c>LICENSE.txt</c>.</summary>
/// <param name="Id">The scheme's ID, which is also its folder's name.</param>
/// <param name="SchemeJson">The scheme's <c>scheme.json</c>, as it is: the list is read from it by <see cref="TerminalSchemeLoader"/>.</param>
/// <param name="Zip">The scheme's files in one zip, named <c>&lt;id&gt;.zip</c> like a theme's, so no scheme has a theme's ID.</param>
/// <param name="Files">Every file the scheme installs, so that an installed copy can be compared without a download.</param>
internal sealed record IndexScheme(string Id, string SchemeJson, IndexZip Zip, IReadOnlyList<IndexFile> Files);

/// <summary>
/// What the themes repository publishes for Browse (issue #628): <c>index.json</c> in a release, with each theme's
/// zip beside it. It is written by <c>tools/ThemeCheck --publish</c> and read by the app, and
/// <see cref="Parse"/> trusts nothing in it: it is a file from the internet.
/// </summary>
/// <param name="Format">The version of this layout. The app refuses one it doesn't know.</param>
/// <param name="Tag">The release the files are in, which never changes once published.</param>
/// <param name="Themes">The themes, by ID.</param>
internal sealed record ThemeIndex(int Format, string Tag, IReadOnlyList<IndexTheme> Themes)
{
    /// <summary>
    /// The terminal colour schemes, by ID (issue #675). The list is an addition to format 1, not a new format, so
    /// versions from before it read only <c>themes</c> and carry on: an index without it has none.
    /// </summary>
    public IReadOnlyList<IndexScheme> Schemes { get; init; } = [];

    /// <summary>The layout this version of PolyTerm writes and reads.</summary>
    public const int CurrentFormat = 1;

    /// <summary>The name of the index in a release.</summary>
    public const string FileName = "index.json";

    /// <summary>The most an index may be, as a file. The themes repository keeps well under it.</summary>
    public const int MaxBytes = 8 * 1024 * 1024;

    /// <summary>The most a theme's <c>theme.json</c> may be if it is to be in the index. The loader's own limit is larger.</summary>
    public const int MaxThemeJsonBytes = 32 * 1024;

    /// <summary>The most a theme's zip may be: the loader's limits for what is in it come to under 2.5 MiB.</summary>
    public const int MaxZipBytes = 4 * 1024 * 1024;

    /// <summary>The most a scheme's <c>scheme.json</c> may be if it is to be in the index: the loader's own limit.</summary>
    public const int MaxSchemeJsonBytes = TerminalSchemeLoader.MaxFileBytes;

    /// <summary>The most themes an index may list.</summary>
    public const int MaxThemes = 1000;

    /// <summary>The most schemes an index may list.</summary>
    public const int MaxSchemes = 1000;

    private static readonly Regex TagPattern = new("^[A-Za-z0-9][A-Za-z0-9._-]{0,99}$", RegexOptions.CultureInvariant);
    private static readonly Regex HashPattern = new("^[0-9a-f]{64}$", RegexOptions.CultureInvariant);

    /// <summary>Why <paramref name="tag"/> can't be a release's tag in the index, or null if it can. It is put in a URL.</summary>
    public static string? WhyNotATag(string tag) =>
        TagPattern.IsMatch(tag) ? null : "a tag has 1 to 100 letters, digits, dots, hyphens and underscores, and starts with a letter or digit";

    /// <summary>The SHA-256 of <paramref name="bytes"/>, as the index writes it.</summary>
    public static string Hash(ReadOnlySpan<byte> bytes) => Convert.ToHexStringLower(SHA256.HashData(bytes));

    /// <summary>The theme in the index with <paramref name="id"/>, or null.</summary>
    public IndexTheme? Find(string id) => Themes.FirstOrDefault(theme => theme.Id == id);

    /// <summary>The scheme in the index with <paramref name="id"/>, or null.</summary>
    public IndexScheme? FindScheme(string id) => Schemes.FirstOrDefault(scheme => scheme.Id == id);

    /// <summary>The index as the JSON the themes repository publishes.</summary>
    public byte[] ToJson()
    {
        using var stream = new MemoryStream();
        using (var json = new Utf8JsonWriter(stream, new JsonWriterOptions { Encoder = System.Text.Encodings.Web.JavaScriptEncoder.UnsafeRelaxedJsonEscaping }))
        {
            json.WriteStartObject();
            json.WriteNumber("format", Format);
            json.WriteString("tag", Tag);
            json.WriteStartArray("themes");
            foreach (var theme in Themes)
            {
                json.WriteStartObject();
                json.WriteString("id", theme.Id);
                json.WriteString("themeJson", theme.ThemeJson);
                json.WriteBoolean("ownIcons", theme.OwnIcons);
                WriteZipAndFiles(json, theme.Zip, theme.Files);
                json.WriteEndObject();
            }
            json.WriteEndArray();
            // Only if there are any, so that a repository without schemes publishes the index it always did.
            if (Schemes.Count > 0)
            {
                json.WriteStartArray("schemes");
                foreach (var scheme in Schemes)
                {
                    json.WriteStartObject();
                    json.WriteString("id", scheme.Id);
                    json.WriteString("schemeJson", scheme.SchemeJson);
                    WriteZipAndFiles(json, scheme.Zip, scheme.Files);
                    json.WriteEndObject();
                }
                json.WriteEndArray();
            }
            json.WriteEndObject();
        }
        return stream.ToArray();
    }

    private static void WriteZipAndFiles(Utf8JsonWriter json, IndexZip zip, IReadOnlyList<IndexFile> files)
    {
        json.WriteStartObject("zip");
        json.WriteString("name", zip.Name);
        json.WriteNumber("size", zip.Size);
        json.WriteString("sha256", zip.Sha256);
        json.WriteEndObject();
        json.WriteStartArray("files");
        foreach (var file in files)
        {
            json.WriteStartObject();
            json.WriteString("name", file.Name);
            json.WriteNumber("size", file.Size);
            json.WriteString("sha256", file.Sha256);
            json.WriteEndObject();
        }
        json.WriteEndArray();
    }

    /// <summary>Reads and checks an index.</summary>
    /// <exception cref="InvalidDataException">
    /// It isn't a usable index, or it is a newer format. The message is for the user and finishes the sentence "The
    /// download can't be used: …".
    /// </exception>
    public static ThemeIndex Parse(ReadOnlySpan<byte> bytes)
    {
        if (bytes.Length > MaxBytes) throw new InvalidDataException($"the index is larger than {MaxBytes / (1024 * 1024)} MiB");
        try
        {
            using var document = JsonDocument.Parse(bytes.ToArray(), new JsonDocumentOptions { MaxDepth = 8 });
            var root = Object(document.RootElement, "the index");

            var format = Integer(root, "format", "the index");
            if (format > CurrentFormat) throw new InvalidDataException("it is for a newer version of PolyTerm: update PolyTerm to browse themes");
            if (format < 1) throw new InvalidDataException("its format number isn't one this version knows");

            var tag = String(root, "tag", "the index");
            if (WhyNotATag(tag) is { } badTag) throw new InvalidDataException($"its tag is wrong: {badTag}");

            var themes = new List<IndexTheme>();
            var ids = new HashSet<string>(StringComparer.Ordinal);
            foreach (var element in Array(root, "themes", "the index"))
            {
                if (themes.Count == MaxThemes) throw new InvalidDataException($"it lists more than {MaxThemes} themes");
                var theme = Theme(element);
                if (!ids.Add(theme.Id)) throw new InvalidDataException($"it lists the theme \"{theme.Id}\" twice");
                themes.Add(theme);
            }

            // Missing in an index from before schemes, and then there are none. A list that is there has to be a good one.
            var schemes = new List<IndexScheme>();
            if (root.TryGetProperty("schemes", out var schemeList))
            {
                if (schemeList.ValueKind != JsonValueKind.Array) throw new InvalidDataException("\"schemes\" of the index isn't a list");
                var schemeIds = new HashSet<string>(StringComparer.Ordinal);
                foreach (var element in schemeList.EnumerateArray())
                {
                    if (schemes.Count == MaxSchemes) throw new InvalidDataException($"it lists more than {MaxSchemes} schemes");
                    var scheme = Scheme(element);
                    if (!schemeIds.Add(scheme.Id)) throw new InvalidDataException($"it lists the scheme \"{scheme.Id}\" twice");
                    // Both zips would be <id>.zip in the same release.
                    if (ids.Contains(scheme.Id)) throw new InvalidDataException($"it lists a theme and a scheme with the same ID, \"{scheme.Id}\"");
                    schemes.Add(scheme);
                }
            }
            return new ThemeIndex((int)format, tag, themes) { Schemes = schemes };
        }
        // InvalidOperationException is for text that is JSON but not Unicode, such as half of a surrogate pair.
        catch (Exception ex) when (ex is JsonException or InvalidOperationException)
        {
            throw new InvalidDataException($"the index isn't JSON: {ex.Message}", ex);
        }
    }

    private static IndexTheme Theme(JsonElement element)
    {
        var theme = Object(element, "a theme");
        var id = String(theme, "id", "a theme");
        if (InstalledThemes.WhyNotAnId(id) is { } why) throw new InvalidDataException($"the theme \"{Shown(id)}\" has a bad ID: {why}");
        var where = $"the theme \"{id}\"";

        var themeJson = String(theme, "themeJson", where);
        if (Encoding.UTF8.GetByteCount(themeJson) > MaxThemeJsonBytes)
            throw new InvalidDataException($"{where} has a {InstalledThemes.ThemeFile} larger than {MaxThemeJsonBytes} bytes");
        if (!theme.TryGetProperty("ownIcons", out var own) || own.ValueKind is not (JsonValueKind.True or JsonValueKind.False))
            throw new InvalidDataException($"{where} doesn't say whether it has its own icons");

        var (zip, files) = ZipAndFiles(theme, id, where, WhyNotAThemeFile, InstalledThemes.ThemeFile);
        return new IndexTheme(id, themeJson, own.GetBoolean(), zip, files);
    }

    /// <summary>A scheme in the list (issue #675): the same checks as a theme, for the files a scheme has.</summary>
    private static IndexScheme Scheme(JsonElement element)
    {
        var scheme = Object(element, "a scheme");
        var id = String(scheme, "id", "a scheme");
        if (InstalledThemes.WhyNotAFolderId(id) is { } why) throw new InvalidDataException($"the scheme \"{Shown(id)}\" has a bad ID: {why}");
        var where = $"the scheme \"{id}\"";

        var schemeJson = String(scheme, "schemeJson", where);
        if (Encoding.UTF8.GetByteCount(schemeJson) > MaxSchemeJsonBytes)
            throw new InvalidDataException($"{where} has a {InstalledSchemes.SchemeFile} larger than {MaxSchemeJsonBytes} bytes");

        var (zip, files) = ZipAndFiles(scheme, id, where, WhyNotASchemeFile, InstalledSchemes.SchemeFile);
        return new IndexScheme(id, schemeJson, zip, files);
    }

    /// <summary>The zip and the files of a theme or scheme, which the index describes in the same way.</summary>
    /// <param name="mainFile">The file the item can't do without: <c>theme.json</c> or <c>scheme.json</c>.</param>
    private static (IndexZip Zip, List<IndexFile> Files) ZipAndFiles(
        JsonElement owner, string id, string where, Func<string, string?> whyNotAFile, string mainFile)
    {
        var zipElement = Object(Property(owner, "zip", where), $"the zip of {where}");
        var zip = new IndexZip(
            String(zipElement, "name", $"the zip of {where}"),
            Integer(zipElement, "size", $"the zip of {where}"),
            Hash(zipElement, $"the zip of {where}"));
        if (zip.Name != id + ".zip") throw new InvalidDataException($"the zip of {where} has the wrong name");
        if (zip.Size is < 1 or > MaxZipBytes) throw new InvalidDataException($"the zip of {where} is not between 1 and {MaxZipBytes} bytes");

        var files = new List<IndexFile>();
        var names = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        foreach (var item in Array(owner, "files", where))
        {
            var file = Object(item, $"a file of {where}");
            var name = String(file, "name", $"a file of {where}");
            if (whyNotAFile(name) is { } reason) throw new InvalidDataException($"{where} has a file \"{Shown(name)}\" that {reason}");
            // Names that differ only in case would be one file on macOS and Windows.
            if (!names.Add(name)) throw new InvalidDataException($"{where} lists the file \"{name}\" twice");
            var size = Integer(file, "size", $"the file {name} of {where}");
            if (size is < 0 or > MaxZipBytes) throw new InvalidDataException($"the file {name} of {where} has an impossible size");
            files.Add(new IndexFile(name, size, Hash(file, $"the file {name} of {where}")));
        }
        if (!names.Contains(mainFile)) throw new InvalidDataException($"{where} has no {mainFile}");
        return (zip, files);
    }

    /// <summary>Why <paramref name="name"/> can't be a file of a theme, or null: only the names a theme installs.</summary>
    private static string? WhyNotAThemeFile(string name)
    {
        if (name is InstalledThemes.ThemeFile or InstalledThemes.IconsFile or ThemeLicense.FileName) return null;
        return name.StartsWith(IconImageReader.Folder, StringComparison.Ordinal) && IconImageReader.WhyNotAName(name) is null
            ? null
            : "isn't one a theme installs";
    }

    /// <summary>Why <paramref name="name"/> can't be a file of a scheme, or null: only the two a scheme has.</summary>
    private static string? WhyNotASchemeFile(string name) =>
        name is InstalledSchemes.SchemeFile or ThemeLicense.FileName ? null : "isn't one a scheme installs";

    /// <summary>A value from the file, with what could be a line break or a command taken out, for a message.</summary>
    private static string Shown(string text) =>
        string.Concat((text.Length > 64 ? text[..64] : text).Select(c => char.IsControl(c) ? '?' : c));

    private static JsonElement Property(JsonElement parent, string name, string where) =>
        parent.TryGetProperty(name, out var value) ? value : throw new InvalidDataException($"{where} has no \"{name}\"");

    private static JsonElement Object(JsonElement element, string where) =>
        element.ValueKind == JsonValueKind.Object ? element : throw new InvalidDataException($"{where} isn't an object");

    private static string String(JsonElement parent, string name, string where) =>
        Property(parent, name, where) is { ValueKind: JsonValueKind.String } value
            ? value.GetString()!
            : throw new InvalidDataException($"\"{name}\" of {where} isn't text");

    private static long Integer(JsonElement parent, string name, string where) =>
        Property(parent, name, where) is { ValueKind: JsonValueKind.Number } value && value.TryGetInt64(out var number)
            ? number
            : throw new InvalidDataException($"\"{name}\" of {where} isn't a whole number");

    private static JsonElement.ArrayEnumerator Array(JsonElement parent, string name, string where) =>
        Property(parent, name, where) is { ValueKind: JsonValueKind.Array } value
            ? value.EnumerateArray()
            : throw new InvalidDataException($"\"{name}\" of {where} isn't a list");

    private static string Hash(JsonElement parent, string where)
    {
        var hash = String(parent, "sha256", where);
        return HashPattern.IsMatch(hash) ? hash : throw new InvalidDataException($"the SHA-256 of {where} isn't 64 lower-case hexadecimal digits");
    }
}
