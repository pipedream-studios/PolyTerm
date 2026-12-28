using System.Buffers.Binary;
using System.IO.Compression;
using System.Text;
using Avalonia.Headless.XUnit;
using AwesomeAssertions;
using Microsoft.Extensions.Logging;
using PolyTerm.App.Icons;
using PolyTerm.App.Icons.Svg;
using PolyTerm.App.Import;
using PolyTerm.App.McpBridge;
using PolyTerm.App.Surfaces.Web;
using PolyTerm.App.Themes;
using PolyTerm.App.Updates;
using PolyTerm.Tests.Fuzzing;
using SkiaSharp;
using Xunit;

namespace PolyTerm.App.Tests;

/// <summary>
/// Damaged files and answers for the app's own parsers (issue #770). Each test says what its parser may do with one:
/// the exceptions it documents, or refusing the file with a reason. Anything else fails, with the input. How it works and
/// how to run it for longer: "Fuzzing the parsers" in docs/testing.md. Hand-made hostile SVG files are in
/// <see cref="SvgHostileFileTests"/>.
/// </summary>
public sealed class ParserFuzzTests(ITestOutputHelper output)
{
    private const string Svg = """
        <svg xmlns="http://www.w3.org/2000/svg" viewBox="0 0 24 24"><style>.a{fill:#369;stroke:currentColor}</style><rect class="a" width="24" height="24"/></svg>
        """;

    private const string Icons = """
        { "formatVersion": 1, "id": "own", "name": "Own", "viewBox": 24, "tabIcons": true, "style": { "mode": "stroke", "strokeWidth": 2 }, "icons": {
          "tree.folder": { "image": "icons/folder.png" },
          "tree.session": { "image": { "dark": "icons/dark.svg", "light": "icons/light.svg" } },
          "action.quit": { "paths": [ "M12 3v12", "m8 11 4 4 4-4", "M3 3 A 9 9 0 0 1 12 12 Z" ] },
          "action.copy": { "glyph": "C" } } }
        """;

    private static readonly string[] s_svgFolders = ["SvgCases", "SvgGoldens"];

    private static readonly string[] s_json =
    [
        "null", "true", "false", "{}", "[]", "{", "}", "[", "]", ",", ":", "\"\"", "\\ud800", "\\udc00", "\\u0000", "\\u202e", "\\", "\"", "\uFEFF", "1e999", "1.5",
        "\"formatVersion\": 1", "\"id\": \"x\"", "\"dark\"", "\"light\"", "\"icons\"",
    ];

    /// <summary>Without the carriage returns a checkout on Windows can add, so that every platform fuzzes the same samples.</summary>
    private static byte[] Bytes(string text) => Encoding.UTF8.GetBytes(text.ReplaceLineEndings("\n"));

    private static byte[] TextFile(string path) => Bytes(File.ReadAllText(path));

    private static MemoryStream Stream(byte[] bytes) => new(bytes, writable: false);

    /// <summary>The start of a 16 pixel PNG, which is all PolyTerm's own code reads of one.</summary>
    private static byte[] Png()
    {
        var bytes = new byte[41];
        byte[] start = [0x89, (byte)'P', (byte)'N', (byte)'G', 0x0D, 0x0A, 0x1A, 0x0A, 0, 0, 0, 13, (byte)'I', (byte)'H', (byte)'D', (byte)'R'];
        start.CopyTo(bytes, 0);
        BinaryPrimitives.WriteUInt32BigEndian(bytes.AsSpan(16), 16);
        BinaryPrimitives.WriteUInt32BigEndian(bytes.AsSpan(20), 16);
        return bytes;
    }

    private static byte[] Zip(CompressionLevel level, params (string Path, byte[] Contents)[] files)
    {
        var stream = new MemoryStream();
        using (var archive = new ZipArchive(stream, ZipArchiveMode.Create, leaveOpen: true))
        {
            foreach (var (path, contents) in files)
            {
                var entry = archive.CreateEntry(path, level);
                // The time is in the file, and every run has to have the same bytes.
                entry.LastWriteTime = new DateTimeOffset(2026, 1, 1, 0, 0, 0, TimeSpan.Zero);
                using var contentsStream = entry.Open();
                contentsStream.Write(contents);
            }
        }
        return stream.ToArray();
    }

    private static List<byte[]> TestThemes() =>
        [.. ThemeTestHost.TestThemeIds.Select(id => TextFile(Path.Combine(ThemeTestHost.TestThemesFolder(), id, "theme.json")))];

