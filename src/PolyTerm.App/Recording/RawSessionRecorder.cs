using PolyTerm.Engine;

namespace PolyTerm.App.Recording;

/// <summary>
/// Writes raw terminal bytes (VT sequences included) to a file.
/// Useful for debugging the emulator or piping to other tools.
/// </summary>
internal sealed class RawSessionRecorder : SessionRecorder
{
    private readonly FileStream _file;

    /// <summary>Opens <paramref name="path"/> (truncating any existing file) and starts tailing <paramref name="channel"/>'s raw output.</summary>
    public RawSessionRecorder(string path, ITerminalChannel channel) : base(channel)
    {
        _file = new FileStream(path, FileMode.Create, FileAccess.Write,
            FileShare.Read, bufferSize: 4096, useAsync: false);
        Start();
    }

    protected override void Write(ReadOnlySpan<byte> data)
    {
        _file.Write(data);
        _file.Flush();
    }

    protected override void CloseFile() => _file.Dispose();
}
