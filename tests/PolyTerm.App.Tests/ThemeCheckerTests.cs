using System.Buffers.Binary;
using System.IO.Compression;
using System.Text;
using Avalonia.Headless.XUnit;
using AwesomeAssertions;
using PolyTerm.App.Icons;
using PolyTerm.ThemeCheck;
using Xunit;

namespace PolyTerm.App.Tests;

/// <summary>The rules for themes in the PolyTerm-Themes repository (<see cref="ThemeChecker"/>, issue #563).</summary>
public sealed class ThemeCheckerTests : IDisposable
{
    private readonly string _folder = Directory.CreateTempSubdirectory("polyterm-check-").FullName;

    public void Dispose() => Directory.Delete(_folder, recursive: true);

    private static string Theme(string id, string name = "A Name", string about = "\"author\": \"Someone\", \"license\": \"MIT\"",
        string icons = "lucide", string dark = "") => $$"""
        { "formatVersion": 1, "id": "{{id}}", "name": "{{name}}", {{about}}, "icons": "{{icons}}", "variants": { "dark": { {{dark}} } } }
        """;

    /// <summary>A theme's folder, with a licence file unless <paramref name="license"/> is null.</summary>
    private string Add(string id, string json, string? icons = null, string? license = "The MIT License\n\nPermission is hereby granted...\n")
    {
        var path = Directory.CreateDirectory(Path.Combine(_folder, id)).FullName;
        File.WriteAllText(Path.Combine(path, "theme.json"), json);
        if (icons is not null) File.WriteAllText(Path.Combine(path, "icons.json"), icons);
        if (license is not null) File.WriteAllText(Path.Combine(path, "LICENSE.txt"), license);
        return path;
    }

    /// <summary>An icons.json that gives each of <paramref name="files"/> to an icon, starting with the folder's.</summary>
    private static string ImageIcons(params string[] files)
    {
        string[] ids = ["tree.folder", "action.recording.toggle"];
        var icons = string.Join(", ", files.Select((file, i) => $"\"{ids[i]}\": {{ \"image\": \"icons/{file}\" }}"));
        return $$"""{ "formatVersion": 1, "id": "own", "icons": { {{icons}} } }""";
    }

    private const string Svg = """<svg xmlns="http://www.w3.org/2000/svg" viewBox="0 0 24 24"><rect width="24" height="24" fill="#336699"/></svg>""";

    /// <summary>A real, small PNG: every row black, so it unpacks to <c>height * (1 + width * 4)</c> bytes.</summary>
    private static byte[] Png(int side = 16, bool rgba = true)
    {
        var raw = new byte[side * (1 + side * (rgba ? 4 : 1))];
        var pixels = new MemoryStream();
        using (var zlib = new ZLibStream(pixels, CompressionLevel.Optimal, leaveOpen: true)) zlib.Write(raw);
        var header = new byte[13];
        BinaryPrimitives.WriteUInt32BigEndian(header, (uint)side);
        BinaryPrimitives.WriteUInt32BigEndian(header.AsSpan(4), (uint)side);
        header[8] = 8;
        header[9] = (byte)(rgba ? 6 : 0);
        var file = new MemoryStream();
        file.Write([0x89, (byte)'P', (byte)'N', (byte)'G', 0x0D, 0x0A, 0x1A, 0x0A]);
        Chunk(file, "IHDR", header);
        Chunk(file, "IDAT", pixels.ToArray());
        Chunk(file, "IEND", []);
        return file.ToArray();
    }

    private static void Chunk(Stream file, string type, byte[] data)
    {
        var length = new byte[4];
        BinaryPrimitives.WriteUInt32BigEndian(length, (uint)data.Length);
        var body = Encoding.ASCII.GetBytes(type).Concat(data).ToArray();
        var crc = new byte[4];
        BinaryPrimitives.WriteUInt32BigEndian(crc, PngCheck.Crc(body));
        file.Write(length);
        file.Write(body);
        file.Write(crc);
    }

