using System.IO.Compression;
using System.Text;
using PolyTerm.App.Themes;

namespace PolyTerm.App.Tests;

/// <summary>
/// A themes repository in memory (issue #628): the index and the zips the real one publishes, without the network.
/// It counts what was asked for, so that tests can say what Browse downloads and when.
/// </summary>
internal sealed class FakeThemeRepository
{
    private readonly Dictionary<string, byte[]> _zips = [];
    private readonly List<IndexTheme> _themes = [];

    /// <summary>What was asked for, in order: <c>index</c>, or <c>zip:&lt;id&gt;</c>.</summary>
    public List<string> Requests { get; } = [];

    /// <summary>When it isn't null, a zip request waits for it, as a slow download does.</summary>
    public Task? ZipGate { get; set; }

    /// <summary>When it isn't null, the next index request answers with it, and nothing is lost if it throws.</summary>
    public Func<ThemeIndex>? IndexAnswer { get; set; }

    /// <summary>When it isn't null, a zip request for the ID is answered with what it does.</summary>
    public Func<string, byte[]?>? ZipAnswer { get; set; }

    private readonly List<IndexScheme> _schemes = [];

    /// <summary>The index as published, with its terminal schemes (issue #676).</summary>
    public ThemeIndex Index => new(ThemeIndex.CurrentFormat, "index-test", [.. _themes]) { Schemes = [.. _schemes] };

    /// <summary>Adds a terminal scheme with its <c>scheme.json</c> and, unless null, its <c>LICENSE.txt</c>.</summary>
    public FakeThemeRepository AddScheme(string id, string schemeJson, string? license = "MIT License\n")
    {
        List<(string Name, byte[] Bytes)> files = [(InstalledSchemes.SchemeFile, Encoding.UTF8.GetBytes(schemeJson))];
        if (license is not null) files.Add((ThemeLicense.FileName, Encoding.UTF8.GetBytes(license)));
        var zip = Zip(files);
        _zips["scheme:" + id] = zip;
        _schemes.Add(new IndexScheme(id, schemeJson, new IndexZip(id + ".zip", zip.Length, ThemeIndex.Hash(zip)),
            [.. files.Select(file => new IndexFile(file.Name, file.Bytes.Length, ThemeIndex.Hash(file.Bytes)))]));
        return this;
    }

    /// <summary>A scheme's zip, as the repository serves it.</summary>
    public byte[] SchemeZip(string id) => _zips["scheme:" + id];

    public Task<byte[]> GetSchemeZip(ThemeIndex index, IndexScheme scheme, CancellationToken cancel)
    {
        Requests.Add("scheme:" + scheme.Id);
        return Task.FromResult(ZipAnswer?.Invoke("scheme:" + scheme.Id) ?? _zips["scheme:" + scheme.Id]);
    }

    public int ZipRequests => Requests.Count(request => request.StartsWith("zip:", StringComparison.Ordinal));

    /// <summary>A repository with the themes in a zip laid out as GitHub made the repository's: <c>&lt;top&gt;/themes/&lt;id&gt;/…</c>.</summary>
    public static FakeThemeRepository FromRepositoryZip(byte[] repository)
    {
        var fake = new FakeThemeRepository();
        foreach (var (id, files) in ThemeTestExtensions.ThemeFiles(repository)) fake.Add(id, [.. files]);
        return fake;
    }

    /// <summary>Adds a theme with <paramref name="files"/>, by the names they have in its folder (<c>theme.json</c>, <c>icons/a.png</c>).</summary>
    public FakeThemeRepository Add(string id, params (string Name, byte[] Bytes)[] files)
    {
        var zip = Zip(files);
        _zips[id] = zip;
        _themes.Add(Entry(id, files, zip));
        return this;
    }

    public FakeThemeRepository Add(string id, string themeJson, params (string Name, byte[] Bytes)[] more) =>
        Add(id, [(InstalledThemes.ThemeFile, Encoding.UTF8.GetBytes(themeJson)), .. more]);

    /// <summary>Adds a theme with text files, such as an <c>icons.json</c>.</summary>
    public FakeThemeRepository Add(string id, string themeJson, string icons) =>
        Add(id, themeJson, ("icons.json", Encoding.UTF8.GetBytes(icons)));

