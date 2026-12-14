// The terminal's screen plus scrollback, CellBuffer.Pooled's PooledTerminal written in Keen#.
//
// The logic is line for line the same. What is gone: every Dispose call, returning the ring to ArrayPool, the
// Own.Escape calls, the hand-written Dispose that walks the ring, and the ordering comment that kept the
// pool alive until the leases were back. What replaces them:
//   - '_pool' is the terminal's allocator, an ordinary owned field: 'new(_pool) BufferCell[n]' takes a buffer from it,
//     and the compiler drops it after everything else the terminal owns.
//   - The ring is an 'OwnerArray<Line>' over 'Lease<Line>.Rent(n)': an owned array of owned lines (each line owns its
//     cells), rented from ArrayPool<Line>.Shared. Dropping the ring drops every line in it, then returns the array.
//   - Assigning to an owned location drops what it held: 'LineAt(i) = default' returns a line's buffer, and
//     '_lines = move lines' drops the old ring with any lines still in it.
//   - 'take LineAt(i)' moves a line out of the ring, leaving the slot empty.
using System;
using System.Threading;
using KeenSharp;

namespace CellBuffer.Keen;

/// <summary>
/// The terminal grid in the baseline's shape (a ring of lines), every line's cells a buffer from the terminal's pool.
/// Managed Pool&lt;T&gt; backing: after warm-up no operation allocates; creating the terminal, and a resize that needs a
/// new pool, allocate the pool's bookkeeping once (inside KeenSharp.Core).
/// </summary>
public unsafe struct KeenTerminal
{
    private static int s_live;

    // The terminal's allocator: 'new(_pool) BufferCell[n]' names it, and it drops after the lines. A resize replaces it.
    private Pool<BufferCell> _pool;

    // The ring of lines, rented from ArrayPool<Line>.Shared: a resize that changes its size reuses arrays.
    private OwnerArray<Line> _lines;

    private int _capacity;
    private int _start;
    private int _length;
    private int _width;

    private int _cols;
    private int _rows;
    private int _yBase;
    private int _yDisp;
    private int _x;
    private int _y;
    private int _scrollTop;
    private int _scrollBottom;
    private long _trimmedLines;

    public KeenTerminal(int cols, int rows, int scrollback)
    {
        ArgumentOutOfRangeException.ThrowIfNegativeOrZero(cols);
        ArgumentOutOfRangeException.ThrowIfNegativeOrZero(rows);
        ArgumentOutOfRangeException.ThrowIfNegative(scrollback);

        _cols = cols;
        _rows = rows;
        _scrollBottom = rows - 1;
        EraseAttributes = AttributeData.Default;
        _capacity = rows + scrollback;
        _width = cols;
        _pool = new Pool<BufferCell>(_capacity, cols);
        _lines = new OwnerArray<Line>(Lease<Line>.Rent(_capacity));
        Interlocked.Increment(ref s_live);

        for (var i = 0; i < rows; i++)
        {
            Push(BufferCell.Space, isWrapped: false);
        }
    }

    /// <summary>Terminals created and not yet dropped, across the process; for leak checks in tests.</summary>
    public static int LiveCount => Volatile.Read(ref s_live);

    public readonly bool IsAllocated => _lines.Length != 0;

    /// <summary>The attributes blank lines and erased cells get.</summary>
    public AttributeData EraseAttributes;

    public readonly int Length => _length;
    public readonly int Cols => _cols;
    public readonly int Rows => _rows;
    public readonly int YDisp => _yDisp;
    public readonly int YBase => _yBase;
    public readonly int Y => _y;
    public readonly int X => _x;
    public readonly int ScrollTop => _scrollTop;
    public readonly int ScrollBottom => _scrollBottom;
    public readonly int MaxLength => _capacity;
    public readonly long TrimmedLines => _trimmedLines;

    /// <summary>The pool's buffers currently out: one per line.</summary>
    public readonly int LeasesInUse => _pool.InUse;

