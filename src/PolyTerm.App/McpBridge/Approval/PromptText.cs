using System.Globalization;
using System.Text;

namespace PolyTerm.App.McpBridge.Approval;

/// <summary>
/// Turns text chosen by an agent into what the approval prompt shows, so that nothing in it is invisible or changes how
/// the rest reads (issue #939).
/// </summary>
internal static class PromptText
{
    /// <summary>What a file to write shows: its path and size, then its content, up to what the audit log records too.</summary>
    public static string ForFile(string path, string content)
    {
        var bytes = Encoding.UTF8.GetBytes(content);
        var size = string.Create(CultureInfo.InvariantCulture, $"{bytes.Length:N0} bytes");
        if (bytes.Length <= McpCallSecrets.MaxContentBytes)
            return $"write {OnOneLine(path)} ({size})\n\n{content}";

        // Not in the middle of a character, whose later bytes all start with the bits 10.
        var end = McpCallSecrets.MaxContentBytes;
        while ((bytes[end] & 0xC0) == 0x80) end--;

        // Said before the content, where it's seen without scrolling to the end.
        var left = string.Create(CultureInfo.InvariantCulture, $"only the start is shown, {bytes.Length - end:N0} bytes are left out");
        return $"write {OnOneLine(path)} ({size}: {left})\n\n{Encoding.UTF8.GetString(bytes, 0, end)}";
    }

    /// <summary>Shows control characters as codes, line breaks and tabs included: for keys, where each does something.</summary>
    public static string OnOneLine(string text) => Escape(text, keepLines: false);

    /// <summary>Shows control characters as codes, apart from tabs and line breaks, which lay the text out as it is.</summary>
    public static string Readable(string text) => Escape(text.Replace("\r\n", "\n", StringComparison.Ordinal), keepLines: true);

    private static string Escape(string text, bool keepLines)
    {
        var shown = new StringBuilder(text.Length);
        foreach (var rune in text.EnumerateRunes())
        {
            if (keepLines && rune.Value is ('\n' or '\t'))
                shown.Append((char)rune.Value);
            else if (Rune.GetUnicodeCategory(rune) is UnicodeCategory.Control)
                shown.Append(CultureInfo.InvariantCulture, $"\\x{rune.Value:x2}");
            // Invisible, and some of them turn the text after them around.
            else if (Rune.GetUnicodeCategory(rune) is UnicodeCategory.Format or UnicodeCategory.LineSeparator or UnicodeCategory.ParagraphSeparator)
                shown.Append(CultureInfo.InvariantCulture, $"\\u{rune.Value:x4}");
            else
                shown.Append(rune);
        }
        return shown.ToString();
    }
}