    private static string Scheme() => $$"""
        { "formatVersion": 1, "id": "mine", "name": "Mine", "author": "Someone", "license": "MIT", "description": "Mine.",
          "colors": { "foreground": "#ffffff", "background": "#000000", "cursor": "#ffffff", "selection": "#333333",
            "ansi": [ {{string.Join(", ", Enumerable.Repeat("\"#112233\"", TerminalSchemeLoader.AnsiCount))}} ] } }
        """;

    // ---- icons and themes ------------------------------------------------------------------------------

    /// <summary>A file is refused with <see cref="SvgRefusedException"/> and nothing else, or it can be drawn.</summary>
    [Fact]
    public void Svg_files()
    {
        var samples = s_svgFolders
            .SelectMany(folder => Directory.GetFiles(Path.Combine(AppContext.BaseDirectory, folder), "*.svg"))
            .OrderBy(Path.GetFileName, StringComparer.Ordinal).Select(TextFile).ToList();
        samples.Should().HaveCountGreaterThan(90);

        Fuzzer.Run("SVG files", samples, 40_000, bytes =>
        {
            SvgDocument document;
            try
            {
                document = SvgReader.Read("icons/fuzz.svg", bytes);
            }
            catch (SvgRefusedException)
            {
                return false;
            }
            using var surface = SKSurface.Create(new SKImageInfo(24, 24, SKColorType.Rgba8888, SKAlphaType.Premul));
            SvgPainter.Draw(surface.Canvas, document, new SKRect(0, 0, 24, 24), SKColors.Black).Should().BeOneOf(SvgDrawResult.Drawn, SvgDrawResult.OverBudget);
            return true;
        }, output,
        [
            "<g>", "</g>", "<use href=\"#a\"/>", "<mask id=\"a\">", "</mask>", "<clipPath id=\"a\">", "<filter id=\"a\">", "</filter>", "<style>", "</style>", "</svg>",
            " id=\"a\"", " mask=\"url(#a)\"", " filter=\"url(#a)\"", " clip-path=\"url(#a)\"", " fill=\"url(#a)\"", " transform=\"scale(0)\"", " transform=\"matrix(1e9 0 0 1e9 0 0)\"",
            " viewBox=\"0 0 0 0\"", " stroke-dasharray=\"0\"", " stroke-dasharray=\"0.0001 1e9\"", " d=\"M0 0A0 0 0 1 1 1e30 1e30\"", " d=\"\"", " style=\"fill:var(--a,#000)\"",
            "<feGaussianBlur stdDeviation=\"32\"/>", "<feMerge><feMergeNode/></feMerge>", "<feOffset in=\"b\" result=\"b\"/>", "<linearGradient id=\"a\" href=\"#a\">", "<!DOCTYPE svg>", "&a;", "&#0;", "<![CDATA[",
            "NaN", "%", "em", "e", "-", ".", "#", "\0", "\uFFFE",
        ], maxLength: 48 * 1024);
    }

    /// <summary>The loader never throws: a bad theme is null and the log says why.</summary>
    [AvaloniaFact]
    public void Theme_files()
    {
        var baseColors = ThemeTestHost.Base();
        // Fuzzer.Run runs on its own thread, so load the cached built-in icon sets on the UI thread first (issue #806).
        var builtInIcons = IconLibrary.BuiltIn;
        Fuzzer.Run("theme files", TestThemes(), 10_000, bytes =>
        {
            var log = new ListLogger();
            var theme = ThemeLoader.Load(Stream(bytes), "fuzz", () => Stream(Bytes(Icons)), builtInIcons, baseColors, log);
            if (theme is not null) return true;
            log.Warnings.Should().NotBeEmpty();
            return false;
        }, output, [.. s_json, "\"variants\"", "\"colors\"", "\"fonts\"", "\"family\"", "\"size\"", "\"iconColors\"", "./icons.json", "#", "#FFF", "#00000000"]);
    }

