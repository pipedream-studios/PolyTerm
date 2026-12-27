using System.Text;
using Avalonia.Headless.XUnit;
using Avalonia.Media;
using AwesomeAssertions;
using Microsoft.Extensions.Logging;
using PolyTerm.App.Icons;
using Xunit;

namespace PolyTerm.App.Tests;

/// <summary>Covers <see cref="IconSetLoader"/> (issue #450): format v1, and rejecting broken or oversized sets with a log line.</summary>
public sealed class IconSetLoaderTests
{
    private sealed class ListLogger : ILogger
    {
        public List<(LogLevel Level, string Message)> Lines { get; } = [];
        public IDisposable? BeginScope<TState>(TState state) where TState : notnull => null;
        public bool IsEnabled(LogLevel logLevel) => true;
        public void Log<TState>(LogLevel logLevel, EventId eventId, TState state, Exception? exception,
            Func<TState, Exception?, string> formatter) => Lines.Add((logLevel, formatter(state, exception)));
    }

    private readonly ListLogger _logger = new();

    private IconSet? Load(string json) => IconSetLoader.Load(new MemoryStream(Encoding.UTF8.GetBytes(json)), "test.json", _logger);

    private static string Set(string icons, string extra = "") =>
        $$"""{ "formatVersion": 1, "id": "test", "name": "Test", {{extra}} "icons": { {{icons}} } }""";

    private static string Paths(int count, string path = "M0 0L1 1") =>
        $$"""{ "paths": [{{string.Join(",", Enumerable.Repeat($"\"{path}\"", count))}}] }""";

    private static string Icons(int count) =>
        string.Join(",", Enumerable.Range(0, count).Select(i => $$"""
            "icon.{{i}}": { "glyph": "x" }
            """));

    /// <summary>Path data exactly <paramref name="length"/> characters long (an odd number of 7 or more).</summary>
    private static string PathOfLength(int length) => "M0 0" + string.Concat(Enumerable.Repeat("h1", (length - 4) / 2)) +
        new string(' ', (length - 4) % 2);

    private void ShouldBeRejected(IconSet? set, string reason)
    {
        set.Should().BeNull();
        var line = _logger.Lines.Should().ContainSingle().Subject;
        line.Level.Should().Be(LogLevel.Warning);
        line.Message.Should().Contain("test.json").And.Contain(reason);
    }

    [AvaloniaFact]
    public void AValidSet_Loads_WithItsStyleAndIcons()
    {
        var set = Load(Set($$"""
            "a": {{Paths(2)}},
            "b": { "glyph": "⚡" },
            "c": { "paths": ["M0 0h4v4z"], "style": { "mode": "fill" } }
            """, """
            "viewBox": 16, "style": { "mode": "stroke", "strokeWidth": 1.5, "lineCap": "butt", "lineJoin": "bevel" },
            """))!;

        set.Id.Should().Be("test");
        set.Name.Should().Be("Test");
        set.Icons["a"].Paths.Should().HaveCount(2);
        set.Icons["a"].ViewBox.Should().Be(16);
        set.Icons["a"].Style.Should().Be(new IconStyle(IconDrawMode.Stroke, 1.5, PenLineCap.Flat, PenLineJoin.Bevel));
        set.Icons["b"].Glyph.Should().Be("⚡");
        set.Icons["b"].Style.Mode.Should().Be(IconDrawMode.Glyph);
        set.Icons["c"].Style.Mode.Should().Be(IconDrawMode.Fill);
        set.Icons["c"].Style.StrokeWidth.Should().Be(1.5, "an icon's style is laid over the set's");
        _logger.Lines.Should().BeEmpty();
    }

    [AvaloniaFact]
    public void ASetThatSaysNothingAboutStyle_IsStrokedAt2In24()
    {
        var icon = Load(Set($$""" "a": {{Paths(1)}} """))!.Icons["a"];

        icon.Style.Should().Be(IconStyle.Default);
        icon.ViewBox.Should().Be(24);
    }

    [AvaloniaFact]
    public void UnknownFields_AreIgnored()
    {
        var set = Load(Set("""
            "a": { "glyph": "x", "future": [1, 2] }
            """, """
            "fonts": { "ui": "Inter" }, "style": { "mode": "glyph", "shadow": true },
            """));

        set!.Icons.Should().ContainKey("a");
        _logger.Lines.Should().BeEmpty();
    }

    [AvaloniaTheory]
    [InlineData("", true)]
    [InlineData("\"tabIcons\": true,", true)]
    [InlineData("\"tabIcons\": false,", false)]
    public void TabIcons_AreOnUnlessTheSetSaysNot(string field, bool expected) =>
        Load(Set("", field))!.TabIcons.Should().Be(expected);

    [AvaloniaFact]
    public void AByteOrderMark_IsAccepted()
    {
        byte[] bytes = [0xEF, 0xBB, 0xBF, .. Encoding.UTF8.GetBytes(Set(""))];

        IconSetLoader.Load(new MemoryStream(bytes), "test.json", _logger).Should().NotBeNull();
    }