    /// <summary>A theme with image icons: <paramref name="files"/> are written to <c>icons/</c>, and the first two named by icons.json.</summary>
    private string AddWithImages(string id, params (string Name, byte[] Bytes)[] files)
    {
        var path = Add(id, Theme(id, icons: "./icons.json"), ImageIcons(files.Take(2).Select(file => file.Name).ToArray()));
        Directory.CreateDirectory(Path.Combine(path, "icons"));
        foreach (var (name, bytes) in files) File.WriteAllBytes(Path.Combine(path, "icons", name), bytes);
        return path;
    }

    private static string Icons(string id) =>
        $$"""{ "formatVersion": 1, "id": "own", "icons": { "{{id}}": { "paths": ["M1 1h2"] } } }""";

    private static IReadOnlyList<string> Problems(string path) =>
        ThemeChecker.Check(path, ThemeTestHost.Base()).Should().ContainSingle().Which.Problems;

    [AvaloniaFact]
    public void GoodThemes_HaveNoProblems_OnTheirOwnOrTogether()
    {
        var own = Add("own-icons", Theme("own-icons", icons: "./icons.json"), Icons("tree.folder"));
        Add("plain", Theme("plain", name: "Plain Theme"));

        Problems(own).Should().BeEmpty();
        Problems(own + Path.DirectorySeparatorChar).Should().BeEmpty();
        var all = ThemeChecker.Check(_folder, ThemeTestHost.Base());
        all.Select(r => r.Name).Should().Equal("own-icons", "plain");
        all.Should().OnlyContain(r => r.Problems.Count == 0);
    }

    [AvaloniaTheory]
    [InlineData("\"author\": \"Someone\"", "license")]
    [InlineData("\"author\": \"Someone\", \"license\": \"GPL-2.0\"", "license")]
    [InlineData("\"license\": \"MIT\"", "author")]
    [InlineData("\"author\": \"Someone\", \"license\": \"MIT\", \"colours\": {}", "colours")]
    public void WhatTheThemeSaysAboutItself_IsRequired_AndNothingUnknownIsAllowed(string about, string expected) =>
        Problems(Add("mine", Theme("mine", about: about))).Should().ContainSingle().Which.Should().Contain(expected);

    [AvaloniaTheory]
    [InlineData("\"colors\": { \"Fluent.Typo\": \"#123456\" }", "Fluent.Typo")]
    [InlineData("\"colors\": { \"Fluent.ChromeBackground\": \"#FFFFFF\" }", "contrast")]
    [InlineData("\"suggestedTerminalScheme\": \"No Such Scheme\"", "No Such Scheme")]
    public void WhatTheAppWouldDrop_IsAProblem(string dark, string expected) =>
        Problems(Add("mine", Theme("mine", dark: dark))).Should().ContainSingle().Which.Should().Contain(expected);

    [AvaloniaFact]
    public void BadIds_Names_Icons_AndFiles_AreProblems()
    {
        Problems(Add("folder-name", Theme("other-id"))).Should().ContainSingle().Which.Should().Contain("other-id");
        Problems(Add("polyterm", Theme("polyterm"))).Should().ContainSingle().Which.Should().Contain("built-in");
        Problems(Add("no-name", Theme("no-name", name: "no-name"))).Should().ContainSingle().Which.Should().Contain("name");
        Problems(Add("icon-typo", Theme("icon-typo", icons: "./icons.json"), Icons("tree.foldr")))
            .Should().ContainSingle().Which.Should().Contain("tree.foldr");
        Problems(Add("unused-icons", Theme("unused-icons"), Icons("tree.folder")))
            .Should().ContainSingle().Which.Should().Contain("doesn't use it");

        var extra = Add("extra", Theme("extra"));
        File.WriteAllText(Path.Combine(extra, "run.sh"), "");
        Problems(extra).Should().ContainSingle().Which.Should().Contain("run.sh");
    }

