using System.Buffers.Binary;
using System.Text;
using Avalonia.Controls;
using Avalonia.Headless.XUnit;
using Avalonia.Styling;
using Avalonia.Threading;
using AwesomeAssertions;
using Microsoft.Extensions.Logging;
using PolyTerm.App.Icons;
using PolyTerm.App.Themes;
using Xunit;

namespace PolyTerm.App.Tests;

/// <summary>PNG files as icons (issue #572): the <c>image</c> field, its limits, and drawing it.</summary>
public sealed class IconImageTests : IDisposable
{
    private readonly ListLogger _logger = new();
    private readonly Dictionary<string, byte[]> _files = new(StringComparer.Ordinal);
    private readonly string _folder = Path.Combine(Path.GetTempPath(), "polyterm-images-" + Guid.NewGuid().ToString("N"));

    public void Dispose()
    {
        IconLibrary.Use(null);
        if (Directory.Exists(_folder)) Directory.Delete(_folder, recursive: true);
    }

    /// <summary>
    /// The start of a PNG file: its signature and header, which is all the loader reads, then
    /// <paramref name="padding"/> bytes. It isn't a picture, so nothing here decodes it.
    /// </summary>
    private static byte[] Png(uint width = 16, uint height = 16, int padding = 0)
    {
        var bytes = new byte[33 + padding];
        byte[] start = [0x89, (byte)'P', (byte)'N', (byte)'G', 0x0D, 0x0A, 0x1A, 0x0A, 0, 0, 0, 13, (byte)'I', (byte)'H', (byte)'D', (byte)'R'];
        start.CopyTo(bytes, 0);
        BinaryPrimitives.WriteUInt32BigEndian(bytes.AsSpan(16), width);
        BinaryPrimitives.WriteUInt32BigEndian(bytes.AsSpan(20), height);
        return bytes;
    }

    private IconSet? Load(string icons, bool withFiles = true) => IconSetLoader.Load(
        new MemoryStream(Encoding.UTF8.GetBytes($$"""{ "formatVersion": 1, "id": "test", "icons": { {{icons}} } }""")),
        "test.json", _logger,
        withFiles ? name => _files.TryGetValue(name, out var bytes) ? new MemoryStream(bytes) : null : null);

    private IconSet Loaded(string icons)
    {
        var set = Load(icons);
        _logger.Entries.Should().BeEmpty();
        return set.Should().NotBeNull().And.Subject.As<IconSet>();
    }

    private void ShouldBeRejected(string icons, string reason, bool withFiles = true)
    {
        Load(icons, withFiles).Should().BeNull();
        var entry = _logger.Entries.Should().ContainSingle().Subject;
        entry.Message.Should().Contain("test.json").And.Contain(reason);
    }

    [AvaloniaFact]
    public void OneFile_IsUsedForDarkAndLight()
    {
        _files["icons/new.png"] = Png(32, 24);

        var image = Loaded(""" "a": { "image": "icons/new.png" } """).Icons["a"].Image!;

        image.Dark.Should().BeSameAs(image.Light);
        image.Dark.Name.Should().Be("icons/new.png");
        image.Dark.Size.Width.Should().Be(32);
        image.Dark.Size.Height.Should().Be(24);
        Loaded(""" "a": { "image": "icons/new.png" } """).Icons["a"].Style.Mode.Should().Be(IconDrawMode.Image);
    }

    [AvaloniaFact]
    public void TwoFiles_AreDarkAndLight_AndAFileUsedTwiceIsReadOnce()
    {
        _files["icons/d.png"] = Png();
        _files["icons/l.png"] = Png();

        var set = Loaded("""
            "a": { "image": { "dark": "icons/d.png", "light": "icons/l.png" } },
            "b": { "image": "icons/d.png" },
            "c": { "glyph": "x" }, "d": { "paths": ["M0 0h4"] }
            """);

        set.Icons["a"].Image!.For(dark: true).Name.Should().Be("icons/d.png");
        set.Icons["a"].Image!.For(dark: false).Name.Should().Be("icons/l.png");
        set.Icons["b"].Image!.Dark.Should().BeSameAs(set.Icons["a"].Image!.Dark, "a file is read once however many icons use it");
        set.Icons["c"].Image.Should().BeNull();
    }

