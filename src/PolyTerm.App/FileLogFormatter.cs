using System.Globalization;
using System.Text;
using Serilog.Core;
using Serilog.Events;
using Serilog.Formatting;
using Serilog.Formatting.Display;

namespace PolyTerm.App;

/// <summary>
/// One line per entry in <see cref="FileLog"/>:
/// <c>2026-01-31 14:05:09.123 +10:00 [INF] Category: message</c>.
/// <para>
/// Line breaks and other control characters in a message are escaped. Messages can carry text from a
/// remote host, which must not be able to add lines that look like entries or send escape sequences to
/// the terminal of whoever reads the file. An exception follows on its own lines, indented for the same
/// reason.
/// </para>
/// </summary>
internal sealed class FileLogFormatter : ITextFormatter
{
    private const string ExceptionIndent = "    ";

    // "l" writes strings without quotes. Adding "j" would quote enums, URLs and other values.
    private readonly MessageTemplateTextFormatter _message = new("{Message:l}", CultureInfo.InvariantCulture);

    public void Format(LogEvent logEvent, TextWriter output)
    {
        output.Write(logEvent.Timestamp.ToString("yyyy-MM-dd HH:mm:ss.fff zzz", CultureInfo.InvariantCulture));
        output.Write(" [");
        output.Write(Abbreviate(logEvent.Level));
        output.Write("] ");

        if (logEvent.Properties.TryGetValue(Constants.SourceContextPropertyName, out var value)
            && value is ScalarValue { Value: string category })
        {
            output.Write(Escape(category));
            output.Write(": ");
        }

        using (var message = new StringWriter(CultureInfo.InvariantCulture))
        {
            _message.Format(logEvent, message);
            output.Write(Escape(message.ToString()));
        }

        output.WriteLine();

        if (logEvent.Exception is { } exception)
        {
            foreach (var line in exception.ToString().ReplaceLineEndings("\n").Split('\n'))
            {
                output.Write(ExceptionIndent);
                output.WriteLine(Escape(line));
            }
        }
    }

    /// <summary>Replaces control characters, other than tabs, with visible escapes such as <c>\n</c>.</summary>
    internal static string Escape(string text)
    {
        var first = 0;
        while (first < text.Length && !NeedsEscape(text[first]))
            first++;
        if (first == text.Length) return text;

        var escaped = new StringBuilder(text, 0, first, text.Length + 16);
        foreach (var c in text.AsSpan(first))
        {
            if (!NeedsEscape(c))
                escaped.Append(c);
            else if (c == '\n')
                escaped.Append("\\n");
            else if (c == '\r')
                escaped.Append("\\r");
            else
                escaped.Append(CultureInfo.InvariantCulture, $"\\u{(int)c:x4}");
        }

        return escaped.ToString();
    }

    // U+2028 and U+2029 aren't control characters, but many viewers break the line at them.
    private static bool NeedsEscape(char c) => (char.IsControl(c) && c != '\t') || c is (char)0x2028 or (char)0x2029;

    private static string Abbreviate(LogEventLevel level) => level switch
    {
        LogEventLevel.Verbose => "TRC",
        LogEventLevel.Debug => "DBG",
        LogEventLevel.Information => "INF",
        LogEventLevel.Warning => "WRN",
        LogEventLevel.Error => "ERR",
        _ => "CRT",
    };
}
