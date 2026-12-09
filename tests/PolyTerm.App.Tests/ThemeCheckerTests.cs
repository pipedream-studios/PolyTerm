using Avalonia.Headless.XUnit;
using AwesomeAssertions;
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

    private string Add(string id, string json, string? icons = null)
    {
        var path = Directory.CreateDirectory(Path.Combine(_folder, id)).FullName;
        File.WriteAllText(Path.Combine(path, "theme.json"), json);
        if (icons is not null) File.WriteAllText(Path.Combine(path, "icons.json"), icons);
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
