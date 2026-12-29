using System.Text.Json;

namespace PolyTerm.Engine;

/// <summary>
/// The setting that lets <c>polyterm-mcp</c> start PolyTerm (issue #195). The app writes it, and <c>polyterm-mcp</c>
/// has to read it while the app isn't running, so both take the names from here.
/// </summary>
public static class McpStartApp
{
    /// <summary>The app's settings file, in <see cref="DataFolder"/>.</summary>
    public const string SettingsFileName = "settings.json";

    /// <summary>The setting's name in that file. Off when it isn't there.</summary>
    public const string SettingName = "mcpStartApp";

    /// <summary>Whether the user has turned it on. Off if that can't be read, as starting a program needs their say-so.</summary>
    public static bool IsEnabled()
    {
        try
        {
            using var settings = JsonDocument.Parse(File.ReadAllText(Path.Combine(DataFolder.Locate(), SettingsFileName)));
            return settings.RootElement.ValueKind == JsonValueKind.Object
                && settings.RootElement.TryGetProperty(SettingName, out var value)
                && value.ValueKind == JsonValueKind.True;
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or JsonException or DataFolderException or ArgumentException)
        {
            return false;
        }
    }
}
