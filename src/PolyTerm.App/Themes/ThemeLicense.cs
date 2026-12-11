using System.Globalization;
using System.Text;

namespace PolyTerm.App.Themes;

/// <summary>
/// A theme's licence text (issue #576): <c>LICENSE.txt</c> beside its <c>theme.json</c>. The app only shows it,
/// as plain text, so what it checks is that it is text people can read and that nothing in it can hide anything.
/// The theme checker holds themes in the themes repository to the same rule.
/// </summary>
internal static class ThemeLicense
{
    /// <summary>The file's name. It is one fixed name, so that a zip or a folder can't use it to point elsewhere.</summary>
    public const string FileName = "LICENSE.txt";

    /// <summary>The most the file may be, in bytes.</summary>
    public const int MaxBytes = 64 * 1024;

    /// <summary>
    /// The text in <paramref name="bytes"/>, or why it can't be shown, as the end of a sentence about the file
    /// (<c>is empty</c>). A byte order mark isn't taken off here. The app's own readers drop one first, as they do
    /// for JSON, but the theme checker reads the file as it is, so one is refused there.
    /// </summary>
    public static (string? Text, string? Why) Check(ReadOnlySpan<byte> bytes)
    {
        if (bytes.Length > MaxBytes) return (null, $"is {bytes.Length} bytes, and the most is {MaxBytes}");

        string text;
        try
        {
            text = new UTF8Encoding(encoderShouldEmitUTF8Identifier: false, throwOnInvalidBytes: true).GetString(bytes);
        }
        catch (DecoderFallbackException)
        {
            return (null, "isn't UTF-8 text");
        }
        if (text.All(char.IsWhiteSpace)) return (null, "is empty");
        // Anything that isn't a line break or tab, and doesn't show, could hide something in what people read.
        return text.Any(c => (char.IsControl(c) && c is not ('\n' or '\r' or '\t')) || char.GetUnicodeCategory(c) == UnicodeCategory.Format)
            ? (null, "has a control or invisible formatting character in it (a byte order mark counts: save it as UTF-8 without one)")
            : (text, null);
    }
}