    [AvaloniaFact]
    public void InAFolderOfThemes_NamesAreUnique_AndOnlyThemeFoldersBelong()
    {
        Add("a", Theme("a", name: "Same"));
        Add("b", Theme("b", name: "same"));
        Add("c", Theme("c", name: "PolyTerm"));
        Directory.CreateDirectory(Path.Combine(_folder, "d"));
        File.WriteAllText(Path.Combine(_folder, "stray.txt"), "");

        var results = ThemeChecker.Check(_folder, ThemeTestHost.Base()).ToDictionary(r => r.Name, r => r.Problems);

        results["a"].Should().BeEmpty();
        results["b"].Should().ContainSingle().Which.Should().Contain("the theme in a");
        results["c"].Should().ContainSingle().Which.Should().Contain("a built-in theme");
        results["d"].Should().ContainSingle();
        results["stray.txt"].Should().ContainSingle();
    }

    [AvaloniaTheory]
    [InlineData("MIT")]
    [InlineData("CC0-1.0")]
    [InlineData("MIT AND CC-BY-4.0")]
    [InlineData("ISC OR BSD-3-Clause OR Apache-2.0")]
    public void AcceptedLicenses_AloneOrJoined_AreGood(string license) =>
        Problems(Add("mine", Theme("mine", about: $"\"author\": \"Someone\", \"license\": \"{license}\""))).Should().BeEmpty();

    [AvaloniaTheory]
    [InlineData("GPL-3.0-only")]
    [InlineData("mit")]
    [InlineData("MIT,ISC")]
    [InlineData("MIT AND")]
    [InlineData("MIT ISC")]
    [InlineData("MIT WITH Classpath-exception-2.0")]
    [InlineData("(MIT)")]
    [InlineData("CC-BY-NC-4.0")]
    public void OtherLicenses_AreProblems(string license) =>
        Problems(Add("mine", Theme("mine", about: $"\"author\": \"Someone\", \"license\": \"{license}\"")))
            .Should().ContainSingle().Which.Should().Contain("license").And.Contain("CC-BY-4.0");

    [AvaloniaFact]
    public void TheLicenseFile_IsRequired_AndHasToBePlainText()
    {
        Problems(Add("none", Theme("none"), license: null)).Should().ContainSingle().Which.Should().Contain("LICENSE.txt");
        Problems(Add("empty", Theme("empty"), license: " \n\n")).Should().ContainSingle().Which.Should().Contain("empty");
        Problems(Add("long", Theme("long"), license: new string('a', 64 * 1024 + 1))).Should().ContainSingle().Which.Should().Contain("65537 bytes");
        Problems(Add("long-enough", Theme("long-enough"), license: new string('a', 64 * 1024))).Should().BeEmpty();
        Problems(Add("escape", Theme("escape"), license: "MIT\u001b[2J")).Should().ContainSingle().Which.Should().Contain("control");
        Problems(Add("hidden", Theme("hidden"), license: "MIT‮terces")).Should().ContainSingle().Which.Should().Contain("invisible");
        Problems(Add("tabs", Theme("tabs"), license: "MIT\r\n\tmore\n")).Should().BeEmpty();

        var bad = Add("not-utf8", Theme("not-utf8"));
        File.WriteAllBytes(Path.Combine(bad, "LICENSE.txt"), [0x4D, 0xFF, 0xFE]);
        Problems(bad).Should().ContainSingle().Which.Should().Contain("UTF-8");
    }

    [AvaloniaFact]
    public void ImageIcons_Png_AndSvg_AreGood()
    {
        var path = AddWithImages("pictures", ("folder.png", Png()), ("session.svg", Encoding.UTF8.GetBytes(Svg)));
        Problems(path).Should().BeEmpty();
        // As one of several themes too, which is how the repository runs the check.
        ThemeChecker.Check(_folder, ThemeTestHost.Base()).Should().ContainSingle().Which.Problems.Should().BeEmpty();
    }

    [AvaloniaFact]
    public void ImageFiles_NothingUses_AreProblems()
    {
        Problems(AddWithImages("spare", ("folder.png", Png()), ("session.svg", Encoding.UTF8.GetBytes(Svg)), ("spare.png", Png())))
            .Should().ContainSingle().Which.Should().Contain("icons/spare.png").And.Contain("isn't used");

        // An icons folder with no icons.json to use it.
        var plain = Add("no-json", Theme("no-json"));
        Directory.CreateDirectory(Path.Combine(plain, "icons"));
        File.WriteAllBytes(Path.Combine(plain, "icons", "a.png"), Png());
        Problems(plain).Should().ContainSingle().Which.Should().Contain("icons/a.png");
    }

