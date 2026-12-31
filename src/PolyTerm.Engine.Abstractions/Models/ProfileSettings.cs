using System.Text.Json;

namespace PolyTerm.Engine;

/// <summary>
/// Reads values from <see cref="ConnectionProfile.Settings"/>. A setting of another type than the one asked for
/// counts as missing.
/// </summary>
public static class ProfileSettings
{
    public const string ShareClipboardKey = "shareClipboard";

    /// <summary>The text setting <paramref name="key"/>, as it was saved, or null if there is none.</summary>
    public static string? GetString(this IReadOnlyDictionary<string, JsonElement> settings, string key) =>
        settings.TryGetValue(key, out var value) && value.ValueKind == JsonValueKind.String ? value.GetString() : null;

    /// <summary>The number setting <paramref name="key"/>, or null if there is none.</summary>
    public static int? GetInt(this IReadOnlyDictionary<string, JsonElement> settings, string key) =>
        settings.TryGetValue(key, out var value) && value.ValueKind == JsonValueKind.Number ? value.GetInt32() : null;

    /// <summary>Whether the setting <paramref name="key"/> is there and on.</summary>
    public static bool IsOn(this IReadOnlyDictionary<string, JsonElement> settings, string key) =>
        settings.TryGetValue(key, out var value) && value.ValueKind == JsonValueKind.True;

    /// <summary>
    /// Whether a profile shares the clipboard (issues #390, #393). On unless it's explicitly <c>false</c>, so
    /// profiles saved before the option existed share it too.
    /// </summary>
    public static bool SharesClipboard(this IReadOnlyDictionary<string, JsonElement> settings) =>
        !(settings.TryGetValue(ShareClipboardKey, out var value) && value.ValueKind == JsonValueKind.False);
}
