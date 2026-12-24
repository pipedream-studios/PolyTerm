using System.Text.Json;

namespace PolyTerm.App.ViewModels;

/// <summary>
/// The tab groups saved in settings (<c>tabGroups</c>, issue #724): <c>[{"name": "prod", "color": "Red"}]</c>. Entries
/// this build can't read are skipped, and written back as they were.
/// </summary>
public sealed class TabGroupStore
{
    private const string NameKey = "name", ColorKey = "color";

    private readonly AppSettings _settings;
    private readonly Action _save;

    internal TabGroupStore(AppSettings settings, Action save)
    {
        _settings = settings;
        _save     = save;
    }

    /// <summary>The saved groups, with their colours as written: this build may not have them.</summary>
    internal IReadOnlyList<(string Name, string? Color)> Load() =>
        [.. Entries().Where(e => NameOf(e) is not null).Select(e => (NameOf(e)!, StringIn(e, ColorKey)))];

    internal void Save(IEnumerable<(string Name, string Color)> groups)
    {
        var unreadable = Entries().Where(e => NameOf(e) is null);
        var known = groups.Select(g => JsonSerializer.SerializeToElement(
            new Dictionary<string, string> { [NameKey] = g.Name, [ColorKey] = g.Color }));
        _settings.TabGroups = JsonSerializer.SerializeToElement(known.Concat(unreadable));
        _save();
    }

    private IEnumerable<JsonElement> Entries() =>
        _settings.TabGroups is { ValueKind: JsonValueKind.Array } saved ? saved.EnumerateArray().ToList() : [];

    private static string? NameOf(JsonElement entry) =>
        StringIn(entry, NameKey) is { } name && !string.IsNullOrWhiteSpace(name) ? name.Trim() : null;

    private static string? StringIn(JsonElement entry, string key) =>
        entry.ValueKind == JsonValueKind.Object && entry.TryGetProperty(key, out var value) && value.ValueKind == JsonValueKind.String
            ? value.GetString()
            : null;
}
