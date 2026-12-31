namespace PolyTerm.Terminal;

/// <summary>
/// 2D cell grid for the terminal active screen.
/// Not thread-safe — all mutations happen on the engine thread; renderer reads a snapshot.
/// </summary>
public sealed class CellGrid
{
    private Cell[] _cells;
    // Per row: true when the row's text ran past its last column and carried on (autowrapped) onto
    // the next row, i.e. the two rows are one logical line. Moves with its row when the grid scrolls.
    private bool[] _wrapped;
    private int _cols;
    private int _rows;

    /// <summary>Current column count.</summary>
    public int Cols => _cols;

    /// <summary>Current row count.</summary>
    public int Rows => _rows;

    /// <summary>Creates a grid of the given size, filled with blank cells.</summary>
    public CellGrid(int cols, int rows)
    {
        _cols = cols;
        _rows = rows;
        _cells = new Cell[cols * rows];
        _wrapped = new bool[rows];
        Fill(Cell.Empty);
    }

    /// <summary>Creates a grid that shows <paramref name="text"/> from the top; rows that don't fit are left out.</summary>
    internal CellGrid(int cols, int rows, ReadOnlySpan<TextRow> text) : this(cols, rows)
    {
        for (var r = 0; r < Math.Min(rows, text.Length); r++)
        {
            var row = _cells.AsSpan(r * cols, cols);
            text[r].Cells.CopyTo(row);
            if (text[r].Wrapped) row[text[r].Length..].Clear(); // not part of the line, see GetRow
            _wrapped[r] = text[r].Wrapped;
        }
    }

    /// <summary>
    /// The row's text. A wrapped row can end in cells that aren't part of its line (codepoint 0), where a wide character
    /// didn't fit; those are left out. Any other row ends at its last cell that shows something.
    /// </summary>
    internal TextRow GetRow(int row)
    {
        var cells = _cells.AsSpan(row * _cols, _cols);
        var wrapped = _wrapped[row];
        var length = _cols;
        while (length > 0 && cells[length - 1] is { IsContinuation: false } cell
            && (wrapped ? cell.Codepoint == 0 : cell.IsBlank && cell.Attribute == CellAttribute.Default)) length--;
        return new TextRow(cells[..length].ToArray(), wrapped);
    }

    /// <summary>Gets a mutable reference to the cell at the given column/row.</summary>
    public ref Cell this[int col, int row] => ref _cells[row * _cols + col];

    /// <summary>Whether <paramref name="row"/> autowrapped onto the next row (they are one logical line).</summary>
    public bool IsWrapped(int row) => _wrapped[row];

    /// <summary>Marks whether <paramref name="row"/> autowrapped onto the next row.</summary>
    public void SetWrapped(int row, bool wrapped) => _wrapped[row] = wrapped;

    /// <summary>
    /// Resizes the grid in place, preserving the overlapping top-left region and
    /// filling any newly exposed cells as blank.
    /// </summary>
    public void Resize(int newCols, int newRows)
    {
        var newCells = new Cell[newCols * newRows];
        for (var i = 0; i < newCells.Length; i++)
            newCells[i] = Cell.Empty;

        var copyRows = Math.Min(_rows, newRows);
        var copyCols = Math.Min(_cols, newCols);
        for (var r = 0; r < copyRows; r++)
        for (var c = 0; c < copyCols; c++)
            newCells[r * newCols + c] = _cells[r * _cols + c];

        // Wrap points only hold for the old width, so they are kept only when the width is unchanged.
        var newWrapped = new bool[newRows];
        if (newCols == _cols) Array.Copy(_wrapped, newWrapped, copyRows);

        _cells   = newCells;
        _wrapped = newWrapped;
        _cols    = newCols;
        _rows  = newRows;
    }

    /// <summary>Scroll up by <paramref name="lines"/>, filling vacated rows with empty cells.</summary>
    public void ScrollUp(int lines, int top, int bottom)
    {
        lines = Math.Min(lines, bottom - top + 1);
        var src = top + lines;
        var dst = top;
        var count = bottom - top + 1 - lines;
        if (count > 0)
        {
            Array.Copy(_cells, src * _cols, _cells, dst * _cols, count * _cols);
            Array.Copy(_wrapped, src, _wrapped, dst, count);
        }
        if (top > 0) _wrapped[top - 1] = false; // the row it carried on in has gone
        // Clear vacated rows
        for (var r = bottom - lines + 1; r <= bottom; r++)
            ClearRow(r);
    }

    /// <summary>Scroll down by <paramref name="lines"/>, filling vacated rows with empty cells.</summary>
    public void ScrollDown(int lines, int top, int bottom)
    {
        lines = Math.Min(lines, bottom - top + 1);
        var src = top;
        var dst = top + lines;
        var count = bottom - top + 1 - lines;
        if (count > 0)
        {
            Array.Copy(_cells, src * _cols, _cells, dst * _cols, count * _cols);
            Array.Copy(_wrapped, src, _wrapped, dst, count);
        }
        if (top > 0) _wrapped[top - 1] = false;
        _wrapped[bottom] = false;
        for (var r = top; r < top + lines; r++)
            ClearRow(r);
    }

    /// <summary>Clears an entire row to blank cells, optionally applying <paramref name="attr"/> (e.g. background color) to the blanks.</summary>
    public void ClearRow(int row, CellAttribute? attr = null)
    {
        var blank = Erased(attr);
        for (var c = 0; c < _cols; c++)
            _cells[row * _cols + c] = blank;
        _wrapped[row] = false;
    }

    /// <summary>Clears cells <paramref name="colStart"/>..<paramref name="colEnd"/> (inclusive) on <paramref name="row"/> to blank, optionally applying <paramref name="attr"/>.</summary>
    public void ClearRegion(int colStart, int row, int colEnd, CellAttribute? attr = null)
    {
        var blank = Erased(attr);
        for (var c = colStart; c <= colEnd; c++)
            _cells[row * _cols + c] = blank;
        if (colEnd == _cols - 1) _wrapped[row] = false; // as xterm: the line now ends here
    }

    // Only the background of an erased cell shows. Codepoint 0 tells it from a space, which is text and can wrap.
    private static Cell Erased(CellAttribute? attr) =>
        attr is { } a && a.Background != TerminalColor.Default ? new Cell { Attribute = a } : Cell.Empty;

    /// <summary>Returns a defensive copy of the backing cell array, in row-major order.</summary>
    public Cell[] TakeSnapshot() => (Cell[])_cells.Clone();

    private void Fill(Cell fill)
    {
        for (var i = 0; i < _cells.Length; i++)
            _cells[i] = fill;
    }
}
