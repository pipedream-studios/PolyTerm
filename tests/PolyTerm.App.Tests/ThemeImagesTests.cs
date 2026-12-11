using System.Buffers.Binary;
using System.IO.Compression;
using System.Text;
using Avalonia.Controls;
using Avalonia.Headless.XUnit;
using Avalonia.Threading;
using AwesomeAssertions;
using PolyTerm.App.Icons;
using PolyTerm.App.Themes;
using PolyTerm.App.Views;
using Xunit;

namespace PolyTerm.App.Tests;

/// <summary>Themes with image files: reading them from a zip, installing, updating and removing them (issue #574).</summary>
public sealed class ThemeImagesTests : IDisposable
{
    private const string Icons = """
        { "formatVersion": 1, "id": "own", "icons": {
            "tree.folder": { "image": "icons/folder.png" },
            "tree.session": { "image": { "dark": "icons/session-dark.svg", "light": "icons/session-light.svg" } } } }
        """;

    private const string OtherIcons = """
        { "formatVersion": 1, "id": "own", "icons": { "tree.folder": { "image": "icons/folder.png" } } }
        """;

    private const string Svg = """<svg xmlns="http://www.w3.org/2000/svg" viewBox="0 0 24 24"><rect width="24" height="24" fill="#336699"/></svg>""";

    private readonly string _root = Path.Combine(Path.GetTempPath(), "polyterm-images-" + Guid.NewGuid().ToString("N"));
    private readonly ListLogger _logger = new();
    private readonly ThemeManager _manager;
    private readonly InstalledThemes _installed;

    public ThemeImagesTests()
    {
        var app = ThemeTestHost.FluentApp();
        var baseColors = ThemeBase.FromApplication(app);
        _installed = new InstalledThemes(ThemesFolder, baseColors, _logger);
        _manager = new ThemeManager(app, BuiltInThemes.Load(baseColors, _logger), () => true);
    }

    private string ThemesFolder => Path.Combine(_root, "themes");

    private string Mine => Path.Combine(ThemesFolder, "mine");

    public void Dispose()
    {
        // The test app is shared: leave it with the stock Fluent and the default theme.
        _manager.Apply(BuiltInThemes.DefaultId, ThemeManager.FollowSystem);
        IconLibrary.Use(null);
        if (Directory.Exists(_root)) Directory.Delete(_root, recursive: true);
    }

    private static string Theme(string id = "mine") =>
        ThemeTestHost.Theme(dark: """ "colors": { "Fluent.ChromeBackground": "#202040" } """, id: id, icons: "./icons.json");

    /// <summary>A theme with the default icons, so with no images.</summary>
    private static string PlainTheme() =>
        ThemeTestHost.Theme(dark: """ "colors": { "Fluent.ChromeBackground": "#202040" } """, id: "mine");

    /// <summary>The start of a PNG file, which is all the loader reads, then <paramref name="padding"/> bytes of <paramref name="fill"/>.</summary>
    private static byte[] Png(byte fill = 0, int padding = 8, uint side = 16)
    {
        var bytes = new byte[33 + padding];
        byte[] start = [0x89, (byte)'P', (byte)'N', (byte)'G', 0x0D, 0x0A, 0x1A, 0x0A, 0, 0, 0, 13, (byte)'I', (byte)'H', (byte)'D', (byte)'R'];
        start.CopyTo(bytes, 0);
        BinaryPrimitives.WriteUInt32BigEndian(bytes.AsSpan(16), side);
        BinaryPrimitives.WriteUInt32BigEndian(bytes.AsSpan(20), side);
        Array.Fill(bytes, fill, 33, padding);
        return bytes;
    }

    private static MemoryStream Zip(params (string Path, byte[] Bytes)[] files)
    {
        var stream = new MemoryStream();
        using (var archive = new ZipArchive(stream, ZipArchiveMode.Create, leaveOpen: true))
        {
            foreach (var (path, bytes) in files)
            {
                using var entry = archive.CreateEntry(path).Open();
                entry.Write(bytes);
            }
        }
        stream.Position = 0;
        return stream;
    }

