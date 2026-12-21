using System.IO.Compression;
using System.Text;
using Avalonia.Headless.XUnit;
using AwesomeAssertions;
using PolyTerm.App.Surfaces.Terminal;
using PolyTerm.App.Themes;
using PolyTerm.ThemeCheck;
using Xunit;

namespace PolyTerm.App.Tests;

/// <summary>
/// The rules for terminal schemes in the PolyTerm-Themes repository, the zips and index that publish them, and the
/// app's reading of that index (issue #675).
/// </summary>
public sealed class SchemeCheckerTests : IDisposable
{
    private readonly string _root = Directory.CreateTempSubdirectory("polyterm-schemes-").FullName;
    private string Themes => Path.Combine(_root, "themes");
    private string Schemes => Path.Combine(_root, "schemes");
    private string Output => Path.Combine(_root, "out");

    public SchemeCheckerTests()
    {
        Directory.CreateDirectory(Themes);
        Directory.CreateDirectory(Schemes);
    }

    public void Dispose() => Directory.Delete(_root, recursive: true);

    private const string Licence = "The MIT License\n\nPermission is hereby granted...\n";
    private const string Ansi = """
        "#15161E", "#F7768E", "#9ECE6A", "#E0AF68", "#7AA2F7", "#BB9AF7", "#7DCFFF", "#A9B1D6",
        "#414868", "#F7768E", "#9ECE6A", "#E0AF68", "#7AA2F7", "#BB9AF7", "#7DCFFF", "#C0CAF5"
        """;

    /// <summary>Prism Dark's values (PolyTerm-Themes issue 13), unless changed.</summary>
    private static string SchemeJson(string id = "prism-dark", string name = "Prism Dark",
        string about = "\"author\": \"Someone\", \"license\": \"MIT\"", string foreground = "#C0CAF5", string background = "#1A1B26") => $$"""
        { "formatVersion": 1, "id": "{{id}}", "name": "{{name}}", {{about}},
          "colors": { "foreground": "{{foreground}}", "background": "{{background}}", "cursor": "#C0CAF5", "selection": "#33467C",
                      "ansi": [ {{Ansi}} ] } }
        """;

    private static string ThemeJson(string id, string name, string? suggested = null) => $$"""
        { "formatVersion": 1, "id": "{{id}}", "name": "{{name}}", "author": "Someone", "license": "MIT", "icons": "lucide",
          "variants": { "dark": { {{(suggested is null ? "" : $"\"suggestedTerminalScheme\": {suggested}")}} } } }
        """;

    /// <summary>A scheme's folder, with a licence file unless <paramref name="license"/> is null.</summary>
    private string AddScheme(string id, string? json = null, string? license = Licence)
    {
        var path = Directory.CreateDirectory(Path.Combine(Schemes, id)).FullName;
        File.WriteAllText(Path.Combine(path, "scheme.json"), json ?? SchemeJson(id, name: "Scheme " + id));
        if (license is not null) File.WriteAllText(Path.Combine(path, "LICENSE.txt"), license);
        return path;
    }

    private string AddTheme(string id, string? json = null)
    {
        var path = Directory.CreateDirectory(Path.Combine(Themes, id)).FullName;
        File.WriteAllText(Path.Combine(path, "theme.json"), json ?? ThemeJson(id, "Theme " + id));
        File.WriteAllText(Path.Combine(path, "LICENSE.txt"), Licence);
        return path;
    }

    private IReadOnlyList<(string Name, IReadOnlyList<string> Problems)> Check() =>
        ThemeChecker.Check(Themes, ThemeTestHost.Base(), Schemes);

    /// <summary>The problems of the one scheme in the folder.</summary>
    private IReadOnlyList<string> Problems() =>
        Check().Where(result => result.Name.StartsWith("schemes/", StringComparison.Ordinal)).Should().ContainSingle().Which.Problems;