    [AvaloniaTheory]
    [InlineData("new.png")]
    [InlineData("icons/")]
    [InlineData("icons/.png")]
    [InlineData("icons/new.jpg")]
    [InlineData("icons/new")]
    [InlineData("icons/sub/new.png")]
    [InlineData("icons/../new.png")]
    [InlineData("icons/..png")]
    [InlineData("icons/.hidden.png")]
    [InlineData("icons/a b.png")]
    [InlineData("icons/é.png")]
    [InlineData("icons/new.png ")]
    [InlineData("icons\\\\new.png")]
    [InlineData("/icons/new.png")]
    [InlineData("C:/new.png")]
    [InlineData("Icons/new.png")]
    [InlineData("icons/CON.png")]
    [InlineData("icons/nul.png")]
    [InlineData("icons/com1.x.png")]
    [InlineData("icons/lpt9.png")]
    public void ABadFileName_IsRejected(string name)
    {
        _files[name] = Png();

        ShouldBeRejected($$""" "a": { "image": "{{name}}" } """, "icon \"a\"");
    }

    [AvaloniaFact]
    public void ANameOfTheLongestLength_IsAccepted_AndOneLongerIsNot()
    {
        var longest = "icons/" + new string('a', IconImageReader.MaxNameLength - 4) + ".png";
        _files[longest] = Png();
        _files[longest + "x"] = Png();

        Loaded($$""" "a": { "image": "{{longest}}" } """);
        ShouldBeRejected($$""" "a": { "image": "{{longest}}" } , "b": { "image": "icons/{{new string('a', IconImageReader.MaxNameLength - 3)}}.png" } """,
            "longer than 64");
    }

    [AvaloniaFact]
    public void NamesThatDifferOnlyInCase_AreRejected()
    {
        _files["icons/new.png"] = Png();
        _files["icons/New.png"] = Png();

        ShouldBeRejected(""" "a": { "image": "icons/new.png" }, "b": { "image": "icons/New.png" } """, "differ only in case");
    }

    [AvaloniaFact]
    public void AFileThatIsntThere_IsRejected() =>
        ShouldBeRejected(""" "a": { "image": "icons/new.png" } """, "isn't there");

    [AvaloniaFact]
    public void ASetThatCantHaveFiles_RejectsAnImage() =>
        ShouldBeRejected(""" "a": { "image": "icons/new.png" } """, "isn't in a theme's folder", withFiles: false);

    [AvaloniaTheory]
    [InlineData(new byte[0])]
    [InlineData(new byte[] { 1, 2, 3 })]
    public void ABrokenFile_IsRejected(byte[] bytes)
    {
        _files["icons/new.png"] = bytes;

        ShouldBeRejected(""" "a": { "image": "icons/new.png" } """, "isn't a PNG");
    }

    [AvaloniaFact]
    public void AJpegCalledPng_IsRejected()
    {
        _files["icons/new.png"] = [0xFF, 0xD8, 0xFF, 0xE0, .. new byte[40]];

        ShouldBeRejected(""" "a": { "image": "icons/new.png" } """, "isn't a PNG");
    }

    [AvaloniaFact]
    public void APngWhoseFirstChunkIsntTheHeader_IsRejected()
    {
        var bytes = Png();
        bytes[12] = (byte)'x';
        _files["icons/new.png"] = bytes;

        ShouldBeRejected(""" "a": { "image": "icons/new.png" } """, "isn't a PNG");
    }

    [AvaloniaFact]
    public void TheLargestFile_IsAccepted_AndOneByteMoreIsNot()
    {
        _files["icons/big.png"] = Png(padding: IconImageReader.MaxFileBytes - 33);
        Loaded(""" "a": { "image": "icons/big.png" } """);

        _files["icons/big.png"] = Png(padding: IconImageReader.MaxFileBytes - 32);
        ShouldBeRejected(""" "a": { "image": "icons/big.png" } """, $"larger than {IconImageReader.MaxFileBytes} bytes");
    }