    private static byte[] Text(string text) => Encoding.UTF8.GetBytes(text);

    /// <summary>A theme with the images <see cref="Icons"/> names, in a zip.</summary>
    private static MemoryStream ThemeZip(string prefix = "", byte[]? folder = null, params (string Path, byte[] Bytes)[] more) =>
        Zip([
            (prefix + "theme.json", Text(Theme())), (prefix + "icons.json", Text(Icons)),
            (prefix + "icons/folder.png", folder ?? Png(1)),
            (prefix + "icons/session-dark.svg", Text(Svg)), (prefix + "icons/session-light.svg", Text(Svg)),
            .. more.Select(file => (prefix + file.Path, file.Bytes)),
        ]);

    private ThemePackage Read(Stream zip) => _installed.ReadZip(zip, "a.zip");

    private string[] Files() => Directory.Exists(ThemesFolder)
        ? [.. Directory.GetFileSystemEntries(ThemesFolder, "*", SearchOption.AllDirectories)
            .Select(path => Path.GetRelativePath(ThemesFolder, path).Replace('\\', '/')).Order(StringComparer.Ordinal)]
        : [];

    private static readonly string[] s_allFiles =
    [
        "mine", "mine/icons", "mine/icons.json", "mine/icons/folder.png", "mine/icons/session-dark.svg", "mine/icons/session-light.svg",
        "mine/theme.json",
    ];

    [AvaloniaTheory]
    [InlineData("")]
    [InlineData("my theme/")]
    public void AZip_WithImages_ReadsOnlyThoseTheIconSetNames(string prefix)
    {
        var package = Read(ThemeZip(prefix, null,
            ("icons/unused.png", Png()), ("screenshot.png", Png()), ("icons/nested/deep.png", Png()), ("notes/folder.png", Png())));

        package.Problems.Should().BeEmpty();
        package.Theme.Should().NotBeNull();
        package.Images.Keys.Should().BeEquivalentTo("icons/folder.png", "icons/session-dark.svg", "icons/session-light.svg");
        package.Images["icons/folder.png"].ToArray().Should().Equal(Png(1));
        package.Theme!.Icons!.Icons["tree.folder"].Image.Should().NotBeNull();
    }

    [AvaloniaFact]
    public void ASvgThatCantBeDrawn_IsShownOnImport_ButAGoodOneIsntWarnedAbout()
    {
        var window = new ManageThemesWindow(_manager, _installed, _ => { }) { Confirm = (_, _, _) => Task.FromResult(true) };
        window.Show();
        string Details() => window.FindControl<SelectableTextBlock>("ResultTitle")!.Text + "|"
            + window.FindControl<SelectableTextBlock>("ResultDetails")!.Text;

        window.ImportAsync(ThemeZip(), "good.zip").GetAwaiter().GetResult();
        Details().Should().Be("\"mine\" was installed.|");

        window.ImportAsync(Zip(("theme.json", Text(Theme())), ("icons.json", Text(Icons)), ("icons/folder.png", Png()),
            ("icons/session-dark.svg", Text("<svg xmlns=\"http://www.w3.org/2000/svg\" viewBox=\"0 0 24 24\"><foreignObject/></svg>")),
            ("icons/session-light.svg", Text(Svg))), "bad.zip").GetAwaiter().GetResult();
        Details().Should().Contain("installed, but not everything").And.Contain("icons/session-dark.svg").And.Contain("foreignObject");
        window.Close();
    }

    [AvaloniaFact]
    public void ATheme_WithoutImages_HasNone_AndAThemeThatWasRefusedHoldsNone()
    {
        Read(Zip(("theme.json", Text(Theme())), ("icons.json", Text("""{ "formatVersion": 1, "id": "own", "icons": { "tree.folder": { "paths": ["M1 1h2"] } } }""")),
            ("icons/folder.png", Png()))).Images.Should().BeEmpty();

        var refused = Read(Zip(("theme.json", Text("{")), ("icons.json", Text(Icons)), ("icons/folder.png", Png())));
        refused.Theme.Should().BeNull();
        refused.Images.Should().BeEmpty();
    }

