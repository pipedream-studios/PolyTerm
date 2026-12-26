using System.Text;
using Avalonia.Headless.XUnit;
using AwesomeAssertions;
using PolyTerm.App.Themes;
using PolyTerm.ThemeCheck;
using Xunit;

namespace PolyTerm.App.Tests;

/// <summary>The index the themes repository publishes for Browse, and the tool that builds it (issue #628).</summary>
public sealed class ThemeIndexTests : IDisposable
{
    private readonly string _root = Directory.CreateTempSubdirectory("polyterm-index-").FullName;
    private string Themes => Path.Combine(_root, "themes");
    private string Output => Path.Combine(_root, "out");

    public ThemeIndexTests() => Directory.CreateDirectory(Themes);

    public void Dispose() => Directory.Delete(_root, recursive: true);

    private const string Licence = "The MIT License\n\nPermission is hereby granted...\n";
    private const string Svg = """<svg xmlns="http://www.w3.org/2000/svg" viewBox="0 0 24 24"><rect width="24" height="24" fill="#336699"/></svg>""";

    private static string ThemeJson(string id, string name, string icons = "lucide") => $$"""
        { "formatVersion": 1, "id": "{{id}}", "name": "{{name}}", "author": "Someone", "license": "MIT", "icons": "{{icons}}",
          "variants": { "dark": { } } }
        """;

    /// <summary>A theme's folder, with a licence file.</summary>
    private string Add(string id, string? json = null, string? icons = null, params (string Name, string Text)[] images)
    {
        var path = Directory.CreateDirectory(Path.Combine(Themes, id)).FullName;
        File.WriteAllText(Path.Combine(path, "theme.json"), json ?? ThemeJson(id, "Theme " + id));
        File.WriteAllText(Path.Combine(path, "LICENSE.txt"), Licence);
        if (icons is not null) File.WriteAllText(Path.Combine(path, "icons.json"), icons);
        if (images.Length > 0) Directory.CreateDirectory(Path.Combine(path, "icons"));
        foreach (var (name, text) in images) File.WriteAllText(Path.Combine(path, "icons", name), text);
        return path;
    }

    private (ThemeIndex? Index, IReadOnlyList<(string Name, IReadOnlyList<string> Problems)> Results) Publish(string tag = "index-abc123") =>
        ThemePublisher.Publish(Themes, Output, tag, ThemeTestHost.Base());

    private static string Icons(params string[] files) =>
        $$"""{ "formatVersion": 1, "id": "own", "icons": { {{string.Join(", ", files.Select((file, i) => $"\"{(i == 0 ? "tree.folder" : "action.recording.toggle")}\": {{ \"image\": \"icons/{file}\" }}"))}} } }""";

    [AvaloniaFact]
    public void GoodThemes_AreInTheIndex_WithTheirFilesAndHashes()
    {
        Add("plain", ThemeJson("plain", "Plain Theme"));
        Add("pictures", ThemeJson("pictures", "Pictures", icons: "./icons.json"), Icons("a.svg", "b.svg"), ("a.svg", Svg), ("b.svg", Svg + "\n"));

        var (index, results) = Publish();

        results.Should().OnlyContain(result => result.Problems.Count == 0);
        index.Should().NotBeNull();
        index!.Format.Should().Be(ThemeIndex.CurrentFormat);
        index.Tag.Should().Be("index-abc123");
        index.Themes.Select(theme => theme.Id).Should().Equal("pictures", "plain");

        var plain = index.Find("plain")!;
        plain.OwnIcons.Should().BeFalse();
        plain.Files.Select(file => file.Name).Should().Equal("theme.json", "LICENSE.txt");
        plain.ThemeJson.Should().Be(File.ReadAllText(Path.Combine(Themes, "plain", "theme.json")));

        var pictures = index.Find("pictures")!;
        pictures.OwnIcons.Should().BeTrue();
        pictures.Files.Select(file => file.Name).Should().Equal("theme.json", "icons.json", "LICENSE.txt", "icons/a.svg", "icons/b.svg");
        foreach (var theme in index.Themes)
        {
            foreach (var file in theme.Files)
            {
                var bytes = File.ReadAllBytes(Path.Combine(Themes, theme.Id, file.Name));
                file.Size.Should().Be(bytes.Length);
                file.Sha256.Should().Be(ThemeIndex.Hash(bytes));
            }
            var zip = File.ReadAllBytes(Path.Combine(Output, theme.Zip.Name));
            theme.Zip.Size.Should().Be(zip.Length);
            theme.Zip.Sha256.Should().Be(ThemeIndex.Hash(zip));
        }
    }

