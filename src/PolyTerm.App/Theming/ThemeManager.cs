using System.Text.Json;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Media;
using Avalonia.Platform;
using Avalonia.Styling;
using Serilog;

namespace PolyTerm.App.Theming;

/// <summary>
/// SPIKE (#440), throwaway. Loads colour themes from data-only JSON (never XAML) and registers each as a
/// custom <see cref="ThemeVariant"/> that inherits Dark or Light. Built-in themes use exactly the path user
/// themes would: <see cref="LoadTheme"/> takes a stream and knows nothing about where it came from.
/// </summary>
internal static class ThemeManager
{
    public sealed record ThemeInfo(string Id, string Name, ThemeVariant Variant, string? SuggestedTerminalScheme);

    public const int SupportedFormatVersion = 1;

    /// <summary>The Fluent keys a theme may set, by the stable name a theme file uses. Deliberately short.</summary>
    private static readonly Dictionary<string, (string Key, bool IsColor)> FluentAllowList = new()
    {
        ["Fluent.Accent"]           = ("SystemAccentColor", true),
        ["Fluent.WindowBackground"] = ("SystemRegionBrush", false),
        ["Fluent.PanelBackground"]  = ("SystemControlBackgroundAltHighBrush", false),
        ["Fluent.ChromeBackground"] = ("SystemControlBackgroundChromeMediumBrush", false),
        ["Fluent.Divider"]          = ("SystemControlBackgroundBaseMediumBrush", false),
        ["Fluent.TextMuted"]        = ("SystemControlForegroundBaseMediumBrush", false),
    };

    private static readonly Dictionary<string, Dictionary<string, Color>> s_defaults = new();
    private static readonly List<ThemeInfo> s_themes = [];

    public static IReadOnlyList<ThemeInfo> Themes => s_themes;

    public static void Initialise(Application app)
    {
        using (var s = AssetLoader.Open(new Uri("avares://PolyTerm/Assets/Themes/defaults.json")))
        using (var doc = JsonDocument.Parse(s))
        {
            foreach (var b in doc.RootElement.GetProperty("bases").EnumerateObject())
                s_defaults[b.Name] = ReadColors(b.Value, $"defaults/{b.Name}");
        }

        app.Resources.ThemeDictionaries[ThemeVariant.Dark]  = Build(s_defaults["Dark"]);
        app.Resources.ThemeDictionaries[ThemeVariant.Light] = Build(s_defaults["Light"]);

        foreach (var uri in AssetLoader.GetAssets(new Uri("avares://PolyTerm/Assets/Themes/"), null))
        {
            if (uri.AbsolutePath.EndsWith("/defaults.json", StringComparison.Ordinal)) continue;
            try
            {
                using var s = AssetLoader.Open(uri);
                if (LoadTheme(s, uri.AbsolutePath) is { } loaded)
                {
                    app.Resources.ThemeDictionaries[loaded.Info.Variant] = loaded.Resources;
                    s_themes.Add(loaded.Info);
                }
            }
            catch (Exception ex)
            {
                Log.Warning(ex, "Theme {Source} could not be loaded; skipped", uri);
            }
        }
        s_themes.Sort((a, b) => string.Compare(a.Name, b.Name, StringComparison.OrdinalIgnoreCase));
    }

    /// <summary>Parses one theme file. Returns null (with a log line) for anything it can't use, never throws for bad content.</summary>
    public static (ThemeInfo Info, ResourceDictionary Resources)? LoadTheme(Stream json, string source)
    {
        using var doc = JsonDocument.Parse(json, new JsonDocumentOptions { MaxDepth = 8 });
        var root = doc.RootElement;

        var version = root.TryGetProperty("formatVersion", out var v) && v.TryGetInt32(out var n) ? n : 0;
        if (version is < 1 or > SupportedFormatVersion)
        {
            Log.Warning("Theme {Source}: formatVersion {Version} not supported; skipped", source, version);
            return null;
        }

        var id   = root.GetProperty("id").GetString()!;
        var name = root.TryGetProperty("name", out var nm) ? nm.GetString() ?? id : id;
        var baseName = root.TryGetProperty("base", out var b) ? b.GetString() : "Dark";
        if (baseName is not ("Dark" or "Light"))
        {
            Log.Warning("Theme {Source}: base {Base} unknown, using Dark", source, baseName);
            baseName = "Dark";
        }

        foreach (var p in root.EnumerateObject())
            if (p.Name is not ("formatVersion" or "id" or "name" or "base" or "colors" or "suggestedTerminalScheme" or "comment"))
                Log.Information("Theme {Source}: section {Section} not used by this version; ignored", source, p.Name);

        // Start from the base's defaults so every token exists, then lay the theme's colours over them.
        var colors = new Dictionary<string, Color>(s_defaults[baseName]);
        if (root.TryGetProperty("colors", out var c))
            foreach (var (k, col) in ReadColors(c, source))
                colors[k] = col;

        EnforceContrast(colors, s_defaults[baseName], source);

        var variant = new ThemeVariant($"PolyTerm.{id}", baseName == "Light" ? ThemeVariant.Light : ThemeVariant.Dark);
        var suggested = root.TryGetProperty("suggestedTerminalScheme", out var ts) ? ts.GetString() : null;
        return (new ThemeInfo(id, name, variant, suggested), Build(colors));
    }