    [AvaloniaFact]
    public void AnImageThatIsMissingOrTooBig_IsNamedWithTheReason()
    {
        var missing = Read(Zip(("theme.json", Text(Theme())), ("icons.json", Text(Icons)), ("icons/folder.png", Png())));
        missing.Theme.Should().NotBeNull("a theme whose icons are refused is still a theme, with the default icons");
        missing.Problems.Should().Contain(p => p.Contains("icons/session-dark.svg") && p.Contains("isn't there"));

        var big = Read(ThemeZip(folder: Png(padding: IconImageReader.MaxFileBytes)));
        big.Problems.Should().Contain(p => p.Contains("icons/folder.png") && p.Contains("larger than"));

        var notPng = Read(ThemeZip(folder: Text("hello, I am not a picture")));
        notPng.Problems.Should().Contain(p => p.Contains("icons/folder.png") && p.Contains("isn't a PNG"));
    }

    [AvaloniaFact]
    public void ARefusedImage_IsShownInManageThemes()
    {
        var window = new ManageThemesWindow(_manager, _installed, _ => { }) { Confirm = (_, _, _) => Task.FromResult(true) };
        window.Show();
        window.ImportAsync(Zip(("theme.json", Text(Theme())), ("icons.json", Text(Icons)), ("icons/folder.png", Png(side: 300))), "a.zip")
            .GetAwaiter().GetResult();
        Dispatcher.UIThread.RunJobs();

        var title = window.FindControl<SelectableTextBlock>("ResultTitle")!.Text;
        var details = window.FindControl<SelectableTextBlock>("ResultDetails")!.Text;
        title.Should().Contain("installed, but not everything");
        details.Should().Contain("icons/folder.png").And.Contain("300 by 300 pixels");
        window.Close();
    }

    [AvaloniaFact]
    public void Installing_WritesTheImages_AndTheThemeLoadsAgainFromThem()
    {
        _installed.Install(Read(ThemeZip(more: [("readme.txt", Text("x")), ("../../escaped.png", Png())])));

        Files().Should().Equal(s_allFiles);
        File.ReadAllBytes(Path.Combine(Mine, "icons", "folder.png")).Should().Equal(Png(1));
        var loaded = _installed.Load().Should().ContainSingle().Which.Icons!.Icons["tree.folder"].Image!.Dark;
        loaded.Name.Should().Be("icons/folder.png");
        loaded.Size.Width.Should().Be(16);
        _logger.Warnings.Should().BeEmpty();
    }

    [AvaloniaFact]
    public void Reinstalling_DropsTheImagesTheNewVersionDoesntHave_AndKeepsOthersFiles()
    {
        _installed.Install(Read(ThemeZip()));
        File.WriteAllText(Path.Combine(Mine, "icons", "mine.txt"), "mine");
        File.WriteAllBytes(Path.Combine(Mine, "icons", "mine.png"), Png());

        _installed.Install(Read(Zip(
            ("theme.json", Text(Theme())), ("icons.json", Text(OtherIcons)), ("icons/folder.png", Png(2)))));

        Files().Should().Equal("mine", "mine/icons", "mine/icons.json", "mine/icons/folder.png", "mine/icons/mine.png", "mine/icons/mine.txt", "mine/theme.json");
        File.ReadAllBytes(Path.Combine(Mine, "icons", "folder.png")).Should().Equal(Png(2));
    }

    [AvaloniaFact]
    public void ReplacingWithAThemeWithoutImages_LeavesNoIconsFolder_ButKeepsOneWithOthersFilesIn()
    {
        _installed.Install(Read(ThemeZip()));
        _installed.Install(Read(Zip(("theme.json", Text(PlainTheme())))));
        Files().Should().Equal("mine", "mine/theme.json");

        _installed.Install(Read(ThemeZip()));
        File.WriteAllText(Path.Combine(Mine, "icons", "mine.txt"), "mine");
        _installed.Install(Read(Zip(("theme.json", Text(PlainTheme())))));
        Files().Should().Equal("mine", "mine/icons", "mine/icons/mine.txt", "mine/theme.json");
    }