    [AvaloniaFact]
    public void FoldersAndLinks_InTheIconsFolder_AreProblems()
    {
        var path = AddWithImages("odd", ("folder.png", Png()));
        Directory.CreateDirectory(Path.Combine(path, "icons", "more"));
        Problems(path).Should().ContainSingle().Which.Should().Contain("icons/more").And.Contain("folder");

        // Making a link needs a privilege on Windows.
        if (OperatingSystem.IsWindows()) return;
        var linked = AddWithImages("linked-image", ("folder.png", Png()));
        File.CreateSymbolicLink(Path.Combine(linked, "icons", "other.png"), Path.Combine(linked, "icons", "folder.png"));
        Problems(linked).Should().ContainSingle().Which.Should().Contain("icons/other.png").And.Contain("link");

        var folderLink = AddWithImages("linked-folder", ("folder.png", Png()));
        var real = Directory.CreateDirectory(Path.Combine(_folder, "elsewhere")).FullName;
        Directory.Delete(Path.Combine(folderLink, "icons"), recursive: true);
        Directory.CreateSymbolicLink(Path.Combine(folderLink, "icons"), real);
        ThemeChecker.Check(_folder, ThemeTestHost.Base()).First(r => r.Name == "linked-folder").Problems
            .Should().ContainSingle().Which.Should().Contain("icons").And.Contain("plain folder");
    }

    [AvaloniaFact]
    public void ImagesTheAppWouldRefuse_AreProblems()
    {
        // The loader refuses the set (and says so, and that the theme gets the default icons); an SVG it can't draw is found when the set is read.
        var missing = AddWithImages("missing", ("folder.png", Png()), ("session.svg", Encoding.UTF8.GetBytes(Svg)));
        File.Delete(Path.Combine(missing, "icons", "session.svg"));
        ShouldBeRefused(missing, "session.svg");
        ShouldBeRefused(AddWithImages("not-a-png", ("folder.png", Encoding.UTF8.GetBytes("hello, I am not a picture, honestly"))), "isn't a PNG");
        ShouldBeRefused(AddWithImages("too-big", ("folder.png", Png(side: 257))), "257");
        Problems(AddWithImages("scripted", ("folder.svg", Encoding.UTF8.GetBytes("""<svg xmlns="http://www.w3.org/2000/svg" viewBox="0 0 24 24"><script>alert(1)</script><foreignObject/></svg>""")))).Should().ContainSingle()
            .Which.Should().Contain("folder.svg");
    }

    [AvaloniaFact]
    public void ThemesOverTheImageLimit_AreProblems()
    {
        // 9 files of 120 KiB each is over a set's 1 MiB, though no file is over its own 128 KiB.
        var big = Encoding.UTF8.GetBytes(Svg + "<!--" + new string('x', 120 * 1024) + "-->");
        var path = AddWithImages("heavy", ("folder.svg", big));
        var ids = IconLibrary.BuiltIn.Values.First().Icons.Keys.Take(9).ToArray();
        for (var i = 0; i < ids.Length; i++) File.WriteAllBytes(Path.Combine(path, "icons", $"more{i}.svg"), big);
        var icons = string.Join(", ", ids.Select((id, i) => $"\"{id}\": {{ \"image\": \"icons/more{i}.svg\" }}"));
        File.WriteAllText(Path.Combine(path, "icons.json"), $$"""{ "formatVersion": 1, "id": "own", "icons": { {{icons}} } }""");
        File.Delete(Path.Combine(path, "icons", "folder.svg"));

        ShouldBeRefused(path, "larger than 1048576 bytes");
    }

    /// <summary>The loader's reason, then its note that the theme gets the default icons.</summary>
    private static void ShouldBeRefused(string path, string reason)
    {
        var problems = Problems(path);
        problems.Should().HaveCount(2);
        problems[0].Should().Contain(reason);
        problems[1].Should().Contain("default set");
    }