    [AvaloniaTheory]
    [InlineData("not json", "invalid")]
    [InlineData("", "JSON tokens")]
    [InlineData("[]", "isn't a JSON object")]
    [InlineData("""{ "id": "test", "icons": {} }""", "formatVersion")]
    [InlineData("""{ "formatVersion": 2, "id": "test", "icons": {} }""", "formatVersion")]
    [InlineData("""{ "formatVersion": "1", "id": "test", "icons": {} }""", "formatVersion")]
    [InlineData("""{ "formatVersion": 1, "icons": {} }""", "no id")]
    [InlineData("""{ "formatVersion": 1, "id": 7, "icons": {} }""", "id")]
    [InlineData("""{ "formatVersion": 1, "id": "test" }""", "icons")]
    [InlineData("""{ "formatVersion": 1, "id": "test", "icons": [] }""", "icons")]
    [InlineData("""{ "formatVersion": 1, "id": "test", "viewBox": 0, "icons": {} }""", "viewBox")]
    [InlineData("""{ "formatVersion": 1, "id": "test", "tabIcons": "no", "icons": {} }""", "tabIcons")]
    [InlineData("""{ "formatVersion": 1, "id": "test", "style": "stroke", "icons": {} }""", "style")]
    [InlineData("""{ "formatVersion": 1, "id": "test", "style": { "mode": "glow" }, "icons": {} }""", "mode")]
    [InlineData("""{ "formatVersion": 1, "id": "test", "style": { "strokeWidth": -1 }, "icons": {} }""", "strokeWidth")]
    [InlineData("""{ "formatVersion": 1, "id": "test", "icons": { "a": "M0 0" } }""", "icon \"a\"")]
    [InlineData("""{ "formatVersion": 1, "id": "test", "icons": { "a": {} } }""", "icon \"a\"")]
    [InlineData("""{ "formatVersion": 1, "id": "test", "icons": { "a": { "paths": [] } } }""", "1 to 16")]
    [InlineData("""{ "formatVersion": 1, "id": "test", "icons": { "a": { "paths": [5] } } }""", "path data")]
    [InlineData("""{ "formatVersion": 1, "id": "test", "icons": { "a": { "paths": ["hello"] } } }""", "icon \"a\"")]
    [InlineData("""{ "formatVersion": 1, "id": "test", "icons": { "a": { "paths": ["M 1"] } } }""", "icon \"a\"")]
    [InlineData("""{ "formatVersion": 1, "id": "test", "icons": { "a": { "glyph": "" } } }""", "glyph")]
    [InlineData("""{ "formatVersion": 1, "id": "test", "icons": { "a": { "glyph": "x", "paths": ["M0 0"] } } }""", "both")]
    [InlineData("""{ "formatVersion": 1, "id": "test", "style": { "mode": "glyph" }, "icons": { "a": { "paths": ["M0 0"] } } }""", "stroke")]
    [InlineData("""{ "formatVersion": 1, "id": "test", "icons": { "a": { "style": { "x": { "y": { "z": { "w": { "v": { "u": {} } } } } } } } } }""", "depth")]
    public void ABrokenSet_IsRejected_WithALogLine(string json, string reason) => ShouldBeRejected(Load(json), reason);

    /// <summary>
    /// Avalonia's path parser never finishes with these (issue #770). If one gets through, this test hangs until the run's
    /// own hang limit.
    /// </summary>
    [AvaloniaTheory]
    [InlineData("z1")]
    [InlineData("M0 0z1")]
    [InlineData("M0 0Z 4-4")]
    [InlineData("M0 0z,")]
    [InlineData("M0 0z\\n-")]
    [InlineData("M0 0z.")]
    [InlineData("M0 0h1z\u0661")] // an Arabic-Indic digit, which the parser counts as one
    public void AValueAfterClosingAPath_IsRejected(string path) =>
        ShouldBeRejected(Load(Set($$""" "a": {{Paths(1, path)}} """)), "after \"z\"");

    [AvaloniaTheory]
    [InlineData("M0 0h4v4z")]
    [InlineData("M0 0h4v4z M8 8h4v4Z ")]
    [InlineData("M0 0h4v4zm8 8h4v4z")]
    public void AClosedPath_IsAccepted(string path) =>
        Load(Set($$""" "a": {{Paths(1, path)}} """)).Should().NotBeNull();

    [AvaloniaFact]
    public void OneBadIcon_RejectsTheWholeSet() =>
        ShouldBeRejected(Load(Set($$""" "good": {{Paths(1)}}, "bad": { "paths": ["nonsense"] } """)), "icon \"bad\"");

    [AvaloniaFact]
    public void PathsPerIcon_AreLimited()
    {
        Load(Set($$""" "a": {{Paths(IconSetLoader.MaxPathsPerIcon)}} """)).Should().NotBeNull();

        ShouldBeRejected(Load(Set($$""" "a": {{Paths(IconSetLoader.MaxPathsPerIcon + 1)}} """)), "1 to 16 paths");
    }

    [AvaloniaFact]
    public void PathLength_IsLimited()
    {
        Load(Set($$""" "a": {{Paths(1, PathOfLength(IconSetLoader.MaxPathLength))}} """)).Should().NotBeNull();

        ShouldBeRejected(Load(Set($$""" "a": {{Paths(1, PathOfLength(IconSetLoader.MaxPathLength + 1))}} """)), "longer than 4096");
    }

    [AvaloniaFact]
    public void IconsPerSet_AreLimited()
    {
        Load(Set(Icons(IconSetLoader.MaxIcons)))!.Icons.Should().HaveCount(IconSetLoader.MaxIcons);

        ShouldBeRejected(Load(Set(Icons(IconSetLoader.MaxIcons + 1))), "more than 512 icons");
    }

    [AvaloniaFact]
    public void GlyphLength_IsLimited() =>
        ShouldBeRejected(Load(Set($$""" "a": { "glyph": "{{new string('x', IconSetLoader.MaxGlyphLength + 1)}}" } """)), "glyph");

    [AvaloniaFact]
    public void AnOversizedFile_IsRejected_WithoutReadingItAll()
    {
        var stream = new MemoryStream(new byte[IconSetLoader.MaxFileBytes * 4]);

        ShouldBeRejected(IconSetLoader.Load(stream, "test.json", _logger), "larger than");
        stream.Position.Should().Be(IconSetLoader.MaxFileBytes + 1);
    }
}
