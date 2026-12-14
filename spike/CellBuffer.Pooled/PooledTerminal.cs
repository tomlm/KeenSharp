using System;
using System.Buffers;
using System.Threading;
using KeenSharp;
using Patina;

namespace CellBuffer.Pooled;

/// <summary>
/// The terminal's screen plus scrollback in the baseline's shape (a ring of lines), with every line a
/// <see cref="Lease{T}"/> from KeenSharp.Core's managed <see cref="Pool{T}"/> (over <see cref="ArrayPool{T}"/>) instead of
/// a new GC object.
/// </summary>
/// <remarks>
/// <para>
/// This is what KeenSharp lowers this to, with the default (managed) backing:
/// </para>
/// <code>
/// class Line { BufferCell[cols] cells; bool wrapped; ... }
/// class TerminalBuffer { Pool&lt;BufferCell&gt; pool = new(capacity, cols); Ring&lt;Line&gt; lines; ... new(pool) BufferCell[cols] ... }
/// </code>
/// <para>
/// Where the baseline writes <c>new BufferLine(cols)</c>, this calls <c>pool.New()</c>. Where the baseline lets a line go
/// to the GC, this disposes the lease, which returns the array to the pool. A full-screen scroll at capacity reuses the
/// evicted line, as the baseline does. Buffers have a fixed length and may be longer than lines, so only a resize past
/// the buffer length (or past the pool's capacity) takes every line from a new pool: the equivalent of the baseline
/// allocating a new array per line.
/// </para>
/// <para>
/// <b>Against CellBuffer.NativePooled.</b> The logic is line for line the same as <c>NativePooledTerminal</c>; what
/// differs is where the line entries live. A managed <see cref="Lease{T}"/> holds an array reference, and the GC can't
/// see references stored in native memory, so the ring is a managed <c>Line[]</c> (rented from
/// <see cref="ArrayPool{T}.Shared"/>, so a resize that changes its size reuses arrays) indexed by <c>ref</c>, where the
/// native variant uses a <c>NativeMemory</c> block indexed by pointer. In Keen# that choice belongs to the compiler,
/// and swapping backings is the one-line change to the <c>using</c> declaration. In hand-written C# it is not: about 80
/// of the ~580 lines differ. Some 60 are pointer syntax turned into <c>ref</c> syntax (<c>line-&gt;X</c> to
/// <c>line.X</c>, <c>Line*</c> parameters to <c>ref Line</c>); the rest are the pool and lease types, renting and
/// returning the ring, and two <c>Own.Escape</c> calls where a lease is stored in a ring entry (Patina does not track
/// owners inside array elements; it doesn't see through the native variant's pointers either).
/// </para>
/// <para>
/// Managed <c>Pool&lt;T&gt;</c> backing: after warm-up, no operation makes a GC allocation. Creating the terminal, and a
/// resize that needs a new pool, allocate the pool's bookkeeping once (inside KeenSharp.Core).
/// </para>
/// </remarks>
[Owned]
public unsafe struct PooledTerminal : IDisposable
{
    private static int s_live;

    // Declared before the lines: leases are returned before their pool goes (Dispose frees in that order).
    [Owns]
    private Pool<BufferCell> _pool;

    // The ring of line entries, rented from ArrayPool<Line>.Shared so a resize that changes its size reuses arrays.
    [Owns]
    private Line[]? _lines;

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

    public PooledTerminal(int cols, int rows, int scrollback)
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
        _lines = RentRing(_capacity);
        Interlocked.Increment(ref s_live);