    [AvaloniaTheory]
    [InlineData(256u, 256u, true)]
    [InlineData(257u, 16u, false)]
    [InlineData(16u, 257u, false)]
    [InlineData(0u, 16u, false)]
    [InlineData(16u, 0u, false)]
    [InlineData(uint.MaxValue, uint.MaxValue, false)]
    public void TheSizeInTheHeader_IsCheckedWithoutDecoding(uint width, uint height, bool accepted)
    {
        _files["icons/new.png"] = Png(width, height);

        if (accepted) Loaded(""" "a": { "image": "icons/new.png" } """);
        else ShouldBeRejected(""" "a": { "image": "icons/new.png" } """, "pixels, and the most is 256 by 256");
    }

    [AvaloniaFact]
    public void AllTheFilesTogether_AreLimitedInBytes()
    {
        // Nine different files of 120 KiB each, each one under the limit for a file.
        for (var i = 0; i < 9; i++) _files[$"icons/f{i}.png"] = Png(padding: 120 * 1024);
        string Icons(int count) => string.Join(",", Enumerable.Range(0, count).Select(i => $$""" "i{{i}}": { "image": "icons/f{{i}}.png" } """));

        Loaded(Icons(8));
        ShouldBeRejected(Icons(9), "larger than 1048576 bytes together");
    }

    [AvaloniaFact]
    public void AllTheFilesTogether_AreLimitedInPixels()
    {
        for (var i = 0; i < 65; i++) _files[$"icons/f{i}.png"] = Png(256, 256);
        string Icons(int count) => string.Join(",", Enumerable.Range(0, count).Select(i => $$""" "i{{i}}": { "image": "icons/f{{i}}.png" } """));

        Loaded(Icons(64));
        ShouldBeRejected(Icons(65), "pixels together");
    }

    [AvaloniaTheory]
    [InlineData(""" "a": { "image": "icons/new.png", "glyph": "x" } """, "as well as")]
    [InlineData(""" "a": { "image": "icons/new.png", "paths": ["M0 0h4"] } """, "as well as")]
    [InlineData(""" "a": { "image": 5 } """, "must be a file name")]
    [InlineData(""" "a": { "image": {} } """, "must be a file name")]
    [InlineData(""" "a": { "image": { "dark": "icons/new.png" } } """, "must be a file name")]
    [InlineData(""" "a": { "image": { "dark": "icons/new.png", "light": 5 } } """, "isn't a string")]
    [InlineData(""" "a": { "image": "" } """, "icon \"a\"")]
    public void ABadImageField_IsRejected(string icons, string reason)
    {
        _files["icons/new.png"] = Png();

        ShouldBeRejected(icons, reason);
    }

    [AvaloniaFact]
    public void ABadImage_RejectsTheWholeSet()
    {
        _files["icons/new.png"] = Png();

        ShouldBeRejected(""" "good": { "image": "icons/new.png" }, "bad": { "image": "icons/missing.png" } """, "icon \"bad\"");
    }

    [AvaloniaFact]
    public void ThePresenter_DrawsTheImage_AtItsSize_AndSwapsItWithDarkAndLight()
    {
        _files["icons/d.png"] = Png();
        _files["icons/l.png"] = Png();
        IconLibrary.Use(Loaded(""" "tree.folder": { "image": { "dark": "icons/d.png", "light": "icons/l.png" } } """));
        var presenter = new IconPresenter { IconId = "tree.folder", Size = 22 };
        var window = new Window { Content = presenter, RequestedThemeVariant = ThemeVariant.Dark };
        window.Show();
        Dispatcher.UIThread.RunJobs();

        var dark = presenter.Child.Should().BeOfType<Image>().Subject;
        dark.Width.Should().Be(22);
        dark.Height.Should().Be(22);
        dark.Source.Should().NotBeNull();

        window.RequestedThemeVariant = ThemeVariant.Light;
        Dispatcher.UIThread.RunJobs();
        var light = presenter.Child.Should().BeOfType<Image>().Subject;
        light.Should().NotBeSameAs(dark, "switching to Light draws the Light file");
        light.Source.Should().NotBeSameAs(dark.Source);
    }

