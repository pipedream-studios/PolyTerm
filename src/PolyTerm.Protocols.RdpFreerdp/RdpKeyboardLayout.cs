using System.Globalization;
using System.Text.Json;
using PolyTerm.Engine;

namespace PolyTerm.Protocols.RdpFreerdp;

/// <summary>
/// Reads the keyboard layout to announce to the server from a profile's settings (issue #447): a Windows
/// layout ID in hex, such as <c>"0x0807"</c> for Swiss German.
/// <para>
/// Only for <see cref="FramebufferKeyboardMode.Scancode"/>. With Unicode input, xrdp turns each character
/// into a key of the announced layout, so if the remote desktop is on another one, even plain letters
/// and punctuation come out wrong.
/// </para>
/// </summary>
internal static class RdpKeyboardLayout
{
    public const string SettingKey = "keyboardLayout";

    /// <summary>Announces no layout. xrdp and Windows then use their own default.</summary>
    public const uint None = 0;

    public static uint FromSettings(IReadOnlyDictionary<string, JsonElement> settings) =>
        RdpKeyboardMode.FromSettings(settings) == FramebufferKeyboardMode.Scancode
        && settings.TryGetValue(SettingKey, out var value)
        && value.ValueKind == JsonValueKind.String
        && value.GetString() is { } text
        && text.StartsWith("0x", StringComparison.OrdinalIgnoreCase)
        && uint.TryParse(text.AsSpan(2), NumberStyles.AllowHexSpecifier, CultureInfo.InvariantCulture, out var id)
            ? id
            : None;
}