    [AvaloniaTheory]
    [InlineData("truncated", "is cut short")]
    [InlineData("damaged-pixels", "damaged")]
    [InlineData("no-pixels", "no pixels")]
    [InlineData("short-pixels", "fewer pixels")]
    [InlineData("after-end", "after its end")]
    [InlineData("two-parts", "in pieces")]
    [InlineData("unknown-critical", "FAKE")]
    public void APngThatDoesntDecode_IsAProblem(string kind, string expected)
    {
        var png = Png();
        // The header is 8 + 12 + 13 = 33 bytes long; then come the IDAT chunk and the 12 bytes of IEND.
        byte[] broken = kind switch
        {
            "truncated" => png[..^20],
            "damaged-pixels" => Corrupt(png, 41),
            "no-pixels" => Chunks(png, "IHDR", "IEND"),
            "short-pixels" => Png(side: 8) is var small ? ReplaceHeaderSide(small, 16) : [],
            "after-end" => [.. png, .. new byte[4]],
            "two-parts" => Chunks(png, "IHDR", "IDAT", "tEXt", "IDAT", "IEND"),
            "unknown-critical" => Chunks(png, "IHDR", "FAKE", "IDAT", "IEND"),
            _ => throw new ArgumentOutOfRangeException(nameof(kind)),
        };
        PngCheck.WhyNot(broken).Should().Contain(expected);
        PngCheck.WhyNot(png).Should().BeNull();
        Problems(AddWithImages("png-" + kind, ("folder.png", broken))).Should().ContainSingle().Which.Should().Contain("icons/folder.png").And.Contain(expected);
    }

    [AvaloniaFact]
    public void RealPngFiles_AreNotProblems()
    {
        // 38 files from a real encoder (resvg), as the goldens' reference pictures.
        var files = Directory.GetFiles(Path.Combine(AppContext.BaseDirectory, "SvgGoldens"), "*.png");
        files.Should().NotBeEmpty();
        foreach (var file in files) PngCheck.WhyNot(File.ReadAllBytes(file)).Should().BeNull(file);
    }

    [AvaloniaTheory]
    // The unpacked sizes are worked out by hand: a filter byte and the row's bits rounded up to bytes, for each row.
    [InlineData(16, 16, 0, 1, false, 16 * (1 + 2), false)]
    [InlineData(16, 16, 3, 4, false, 16 * (1 + 8), true)]
    [InlineData(5, 3, 2, 16, false, 3 * (1 + 30), false)]
    [InlineData(8, 8, 6, 8, true, 5 + 5 + 9 + 18 + 34 + 68 + 132, false)]
    // Adam7 skips a pass with no pixels in it: a 1 by 1 picture has only the first.
    [InlineData(1, 1, 6, 8, true, 5, false)]
    public void PngsOfEveryKind_AreRead_WhateverTheirSize(int width, int height, int colour, int depth, bool interlaced, int unpacked, bool palette)
    {
        PngCheck.WhyNot(Png(width, height, colour, depth, interlaced, unpacked, palette)).Should().BeNull();
        PngCheck.WhyNot(Png(width, height, colour, depth, interlaced, unpacked - 1, palette)).Should().Contain("fewer pixels");
        // More than needed is left alone: a decoder stops when it has the picture.
        PngCheck.WhyNot(Png(width, height, colour, depth, interlaced, unpacked + 1, palette)).Should().BeNull();
    }