    public int ViewportY
    {
        readonly get => _yDisp;
        set => _yDisp = Math.Clamp(value, 0, _yBase);
    }

    public readonly Span<BufferCell> GetLine(int y) => Cells(ref LineAt(y));

    public readonly bool IsWrapped(int y) => LineAt(y).IsWrapped;

    public readonly int WriteText(int y, Span<char> destination, bool trimRight = false)
    {
        var cells = GetLine(y);
        var written = 0;
        foreach (ref readonly var cell in cells)
        {
            var codePoint = cell.CodePoint;
            if (codePoint == 0)
                continue;

            var needed = codePoint <= 0xFFFF ? 1 : 2;
            if (written + needed > destination.Length)
                ThrowDestinationTooSmall();

            if (needed == 1)
            {
                destination[written++] = (char)codePoint;
            }
            else
            {
                var value = codePoint - 0x10000;
                destination[written++] = (char)(0xD800 + (value >> 10));
                destination[written++] = (char)(0xDC00 + (value & 0x3FF));
            }
        }

        if (trimRight)
        {
            while (written > 0 && char.IsWhiteSpace(destination[written - 1]))
                written--;
        }

        return written;
    }

    // ---- Scrolling ----

    public void ScrollUp(int lines, bool isWrapped = false)
    {
        for (var i = 0; i < lines; i++)
        {
            if (_scrollTop == 0 && _scrollBottom == _rows - 1 && _capacity > _rows)
            {
                var willBeRecycled = _length >= _capacity;
                if (willBeRecycled)
                {
                    // The baseline's recycling: the evicted line becomes the new bottom line.
                    _start = _start + 1 == _capacity ? 0 : _start + 1;
                    Reset(ref LineAt(_length - 1), BlankFill(), isWrapped);
                    _trimmedLines++;
                }
                else
                {
                    Push(BlankFill(), isWrapped);
                    _yBase++;
                }

                if (_yDisp + 1 >= _yBase)
                    _yDisp = _yBase;
            }
            else
            {
                // The baseline's Splice: the top line of the region drops, the rest move up, and a new line goes in at
                // the bottom. The top line drops first, so its buffer is back before the new line takes one.
                var top = _yBase + _scrollTop;
                var bottom = _yBase + _scrollBottom;
                LineAt(top) = default;
                for (var line = top; line < bottom; line++)
                    LineAt(line) = take LineAt(line + 1);
                NewLine(ref LineAt(bottom), BlankFill(), isWrapped);
            }
        }
    }

    public void ScrollDown(int lines)
    {
        for (var i = 0; i < lines; i++)
        {
            var top = _yBase + _scrollTop;
            var bottom = _yBase + _scrollBottom;
            LineAt(bottom) = default;
            for (var line = bottom; line > top; line--)
                LineAt(line) = take LineAt(line - 1);
            NewLine(ref LineAt(top), BlankFill(), isWrapped: false);
        }
    }

    public void SetScrollRegion(int top, int bottom)
    {
        _scrollTop = Math.Clamp(top, 0, _rows - 1);
        _scrollBottom = Math.Clamp(bottom, _scrollTop, _rows - 1);
    }

    public void ResetScrollRegion()
    {
        _scrollTop = 0;
        _scrollBottom = _rows - 1;
    }

    // ---- Resize: the baseline's steps. ----