    [AvaloniaFact]
    public void GoodSchemes_AreChecked_WithTheThemes()
    {
        AddTheme("prism", ThemeJson("prism", "Prism", suggested: "\"Prism Dark\""));
        AddScheme("prism-dark", SchemeJson());
        AddScheme("prism-light", SchemeJson("prism-light", "Prism Light", foreground: "#4C4F69", background: "#EFF1F5"));

        var results = Check();

        results.Select(result => result.Name).Should().Equal("prism", "schemes/prism-dark", "schemes/prism-light");
        results.Should().OnlyContain(result => result.Problems.Count == 0);
        // The same, with only the schemes' folder looked at, and without any.
        ThemeChecker.Check(Themes, ThemeTestHost.Base()).Should().ContainSingle().Which.Problems.Should().ContainSingle()
            .Which.Should().Contain("Prism Dark");
    }

    [AvaloniaTheory]
    [InlineData("\"author\": \"Someone\"", "license")]
    [InlineData("\"author\": \"Someone\", \"license\": \"GPL-2.0\"", "license")]
    [InlineData("\"license\": \"MIT\"", "author")]
    [InlineData("\"author\": \"Someone\", \"license\": \"MIT\", \"colours\": {}", "colours")]
    public void WhatTheSchemeSaysAboutItself_IsRequired_AndNothingUnknownIsAllowed(string about, string expected) =>
        Problems(about).Should().ContainSingle().Which.Should().Contain(expected);

    private IReadOnlyList<string> Problems(string about)
    {
        AddScheme("mine", SchemeJson("mine", about: about));
        return Problems();
    }

    [AvaloniaFact]
    public void ANameThatIsJustTheId_IsAProblem()
    {
        AddScheme("mine", SchemeJson("mine", name: "mine"));
        Problems().Should().ContainSingle().Which.Should().Contain("name");
    }

    [AvaloniaFact]
    public void TheLicenseFile_IsRequired_AndHasToBePlainText()
    {
        AddScheme("none", license: null);
        Problems().Should().ContainSingle().Which.Should().Contain("LICENSE.txt");
        Directory.Delete(Path.Combine(Schemes, "none"), recursive: true);

        AddScheme("escape", license: "MIT\u001b[2J");
        Problems().Should().ContainSingle().Which.Should().Contain("control");
        Directory.Delete(Path.Combine(Schemes, "escape"), recursive: true);

        var bom = AddScheme("bom");
        File.WriteAllBytes(Path.Combine(bom, "LICENSE.txt"), [.. Encoding.UTF8.GetPreamble(), .. Encoding.UTF8.GetBytes(Licence)]);
        Problems().Should().ContainSingle().Which.Should().Contain("control or invisible");
    }

    [AvaloniaFact]
    public void OtherFiles_AreProblems()
    {
        var path = AddScheme("extra");
        File.WriteAllText(Path.Combine(path, "run.sh"), "");
        Problems().Should().ContainSingle().Which.Should().Contain("run.sh");
        File.Delete(Path.Combine(path, "run.sh"));

        Directory.CreateDirectory(Path.Combine(path, "more"));
        Problems().Should().ContainSingle().Which.Should().Contain("more");
    }

    [AvaloniaFact]
    public void TheIdMustBeTheFoldersName_AndAFolderId()
    {
        AddScheme("folder-name", SchemeJson("other-id"));
        Problems().Should().ContainSingle().Which.Should().Contain("other-id");
        Directory.Delete(Path.Combine(Schemes, "folder-name"), recursive: true);

        AddScheme("Upper", SchemeJson("Upper"));
        Problems().Should().ContainSingle().Which.Should().Contain("ID");
    }

    [AvaloniaFact]
    public void SchemeJson_MustFitTheIndex_AndBePlainUtf8()
    {
        var big = AddScheme("big", SchemeJson("big", name: "Big", about: $"\"author\": \"Someone\", \"license\": \"MIT\", \"x\": \"{new string('x', ThemeIndex.MaxSchemeJsonBytes)}\""));
        Problems().Should().ContainSingle().Which.Should().Contain("most that Browse lists");
        Directory.Delete(big, recursive: true);

        var bom = AddScheme("bom", SchemeJson("bom", name: "Bom"));
        File.WriteAllBytes(Path.Combine(bom, "scheme.json"), [.. Encoding.UTF8.GetPreamble(), .. Encoding.UTF8.GetBytes(SchemeJson("bom", name: "Bom"))]);
        Problems().Should().ContainSingle().Which.Should().Contain("byte order mark");
    }