    private static byte[] Png(int width, int height, int colour, int depth, bool interlaced, int unpacked, bool palette)
    {
        var pixels = new MemoryStream();
        using (var zlib = new ZLibStream(pixels, CompressionLevel.Optimal, leaveOpen: true)) zlib.Write(new byte[unpacked]);
        var header = new byte[13];
        BinaryPrimitives.WriteUInt32BigEndian(header, (uint)width);
        BinaryPrimitives.WriteUInt32BigEndian(header.AsSpan(4), (uint)height);
        header[8] = (byte)depth;
        header[9] = (byte)colour;
        header[12] = (byte)(interlaced ? 1 : 0);
        var file = new MemoryStream();
        file.Write([0x89, (byte)'P', (byte)'N', (byte)'G', 0x0D, 0x0A, 0x1A, 0x0A]);
        Chunk(file, "IHDR", header);
        if (palette) Chunk(file, "PLTE", new byte[3 * 16]);
        Chunk(file, "IDAT", pixels.ToArray());
        Chunk(file, "IEND", []);
        return file.ToArray();
    }

    /// <summary>The PNG's bytes with one flipped, which a checksum catches.</summary>
    private static byte[] Corrupt(byte[] png, int index)
    {
        var copy = png.ToArray();
        copy[index] ^= 0xFF;
        return copy;
    }

    /// <summary>The PNG with its header saying <paramref name="side"/> pixels, and the checksum written again, so only the size is wrong.</summary>
    private static byte[] ReplaceHeaderSide(byte[] png, uint side)
    {
        var copy = png.ToArray();
        BinaryPrimitives.WriteUInt32BigEndian(copy.AsSpan(16), side);
        BinaryPrimitives.WriteUInt32BigEndian(copy.AsSpan(20), side);
        BinaryPrimitives.WriteUInt32BigEndian(copy.AsSpan(29), PngCheck.Crc(copy.AsSpan(12, 17)));
        return copy;
    }

    /// <summary>A PNG made of the named kinds of chunk, taking each from <paramref name="png"/> (a new, empty one for a name it hasn't).</summary>
    private static byte[] Chunks(byte[] png, params string[] types)
    {
        var file = new MemoryStream();
        file.Write(png.AsSpan(0, 8));
        foreach (var type in types)
        {
            var position = 8;
            byte[]? found = null;
            while (position < png.Length && found is null)
            {
                var length = (int)BinaryPrimitives.ReadUInt32BigEndian(png.AsSpan(position));
                if (Encoding.ASCII.GetString(png, position + 4, 4) == type) found = png[position..(position + 12 + length)];
                position += 12 + length;
            }
            if (found is not null) file.Write(found);
            else Chunk(file, type, []);
        }
        return file.ToArray();
    }

    [AvaloniaFact]
    public void TheThemesTogether_AreHeldWellUnderTheRepositoryZipLimit()
    {
        ThemeChecker.MaxTotalBytes.Should().BeLessThan(PolyTerm.App.Themes.ThemeRepository.MaxZip * 3 / 4);

        Add("a", Theme("a", name: "Alpha"));
        var heavy = Add("b", Theme("b", name: "Beta"));
        // Not a file a theme may hold, but the size is counted whatever it is: this is what a large file costs everyone.
        File.WriteAllBytes(Path.Combine(heavy, "screenshot.bin"), new byte[25 * 1024 * 1024]);

        var results = ThemeChecker.Check(_folder, ThemeTestHost.Base());
        results.Select(r => r.Name).Should().Equal("a", "b", "All the themes together");
        results[^1].Problems.Should().ContainSingle().Which.Should().Contain("They take 25 MiB").And.Contain("most the repository holds is 20 MiB").And.Contain("32 MiB");
    }

    [AvaloniaFact]
    public void Links_AreProblems()
    {
        // Making a link needs a privilege on Windows.
        if (OperatingSystem.IsWindows()) return;
        var real = Add("real", Theme("real"));
        Directory.CreateSymbolicLink(Path.Combine(_folder, "linked"), real);
        var file = Directory.CreateDirectory(Path.Combine(_folder, "linked-file")).FullName;
        File.CreateSymbolicLink(Path.Combine(file, "theme.json"), Path.Combine(real, "theme.json"));

        var results = ThemeChecker.Check(_folder, ThemeTestHost.Base()).ToDictionary(r => r.Name, r => r.Problems);

        results["real"].Should().BeEmpty();
        results["linked"].Should().ContainSingle().Which.Should().Contain("link");
        results["linked-file"].Should().ContainSingle().Which.Should().Contain("plain file");
    }
}