    /// <summary>The theme's entry as the index says it is, with <paramref name="zip"/> as its zip.</summary>
    public static IndexTheme Entry(string id, IReadOnlyList<(string Name, byte[] Bytes)> files, byte[] zip) =>
        new(id, Encoding.UTF8.GetString(files.First(file => file.Name == InstalledThemes.ThemeFile).Bytes),
            files.Any(file => file.Name == InstalledThemes.IconsFile),
            new IndexZip(id + ".zip", zip.Length, ThemeIndex.Hash(zip)),
            [.. files.Select(file => new IndexFile(file.Name, file.Bytes.Length, ThemeIndex.Hash(file.Bytes)))]);

    public static byte[] Zip(IEnumerable<(string Name, byte[] Bytes)> files)
    {
        using var stream = new MemoryStream();
        using (var archive = new ZipArchive(stream, ZipArchiveMode.Create, leaveOpen: true))
        {
            foreach (var (name, bytes) in files)
            {
                using var entry = archive.CreateEntry(name).Open();
                entry.Write(bytes);
            }
        }
        return stream.ToArray();
    }

    public Task<ThemeIndex> GetIndex(CancellationToken cancel)
    {
        Requests.Add("index");
        return Task.FromResult(IndexAnswer?.Invoke() ?? Index);
    }

    public async Task<byte[]> GetZip(ThemeIndex index, IndexTheme theme, CancellationToken cancel)
    {
        Requests.Add("zip:" + theme.Id);
        if (ZipGate is { } gate) await gate.WaitAsync(cancel);
        return ZipAnswer?.Invoke(theme.Id) ?? _zips[theme.Id];
    }
}

/// <summary>Reading themes the way the tests were written before the index, which is still a good way to make a package.</summary>
internal static class ThemeTestExtensions
{
    /// <summary>
    /// The packages in a zip laid out as GitHub made the repository's: <c>&lt;top&gt;/themes/&lt;id&gt;/…</c>. Each theme is
    /// zipped on its own and read as an import is.
    /// </summary>
    public static IReadOnlyList<ThemePackage> ReadRepository(this InstalledThemes installed, byte[] repository)
    {
        var packages = new List<ThemePackage>();
        foreach (var (id, files) in ThemeFiles(repository))
        {
            using var zip = new MemoryStream(FakeThemeRepository.Zip(files));
            packages.Add(installed.ReadZip(zip, id));
        }
        return packages.Count > 0 ? packages : throw new InvalidDataException("it has no themes");
    }

    /// <summary>Each theme's files, by the names they have in its folder, in a zip laid out as GitHub made the repository's.</summary>
    public static IEnumerable<(string Id, List<(string Name, byte[] Bytes)> Files)> ThemeFiles(byte[] repository)
    {
        using var archive = new ZipArchive(new MemoryStream(repository), ZipArchiveMode.Read);
        var themes = archive.Entries
            .Select(entry => (Entry: entry, Parts: entry.FullName.Split('/')))
            .Where(item => item.Parts.Length >= 4 && item.Parts[1] == "themes" && !item.Entry.FullName.EndsWith('/'))
            .GroupBy(item => item.Parts[2]);
        foreach (var theme in themes)
        {
            var files = theme.Select(item =>
            {
                using var stream = item.Entry.Open();
                using var copy = new MemoryStream();
                stream.CopyTo(copy);
                return (Name: string.Join('/', item.Parts.Skip(3)), Bytes: copy.ToArray());
            }).ToList();
            yield return (theme.Key, files);
        }
    }

    /// <summary>The index's entry for a package's files, as the repository would publish it.</summary>
    public static IndexTheme EntryOf(this ThemePackage package)
    {
        var files = new List<(string Name, byte[] Bytes)> { (InstalledThemes.ThemeFile, package.ThemeFile.ToArray()) };
        if (package.IconsFile is { } icons) files.Add((InstalledThemes.IconsFile, icons.ToArray()));
        if (package.LicenseFile is { } license) files.Add((ThemeLicense.FileName, license.ToArray()));
        files.AddRange(package.Images.Select(image => (image.Key, image.Value.ToArray())));
        return FakeThemeRepository.Entry(package.Theme!.Id, files, FakeThemeRepository.Zip(files));
    }

    /// <summary>Whether the installed theme has the same files as <paramref name="package"/>.</summary>
    public static bool Matches(this InstalledThemes installed, ThemePackage package) =>
        package.Theme is not null && installed.Matches(package.EntryOf());
}