    [AvaloniaFact]
    public void AnImageThatDiffersOnlyInCase_IsNotDeletedAsOld()
    {
        _installed.Install(Read(Zip(("theme.json", Text(Theme())),
            ("icons.json", Text("""{ "formatVersion": 1, "id": "own", "icons": { "tree.folder": { "image": "icons/Folder.png" } } }""")),
            ("icons/Folder.png", Png(5)))));

        _installed.Install(Read(ThemeZip()));

        // Wherever the files are told apart, "icons/folder.png" is there now, and on macOS and Windows it is the old one's place.
        File.Exists(Path.Combine(Mine, "icons", "folder.png")).Should().BeTrue();
        File.ReadAllBytes(Path.Combine(Mine, "icons", "folder.png")).Should().Equal(Png(1));
    }

    [AvaloniaFact]
    public void AnInstallThatFailsPartWay_LeavesTheOldThemeAsItWas_AndNothingBehind()
    {
        _installed.Install(Read(ThemeZip()));
        var before = Files();
        // A folder where a temporary file goes can't be deleted as a file, so writing the images fails.
        var blocker = Directory.CreateDirectory(Path.Combine(Mine, "icons", "session-light.svg.tmp")).FullName;
        File.WriteAllText(Path.Combine(blocker, "x"), "x");

        var again = Read(ThemeZip(folder: Png(9)));
        _installed.Invoking(i => i.Install(again)).Should().Throw<Exception>();

        Files().Should().BeEquivalentTo([.. before, "mine/icons/session-light.svg.tmp", "mine/icons/session-light.svg.tmp/x"]);
        File.ReadAllBytes(Path.Combine(Mine, "icons", "folder.png")).Should().Equal(Png(1));
        Directory.Delete(blocker, recursive: true);
        _installed.Load().Should().ContainSingle("the old theme still loads");
    }

    [AvaloniaFact]
    public void ALinkedIconsFolder_LosesTheLink_NotWhatItPointsTo()
    {
        // Making a link needs a privilege on Windows.
        if (OperatingSystem.IsWindows()) return;
        var source = Directory.CreateDirectory(Path.Combine(_root, "source")).FullName;
        File.WriteAllBytes(Path.Combine(source, "folder.png"), Png(7));
        Directory.CreateDirectory(Mine);
        Directory.CreateSymbolicLink(Path.Combine(Mine, "icons"), source);

        _installed.Install(Read(ThemeZip()));

        File.ReadAllBytes(Path.Combine(source, "folder.png")).Should().Equal(Png(7));
        Files().Should().Equal(s_allFiles);
        new DirectoryInfo(Path.Combine(Mine, "icons")).LinkTarget.Should().BeNull();

        // And removing doesn't go through one either.
        Directory.Delete(Path.Combine(Mine, "icons"), recursive: true);
        Directory.CreateSymbolicLink(Path.Combine(Mine, "icons"), source);
        _installed.Delete("mine");
        File.ReadAllBytes(Path.Combine(source, "folder.png")).Should().Equal(Png(7));
    }

    [AvaloniaFact]
    public void MatchesComparesTheImagesToo()
    {
        var package = Read(ThemeZip());
        _installed.Matches(package).Should().BeFalse("nothing is installed");
        _installed.Install(package);
        _installed.Matches(package).Should().BeTrue();
        _installed.Matches(Read(ThemeZip(folder: Png(2)))).Should().BeFalse("only one image's bytes differ");

        File.Delete(Path.Combine(Mine, "icons", "session-light.svg"));
        _installed.Matches(package).Should().BeFalse("an image is missing");
        _installed.Install(package);

        File.WriteAllText(Path.Combine(Mine, "icons", "mine.txt"), "mine");
        _installed.Matches(package).Should().BeTrue("a file that is not the theme's makes no difference");
    }