    /// <summary>The loader never throws, and never hangs in the path parser: a bad set is null and the log says why.</summary>
    [AvaloniaFact]
    public void Icon_sets()
    {
        const string Paths = """
            { "formatVersion": 1, "id": "own", "icons": {
              "action.quit": { "paths": [ "M12 3v12", "m8 11 4 4 4-4z", "M3 3 A 9 9 0 0 1 12 12 Z", "F1 M1 1c1 1 2 2 3 3s1 1 2 2q1 1 2 2t1 1zM4 4h1" ] },
              "action.copy": { "glyph": "C" } } }
            """;
        Fuzzer.Run("icon sets", [Bytes(Icons), Bytes(Paths)], 20_000, bytes =>
        {
            var log = new ListLogger();
            var set = IconSetLoader.Load(Stream(bytes), "fuzz", log, _ => Stream(Png()));
            if (set is not null) return true;
            log.Warnings.Should().NotBeEmpty();
            return false;
        }, output, [.. s_json, "\"paths\"", "\"glyph\"", "\"image\"", "\"style\"", "\"viewBox\"", "M0 0", "z", "Z", "z1", "z ", ",", "-", ".", "e", "F1", "a1 1 0 0 1 2 2", "1e999"]);
    }

    [Fact]
    public void Terminal_scheme_files()
    {
        Fuzzer.Run("terminal schemes", [Bytes(Scheme())], 20_000, bytes =>
        {
            var log = new ListLogger();
            var scheme = TerminalSchemeLoader.Load(Stream(bytes), "fuzz", log);
            if (scheme is not null)
            {
                scheme.Ansi.Should().HaveCount(TerminalSchemeLoader.AnsiCount);
                return true;
            }
            log.Warnings.Should().NotBeEmpty();
            return false;
        }, output, [.. s_json, "\"colors\"", "\"ansi\"", "#112233", "#"]);
    }

    /// <summary>A zip that is damaged itself, as well as what is in it. Refused with a reason, never an exception.</summary>
    [AvaloniaFact]
    public void Theme_and_scheme_packages()
    {
        var baseColors = ThemeTestHost.Base();
        // ThemePackage.Read reads IconLibrary.BuiltIn; load the cached sets on the UI thread before Fuzzer.Run's worker starts (issue #806).
        _ = IconLibrary.BuiltIn;
        var theme = Bytes(ThemeTestHost.Theme(dark: """ "colors": { "Fluent.ChromeBackground": "#202040" } """));
        (string, byte[])[] files = [("theme.json", theme), ("LICENSE.txt", Bytes("MIT"))];
        // Not compressed, so that the damage reaches the files' contents too.
        byte[][] samples =
        [
            Zip(CompressionLevel.NoCompression, files), Zip(CompressionLevel.Optimal, files),
            Zip(CompressionLevel.NoCompression, ("scheme.json", Bytes(Scheme())), ("LICENSE.txt", Bytes("MIT"))),
            Zip(CompressionLevel.Optimal, ("mine/scheme.json", Bytes(Scheme()))),
        ];

        Fuzzer.Run("theme packages", samples, 10_000, bytes =>
        {
            if (SchemePackage.IsSchemeZip(bytes))
            {
                var scheme = SchemePackage.Read(Stream(bytes), "fuzz.zip", new ListLogger());
                if (scheme.Scheme is null) scheme.Problems.Should().NotBeEmpty();
                return scheme.Scheme is not null;
            }
            var package = ThemePackage.Read(Stream(bytes), "fuzz.zip", baseColors, new ListLogger());
            if (package.Theme is null) package.Problems.Should().NotBeEmpty();
            package.Images.Keys.Should().OnlyContain(name => IconImageReader.WhyNotAName(name) == null);
            return package.Theme is not null;
        }, output, ["PK\u0001\u0002", "PK\u0003\u0004", "PK\u0005\u0006", "theme.json", "scheme.json", "icons/", "../", "\0\0\0\0"]);
    }

    [Fact]
    public void The_themes_index()
    {
        var hash = new string('a', 64);
        IndexFile[] files = [new("theme.json", 10, hash), new("icons.json", 10, hash), new("icons/new.png", 10, hash)];
        var index = new ThemeIndex(ThemeIndex.CurrentFormat, "index-1",
            [new IndexTheme("nord", "{}", false, new IndexZip("nord.zip", 100, hash), files), new IndexTheme("own", "{}", true, new IndexZip("own.zip", 100, hash), files)])
        {
            Schemes = [new IndexScheme("mine", Scheme(), new IndexZip("mine.zip", 100, hash), [new IndexFile("scheme.json", 10, hash)])],
        };

        Fuzzer.Run("themes index", [index.ToJson()], 20_000, bytes =>
        {
            try
            {
                var read = ThemeIndex.Parse(bytes);
                read.Themes.Select(t => t.Id).Should().OnlyHaveUniqueItems();
                return true;
            }
            catch (InvalidDataException)
            {
                return false;
            }
        }, output, [.. s_json, "\"themes\"", "\"schemes\"", "\"files\"", "\"zip\"", "\"size\"", "../", "icons/"]);
    }