    [AvaloniaTheory]
    [InlineData("C0CAF5", "foreground")]
    [InlineData("#C0CAF580", "foreground")]
    public void ColoursTheAppWouldRefuse_AreProblems(string foreground, string expected)
    {
        AddScheme("mine", SchemeJson("mine", name: "Mine", foreground: foreground));
        Problems().Should().ContainSingle().Which.Should().Contain(expected);
    }

    [AvaloniaTheory]
    [InlineData("#777777", "#888888")]
    [InlineData("#C0CAF5", "#FFFFFF")]
    public void TextThatIsHardToRead_IsAProblem(string foreground, string background)
    {
        AddScheme("faint", SchemeJson("faint", name: "Faint", foreground: foreground, background: background));
        Problems().Should().ContainSingle().Which.Should().Contain("contrast").And.Contain("4.5:1");
    }

    [AvaloniaFact]
    public void TheContrastFigure_IsWcagAaForText_AndTheFigureItself_Passes()
    {
        SchemeChecker.MinContrast.Should().Be(4.5);
        // #767676 on white is the lightest grey that WCAG AA allows on white: 4.54:1.
        AddScheme("grey", SchemeJson("grey", name: "Grey", foreground: "#767676", background: "#FFFFFF"));
        Problems().Should().BeEmpty();
        Directory.Delete(Path.Combine(Schemes, "grey"), recursive: true);

        AddScheme("greyer", SchemeJson("greyer", name: "Greyer", foreground: "#777777", background: "#FFFFFF"));
        Problems().Should().ContainSingle().Which.Should().Contain("4.48:1");
    }

    [AvaloniaFact]
    public void TheBuiltInSchemes_AgainstTheContrastFigure()
    {
        // The tool doesn't check the built-in schemes; this records which of them it would refuse. Solarized Light's
        // text is the palette's own base00 on base3, which its author chose for a soft look: 4.13:1.
        var below = TerminalColorScheme.BuiltIn
            .Where(scheme => ColorContrast.Ratio(scheme.Foreground, scheme.Background) < SchemeChecker.MinContrast)
            .Select(scheme => scheme.Name);

        below.Should().Equal("Solarized Light");
    }

    [AvaloniaFact]
    public void NamesAreUnique_AndNotABuiltInSchemesName()
    {
        AddScheme("a", SchemeJson("a", name: "Same"));
        AddScheme("b", SchemeJson("b", name: "same"));
        AddScheme("c", SchemeJson("c", name: "nord"));
        Directory.CreateDirectory(Path.Combine(Schemes, "d"));
        File.WriteAllText(Path.Combine(Schemes, "stray.txt"), "");

        var results = Check().ToDictionary(result => result.Name, result => result.Problems);

        results["schemes/a"].Should().BeEmpty();
        results["schemes/b"].Should().ContainSingle().Which.Should().Contain("the scheme in a");
        results["schemes/c"].Should().ContainSingle().Which.Should().Contain("a built-in scheme");
        results["schemes/d"].Should().NotBeEmpty();
        results["schemes/stray.txt"].Should().ContainSingle().Which.Should().Contain("Only scheme folders");
    }

    [AvaloniaFact]
    public void ASchemeWithAThemesId_IsAProblem_BecauseBothZipsAreCalledTheSame()
    {
        AddTheme("shared");
        AddScheme("shared");

        var results = Check().ToDictionary(result => result.Name, result => result.Problems);

        results["shared"].Should().BeEmpty();
        results["schemes/shared"].Should().ContainSingle().Which.Should().Contain("theme's");
    }

    [AvaloniaFact]
    public void Links_AreProblems()
    {
        // Making a link needs a privilege on Windows.
        if (OperatingSystem.IsWindows()) return;
        var real = AddScheme("real");
        Directory.CreateSymbolicLink(Path.Combine(Schemes, "linked"), real);
        var file = Directory.CreateDirectory(Path.Combine(Schemes, "linked-file")).FullName;
        File.CreateSymbolicLink(Path.Combine(file, "scheme.json"), Path.Combine(real, "scheme.json"));
        File.WriteAllText(Path.Combine(file, "LICENSE.txt"), Licence);

        var results = Check().ToDictionary(result => result.Name, result => result.Problems);

        results["schemes/real"].Should().BeEmpty();
        results["schemes/linked"].Should().ContainSingle().Which.Should().Contain("link");
        results["schemes/linked-file"].Should().ContainSingle().Which.Should().Contain("plain file");
    }

