using System.Runtime.InteropServices;
using System.Runtime.Versioning;

namespace PolyTerm.Protocols.LocalShell.Platform;

/// <summary>
/// The console layer (ConPTY) that a local shell runs in: the newer one that ships beside PolyTerm (issue #884), or the
/// one built into Windows.
/// </summary>
[SupportedOSPlatform("windows")]
internal sealed class ConsoleLayer
{
    private delegate int CreateFunction(Coord size, nint input, nint output, uint flags, out nint console);
    private delegate int ResizeFunction(nint console, Coord size);
    private delegate void CloseFunction(nint console);

    [StructLayout(LayoutKind.Sequential)]
    private readonly record struct Coord(short X, short Y);

    private static readonly Lazy<ConsoleLayer?> s_shipped = new(() => Load(AppContext.BaseDirectory));

    private readonly CreateFunction _create;
    private readonly ResizeFunction _resize;
    private readonly CloseFunction _close;
    private volatile bool _hasFailed;

    /// <summary>The one built into Windows.</summary>
    public static ConsoleLayer BuiltIn { get; } =
        new("Windows' own", NativeLibrary.Load(Path.Combine(Environment.SystemDirectory, "kernel32.dll")), "");

    /// <summary>The one beside PolyTerm, or null when its files are missing or can't be loaded.</summary>
    public static ConsoleLayer? Shipped => s_shipped.Value;

    /// <summary>What to call it in the log.</summary>
    public string Name { get; }

    /// <summary>It didn't work on this computer, so no more shells are started in it.</summary>
    public bool HasFailed
    {
        get => _hasFailed;
        set => _hasFailed = value;
    }

    private ConsoleLayer(string name, nint library, string prefix)
    {
        Name = name;
        _create = Get<CreateFunction>("CreatePseudoConsole");
        _resize = Get<ResizeFunction>("ResizePseudoConsole");
        _close  = Get<CloseFunction>("ClosePseudoConsole");

        T Get<T>(string function) where T : Delegate =>
            Marshal.GetDelegateForFunctionPointer<T>(NativeLibrary.GetExport(library, prefix + function));
    }

    public int Create(int cols, int rows, nint input, nint output, out nint console) =>
        _create(new Coord((short)cols, (short)rows), input, output, 0, out console);

    public void Resize(nint console, int cols, int rows) => _ = _resize(console, new Coord((short)cols, (short)rows));

    public void Close(nint console) => _close(console);

    /// <summary>Loads the newer layer from a folder, or returns null when its files are missing or can't be loaded.</summary>
    internal static ConsoleLayer? Load(string folder)
    {
        // conpty.dll starts OpenConsole.exe from its own folder. Without it, it would quietly use Windows' own.
        if (!File.Exists(Path.Combine(folder, "OpenConsole.exe"))) return null;
        if (!NativeLibrary.TryLoad(Path.Combine(folder, "conpty.dll"), out var handle)) return null;
        try
        {
            return new ConsoleLayer("Windows Terminal's", handle, "Conpty");
        }
        catch (EntryPointNotFoundException)
        {
            return null;
        }
    }
}