    [AvaloniaFact]
    public void ThePresenter_KeepsTheImagesColours_AndFadesItWhenDisabled()
    {
        _files["icons/new.png"] = Png();
        IconLibrary.Use(Loaded(""" "tree.folder": { "image": "icons/new.png" } """));
        var presenter = new IconPresenter { IconId = "tree.folder" };
        var window = new Window { Content = presenter, Foreground = Avalonia.Media.Brushes.Red };
        window.Show();
        Dispatcher.UIThread.RunJobs();

        presenter.Child!.Opacity.Should().Be(1);
        presenter.IsEnabled = false;
        Dispatcher.UIThread.RunJobs();
        presenter.Child.Opacity.Should().BeLessThan(1, "a disabled icon with its own colours is faded, as the others are");
    }

    [AvaloniaFact]
    public void AThemeFolder_WithImages_ShowsThem()
    {
        var themeFolder = Directory.CreateDirectory(Path.Combine(_folder, "pics")).FullName;
        Directory.CreateDirectory(Path.Combine(themeFolder, "icons"));
        File.WriteAllText(Path.Combine(themeFolder, "theme.json"), ThemeTestHost.Theme(dark: "", id: "pics", icons: "./icons.json"));
        File.WriteAllText(Path.Combine(themeFolder, "icons.json"),
            """{ "formatVersion": 1, "id": "pics", "icons": { "tree.folder": { "image": "icons/new.png" } } }""");
        File.WriteAllBytes(Path.Combine(themeFolder, "icons", "new.png"), Png());

        var theme = new InstalledThemes(_folder, ThemeTestHost.Base(), _logger).Load("pics");

        _logger.Entries.Should().BeEmpty();
        theme!.Icons!.Icons["tree.folder"].Image!.Dark.Size.Width.Should().Be(16);
    }

    [AvaloniaTheory]
    [InlineData(true)]
    [InlineData(false)]
    public void AThemeFolder_WhoseImageOrIconsFolderIsALink_IsRefusedItsIcons(bool linkTheFolder)
    {
        var elsewhere = Directory.CreateDirectory(Path.Combine(_folder, "elsewhere")).FullName;
        File.WriteAllBytes(Path.Combine(elsewhere, "new.png"), Png());
        var themeFolder = Directory.CreateDirectory(Path.Combine(_folder, "pics")).FullName;
        File.WriteAllText(Path.Combine(themeFolder, "theme.json"), ThemeTestHost.Theme(dark: "", id: "pics", icons: "./icons.json"));
        File.WriteAllText(Path.Combine(themeFolder, "icons.json"),
            """{ "formatVersion": 1, "id": "pics", "icons": { "tree.folder": { "image": "icons/new.png" } } }""");
        try
        {
            if (linkTheFolder) Directory.CreateSymbolicLink(Path.Combine(themeFolder, "icons"), elsewhere);
            else
            {
                Directory.CreateDirectory(Path.Combine(themeFolder, "icons"));
                File.CreateSymbolicLink(Path.Combine(themeFolder, "icons", "new.png"), Path.Combine(elsewhere, "new.png"));
            }
        }
        catch (Exception ex) when (ex is UnauthorizedAccessException or IOException or PlatformNotSupportedException)
        {
            // Windows only lets an administrator, or a user in developer mode, make a link.
            return;
        }

        var theme = new InstalledThemes(_folder, ThemeTestHost.Base(), _logger).Load("pics");

        theme.Should().NotBeNull("a theme whose icons can't be used gets the default ones, and keeps its colours");
        theme!.Icons.Should().BeNull();
        _logger.Entries.Should().Contain(e => e.Message.Contains("links aren't followed"));
    }
}
