using System.Diagnostics;
using System.Text;
using System.Text.Json;
using PolyTerm.Engine;

namespace PolyTerm.App.Recording;

/// <summary>
/// Records terminal output in the asciicast v2 format (https://docs.asciinema.org/manual/asciicast/v2/).
/// The resulting .cast file can be played back with <c>asciinema play</c> or embedded on asciinema.org.
/// The elapsed-time clock runs on while the recording is paused or moves to another channel, so later
/// events still land at the right time.
/// </summary>
internal sealed class AsciicastRecorder : SessionRecorder
{
    private readonly StreamWriter _writer;
    private readonly Stopwatch _timer = Stopwatch.StartNew();

    /// <summary>Opens <paramref name="path"/> (truncating any existing file) and writes the asciicast v2 header, then starts tailing <paramref name="channel"/>'s output.</summary>
    public AsciicastRecorder(string path, ITerminalChannel channel, int cols, int rows, string title) : base(channel)
    {
        _writer = new StreamWriter(
            new FileStream(path, FileMode.Create, FileAccess.Write, FileShare.Read),
            Encoding.UTF8, leaveOpen: false);

        // asciicast v2 header — one JSON object on line 1
        _writer.WriteLine(JsonSerializer.Serialize(new
        {
            version   = 2,
            width     = cols,
            height    = rows,
            timestamp = DateTimeOffset.UtcNow.ToUnixTimeSeconds(),
            title     = title,
        }));
        _writer.Flush();

        Start();
    }

    protected override void Write(ReadOnlySpan<byte> data)
    {
        // asciicast event: [elapsed_seconds, "o", "data_as_utf8_string"]
        var elapsed = _timer.Elapsed.TotalSeconds;
        var text    = Encoding.UTF8.GetString(data);
        _writer.Write('[');
        _writer.Write(elapsed.ToString("F6", System.Globalization.CultureInfo.InvariantCulture));
        _writer.Write(",\"o\",");
        _writer.Write(JsonSerializer.Serialize(text));
        _writer.WriteLine(']');
        _writer.Flush();
    }

    protected override void CloseFile() => _writer.Dispose();
}
