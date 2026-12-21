using System.Text;
using Avalonia.Media;
using AwesomeAssertions;
using PolyTerm.App.Surfaces.Terminal;
using PolyTerm.App.Themes;
using Xunit;

namespace PolyTerm.App.Tests;

/// <summary>Installed terminal colour schemes (issue #673): the loader's refusals and limits, the folder, and the scheme list.</summary>
public sealed class TerminalSchemeTests : IDisposable
{
    private readonly string _folder = Path.Combine(Path.GetTempPath(), "polyterm-schemes-" + Guid.NewGuid().ToString("N"));
    private readonly ListLogger _logger = new();

    public void Dispose()
    {
        if (Directory.Exists(_folder)) Directory.Delete(_folder, recursive: true);
    }

    private static readonly string[] s_ansi =
    [
        "#15161E", "#F7768E", "#9ECE6A", "#E0AF68", "#7AA2F7", "#BB9AF7", "#7DCFFF", "#A9B1D6",
        "#414868", "#F7768E", "#9ECE6A", "#E0AF68", "#7AA2F7", "#BB9AF7", "#7DCFFF", "#C0CAF5",
    ];

    /// <summary>A scheme record for other tests, as an installed one would be.</summary>
    internal static TerminalColorScheme Scheme(string name, string id = "test") =>
        new(name, Colors.White, Colors.Black, Colors.White, Colors.Gray, Enumerable.Repeat(Colors.Red, 16).ToArray()) { Id = id };

    /// <summary>A whole <c>scheme.json</c>, with <paramref name="extra"/> fields at the top and <paramref name="colors"/> in place of the usual ones.</summary>
    private static string Json(string id = "prism-dark", string? name = "Prism Dark", string extra = "", string? colors = null,
        string? ansi = null)
    {
        ansi ??= string.Join(", ", s_ansi.Select(c => $"\"{c}\""));
        colors ??= $$""" "foreground": "#C0CAF5", "background": "#1A1B26", "cursor": "#C0CAF5", "selection": "#33467C", "ansi": [ {{ansi}} ] """;
        var nameField = name is null ? "" : $"\"name\": {System.Text.Json.JsonSerializer.Serialize(name)},";
        return $$"""{ "formatVersion": 1, "id": "{{id}}", {{nameField}} {{extra}} "colors": { {{colors}} } }""";
    }

    private TerminalColorScheme? Load(string json) =>
        TerminalSchemeLoader.Load(new MemoryStream(Encoding.UTF8.GetBytes(json)), "test", _logger);

    private void Install(string folderName, string? json, string? license = null)
    {
        var path = Directory.CreateDirectory(Path.Combine(_folder, folderName)).FullName;
        if (json is not null) File.WriteAllText(Path.Combine(path, InstalledSchemes.SchemeFile), json);
        if (license is not null) File.WriteAllText(Path.Combine(path, ThemeLicense.FileName), license);
    }

    private InstalledSchemes Installed() => new(_folder, _logger);

    // ─── The loader ───────────────────────────────────────────────────────

    [Fact]
    public void AWholeScheme_Loads_WithItsColoursInOrder()
    {
        var scheme = Load(Json(extra: """ "author": "Someone", "license": "MIT", "description": "Night colours.", """))!;

        scheme.Should().NotBeNull();
        scheme.Id.Should().Be("prism-dark");
        scheme.Name.Should().Be("Prism Dark");
        scheme.Author.Should().Be("Someone");
        scheme.License.Should().Be("MIT");
        scheme.Description.Should().Be("Night colours.");
        scheme.IsBuiltIn.Should().BeFalse();
        scheme.Foreground.Should().Be(Color.Parse("#C0CAF5"));
        scheme.Background.Should().Be(Color.Parse("#1A1B26"));
        scheme.Cursor.Should().Be(Color.Parse("#C0CAF5"));
        scheme.Selection.Should().Be(Color.Parse("#33467C"));
        scheme.Ansi.Should().Equal(s_ansi.Select(Color.Parse));
        _logger.Messages.Should().BeEmpty();
    }

    [Fact]
    public void WithNoName_TheIdIsItsName()
    {
        Load(Json(name: null))!.Name.Should().Be("prism-dark");
    }

    [Fact]
    public void UnknownSections_AreIgnored_WithALogLine()
    {
        Load(Json(extra: """ "palette2": 1, """))!.Should().NotBeNull();
        _logger.Messages.Should().ContainSingle(m => m.Contains("\"palette2\" isn't used"));
    }

