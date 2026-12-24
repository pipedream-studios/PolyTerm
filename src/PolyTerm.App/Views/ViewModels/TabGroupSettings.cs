using System.Text.Json;
using PolyTerm.Engine;

namespace PolyTerm.App.ViewModels;

/// <summary>A saved connection's default tab group (issue #724): the group's name, under "tabGroup" in its settings.</summary>
internal static class TabGroupSettings
{
    private const string Key = "tabGroup";

    public static string? GetTabGroup(this Dictionary<string, JsonElement> settings) =>
        settings.TryGetValue(Key, out var value) && value.ValueKind == JsonValueKind.String
        && value.GetString() is { } name && !string.IsNullOrWhiteSpace(name)
            ? name.Trim()
            : null;

    public static void SetTabGroup(this Dictionary<string, JsonElement> settings, string? name)
    {
        if (string.IsNullOrWhiteSpace(name)) settings.Remove(Key);
        else settings[Key] = JsonSerializer.SerializeToElement(name.Trim());
    }

    /// <summary>Whether the connection's group is <paramref name="name"/>, whatever the capitals.</summary>
    public static bool IsInTabGroup(this ConnectionProfile profile, string name) =>
        !profile.IsFolder && string.Equals(profile.Settings.GetTabGroup(), name, StringComparison.OrdinalIgnoreCase);
}
