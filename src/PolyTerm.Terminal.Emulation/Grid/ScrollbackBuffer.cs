namespace PolyTerm.Terminal;

/// <summary>
/// Ring buffer that holds scrollback lines as cell arrays.
/// Capacity is the max number of lines to keep. Wrapping again at a narrower width may exceed it, so that making the
/// window narrow for a moment loses nothing; the buffer doesn't grow beyond that.
/// </summary>
public sealed class ScrollbackBuffer
{
    private readonly int _capacity;
    private TextRow[] _lines; // longer than the capacity only while full
    private int _head;   // index of oldest line
    private int _count;  // how many lines are filled

    /// <summary>Creates a scrollback buffer that retains at most <paramref name="capacity"/> lines.</summary>
    public ScrollbackBuffer(int capacity)
    {
        _capacity = capacity;
        _lines = new TextRow[capacity];
    }

    /// <summary>Number of lines currently held (more than the capacity only after wrapping again at a narrower width).</summary>
    public int Count => _count;

    /// <summary>Discards every retained line.</summary>
    public void Clear()
    {
        _lines = new TextRow[_capacity];
        _head  = 0;
        _count = 0;
    }

    /// <summary>Appends a line as the newest entry, evicting the oldest line once at capacity.</summary>
    public void Push(Cell[] line) => Push(new TextRow(line, false));

    internal void Push(TextRow line)
    {
        if (_count < _lines.Length)
        {
            _lines[(_head + _count) % _lines.Length] = line;
            _count++;
        }
        else
        {
            // Overwrite oldest
            _lines[_head] = line;
            _head = (_head + 1) % _lines.Length;
        }
    }

    /// <summary>
    /// Returns the line at <paramref name="index"/> from oldest (0) to newest (Count-1).
    /// </summary>
    public Cell[] this[int index] => Row(index).ToArray();

    internal TextRow Row(int index) => _lines[(_head + index) % _lines.Length];

    /// <summary>The newest line doesn't carry on in what is now the screen's first row.</summary>
    internal void EndLastLine()
    {
        if (_count == 0) return;
        ref var last = ref _lines[(_head + _count - 1) % _lines.Length];
        last = last with { Wrapped = false };
    }

    internal void Replace(ReadOnlySpan<TextRow> lines)
    {
        _lines = new TextRow[Math.Max(_capacity, lines.Length)];
        lines.CopyTo(_lines);
        _head  = 0;
        _count = lines.Length;
    }
}