    [AvaloniaFact]
    public void TheIndexOnDisk_IsTheOneTheAppReads()
    {
        Add("plain");
        var (index, _) = Publish();

        var read = ThemeIndex.Parse(File.ReadAllBytes(Path.Combine(Output, "index.json")));

        read.Should().BeEquivalentTo(index);
    }

    [AvaloniaFact]
    public void TheZip_IsOneTheAppImports_WithItsImages()
    {
        Add("pictures", ThemeJson("pictures", "Pictures", icons: "./icons.json"), Icons("a.svg"), ("a.svg", Svg));
        Publish();

        using var zip = File.OpenRead(Path.Combine(Output, "pictures.zip"));
        var package = ThemePackage.Read(zip, "pictures.zip", ThemeTestHost.Base(), new ListLogger());

        package.Theme.Should().NotBeNull();
        package.Theme!.Id.Should().Be("pictures");
        package.Images.Keys.Should().Equal("icons/a.svg");
        package.LicenseText.Should().Be(Licence);
    }

    [AvaloniaFact]
    public void TheSameThemes_GiveTheSameFiles()
    {
        Add("pictures", ThemeJson("pictures", "Pictures", icons: "./icons.json"), Icons("a.svg"), ("a.svg", Svg));
        Publish();
        var first = File.ReadAllBytes(Path.Combine(Output, "pictures.zip"));
        Directory.Delete(Output, recursive: true);

        Publish();

        File.ReadAllBytes(Path.Combine(Output, "pictures.zip")).Should().Equal(first);
    }

    [AvaloniaFact]
    public void ABadTheme_WritesNothing()
    {
        Add("good");
        Add("bad", ThemeJson("bad", "Bad").Replace("\"MIT\"", "\"GPL-2.0\""));

        var (index, results) = Publish();

        index.Should().BeNull();
        results.Single(result => result.Name == "bad").Problems.Should().NotBeEmpty();
        Directory.Exists(Output).Should().BeFalse();
    }

    [AvaloniaFact]
    public void TheOutputFolder_MustBeEmpty_TheTagAPlainOne_AndTheThemesAFolderOfThem()
    {
        Add("good");
        Directory.CreateDirectory(Output);
        File.WriteAllText(Path.Combine(Output, "old.zip"), "x");
        Publish().Results.Single().Problems.Should().ContainSingle().Which.Should().Contain("empty");
        File.Delete(Path.Combine(Output, "old.zip"));

        Publish("../escape").Results.Single().Problems.Should().ContainSingle().Which.Should().Contain("tag");
        Publish("with space").Index.Should().BeNull();

        ThemePublisher.Publish(Path.Combine(Themes, "good"), Output, "index-1", ThemeTestHost.Base())
            .Results.Single().Problems.Should().ContainSingle().Which.Should().Contain("folder of theme folders");
        Directory.EnumerateFileSystemEntries(Output).Should().BeEmpty();
    }

    [AvaloniaFact]
    public void ThemeJson_MustFitTheIndex_AndBePlainUtf8()
    {
        var padded = ThemeJson("big", "Big").Replace("\"variants\"", $"\"description\": \"{new string('x', ThemeIndex.MaxThemeJsonBytes)}\", \"variants\"");
        Add("big", padded);
        var path = Add("bom", ThemeJson("bom", "Bom"));
        File.WriteAllBytes(Path.Combine(path, "theme.json"), [.. Encoding.UTF8.GetPreamble(), .. Encoding.UTF8.GetBytes(ThemeJson("bom", "Bom"))]);

        var (index, results) = Publish();

        index.Should().BeNull();
        var problems = results.ToDictionary(result => result.Name, result => result.Problems);
        problems["big"].Should().Contain(problem => problem.Contains("most that Browse lists"));
        problems["bom"].Should().Contain(problem => problem.Contains("byte order mark"));
    }

    private static byte[] Json(Func<string, string>? change = null)
    {
        var good = $$"""
            { "format": 1, "tag": "index-abc", "themes": [ { "id": "plum", "themeJson": "{}", "ownIcons": false,
              "zip": { "name": "plum.zip", "size": 100, "sha256": "{{new string('a', 64)}}" },
              "files": [ { "name": "theme.json", "size": 2, "sha256": "{{new string('b', 64)}}" },
                         { "name": "icons/a.png", "size": 9, "sha256": "{{new string('c', 64)}}" } ] } ] }
            """;
        return Encoding.UTF8.GetBytes(change is null ? good : change(good));
    }