    [AvaloniaTheory]
    [InlineData("\"No Such Scheme\"", false)]
    [InlineData("\"Prism Dark\"", true)]
    [InlineData("\"prism dark\"", false)]
    [InlineData("\"Nord\"", true)]
    [InlineData("\"nord\"", false)]
    public void ASuggestedScheme_MustBeBuiltIn_OrInTheSchemesFolder(string suggested, bool good)
    {
        AddScheme("prism-dark", SchemeJson());
        AddTheme("mine", ThemeJson("mine", "Mine", suggested));

        var problems = Check().Single(result => result.Name == "mine").Problems;

        if (good) problems.Should().BeEmpty();
        else problems.Should().ContainSingle().Which.Should().Contain("suggestedTerminalScheme").And.Contain("neither a built-in terminal scheme nor one in the schemes folder");
    }

    [AvaloniaFact]
    public void ASuggestedScheme_OfEitherVariant_IsChecked_AndWithoutSchemesOnlyBuiltInOnesPass()
    {
        AddTheme("mine", """
            { "formatVersion": 1, "id": "mine", "name": "Mine", "author": "Someone", "license": "MIT", "icons": "lucide",
              "variants": { "dark": { "suggestedTerminalScheme": "Dracula" }, "light": { "suggestedTerminalScheme": "Prism Light" } } }
            """);

        ThemeChecker.Check(Themes, ThemeTestHost.Base()).Should().ContainSingle()
            .Which.Problems.Should().ContainSingle().Which.Should().Contain("light variant").And.Contain("Prism Light");
    }

    [AvaloniaFact]
    public void TheSizeCap_CountsSchemesWithThemes()
    {
        AddTheme("a");
        var path = AddScheme("b");
        // Not a file a scheme may hold, but the size is counted whatever it is.
        File.WriteAllBytes(Path.Combine(path, "screenshot.bin"), new byte[25 * 1024 * 1024]);

        var results = Check();

        results.Select(result => result.Name).Should().Equal("a", "schemes/b", "All the themes and schemes together");
        results[^1].Problems.Should().ContainSingle().Which.Should().Contain("They take 25 MiB");
    }

    // The published files.

    private (ThemeIndex? Index, IReadOnlyList<(string Name, IReadOnlyList<string> Problems)> Results) Publish(string tag = "index-abc123") =>
        ThemePublisher.Publish(Themes, Output, tag, ThemeTestHost.Base(), Schemes);

    [AvaloniaFact]
    public void GoodSchemes_AreInTheIndex_WithTheirZipsFilesAndHashes()
    {
        AddTheme("prism", ThemeJson("prism", "Prism", suggested: "\"Prism Dark\""));
        AddScheme("prism-dark", SchemeJson());
        AddScheme("prism-light", SchemeJson("prism-light", "Prism Light", foreground: "#4C4F69", background: "#EFF1F5"));

        var (index, results) = Publish();

        results.Should().OnlyContain(result => result.Problems.Count == 0);
        index.Should().NotBeNull();
        index!.Format.Should().Be(1);
        index.Themes.Select(theme => theme.Id).Should().Equal("prism");
        index.Schemes.Select(scheme => scheme.Id).Should().Equal("prism-dark", "prism-light");
        Directory.GetFiles(Output).Select(Path.GetFileName).Should().BeEquivalentTo("index.json", "prism.zip", "prism-dark.zip", "prism-light.zip");

        foreach (var scheme in index.Schemes)
        {
            scheme.Zip.Name.Should().Be(scheme.Id + ".zip");
            scheme.SchemeJson.Should().Be(File.ReadAllText(Path.Combine(Schemes, scheme.Id, "scheme.json")));
            scheme.Files.Select(file => file.Name).Should().Equal("scheme.json", "LICENSE.txt");
            foreach (var file in scheme.Files)
            {
                var bytes = File.ReadAllBytes(Path.Combine(Schemes, scheme.Id, file.Name));
                file.Size.Should().Be(bytes.Length);
                file.Sha256.Should().Be(ThemeIndex.Hash(bytes));
            }
            var zip = File.ReadAllBytes(Path.Combine(Output, scheme.Zip.Name));
            scheme.Zip.Size.Should().Be(zip.Length);
            scheme.Zip.Sha256.Should().Be(ThemeIndex.Hash(zip));
        }
    }