    // ---- connection imports ----------------------------------------------------------------------------

    /// <summary>Folders come before what is in them, because saving needs that.</summary>
    private static void ShouldBeInOrder(ImportResult result)
    {
        var seen = new HashSet<Guid>();
        foreach (var profile in result.Profiles)
        {
            if (profile.ParentId is { } parent) seen.Should().Contain(parent);
            seen.Add(profile.Id).Should().BeTrue();
        }
    }

    /// <summary>The file is refused with a <see cref="FormatException"/>, or read as far as it makes sense.</summary>
    [Fact]
    public void MRemoteNg_files()
    {
        const string File = """
            <?xml version="1.0" encoding="utf-8"?>
            <Connections Name="Connections" ConfVersion="2.6">
              <Node Name="Folder" Type="Container" Hostname="10.0.0.1" Port="22" Username="alice" InheritPort="True">
                <Node Name="Server" Type="Connection" Protocol="SSH2" Hostname="10.0.0.2" Port="2222" InheritUsername="True" Password="8T0xN+tYMK56n7qEfT+8EvnRyZLHE/Fwars0CVA3adEUCH8hzkvtWIqvsFxeWkkieL+p3syA0/4JZZ6r2No4JqTwn8A=" />
                <Node Name="Desktop" Type="Connection" Protocol="RDP" Hostname="win" Port="3389" />
              </Node>
              <Node Name="Old" Type="Connection" Protocol="RAW" Hostname="h" />
            </Connections>
            """;
        Fuzzer.Run("mRemoteNG files", [Bytes(File)], 8000, bytes =>
        {
            try
            {
                ShouldBeInOrder(MRemoteNgImporter.Import(Stream(bytes)));
                return true;
            }
            catch (FormatException)
            {
                return false;
            }
        }, output,
        [
            "<Node>", "</Node>", "<Node Type=\"Container\">", "<Node Type=\"Connection\" Protocol=\"SSH2\"/>", " Password=\"AAAA\"", " Password=\"=\"", " Port=\"70000\"", " InheritHostname=\" true \"",
            "<!DOCTYPE a [<!ENTITY a \"aaaaaaaaaa\">]>", "&a;", "&#xD800;", "&#0;", "<!--", "-->", "<![CDATA[", "\0", "xmlns=\"x\"", "encoding=\"utf-16\"", "encoding=\"x\"",
        ]);
    }

    /// <summary>Every line that makes no sense is skipped, so this one never refuses a file.</summary>
    [Fact]
    public void MobaXterm_files()
    {
        const string File = """
            [Bookmarks]
            SubRep=
            ImgNum=41
            Server= #109#0%192.168.1.10%22%root%-1%-1%%-1%0%%-1%%0# %-1#-1
            [Bookmarks_1]
            SubRep=Work\Servers
            ImgNum=41
            Desktop= #91#4%win__PIPE__%3389%[loginuser]%0%-1%-1#MobaFont%10#0# #-1
            Folder= #91#99%x#-1
            [Misc]
            a=b
            """;
        Fuzzer.Run("MobaXterm files", [Bytes(File)], 20_000, bytes =>
        {
            ShouldBeInOrder(MobaXtermImporter.Import(Stream(bytes)));
            return true;
        }, output, ["[", "]", "[]", "=", "#", "%", "\\", "\\\\", "\n", "\r", "[Bookmarks_2]\n", "SubRep=", "SubRep=\\\n", "SubRep=a\\\\b\n", "__DBLQUO__", "a= #1#0%h\n"]);
    }

    // ---- downloads --------------------------------------------------------------------------------------