    public void Resize(int newCols, int newRows)
    {
        ArgumentOutOfRangeException.ThrowIfNegativeOrZero(newCols);
        ArgumentOutOfRangeException.ThrowIfNegativeOrZero(newRows);

        var newMaxLength = newRows + (_capacity - _rows);

        // A bigger ring or wider lines. Buffers may be longer than lines, and the pool may have more buffers than the
        // ring has lines, so this only needs a new pool when lines outgrow the buffers or outnumber them.
        if (newMaxLength > _pool.Capacity || newCols > _pool.SlotLength)
        {
            Rebuild(Math.Max(newMaxLength, _capacity), Math.Max(newCols, _width));
        }
        else
        {
            if (newMaxLength > _capacity)
                Relinearize(newMaxLength);
            if (newCols > _width)
                Widen(newCols);
        }

        while (_length < newRows)
            Push(BufferCell.Space, isWrapped: false);

        var yBaseBefore = _yBase;
        _yBase = Math.Min(_yBase, Math.Max(0, _length - newRows));
        _y += yBaseBefore - _yBase;
        _yDisp = Math.Clamp(_yDisp, 0, _yBase);

        var keepRows = Math.Max(1, newRows);
        if (_length > _yBase + keepRows)
        {
            var wasFollowing = _yDisp == _yBase;
            while (_length > _yBase + keepRows)
            {
                var belowCursor = _length > _yBase + _y + 1;
                if (belowCursor && !HasSnapshotContent(ref LineAt(_length - 1)))
                {
                    Pop();
                }
                else if (_y > 0)
                {
                    _yBase++;
                    _y--;
                }
                else
                {
                    Pop();
                }
            }

            _yDisp = wasFollowing ? _yBase : Math.Min(_yDisp, _yBase);
        }

        var oldRows = _rows;
        _cols = newCols;
        _rows = newRows;

        _scrollBottom = _scrollBottom == oldRows - 1 ? newRows - 1 : Math.Min(_scrollBottom, newRows - 1);
        _scrollTop = Math.Min(_scrollTop, newRows - 1);
        _x = Math.Clamp(_x, 0, Math.Max(0, newCols - 1));

        var newBottom = Math.Max(0, newRows - 1);
        if (_y > newBottom)
        {
            var overflow = _y - newBottom;
            var room = Math.Max(0, _length - newRows - _yBase);
            var wasFollowing = _yDisp == _yBase;
            var shift = Math.Min(room, wasFollowing ? _y : overflow);
            _yBase += shift;
            _y -= shift;
            if (wasFollowing)
                _yDisp = _yBase;
        }

        _y = Math.Clamp(_y, 0, newBottom);

        if (newMaxLength < _capacity)
        {
            var amountToTrim = _length - newMaxLength;
            if (amountToTrim > 0)
            {
                var wasFollowingBottom = _yDisp == _yBase;
                for (var i = 0; i < amountToTrim; i++)
                    LineAt(i) = default;
                _start = (_start + amountToTrim) % _capacity;
                _length -= amountToTrim;
                _trimmedLines += amountToTrim;
                _yBase = Math.Max(0, _length - _rows);
                _yDisp = wasFollowingBottom
                    ? _yBase
                    : Math.Clamp(_yDisp - amountToTrim, 0, _yBase);
            }
        }

        // A smaller ring moves only the lines; narrower lines keep their buffers and use fewer cells.
        if (newMaxLength < _capacity)
            Relinearize(newMaxLength);
        if (newCols < _width)
            _width = newCols;
    }

    // ---- Cursor and write API (the same as the baseline's). ----

    public void CarriageReturn() => _x = 0;

    public void SetCursor(int x, int y)
    {
        _x = Math.Clamp(x, 0, _cols - 1);
        _y = Math.Clamp(y, 0, _rows - 1);
    }

    public void Print(ReadOnlySpan<byte> ascii, AttributeData attributes)
    {
        while (!ascii.IsEmpty)
        {
            if (_x >= _cols)
            {
                _x = 0;
                LineFeed(isWrapped: true);
            }

            var count = Math.Min(ascii.Length, _cols - _x);
            ref var line = ref LineAt(_yBase + _y);
            // count is within both the line and the text, so the loop needs no bounds checks.
            fixed (BufferCell* start = line.Cells.AsSpan(_x, count))
            fixed (byte* text = ascii)
            {
                var cell = start;
                for (var i = 0; i < count; i++, cell++)
                {
                    cell->CodePoint = text[i];
                    cell->Width = 1;
                    cell->Attributes = attributes;
                }
            }

            line.Version++;
            _x += count;
            ascii = ascii[count..];
        }
    }