    [AvaloniaFact]
    public void TheSchemeZip_HoldsOnlyTheTwoFiles_AndTheSchemeInItLoads()
    {
        AddTheme("prism");
        AddScheme("prism-dark", SchemeJson());
        Publish();

        using var archive = ZipFile.OpenRead(Path.Combine(Output, "prism-dark.zip"));
        archive.Entries.Select(entry => entry.FullName).Should().Equal("scheme.json", "LICENSE.txt");
        archive.Entries.Should().OnlyContain(entry => entry.LastWriteTime.DateTime == new DateTime(2000, 1, 1));
        using var json = archive.GetEntry("scheme.json")!.Open();
        var scheme = TerminalSchemeLoader.Load(json, "prism-dark.zip", new ListLogger());

        scheme.Should().NotBeNull();
        scheme!.Name.Should().Be("Prism Dark");
        scheme.Background.Should().Be(Avalonia.Media.Color.Parse("#1A1B26"));
    }

    [AvaloniaFact]
    public void TheSameSchemes_GiveTheSameFiles()
    {
        AddTheme("prism");
        AddScheme("prism-dark", SchemeJson());
        Publish();
        var zip = File.ReadAllBytes(Path.Combine(Output, "prism-dark.zip"));
        var index = File.ReadAllBytes(Path.Combine(Output, "index.json"));
        Directory.Delete(Output, recursive: true);

        Publish();

        File.ReadAllBytes(Path.Combine(Output, "prism-dark.zip")).Should().Equal(zip);
        File.ReadAllBytes(Path.Combine(Output, "index.json")).Should().Equal(index);
    }

    [AvaloniaFact]
    public void TheIndexOnDisk_IsTheOneTheAppReads_WithItsSchemes()
    {
        AddTheme("prism");
        AddScheme("prism-dark", SchemeJson());
        var (index, _) = Publish();

        var read = ThemeIndex.Parse(File.ReadAllBytes(Path.Combine(Output, "index.json")));

        read.Should().BeEquivalentTo(index);
        read.Schemes.Should().ContainSingle();
        read.FindScheme("prism-dark")!.Zip.Name.Should().Be("prism-dark.zip");
        read.FindScheme("nothing").Should().BeNull();
    }

    [AvaloniaFact]
    public void WithoutSchemes_TheIndexIsTheOneItAlwaysWas_WithNoSchemesList()
    {
        AddTheme("prism");
        Publish();
        var withFolder = File.ReadAllBytes(Path.Combine(Output, "index.json"));
        Directory.Delete(Output, recursive: true);
        ThemePublisher.Publish(Themes, Output, "index-abc123", ThemeTestHost.Base());

        File.ReadAllBytes(Path.Combine(Output, "index.json")).Should().Equal(withFolder);
        Encoding.UTF8.GetString(withFolder).Should().NotContain("schemes");
        ThemeIndex.Parse(withFolder).Schemes.Should().BeEmpty();
    }

    [AvaloniaFact]
    public void ABadScheme_WritesNothing()
    {
        AddTheme("prism");
        AddScheme("good");
        AddScheme("bad", SchemeJson("bad", name: "Bad", about: "\"author\": \"Someone\", \"license\": \"GPL-2.0\""));

        var (index, results) = Publish();

        index.Should().BeNull();
        results.Single(result => result.Name == "schemes/bad").Problems.Should().NotBeEmpty();
        results.Single(result => result.Name == "schemes/good").Problems.Should().BeEmpty();
        Directory.Exists(Output).Should().BeFalse();
    }

    // The app's reading of the index.

