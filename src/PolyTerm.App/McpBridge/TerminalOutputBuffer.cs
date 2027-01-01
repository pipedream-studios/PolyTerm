using System.Text;
using System.Text.RegularExpressions;

namespace PolyTerm.App.McpBridge;

/// <summary>
/// Thread-safe rolling buffer of decoded, ANSI-stripped terminal output lines.
/// Caps at <see cref="MaxLines"/> (5000) lines and <see cref="MaxChars"/> characters, dropping the oldest as new ones
/// arrive. A line longer than <see cref="MaxLineLength"/> is split.
/// Written by the engine thread via Append(); read by the MCP bridge pipe thread.
/// </summary>
internal sealed partial class TerminalOutputBuffer
{
    private readonly StringBuilder _partial = new();
    private readonly Queue<string>  _lines   = new();
    private const    int            MaxLines = 5000;
    /// <summary>The longest unfinished line to hold, escape sequences included.</summary>
    internal const   int            MaxLineLength = 64 * 1024;
    /// <summary>The most characters to hold in finished lines.</summary>
    internal const   int            MaxChars = 8 * 1024 * 1024;
    private          long           _lineChars; // in _lines, and guarded by it
    private          string?        _leftByMoving; // guarded by _partial
    private          long           _totalLinesWritten;
    private          long           _lastOutputTicks;

    public long          TotalLinesWritten => Volatile.Read(ref _totalLinesWritten);
    public DateTimeOffset LastOutputAt      => new DateTimeOffset(Volatile.Read(ref _lastOutputTicks), TimeSpan.Zero);

    /// <summary>Decodes and accumulates raw output bytes, committing a line each time a <c>\n</c> is seen.</summary>
    public void Append(ReadOnlyMemory<byte> data)
    {
        Volatile.Write(ref _lastOutputTicks, DateTime.UtcNow.Ticks);

        // Best-effort UTF-8; replacement chars for invalid sequences are acceptable
        var text = Encoding.UTF8.GetString(data.Span);
        lock (_partial) // PendingLine reads it from the MCP bridge thread
        foreach (var ch in text)
        {
            if (ch == '\r') continue;
            if (ch == '\n')
            {
                Commit(_partial.ToString());
                _partial.Clear();
                _leftByMoving = null;
            }
            // ESC and BEL are kept until Commit so StripAnsi can see whole escape sequences - dropping
            // ESC here left their parameter text behind ("[?2004h", "]0;user@host: ~").
            else if (ch >= ' ' || ch == '\t' || ch == '\x1B' || ch == '\x07')
            {
                _partial.Append(ch);

                // Windows ConPTY (conhost) often moves to the next line with a cursor-position sequence
                // (ESC[8;1H) instead of "\r\n", so without this a command's output after its first line
                // never gets committed. Only commits when the line has visible text, so a full-screen
                // repaint doesn't turn into a run of blank lines.
                if (ch is 'H' or 'f' or 'd' or 'E' or 'F' && EndsWithRowMovingCsi())
                {
                    // Cleared even with nothing visible in it: kept, it would be cleaned again at every
                    // move, and a program that only moves the cursor would take ever longer.
                    _leftByMoving = CommitVisible(_partial.ToString()) ?? _leftByMoving;
                    _partial.Clear();
                }
                else if (_partial.Length >= MaxLineLength)
                {
                    SplitLongLine();
                }
            }
        }
    }

    /// <summary>
    /// Whether <see cref="_partial"/> ends with a CSI sequence that can move the cursor to a different row:
    /// CUP/HVP (<c>H</c>/<c>f</c>), VPA (<c>d</c>), CNL/CPL (<c>E</c>/<c>F</c>). Parameters are digits and <c>;</c>
    /// only, so private-mode sequences like <c>ESC[?25h</c> never match.
    /// </summary>
    private bool EndsWithRowMovingCsi()
    {
        var i = _partial.Length - 2;
        while (i >= 0 && (char.IsAsciiDigit(_partial[i]) || _partial[i] == ';')) i--;
        return i >= 1 && _partial[i] == '[' && _partial[i - 1] == '\x1B';
    }