    public void SetCell(int x, int y, BufferCell cell)
    {
        if (x < 0 || x >= _width)
            return;

        ref var line = ref LineAt(_yBase + y);
        if (cell.Width == 2)
            line.HasWideCells = true;

        Cells(ref line)[x] = cell;
        line.Version++;
    }

    public void LineFeed(bool isWrapped = false)
    {
        if (_y == _scrollBottom)
        {
            ScrollUp(1, isWrapped);
        }
        else if (_y < _rows - 1)
        {
            _y++;
            if (isWrapped)
                LineAt(_yBase + _y).IsWrapped = true;
        }
    }

    public void EraseInLine(int mode)
    {
        ref var line = ref LineAt(_yBase + _y);
        var x = Math.Min(_x, _cols - 1);
        switch (mode)
        {
            case 0:
                Fill(ref line, BlankFill(), x, _cols);
                break;
            case 1:
                Fill(ref line, BlankFill(), 0, x + 1);
                break;
            case 2:
                Fill(ref line, BlankFill(), 0, _cols);
                break;
        }
    }

    public void EraseInDisplay(int mode)
    {
        switch (mode)
        {
            case 0:
                EraseInLine(0);
                for (var row = _y + 1; row < _rows; row++)
                    Fill(ref LineAt(_yBase + row), BlankFill(), 0, _width);
                break;
            case 1:
                for (var row = 0; row < _y; row++)
                    Fill(ref LineAt(_yBase + row), BlankFill(), 0, _width);
                EraseInLine(1);
                break;
            case 2:
                for (var row = 0; row < _rows; row++)
                    Fill(ref LineAt(_yBase + row), BlankFill(), 0, _width);
                break;
        }
    }

    /// <summary>
    /// The terminal's drop: it only keeps the live count. The compiler drops the ring (every line returns its buffer)
    /// and then the pool, after this.
    /// </summary>
    public void Dispose()
    {
        if (_lines.Length != 0)
            Interlocked.Decrement(ref s_live);
        _length = 0;
        _capacity = 0;
    }

    // ---- Internals ----

    /// <summary>A line: its cells (a buffer from the terminal's pool) and its flags. The baseline's BufferLine, unboxed.</summary>
    private struct Line
    {
        public BufferCell[] Cells;
        public long Version;
        public bool IsWrapped;
        public bool HasWideCells;
    }

    private readonly BufferCell BlankFill()
    {
        var cell = BufferCell.Space;
        cell.Attributes = EraseAttributes;
        return cell;
    }

    private readonly ref Line LineAt(int line)
    {
        if ((uint)line >= (uint)_length)
            ThrowLineOutOfRange();

        var index = _start + line;
        return ref _lines[index >= _capacity ? index - _capacity : index];
    }

    /// <summary>Appends a line with new cells (the baseline's <c>new BufferLine</c>).</summary>
    private void Push(BufferCell fill, bool isWrapped)
    {
        _length++;
        NewLine(ref LineAt(_length - 1), fill, isWrapped);
    }

    /// <summary>Drops the last line (the baseline's <c>Pop</c>).</summary>
    private void Pop()
    {
        LineAt(_length - 1) = default;
        _length--;
    }

    private readonly void NewLine(ref Line line, BufferCell fill, bool isWrapped)
    {
        line.Cells = new(_pool) BufferCell[_pool.SlotLength];
        line.Version = 0;
        line.HasWideCells = false;
        Reset(ref line, fill, isWrapped);
    }

    private readonly void Reset(ref Line line, BufferCell fill, bool isWrapped)
    {
        Cells(ref line).Fill(fill);
        line.IsWrapped = isWrapped;
        line.HasWideCells = fill.Width == 2;
        line.Version++;
    }