    [Theory]
    [InlineData("""{ "formatVersion": 2, "id": "x", "colors": {} }""", "formatVersion must be 1")]
    [InlineData("""[1, 2]""", "it isn't a JSON object")]
    [InlineData("""{ "formatVersion": 1, "colors": {} }""", "it has no id")]
    [InlineData("""{ "formatVersion": 1, "id": "x" }""", "it has no \"colors\" object")]
    [InlineData("""not json""", "rejected")]
    public void AFileThatIsntAScheme_IsRefused(string json, string reason)
    {
        Load(json).Should().BeNull();
        _logger.Warnings.Should().ContainSingle(m => m.Contains("rejected") && m.Contains(reason));
    }

    [Theory]
    [InlineData("foreground")]
    [InlineData("background")]
    [InlineData("cursor")]
    [InlineData("selection")]
    public void AMissingColour_RefusesTheWholeScheme(string missing)
    {
        var colors = string.Join(", ", TerminalSchemeLoader.NamedColors.Where(c => c != missing).Select(c => $"\"{c}\": \"#101010\""))
                     + ", \"ansi\": [" + string.Join(", ", s_ansi.Select(c => $"\"{c}\"")) + "]";

        Load(Json(colors: colors)).Should().BeNull();
        _logger.Warnings.Should().ContainSingle(m => m.Contains($"colors.{missing} is missing"));
    }

    [Theory]
    [InlineData("#FFF")]
    [InlineData("#FF00FF80")]
    [InlineData("red")]
    [InlineData("#GG0000")]
    [InlineData("12")]
    public void AColourThatIsntRrggbb_RefusesTheWholeScheme(string color)
    {
        Load(Json(colors: $$""" "foreground": "{{color}}", "background": "#000000", "cursor": "#FFFFFF", "selection": "#333333", "ansi": [ {{string.Join(", ", s_ansi.Select(c => $"\"{c}\""))}} ] """))
            .Should().BeNull();
        _logger.Warnings.Should().ContainSingle(m => m.Contains("colors.foreground"));
    }

    [Theory]
    [InlineData(15)]
    [InlineData(17)]
    [InlineData(0)]
    public void AnAnsiListThatIsntSixteen_IsRefused(int count)
    {
        Load(Json(ansi: string.Join(", ", Enumerable.Repeat("\"#101010\"", count)))).Should().BeNull();
        _logger.Warnings.Should().ContainSingle(m => m.Contains("colors.ansi must be a list of 16"));
    }

    [Fact]
    public void ABadAnsiColour_IsRefused_ByItsPlace()
    {
        Load(Json(ansi: string.Join(", ", s_ansi.Select((c, i) => i == 9 ? "\"pink\"" : $"\"{c}\"")))).Should().BeNull();
        _logger.Warnings.Should().ContainSingle(m => m.Contains("colors.ansi[9]"));
    }

    [Theory]
    [InlineData("Prism\u0007Dark")]
    [InlineData("Prism\u200EDark")]
    [InlineData("Prism\u2028Dark")]
    [InlineData(" Prism Dark")]
    [InlineData("   ")]
    public void ANameThatIsntPlainText_RefusesTheScheme(string name)
    {
        // The name is what settings store, so a bad one isn't quietly swapped for the ID.
        Load(Json(name: name)).Should().BeNull();
        _logger.Warnings.Should().ContainSingle(m => m.Contains("rejected"));
    }

    [Fact]
    public void AnOverlongName_RefusesTheScheme()
    {
        Load(Json(name: new string('a', TerminalSchemeLoader.MaxNameLength + 1))).Should().BeNull();
    }

    [Fact]
    public void BadAboutText_IsDropped_NotTheScheme()
    {
        var scheme = Load(Json(extra: $$""" "author": "A\u202EB", "license": 5, "description": "{{new string('d', TerminalSchemeLoader.MaxDescriptionLength + 1)}}", """))!;

        scheme.Should().NotBeNull();
        scheme.Author.Should().BeNull();
        scheme.License.Should().BeNull();
        scheme.Description.Should().BeNull();
        _logger.Warnings.Should().HaveCount(3).And.OnlyContain(m => m.Contains("ignored"));
    }

    [Fact]
    public void AFileOverTheLimit_IsRefused_WithoutReadingItAll()
    {
        var json = Json(extra: $$""" "padding": "{{new string('x', TerminalSchemeLoader.MaxFileBytes)}}", """);

        Load(json).Should().BeNull();
        _logger.Warnings.Should().ContainSingle(m => m.Contains($"larger than {TerminalSchemeLoader.MaxFileBytes} bytes"));
    }

    [Fact]
    public void DeepNesting_IsRefused()
    {
        Load(Json(extra: """ "deep": { "a": { "b": { "c": { "d": 1 } } } }, """)).Should().BeNull();
    }

