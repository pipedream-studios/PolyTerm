using System.Text.Json;
using PolyTerm.Engine;

namespace PolyTerm.Protocols.RdpFreerdp;

/// <summary>
/// Reads the per-connection RDP keyboard input mode from a profile's settings (issue #402).
/// Defaults to <see cref="FramebufferKeyboardMode.Unicode"/> when omitted or unrecognized so
/// existing profiles keep their behaviour unchanged.
/// </summary>
internal static class RdpKeyboardMode
{
    public const string SettingKey = "keyboardMode";
    public const string UnicodeValue = "unicode";
    public const string ScancodeValue = "scancode";

    public static FramebufferKeyboardMode FromSettings(IReadOnlyDictionary<string, JsonElement> settings) =>
        settings.TryGetValue(SettingKey, out var value)
        && value.ValueKind == JsonValueKind.String
        && string.Equals(value.GetString(), ScancodeValue, StringComparison.OrdinalIgnoreCase)
            ? FramebufferKeyboardMode.Scancode
            : FramebufferKeyboardMode.Unicode;
}
