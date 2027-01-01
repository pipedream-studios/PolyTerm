namespace PolyTerm.Terminal;

/// <summary>
/// Contract for terminal emulator implementations.
/// Future milestones will populate a user-facing emulator list from types that
/// implement this interface (VT100, xterm-256color, VT220, etc.).
/// </summary>
public interface ITerminalEmulator
{
    /// <summary>Current screen width in columns.</summary>
    int Cols { get; }

    /// <summary>Current screen height in rows.</summary>
    int Rows { get; }

    /// <summary>Cursor's current column (0-based).</summary>
    int CursorCol { get; }

    /// <summary>Cursor's current row (0-based).</summary>
    int CursorRow { get; }

    /// <summary>Whether the cursor should be rendered (DECTCEM, CSI ?25h/l).</summary>
    bool CursorVisible { get; }

    /// <summary>
    /// DECCKM (private mode 1) — when true, the four arrow keys should be encoded as application
    /// sequences (<c>ESC O A/B/C/D</c>) instead of normal-mode ones (<c>ESC [ A/B/C/D</c>). Consulted
    /// by the surface layer's key encoder, not by the emulator itself (which only sends <see cref="Reply"/>).
    /// </summary>
    bool CursorKeyApplicationMode { get; }

    /// <summary>
    /// Whether the program wants pasted text between <c>ESC [ 200~</c> and <c>ESC [ 201~</c> (private mode 2004), so
    /// that it can tell it from typing. For the surface layer, which does the pasting.
    /// </summary>
    bool BracketedPasteMode { get; }

    /// <summary>The current terminal title, as last set via OSC 0/1/2.</summary>
    string Title { get; }

    /// <summary>Number of lines currently held in the scrollback buffer.</summary>
    int ScrollbackLineCount { get; }

    /// <summary>Discards all scrollback lines; the visible screen is left untouched.</summary>
    void ClearScrollback();

    /// <summary>
    /// Clears the scrollback and the screen except for the cursor's line, which moves to the top row
    /// (the cursor moves with it), like iTerm2's Clear Buffer (Cmd+K). A line that has autowrapped
    /// across several rows is kept whole. The prompt stays visible
    /// without the remote side having to redraw it. On the alternate screen (vim, htop and so on)
    /// only the scrollback is cleared, because the full-screen program owns that screen.
    /// </summary>
    void ClearScreenAndScrollback();

    /// <summary>Fires whenever the visible screen changes.</summary>
    event EventHandler? ScreenUpdated;

    /// <summary>Fires when the terminal title changes (OSC 0/1/2).</summary>
    event EventHandler<string>? TitleChanged;

    /// <summary>
    /// Fires with the bytes to send back when the program asks about the terminal (CSI 5n, 6n, c and > c, and OSC 7501 ; ?).
    /// Raised during <see cref="Feed"/>, on its thread. PowerShell on macOS and Linux waits for the answer (#859).
    /// </summary>
    event EventHandler<byte[]>? Reply;

    /// <summary>What the program says it is doing (OSC 7501, or OSC 9;4 progress).</summary>
    ProgramStatus Status { get; }

    /// <summary>Fires when <see cref="Status"/> changes, during <see cref="Feed"/> and on its thread.</summary>
    event EventHandler<ProgramStatus>? StatusChanged;

    /// <summary>Feeds raw output bytes from the remote/child process into the emulator, updating grid, cursor, and title state.</summary>
    void Feed(ReadOnlySpan<byte> data);

    /// <summary>
    /// Changes the size. Lines on the main screen and in the scrollback that wrapped by themselves are wrapped again at
    /// the new width, and the cursor stays on its character. The alternate screen is cut, as its program draws it again.
    /// </summary>
    /// <param name="cols">The new width.</param>
    /// <param name="rows">The new height.</param>
    /// <param name="positions">
    /// Places in the text, such as a selection's ends, changed to where they are afterwards. A place past the end of its
    /// line can end up past the last column.
    /// </param>
    void Resize(int cols, int rows, Span<TerminalPosition> positions = default);

    /// <summary>
    /// Whether the other side draws the whole screen again after a resize without knowing the scrollback, as Windows'
    /// console layer does. Then nothing comes back from the scrollback, as it would be drawn over and lost. Also turns
    /// on by itself when that layer announces itself, for example over SSH.
    /// </summary>
    bool RedrawsItself { get; set; }

    /// <summary>Returns the current screen as a [row, col] cell array.</summary>
    Cell[,] GetScreenSnapshot();

    /// <summary>
    /// Returns a scrollback line by logical index (0 = oldest, Count-1 = most recent).
    /// </summary>
    Cell[] GetScrollbackLine(int index);

    /// <summary>
    /// Returns the text of a row, numbered as in <see cref="TerminalPosition.Line"/>, without the empty cells after it.
    /// </summary>
    /// <param name="line">The row, in the scrollback or on the screen.</param>
    /// <param name="wrapped">Whether the line wrapped by itself and carries on in the next row.</param>
    Cell[] GetLine(int line, out bool wrapped);
}