    [Fact]
    public void AByteOrderMark_IsAllowed()
    {
        var bytes = new byte[] { 0xEF, 0xBB, 0xBF }.Concat(Encoding.UTF8.GetBytes(Json())).ToArray();

        TerminalSchemeLoader.Load(new MemoryStream(bytes), "test", _logger).Should().NotBeNull();
    }

    // ─── Installed schemes ────────────────────────────────────────────────

    [Fact]
    public void WithNoFolder_ThereAreNone()
    {
        Installed().Load().Should().BeEmpty();
        _logger.Messages.Should().BeEmpty();
    }

    [Fact]
    public void InstalledSchemes_Load_ByName()
    {
        Install("zeta", Json("zeta", "Alpha Scheme"));
        Install("alpha", Json("alpha", "Zeta Scheme"));
        Install(".git", null);

        Installed().Load().Select(s => s.Name).Should().Equal("Alpha Scheme", "Zeta Scheme");
        _logger.Messages.Should().BeEmpty("a folder starting with a dot is nobody's scheme");
    }

    [Fact]
    public void ASchemeWhoseIdIsntItsFolder_IsRefused()
    {
        Install("other", Json("prism-dark"));

        Installed().Load().Should().BeEmpty();
        _logger.Warnings.Should().ContainSingle(m => m.Contains("isn't its folder's name"));
    }

    [Theory]
    [InlineData("Upper")]
    [InlineData("con")]
    [InlineData("has space")]
    public void AFolderThatIsntAnId_IsRefused(string folderName)
    {
        Install(folderName, Json(folderName));

        Installed().Load().Should().BeEmpty();
        _logger.Warnings.Should().ContainSingle(m => m.Contains("rejected"));
    }

    [Fact]
    public void AFolderWithNoSchemeFile_IsRefused()
    {
        Install("empty", null);

        Installed().Load().Should().BeEmpty();
        _logger.Warnings.Should().ContainSingle(m => m.Contains("no scheme.json"));
    }

    [Fact]
    public void ASchemeWithABuiltInName_IsLeftOut()
    {
        Install("my-dracula", Json("my-dracula", "dracula"));

        Installed().Load().Should().BeEmpty();
        _logger.Warnings.Should().ContainSingle(m => m.Contains("a built-in scheme is called"));
    }

    [Fact]
    public void TwoSchemesWithOneName_KeepTheFirstByFolder()
    {
        Install("b-copy", Json("b-copy", "Prism Dark"));
        Install("a-first", Json("a-first", "PRISM DARK"));

        var schemes = Installed().Load();

        schemes.Should().ContainSingle().Which.Id.Should().Be("a-first");
        _logger.Warnings.Should().ContainSingle(m => m.Contains("b-copy") && m.Contains("another installed scheme"));
    }

    [Fact]
    public void ALicence_IsRead_UnderTheThemeRules()
    {
        Install("prism-dark", Json(), license: "MIT License\n");
        Install("no-licence", Json("no-licence", "No Licence"));
        Install("bad-licence", Json("bad-licence", "Bad Licence"), license: "hidden\u200Btext");
        var installed = Installed();

        installed.ReadLicense("prism-dark").Should().Be(("MIT License\n", null));
        installed.HasLicense("no-licence").Should().BeFalse();
        installed.ReadLicense("no-licence").Should().Be((null, null));
        installed.ReadLicense("bad-licence").Text.Should().BeNull();
        installed.ReadLicense("bad-licence").Problem.Should().Contain("invisible");
        installed.ReadLicense("../x").Should().Be((null, null), "a name that isn't an ID is never a path");
    }

    // ─── The scheme list ──────────────────────────────────────────────────

    [Fact]
    public void TheList_HasTheBuiltInSchemesFirst_ThenTheInstalledOnes()
    {
        var mine = Scheme("Prism Dark");
        var schemes = new TerminalSchemes([mine]);

        schemes.All.Should().Equal([.. TerminalColorScheme.BuiltIn, mine]);
        schemes.Installed.Should().Equal(mine);
        schemes.Get("prism dark").Should().BeSameAs(mine);
        schemes.Get("Dracula")!.Name.Should().Be("Dracula");
        schemes.Exists("PRISM DARK").Should().BeTrue();
        schemes.Exists("Prism Light").Should().BeFalse();
        schemes.Get(null).Should().BeNull();
        schemes.Find("Prism Light").Should().BeSameAs(TerminalColorScheme.Default);
        schemes.Find(null).Should().BeSameAs(TerminalColorScheme.Default);
        TerminalSchemes.BuiltInOnly.All.Should().Equal(TerminalColorScheme.BuiltIn);
    }
}