    /// <summary>Text tokens and what they're drawn on (composited over the window background). Spike list, not complete.</summary>
    private static readonly (string Text, string Background)[] ContrastPairs =
    [
        ("PolyTerm.Status.Danger.Text", "PolyTerm.Status.Danger.Background"),
        ("PolyTerm.Broadcast.Label", "PolyTerm.Broadcast.Background"),
    ];

    /// <summary>A text colour below WCAG AA (4.5:1) against its background falls back to the base's default, with a log line.</summary>
    private static void EnforceContrast(Dictionary<string, Color> colors, Dictionary<string, Color> defaults, string source)
    {
        var window = colors.TryGetValue("Fluent.WindowBackground", out var w) ? w : (defaults == s_defaults.GetValueOrDefault("Light") ? Colors.White : Color.Parse("#1F1F1F"));
        foreach (var (textKey, bgKey) in ContrastPairs)
        {
            if (!colors.TryGetValue(textKey, out var text) || !colors.TryGetValue(bgKey, out var bg)) continue;
            var ratio = Contrast(text, Over(bg, window));
            if (ratio >= 4.5) continue;
            Log.Warning("Theme {Source}: {Text} on {Background} has contrast {Ratio:0.0}:1 (< 4.5); using the base value", source, textKey, bgKey, ratio);
            colors[textKey] = defaults[textKey];
            colors[bgKey] = defaults[bgKey];
        }
    }

    private static Color Over(Color top, Color under)
    {
        var a = top.A / 255.0;
        byte Mix(byte t, byte u) => (byte)Math.Round(t * a + u * (1 - a));
        return Color.FromRgb(Mix(top.R, under.R), Mix(top.G, under.G), Mix(top.B, under.B));
    }

    internal static double Contrast(Color a, Color b)
    {
        static double Channel(byte c) { var s = c / 255.0; return s <= 0.03928 ? s / 12.92 : Math.Pow((s + 0.055) / 1.055, 2.4); }
        static double Luminance(Color c) => 0.2126 * Channel(c.R) + 0.7152 * Channel(c.G) + 0.0722 * Channel(c.B);
        double l1 = Luminance(a), l2 = Luminance(b);
        return (Math.Max(l1, l2) + 0.05) / (Math.Min(l1, l2) + 0.05);
    }

    private static Dictionary<string, Color> ReadColors(JsonElement obj, string source)
    {
        var result = new Dictionary<string, Color>();
        foreach (var p in obj.EnumerateObject())
        {
            if (!p.Name.StartsWith("PolyTerm.", StringComparison.Ordinal) && !FluentAllowList.ContainsKey(p.Name))
            {
                Log.Information("Theme {Source}: token {Token} unknown; ignored", source, p.Name);
                continue;
            }
            if (p.Value.ValueKind == JsonValueKind.String && Color.TryParse(p.Value.GetString(), out var col))
                result[p.Name] = col;
            else
                Log.Warning("Theme {Source}: token {Token} has no valid colour; base value kept", source, p.Name);
        }
        return result;
    }

    private static ResourceDictionary Build(Dictionary<string, Color> colors)
    {
        var dict = new ResourceDictionary();
        foreach (var (token, color) in colors)
        {
            if (FluentAllowList.TryGetValue(token, out var fluent))
                dict[fluent.Key] = fluent.IsColor ? color : new SolidColorBrush(color);
            else
                dict[token] = new SolidColorBrush(color);
        }
        return dict;
    }

    /// <summary>Resolves a saved theme setting ("Dark", "Light", "Default" or a theme id) to a variant.</summary>
    public static ThemeVariant Resolve(string setting) => setting switch
    {
        "Light" => ThemeVariant.Light,
        "Dark"  => ThemeVariant.Dark,
        _ => s_themes.FirstOrDefault(t => t.Id == setting)?.Variant ?? ThemeVariant.Default,
    };
}