    /// <summary>GitHub's answer about the newest release, and its notes, which the update window draws.</summary>
    [Fact]
    public void The_newest_release_and_its_notes()
    {
        const string Notes = """
            ## Highlights in v1.5.0

            - **Themes** can have [their own icons](https://example.com/a_(b) "title"), see `docs/themes.md`
              and more
                - Nested \*bullet\*
            ### Smaller things
            ```
            code
            ```
            <!-- hidden -->
            ![A picture](https://example.com/a.png)
            ## Behind the scenes
            """;
        var answer = System.Text.Json.JsonSerializer.SerializeToUtf8Bytes(new
        {
            tag_name = "v1.5.0-beta.1+abc",
            body = Notes,
            assets = new[] { new { name = "PolyTerm-1.5.0-osx-arm64.dmg", state = "uploaded" }, new { name = "a", state = "new" } },
        });

        Fuzzer.Run("newest release", [answer], 20_000, bytes =>
        {
            try
            {
                var release = LatestRelease.Parse(bytes);
                release.Version.CompareTo(ReleaseVersion.Parse(release.Version.ToString())).Should().Be(0);
                release.IsFor("osx-arm64");
                return true;
            }
            catch (InvalidDataException)
            {
                return false;
            }
        }, output, [.. s_json, "\"tag_name\"", "\"assets\"", "\"body\"", "v1.2.3", "-0.a", "+"]);

        Fuzzer.Run("release notes", [Bytes(Notes)], 8000, bytes =>
        {
            var blocks = ReleaseHighlights.Parse(Encoding.UTF8.GetString(bytes));
            blocks.SelectMany(b => b.Runs).Should().OnlyContain(run => run.Link == null || run.Link.Scheme == Uri.UriSchemeHttps);
            return blocks.Count > 0;
        }, output, ["## Highlights\n", "**", "`", "```\n", "[", "](", ")", "![", "[a](https://b)", "[a](javascript:b)", "[a](https://u@b)", "\\", "<!--", "-->", "- ", "\t", "#", "\r", "\u2028"]);
    }

    // ---- what a session's program or page sends ----------------------------------------------------------

    /// <summary>The marker PolyTerm looks for in a session's output, which the program on the other end can write too.</summary>
    [Fact]
    public void Shell_markers()
    {
        const string Token = "abcd1234";
        var suffix = ShellSentinel.Wrap("ls", ShellKind.Posix, Token).Suffix;
        Fuzzer.Run("shell markers", [Bytes($"$ ls{suffix}\na.txt\n__PT_{Token}_0__\n"), Bytes($"__PT_SH_{Token}_3.7/\n")], 20_000, bytes =>
        {
            var lines = Encoding.UTF8.GetString(bytes).Split('\n');
            _ = ShellSentinel.ParseProbe(lines, Token);
            if (!ShellSentinel.TryFindMarker(lines, Token, out _, out var line, out var before)) return false;
            _ = ShellSentinel.CleanOutput(lines, line, before, suffix, Token).ToList();
            return true;
        }, output, [$"__PT_{Token}_", $"__PT_{Token}_-1__", "__", $"__PT_SH_{Token}_", "/", "\"", "\n", suffix]);
    }

    /// <summary>The text MCP clients read: no escapes left in it, and never more than the limits.</summary>
    [Fact]
    public void Output_for_MCP_clients()
    {
        byte[][] samples =
        [
            Bytes("\u001b[?2004h\u001b]0;me@host: ~\u0007\u001b[01;32mme@host\u001b[00m:~$ ls\na.txt\n"),
            Bytes("one\u001b[8;1Htwo\u001b[10;1H\u001b(B\u001bP1$r0m\u001b\\three\u001b[H\u001b[2J"),
        ];
        Fuzzer.Run("output for MCP clients", samples, 20_000, bytes =>
        {
            var buffer = new TerminalOutputBuffer();
            buffer.Append(bytes.AsMemory(0, bytes.Length / 2));
            buffer.Append(bytes.AsMemory(bytes.Length / 2));
            string[] lines = [.. buffer.GetRecentLines(int.MaxValue), buffer.PendingLine];
            lines.Should().OnlyContain(line => line.Length <= TerminalOutputBuffer.MaxLineLength && !line.Contains('\u001b') && !line.Contains('\u0007'));
            return true;
        }, output, ["\u001b", "\u001b[", "\u001b[H", "\u001b[5;5H", "\u001b[d", "\u001b]", "\u001bP", "\u001b\\", "\u0007", ";", "H", "\n", "\r"]);
    }

    /// <summary>A web page chooses its title.</summary>
    [Fact]
    public void Web_page_titles()
    {
        Fuzzer.Run("web page titles", [Bytes("=My page"), Bytes("\"=My \\\"page\\\"\""), Bytes("\"=\\u00e9\"")], 20_000, bytes =>
        {
            try
            {
                return WebPageTitle.Decode(Encoding.UTF8.GetString(bytes)).Length > 0;
            }
            catch (System.Text.Json.JsonException)
            {
                return false;
            }
        }, output, ["\"", "=", "\\", "\\u", "\\n", "\"=", "\\ud83c"]);
    }
}
