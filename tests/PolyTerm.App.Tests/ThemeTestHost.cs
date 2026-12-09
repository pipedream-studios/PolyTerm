using System.Runtime.CompilerServices;
using System.Text;
using Avalonia;
using Avalonia.Themes.Fluent;
using Microsoft.Extensions.Logging;
using PolyTerm.App.Icons;
using PolyTerm.App.Themes;

namespace PolyTerm.App.Tests;

/// <summary>Keeps what is logged, so tests can check that a problem was reported.</summary>
internal sealed class ListLogger : ILogger
{
    public List<(LogLevel Level, string Message)> Entries { get; } = [];

    public IEnumerable<string> Messages => Entries.Select(e => e.Message);

    public IEnumerable<string> Warnings => Entries.Where(e => e.Level >= LogLevel.Warning).Select(e => e.Message);

    public IDisposable? BeginScope<TState>(TState state) where TState : notnull => null;

    public bool IsEnabled(LogLevel logLevel) => true;

    public void Log<TState>(LogLevel logLevel, EventId eventId, TState state, Exception? exception,
        Func<TState, Exception?, string> formatter) => Entries.Add((logLevel, formatter(state, exception)));
}

/// <summary>What the theme tests stand on. Needs Avalonia to be running (<c>[AvaloniaFact]</c>).</summary>
internal static class ThemeTestHost
{
    /// <summary>The test app with Fluent added, so the base colours are the ones the real app has.</summary>
    public static Application FluentApp()
    {
        var app = Application.Current!;
        if (!app.Styles.OfType<FluentTheme>().Any()) app.Styles.Add(new FluentTheme());
        return app;
    }

    public static ThemeBase Base() => ThemeBase.FromApplication(FluentApp());

    /// <summary>
    /// The IDs of the themes in TestThemes: copies of the ones that were built in until issue #526 moved them
    /// to the PolyTerm-Themes repository. Outline has PolyTerm's colours, Nord only Dark, and Solarized Light
    /// only Light, each with the lucide icons.
    /// </summary>
    public static IReadOnlyList<string> TestThemeIds { get; } = ["polyterm-outline", "nord", "solarized-light"];

    /// <summary>The built-in themes, then the test themes, as the app has them with those installed.</summary>
    public static List<ThemeDefinition> BuiltInAndTestThemes(ThemeBase baseColors, ILogger logger) =>
        [.. BuiltInThemes.Load(baseColors, logger), .. TestThemes(baseColors, logger)];

    /// <summary>The themes in TestThemes, in <see cref="TestThemeIds"/> order.</summary>
    public static List<ThemeDefinition> TestThemes(ThemeBase baseColors, ILogger logger)
    {
        var themes = new List<ThemeDefinition>();
        foreach (var id in TestThemeIds)
        {
            using var stream = File.OpenRead(Path.Combine(TestThemesFolder(), id, "theme.json"));
            themes.Add(ThemeLoader.Load(stream, id, () => null, IconLibrary.BuiltIn, baseColors, logger)!);
        }
        return themes;
    }

    /// <summary>Where the test themes are: beside this file.</summary>
    public static string TestThemesFolder([CallerFilePath] string thisFile = "") =>
        Path.Combine(Path.GetDirectoryName(thisFile)!, "TestThemes");

    public static Stream Json(string json) => new MemoryStream(Encoding.UTF8.GetBytes(json));

    public static ThemeDefinition? Load(string json, ListLogger logger, string? ownIcons = null) =>
        ThemeLoader.Load(Json(json), "test", () => ownIcons is null ? null : Json(ownIcons), IconLibrary.BuiltIn, Base(), logger);

    /// <summary>A theme file with the given variant bodies (the JSON inside each variant's braces).</summary>
    public static string Theme(string? dark = null, string? light = null, string id = "mine", string icons = "classic")
    {
        var variants = new List<string>();
        if (dark is not null) variants.Add($"\"dark\": {{ {dark} }}");
        if (light is not null) variants.Add($"\"light\": {{ {light} }}");
        return $$"""
            { "formatVersion": 1, "id": "{{id}}", "name": "{{id}}", "icons": "{{icons}}", "variants": { {{string.Join(", ", variants)}} } }
            """;
    }
}
