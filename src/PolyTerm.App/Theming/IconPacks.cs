using System.Text.Json;
using Avalonia.Media;
using Avalonia.Platform;
using Serilog;

namespace PolyTerm.App.Theming;

/// <summary>SPIKE (#440), throwaway. How a pack draws its icons. An icon may override the pack's style.</summary>
internal sealed record IconStyle(string Mode, double StrokeWidth, PenLineCap LineCap, PenLineJoin LineJoin);

/// <summary>One icon: path data drawn in <see cref="IconStyle"/>, or a text glyph.</summary>
internal sealed record IconDefinition(IReadOnlyList<Geometry> Paths, string? Glyph, IconStyle Style, double ViewBox);

internal sealed record IconPack(string Id, string Name, IReadOnlyDictionary<string, IconDefinition> Icons);

/// <summary>
/// SPIKE (#440), throwaway. Loads icon packs from data-only JSON: SVG path data parsed by
/// <see cref="StreamGeometry.Parse"/>, or text glyphs. No SVG parser, no images, no XAML.
/// </summary>
internal static class IconPacks
{
    public const string DefaultPackId = "lucide";
    private const int MaxPathLength = 4096, MaxPathsPerIcon = 16, MaxIcons = 512;

    private static readonly List<IconPack> s_packs = [];
    private static IconPack? s_current, s_default;

    public static IReadOnlyList<IconPack> Packs => s_packs;
    public static IconPack? Current => s_current;

    /// <summary>Raised when the selected pack changes, so every icon on screen redraws.</summary>
    public static event EventHandler? Changed;

    public static void Initialise(string? selected)
    {
        foreach (var uri in AssetLoader.GetAssets(new Uri("avares://PolyTerm/Assets/IconPacks/"), null))
        {
            try
            {
                using var s = AssetLoader.Open(uri);
                if (Load(s, uri.AbsolutePath) is { } pack) s_packs.Add(pack);
            }
            catch (Exception ex)
            {
                Log.Warning(ex, "Icon pack {Source} could not be loaded; skipped", uri);
            }
        }
        s_default = s_packs.FirstOrDefault(p => p.Id == DefaultPackId);
        Select(selected ?? DefaultPackId);
    }

    public static void Select(string id)
    {
        s_current = s_packs.FirstOrDefault(p => p.Id == id) ?? s_default;
        Changed?.Invoke(null, EventArgs.Empty);
    }

    /// <summary>The selected pack's icon, else the default pack's, else null (the caller shows its text fallback).</summary>
    public static IconDefinition? Resolve(string? iconId)
    {
        if (string.IsNullOrEmpty(iconId)) return null;
        if (s_current?.Icons.TryGetValue(iconId, out var icon) == true) return icon;
        return s_default?.Icons.TryGetValue(iconId, out icon) == true ? icon : null;
    }

    public static IconPack? Load(Stream json, string source)
    {
        using var doc = JsonDocument.Parse(json, new JsonDocumentOptions { MaxDepth = 8 });
        var root = doc.RootElement;
        if (!root.TryGetProperty("formatVersion", out var v) || v.GetInt32() != 1)
        {
            Log.Warning("Icon pack {Source}: unsupported formatVersion; skipped", source);
            return null;
        }

        var id = root.GetProperty("id").GetString()!;
        var name = root.TryGetProperty("name", out var n) ? n.GetString() ?? id : id;
        var viewBox = root.TryGetProperty("viewBox", out var vb) ? vb.GetDouble() : 24;
        var packStyle = ReadStyle(root.TryGetProperty("style", out var st) ? st : default, null);

        var icons = new Dictionary<string, IconDefinition>();
        foreach (var p in root.GetProperty("icons").EnumerateObject())
        {
            if (icons.Count >= MaxIcons) { Log.Warning("Icon pack {Source}: more than {Max} icons; rest ignored", source, MaxIcons); break; }
            var style = p.Value.TryGetProperty("style", out var ist) ? ReadStyle(ist, packStyle) : packStyle;
            if (p.Value.TryGetProperty("glyph", out var g) && g.GetString() is { Length: > 0 and <= 8 } glyph)
            {
                icons[p.Name] = new IconDefinition([], glyph, style with { Mode = "glyph" }, viewBox);
                continue;
            }
            if (!p.Value.TryGetProperty("paths", out var paths)) continue;
            var geometries = new List<Geometry>();
            foreach (var d in paths.EnumerateArray().Take(MaxPathsPerIcon))
            {
                var data = d.GetString();
                if (data is null || data.Length > MaxPathLength) continue;
                try { geometries.Add(StreamGeometry.Parse(data)); }
                catch (Exception ex) { Log.Warning("Icon pack {Source}: icon {Icon} has bad path data ({Message}); path skipped", source, p.Name, ex.Message); }
            }
            if (geometries.Count > 0) icons[p.Name] = new IconDefinition(geometries, null, style, viewBox);
        }
        Log.Information("Icon pack {Id} loaded: {Count} icons", id, icons.Count);
        return new IconPack(id, name, icons);
    }

    private static IconStyle ReadStyle(JsonElement e, IconStyle? inherit)
    {
        var s = inherit ?? new IconStyle("stroke", 2, PenLineCap.Round, PenLineJoin.Round);
        if (e.ValueKind != JsonValueKind.Object) return s;
        if (e.TryGetProperty("mode", out var m) && m.GetString() is "stroke" or "fill" or "glyph") s = s with { Mode = m.GetString()! };
        if (e.TryGetProperty("strokeWidth", out var w) && w.TryGetDouble(out var wd) && wd is > 0 and <= 8) s = s with { StrokeWidth = wd };
        if (e.TryGetProperty("lineCap", out var lc)) s = s with { LineCap = lc.GetString() switch { "square" => PenLineCap.Square, "butt" => PenLineCap.Flat, _ => PenLineCap.Round } };
        if (e.TryGetProperty("lineJoin", out var lj)) s = s with { LineJoin = lj.GetString() switch { "miter" => PenLineJoin.Miter, "bevel" => PenLineJoin.Bevel, _ => PenLineJoin.Round } };
        return s;
    }
}