    private readonly void Fill(ref Line line, BufferCell fill, int startCol, int endCol)
    {
        var cells = Cells(ref line);
        if (line.HasWideCells)
        {
            if (startCol > 0 && startCol < cells.Length && cells[startCol - 1].Width == 2)
                startCol--;

            if (endCol < cells.Length && endCol > 0 && cells[endCol - 1].Width == 2)
                endCol++;
        }

        var end = Math.Min(endCol, cells.Length);
        if (end > startCol)
            cells[startCol..end].Fill(fill);

        line.Version++;
    }

    private readonly bool HasSnapshotContent(ref Line line)
    {
        var defaultAttributes = AttributeData.Default;
        var cells = Cells(ref line);
        for (var i = cells.Length - 1; i >= 0; i--)
        {
            ref var cell = ref cells[i];
            if ((!cell.IsSpace() && !cell.IsEmpty()) || cell.Attributes != defaultAttributes || cell.Width > 1)
                return true;
        }

        return line.IsWrapped;
    }

    /// <summary>
    /// Copies the newest lines that fit into a new pool of <paramref name="capacity"/> buffers × <paramref name="width"/>
    /// cells, oldest first, truncating or padding each line; then the old ring drops (returning the old buffers) and
    /// the old pool after it.
    /// </summary>
    private void Rebuild(int capacity, int width)
    {
        var count = Math.Min(_length, capacity);
        var first = _length - count;
        var newPool = new Pool<BufferCell>(capacity, width);
        var lines = new OwnerArray<Line>(Lease<Line>.Rent(capacity));
        var copy = Math.Min(_width, width);
        for (var i = 0; i < count; i++)
        {
            ref var source = ref LineAt(first + i);
            ref var target = ref lines[i];
            target.Cells = new(newPool) BufferCell[width];
            var cells = target.Cells.AsSpan();
            source.Cells.AsSpan(0, copy).CopyTo(cells);
            if (width > copy)
                cells[copy..].Fill(BufferCell.Space);

            target.IsWrapped = source.IsWrapped;
            target.HasWideCells = source.HasWideCells;
            target.Version = source.Version + (width != _width ? 1 : 0);
        }

        _lines = move lines;    // the old ring drops: every old line returns its buffer to the old pool, then the array
                                // goes back to ArrayPool<Line>.Shared
        _pool = move newPool;   // then the old pool drops, with nothing out
        _capacity = capacity;
        _width = width;
        _start = 0;
        _length = count;
    }

    /// <summary>
    /// Changes the ring to <paramref name="capacity"/> lines, keeping the newest lines that fit, oldest first. Only the
    /// lines move: each keeps its buffer. The lines that don't fit drop with the old ring.
    /// </summary>
    private void Relinearize(int capacity)
    {
        var count = Math.Min(_length, capacity);
        var first = _length - count;
        var lines = new OwnerArray<Line>(Lease<Line>.Rent(capacity));
        for (var i = 0; i < count; i++)
            lines[i] = take LineAt(first + i);

        _lines = move lines;
        _capacity = capacity;
        _start = 0;
        _length = count;
    }

    /// <summary>Widens every line within its buffer, padding with spaces (the baseline's BufferLine.Resize).</summary>
    private void Widen(int width)
    {
        for (var i = 0; i < _length; i++)
        {
            ref var line = ref LineAt(i);
            line.Cells.AsSpan(_width, width - _width).Fill(BufferCell.Space);
            line.Version++;
        }

        _width = width;
    }

    /// <summary>A line's cells: the first <c>_width</c> elements of its buffer, which may be longer.</summary>
    private readonly Span<BufferCell> Cells(ref Line line) => line.Cells.AsSpan(0, _width);

    private static void ThrowLineOutOfRange() => throw new ArgumentOutOfRangeException("y");

    private static void ThrowDestinationTooSmall() => throw new ArgumentException("Destination is too small for the line's text.", "destination");
}