    /// <summary>
    /// Commits what there is of a line that has got too long. If it ends inside an escape string (ESC ] and the like),
    /// the rest of that string still has to be stripped, so the next part starts with its opening.
    /// </summary>
    private void SplitLongLine()
    {
        var raw = _partial.ToString();
        CommitVisible(raw);
        _partial.Clear();

        var esc = raw.LastIndexOf('\x1B');
        if (esc >= 0 && esc + 1 < raw.Length && raw[esc + 1] is ']' or 'P' or 'X' or '^' or '_' && raw.IndexOf('\x07', esc) < 0)
            _partial.Append(raw, esc, 2);
    }

    /// <summary>Cleans a line and enqueues it, unless nothing in it can be seen: null then.</summary>
    private string? CommitVisible(string raw)
    {
        var line = Clean(raw);
        if (line.Trim().Length == 0) return null;
        Enqueue(line);
        return line;
    }

    /// <summary>Cleans a completed line and enqueues it.</summary>
    private void Commit(string raw) => Enqueue(Clean(raw));

    /// <summary>Strips ANSI escape sequences, then any stray ESC/BEL left over.</summary>
    private static string Clean(string raw) => StripAnsi(raw).Replace("\x1B", "").Replace("\x07", "");

    /// <summary>Enqueues an already-cleaned line, evicting the oldest line if at capacity.</summary>
    private void Enqueue(string line)
    {
        lock (_lines)
        {
            _lines.Enqueue(line);
            _lineChars += line.Length;
            while (_lines.Count > MaxLines || _lineChars > MaxChars) _lineChars -= _lines.Dequeue().Length;
            Interlocked.Increment(ref _totalLinesWritten);
        }
    }

    /// <summary>
    /// The current line, not yet ended by a newline - usually the shell prompt, or a program waiting for input
    /// ("Password: "). Cleaned like a committed line.
    /// </summary>
    public string PendingLine
    {
        get { lock (_partial) return Clean(_partial.ToString()); }
    }

    /// <summary>
    /// <see cref="PendingLine"/>, or null when it's blank. What the MCP tools append after committed output, so a
    /// prompt with no newline after it (<c>switch&gt;</c>, <c>Password: </c>, <c>--More--</c>) isn't lost.
    /// </summary>
    public string? VisiblePendingLine => PendingLine is { } line && line.Trim().Length > 0 ? line : null;

    /// <summary>
    /// The line that a program waiting for input has left on the screen: <see cref="VisiblePendingLine"/>, or on Windows
    /// perhaps one that ended with the cursor being put after it, which counts as finished here (see <see cref="Append"/>).
    /// </summary>
    public string? PromptLine
    {
        get { lock (_partial) return VisiblePendingLine ?? _leftByMoving; }
    }

    /// <summary>Returns the last <paramref name="count"/> committed lines.</summary>
    public string[] GetRecentLines(int count)
    {
        lock (_lines)
        {
            var skip = Math.Max(0, _lines.Count - count);
            return _lines.Skip(skip).ToArray();
        }
    }

    /// <summary>
    /// Returns lines committed after <paramref name="lineIndex"/> (exclusive).
    /// <paramref name="lineIndex"/> should be a snapshot of <see cref="TotalLinesWritten"/>
    /// taken before the command was sent.
    /// </summary>
    public string[] GetLinesSince(long lineIndex)
    {
        lock (_lines)
        {
            var bufStart = _totalLinesWritten - _lines.Count;
            var skip     = (int)Math.Max(0, lineIndex - bufStart);
            return skip >= _lines.Count ? [] : _lines.Skip(skip).ToArray();
        }
    }

    // In order: OSC/DCS/SOS/PM/APC strings (ESC ] 0;title BEL, terminated by BEL or ST, or running to
    // end of line if unterminated), CSI sequences, escapes with intermediate characters (ESC ( B, ESC # 8),
    // then any other two-character escape, private ones (ESC =, ESC 7) included. ESC [ is left out of the
    // last: alone, it's a CSI sequence that hasn't all arrived.
    [GeneratedRegex(@"\x1B[\]PX^_][^\x07\x1B]*(?:\x07|\x1B\\)?|\x1B\[[0-?]*[ -/]*[@-~]|\x1B[ -/]+[0-~]|\x1B[0-Z\\-~]")]
    private static partial Regex AnsiPattern();

    private static string StripAnsi(string s) => AnsiPattern().Replace(s, "");
}