        for (var i = 0; i < rows; i++)
        {
            Push(BufferCell.Space, isWrapped: false);
        }
    }

    /// <summary>Terminals created and not yet disposed, across the process; for leak checks in tests.</summary>
    public static int LiveCount => Volatile.Read(ref s_live);

    public readonly bool IsAllocated => _lines is not null;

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

    /// <summary>The pool's leases currently out: one per line.</summary>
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
                // The baseline's Splice: the top line of the region is dropped and a new line is inserted at the
                // bottom. Dropping returns its lease; the new line takes one.
                var top = _yBase + _scrollTop;
                var bottom = _yBase + _scrollBottom;
                LineAt(top).Cells.Dispose();
                for (var line = top; line < bottom; line++)
                    LineAt(line) = LineAt(line + 1);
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
            LineAt(bottom).Cells.Dispose();
            for (var line = bottom; line > top; line--)
                LineAt(line) = LineAt(line - 1);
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

        // A bigger ring or wider lines. Slots may be longer than lines, and the pool may have more slots than the ring,
        // so this only needs a new pool when lines outgrow the slots or outnumber them.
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
                    LineAt(i).Cells.Dispose();
                _start = (_start + amountToTrim) % _capacity;
                _length -= amountToTrim;
                _trimmedLines += amountToTrim;
                _yBase = Math.Max(0, _length - _rows);
                _yDisp = wasFollowingBottom
                    ? _yBase
                    : Math.Clamp(_yDisp - amountToTrim, 0, _yBase);
            }
        }

        // A smaller ring moves only the line entries; narrower lines keep their slots and use fewer cells.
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
            fixed (BufferCell* start = line.Cells.Span.Slice(_x, count))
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

    /// <summary>Returns every line's lease, then frees the ring and the pool. Safe to call twice.</summary>
    public void Dispose()
    {
        var lines = _lines;
        var wasAllocated = lines is not null;
        if (wasAllocated)
        {
            for (var i = 0; i < _length; i++)
                LineAt(i).Cells.Dispose();
            ArrayPool<Line>.Shared.Return(lines!, clearArray: true);
        }

        _lines = null;
        _pool.Dispose();
        _length = 0;
        _capacity = 0;
        if (wasAllocated)
            Interlocked.Decrement(ref s_live);
    }

    // ---- Internals ----

    /// <summary>A line: its cells (a lease from the pool) and its flags. The baseline's BufferLine, unboxed.</summary>
    private struct Line
    {
        public Lease<BufferCell> Cells;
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
        return ref _lines![index >= _capacity ? index - _capacity : index];
    }

    /// <summary>Appends a line with a new lease (the baseline's <c>new BufferLine</c>).</summary>
    private void Push(BufferCell fill, bool isWrapped)
    {
        _length++;
        NewLine(ref LineAt(_length - 1), fill, isWrapped);
    }

    /// <summary>Drops the last line, returning its lease (the baseline's <c>Pop</c>).</summary>
    private void Pop()
    {
        LineAt(_length - 1).Cells.Dispose();
        _length--;
    }

    private readonly void NewLine(ref Line line, BufferCell fill, bool isWrapped)
    {
        line.Cells = Own.Escape(_pool.New());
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
    /// Moves the newest lines that fit into a new pool of <paramref name="capacity"/> slots × <paramref name="width"/>
    /// cells, oldest first, truncating or padding each line, then returns the old leases and frees the old pool.
    /// </summary>
    private void Rebuild(int capacity, int width)
    {
        var count = Math.Min(_length, capacity);
        var first = _length - count;
        var pool = new Pool<BufferCell>(capacity, width);
        var lines = RentRing(capacity);
        var copy = Math.Min(_width, width);
        for (var i = 0; i < count; i++)
        {
            ref var source = ref LineAt(first + i);
            ref var target = ref lines[i];
            target.Cells = Own.Escape(pool.New());
            var cells = target.Cells.Span;
            source.Cells.Span[..copy].CopyTo(cells);
            if (width > copy)
                cells[copy..].Fill(BufferCell.Space);

            target.IsWrapped = source.IsWrapped;
            target.HasWideCells = source.HasWideCells;
            target.Version = source.Version + (width != _width ? 1 : 0);
        }

        for (var i = 0; i < _length; i++)
            LineAt(i).Cells.Dispose();

        ArrayPool<Line>.Shared.Return(_lines!, clearArray: true);
        _pool.Dispose();
        _lines = lines;
        _pool = Own.Move(pool);
        _capacity = capacity;
        _width = width;
        _start = 0;
        _length = count;
    }

    /// <summary>
    /// Changes the ring to <paramref name="capacity"/> line entries, keeping the newest lines that fit, oldest first.
    /// Moves only the entries: every line keeps its lease and its cells stay where they are.
    /// </summary>
    private void Relinearize(int capacity)
    {
        var count = Math.Min(_length, capacity);
        var first = _length - count;
        for (var i = 0; i < first; i++)
            LineAt(i).Cells.Dispose();

        var lines = RentRing(capacity);
        for (var i = 0; i < count; i++)
            lines[i] = LineAt(first + i);

        ArrayPool<Line>.Shared.Return(_lines!, clearArray: true);
        _lines = lines;
        _capacity = capacity;
        _start = 0;
        _length = count;
    }

    /// <summary>Widens every line within its slot, padding with spaces (the baseline's BufferLine.Resize).</summary>
    private void Widen(int width)
    {
        for (var i = 0; i < _length; i++)
        {
            ref var line = ref LineAt(i);
            line.Cells.Span[_width..width].Fill(BufferCell.Space);
            line.Version++;
        }

        _width = width;
    }

    /// <summary>A line's cells: the first <see cref="_width"/> elements of its slot, which may be longer.</summary>
    private readonly Span<BufferCell> Cells(ref Line line) => line.Cells.Span[.._width];

    /// <summary>A ring of at least <paramref name="capacity"/> line entries, cleared (rented arrays may hold old entries).</summary>
    private static Line[] RentRing(int capacity)
    {
        var lines = ArrayPool<Line>.Shared.Rent(capacity);
        Array.Clear(lines);
        return lines;
    }

    private static void ThrowLineOutOfRange() => throw new ArgumentOutOfRangeException("y");

    private static void ThrowDestinationTooSmall() => throw new ArgumentException("Destination is too small for the line's text.", "destination");
}