    [AvaloniaFact]
    public void Removing_DeletesTheImagesAndTheFolder_AndLeavesOthersFiles()
    {
        _installed.Install(Read(ThemeZip()));
        _installed.Delete("mine");
        Files().Should().BeEmpty();

        _installed.Install(Read(ThemeZip()));
        File.WriteAllText(Path.Combine(Mine, "icons", "mine.txt"), "mine");
        _installed.Delete("mine");
        Files().Should().Equal("mine", "mine/icons", "mine/icons/mine.txt");
    }

    [AvaloniaTheory]
    [InlineData("{ not json")]
    [InlineData("""{ "icons": { "a": { "image": "../../etc/passwd" }, "b": { "image": "icons/ok.png" } } }""")]
    public void RemovingAThemeWhoseIconsFileCantBeUsed_NeverDeletesWhatItNames(string icons)
    {
        Directory.CreateDirectory(Path.Combine(Mine, "icons"));
        File.WriteAllText(Path.Combine(Mine, "theme.json"), Theme());
        File.WriteAllText(Path.Combine(Mine, "icons.json"), icons);
        var outside = Path.Combine(_root, "etc", "passwd");
        Directory.CreateDirectory(Path.GetDirectoryName(outside)!);
        File.WriteAllText(outside, "x");
        File.WriteAllBytes(Path.Combine(Mine, "icons", "other.png"), Png());

        _installed.Delete("mine");

        File.Exists(outside).Should().BeTrue();
        Files().Should().Contain("mine/icons/other.png").And.NotContain("mine/theme.json");
    }

    [AvaloniaFact]
    public void ImageNames_AreTheOnesTheLoaderWouldAccept_WithoutDuplicates()
    {
        IconSetLoader.ImageNames(Text("""
            { "icons": {
              "a": { "image": "icons/a.png" }, "b": { "image": { "dark": "icons/a.png", "light": "icons/b.svg" } },
              "c": { "image": "icons/../c.png" }, "d": { "image": "elsewhere/d.png" }, "e": { "image": 5 },
              "f": { "paths": ["M1 1h2"] }, "g": 7, "h": { "image": { "dark": "icons/h.png" } } } }
            """)).Should().Equal("icons/a.png", "icons/b.svg", "icons/h.png");
        IconSetLoader.ImageNames(Text("[]")).Should().BeEmpty();
        IconSetLoader.ImageNames(Text("""{ "icons": [] }""")).Should().BeEmpty();
        IconSetLoader.ImageNames(default).Should().BeEmpty();
    }

    [AvaloniaFact]
    public void ReadingTheRepository_HoldsTheImagesOfEachTheme_AndOnlyThoseNamed()
    {
        using var stream = new MemoryStream();
        using (var archive = new ZipArchive(stream, ZipArchiveMode.Create, leaveOpen: true))
        {
            foreach (var (name, bytes) in new (string, byte[])[]
            {
                ("themes/a/theme.json", Text(Theme("a"))), ("themes/a/icons.json", Text(OtherIcons)),
                ("themes/a/icons/folder.png", Png(1)), ("themes/a/icons/unused.png", Png(2)),
                ("themes/b/theme.json", Text(Theme("b"))), ("themes/b/icons.json", Text(OtherIcons)),
                ("themes/b/icons/folder.png", Png(3)),
            })
            {
                using var entry = archive.CreateEntry("PolyTerm-Themes-main/" + name).Open();
                entry.Write(bytes);
            }
        }

        var packages = _installed.ReadRepository(stream.ToArray());

        packages.Select(p => p.Theme!.Id).Should().Equal("a", "b");
        packages[0].Images.Keys.Should().Equal("icons/folder.png");
        packages[0].Images["icons/folder.png"].ToArray().Should().Equal(Png(1));
        packages[1].Images["icons/folder.png"].ToArray().Should().Equal(Png(3), "each theme has its own files");
    }
}