    [Fact]
    public void AGoodIndex_IsRead()
    {
        var index = ThemeIndex.Parse(Json());

        index.Tag.Should().Be("index-abc");
        index.Themes.Should().ContainSingle().Which.Files.Select(file => file.Name).Should().Equal("theme.json", "icons/a.png");
    }

    [Theory]
    [InlineData("\"format\": 1", "\"format\": 2", "update PolyTerm")]
    [InlineData("\"format\": 1", "\"format\": 0", "format number")]
    [InlineData("\"index-abc\"", "\"../x\"", "tag")]
    [InlineData("\"id\": \"plum\"", "\"id\": \"Plum\"", "bad ID")]
    [InlineData("\"id\": \"plum\"", "\"id\": \"polyterm\"", "built-in")]
    [InlineData("\"name\": \"plum.zip\"", "\"name\": \"other.zip\"", "wrong name")]
    [InlineData("\"size\": 100", "\"size\": 0", "between")]
    [InlineData("\"size\": 100", "\"size\": 99999999999", "between")]
    [InlineData(" \"sha256\": \"aaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaa\"", " \"sha256\": \"AAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAA\"", "SHA-256")]
    [InlineData("\"name\": \"icons/a.png\"", "\"name\": \"icons/../a.png\"", "isn't one a theme installs")]
    [InlineData("\"name\": \"icons/a.png\"", "\"name\": \"run.sh\"", "isn't one a theme installs")]
    [InlineData("\"name\": \"icons/a.png\"", "\"name\": \"theme.json\"", "twice")]
    [InlineData("\"ownIcons\": false", "\"ownIcons\": \"no\"", "own icons")]
    [InlineData("\"themeJson\": \"{}\"", "\"themeJson\": 5", "isn't text")]
    [InlineData("\"themes\": [", "\"themes\": {} , \"x\": [", "isn't a list")]
    [InlineData("\"themeJson\": \"{}\"", "\"themeJson\": \"\\ud800\"", "isn't JSON")] // Half a surrogate pair (issue #770).
    public void ABadIndex_IsRefused(string from, string to, string why)
    {
        var act = () => ThemeIndex.Parse(Json(json => json.Replace(from, to)));

        act.Should().Throw<InvalidDataException>().Which.Message.Should().Contain(why);
    }

    [Fact]
    public void AThemeWithoutThemeJson_ATwiceListedTheme_AndNonsense_AreRefused()
    {
        var noTheme = () => ThemeIndex.Parse(Json(json => json.Replace("\"name\": \"theme.json\"", "\"name\": \"LICENSE.txt\"")));
        noTheme.Should().Throw<InvalidDataException>().Which.Message.Should().Contain("no theme.json");

        var twice = () => ThemeIndex.Parse(Json(json =>
        {
            var start = json.IndexOf("{ \"id\"", StringComparison.Ordinal);
            var theme = json[start..json.LastIndexOf(']')].TrimEnd();
            return json.Insert(json.LastIndexOf(']'), ", " + theme);
        }));
        twice.Should().Throw<InvalidDataException>().Which.Message.Should().Contain("twice");

        var notJson = () => ThemeIndex.Parse("<html>"u8);
        notJson.Should().Throw<InvalidDataException>();
        var notAnObject = () => ThemeIndex.Parse("[]"u8);
        notAnObject.Should().Throw<InvalidDataException>();
    }

    [Fact]
    public void AnIndexTooLarge_OrWithTooLargeAThemeFile_IsRefused()
    {
        var huge = () => ThemeIndex.Parse(new byte[ThemeIndex.MaxBytes + 1]);
        huge.Should().Throw<InvalidDataException>().Which.Message.Should().Contain("larger");

        var big = () => ThemeIndex.Parse(Json(json => json.Replace("\"themeJson\": \"{}\"", $"\"themeJson\": \"{new string('x', ThemeIndex.MaxThemeJsonBytes + 1)}\"")));
        big.Should().Throw<InvalidDataException>().Which.Message.Should().Contain("larger");
    }

    [Fact]
    public void ControlCharactersInTheIndex_AreNotQuotedInMessages()
    {
        var act = () => ThemeIndex.Parse(Json(json => json.Replace("\"id\": \"plum\"", "\"id\": \"a\\nb::error::x\"")));

        act.Should().Throw<InvalidDataException>().Which.Message.Should().NotContain("\n");
    }
}