    private static byte[] Json(Func<string, string>? change = null)
    {
        var good = $$"""
            { "format": 1, "tag": "index-abc",
              "themes": [ { "id": "plum", "themeJson": "{}", "ownIcons": false,
                "zip": { "name": "plum.zip", "size": 100, "sha256": "{{new string('a', 64)}}" },
                "files": [ { "name": "theme.json", "size": 2, "sha256": "{{new string('b', 64)}}" } ] } ],
              "schemes": [ { "id": "prism-dark", "schemeJson": "{}",
                "zip": { "name": "prism-dark.zip", "size": 100, "sha256": "{{new string('d', 64)}}" },
                "files": [ { "name": "scheme.json", "size": 2, "sha256": "{{new string('e', 64)}}" },
                           { "name": "LICENSE.txt", "size": 9, "sha256": "{{new string('f', 64)}}" } ] } ] }
            """;
        return Encoding.UTF8.GetBytes(change is null ? good : change(good));
    }

    [Fact]
    public void AnIndexWithSchemes_IsRead_AndOneWithoutThemHasNone()
    {
        var index = ThemeIndex.Parse(Json());

        index.Themes.Should().ContainSingle().Which.Id.Should().Be("plum");
        var scheme = index.Schemes.Should().ContainSingle().Which;
        scheme.Id.Should().Be("prism-dark");
        scheme.SchemeJson.Should().Be("{}");
        scheme.Files.Select(file => file.Name).Should().Equal("scheme.json", "LICENSE.txt");

        var older = ThemeIndex.Parse(Json(json => json[..json.IndexOf("\"schemes\"", StringComparison.Ordinal)].TrimEnd().TrimEnd(',') + "}"));
        older.Themes.Should().ContainSingle();
        older.Schemes.Should().BeEmpty();
    }

    [Theory]
    [InlineData("\"id\": \"prism-dark\"", "\"id\": \"Prism\"", "bad ID")]
    [InlineData("\"name\": \"prism-dark.zip\"", "\"name\": \"other.zip\"", "wrong name")]
    [InlineData("\"name\": \"scheme.json\"", "\"name\": \"theme.json\"", "isn't one a scheme installs")]
    [InlineData("\"name\": \"LICENSE.txt\"", "\"name\": \"icons/a.png\"", "isn't one a scheme installs")]
    [InlineData("\"schemeJson\": \"{}\"", "\"schemeJson\": 5", "isn't text")]
    [InlineData("\"schemes\": [", "\"schemes\": {} , \"x\": [", "isn't a list")]
    public void ABadSchemeList_IsRefused(string from, string to, string why)
    {
        var act = () => ThemeIndex.Parse(Json(json => json.Replace(from, to)));

        act.Should().Throw<InvalidDataException>().Which.Message.Should().Contain(why);
    }

    [Fact]
    public void ASchemeWithoutSchemeJson_OrWithAThemesId_IsRefused()
    {
        var none = () => ThemeIndex.Parse(Json(json => json.Replace(
            $"{{ \"name\": \"scheme.json\", \"size\": 2, \"sha256\": \"{new string('e', 64)}\" }},", "")));
        none.Should().Throw<InvalidDataException>().Which.Message.Should().Contain("no scheme.json");

        // Both zips would be plum.zip.
        var same = () => ThemeIndex.Parse(Json(json => json.Replace("prism-dark", "plum")));
        same.Should().Throw<InvalidDataException>().Which.Message.Should().Contain("same ID");
    }

    [Fact]
    public void ASchemeListedTwice_OrTooLarge_IsRefused()
    {
        var twice = () => ThemeIndex.Parse(Json(json =>
        {
            var start = json.IndexOf("{ \"id\": \"prism-dark\"", StringComparison.Ordinal);
            var end = json.LastIndexOf(']');
            return json.Insert(end, ", " + json[start..end].TrimEnd());
        }));
        twice.Should().Throw<InvalidDataException>().Which.Message.Should().Contain("twice");

        var big = () => ThemeIndex.Parse(Json(json => json.Replace("\"schemeJson\": \"{}\"", $"\"schemeJson\": \"{new string('x', ThemeIndex.MaxSchemeJsonBytes + 1)}\"")));
        big.Should().Throw<InvalidDataException>().Which.Message.Should().Contain("larger");
    }
}
