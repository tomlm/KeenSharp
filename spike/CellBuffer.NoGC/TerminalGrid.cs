using System;
using System.Runtime.CompilerServices;
using System.Runtime.InteropServices;
using System.Threading;
using Patina;

namespace CellBuffer.NoGC;

/// <summary>
/// The terminal's screen plus scrollback, with every line in one native slab: the zero-GC rewrite of
/// <c>CellBuffer.Baseline.TerminalBuffer</c>, with the same behavior.
/// </summary>
/// <remarks>
/// <para>
/// Memory: <c>capacity × stride</c> cells in one <see cref="NativeMemory"/> block, a per-slot info block, and a
/// ring that maps a logical line (0 = oldest scrollback line) to the slot holding its cells. Scrolling moves slot
/// numbers, never cells, and never allocates: a full-screen scroll at capacity reuses the evicted slot by
/// advancing the ring start, and a partial-region scroll rotates the slot numbers inside the region. Only
/// <see cref="Resize"/> allocates, and it allocates native memory.
/// </para>
/// <para>
/// An owned value: it frees its memory in <see cref="Dispose"/>, and copying it would alias that memory, so pass
/// it by <c>ref</c> and keep one owner (Patina checks this).
/// </para>
/// </remarks>
[Owned]
public unsafe struct TerminalGrid : IDisposable
{
    private static int s_live;

    [Owns]
    private BufferCell* _cells;

    [Owns]
    private LineInfo* _info;

    [Owns]
    private int* _ring;
    private int _capacity;
    private int _stride;
    private int _start;
    private int _length;
    private nint _allocatedCells;

    private int _cols;
    private int _rows;
    private int _yBase;
    private int _yDisp;
    private int _x;
    private int _y;
    private int _scrollTop;
    private int _scrollBottom;
    private long _trimmedLines;

    /// <summary>Creates a grid of <paramref name="cols"/> × <paramref name="rows"/> with room for <paramref name="scrollback"/> more lines.</summary>
    public TerminalGrid(int cols, int rows, int scrollback)
    {
        ArgumentOutOfRangeException.ThrowIfNegativeOrZero(cols);
        ArgumentOutOfRangeException.ThrowIfNegativeOrZero(rows);
        ArgumentOutOfRangeException.ThrowIfNegative(scrollback);

        _cols = cols;
        _rows = rows;
        _scrollBottom = rows - 1;
        EraseAttributes = AttributeData.Default;
        Allocate(rows + scrollback, cols);
        Interlocked.Increment(ref s_live);

        for (var i = 0; i < rows; i++)
        {
            ResetSlot(PushSlot(), BufferCell.Space, isWrapped: false);
        }
    }

    /// <summary>Grids created and not yet disposed, across the process; for leak checks in tests.</summary>
    public static int LiveCount => Volatile.Read(ref s_live);

    /// <summary>Whether this grid holds memory (false for a default or disposed value).</summary>
    public readonly bool IsAllocated => _cells != null;

    /// <summary>The attributes blank lines and erased cells get (the current SGR background, in a terminal).</summary>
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

    /// <summary>Lines dropped off the top of a full scrollback.</summary>
    public readonly long TrimmedLines => _trimmedLines;

    public int ViewportY
    {
        readonly get => _yDisp;
        set => _yDisp = Math.Clamp(value, 0, _yBase);
    }

    /// <summary>The cells of logical line <paramref name="y"/> (0 = oldest), borrowed until the grid next changes shape.</summary>
    public readonly Span<BufferCell> GetLine(int y)
    {
        CheckLine(y);
        return new Span<BufferCell>(Row(SlotAt(y)), _stride);
    }

    public readonly bool IsWrapped(int y)
    {
        CheckLine(y);
        return _info[SlotAt(y)].IsWrapped;
    }

    public readonly long GetVersion(int y)
    {
        CheckLine(y);
        return _info[SlotAt(y)].Version;
    }

    public void SetWrapped(int y, bool value)
    {
        CheckLine(y);
        _info[SlotAt(y)].IsWrapped = value;
    }

    /// <summary>
    /// Writes logical line <paramref name="y"/> as UTF-16 into <paramref name="destination"/> and returns the
    /// length written. Empty cells write nothing; <paramref name="trimRight"/> drops trailing whitespace.
    /// </summary>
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
                // Full screen: the top line goes to scrollback. At capacity the ring start advances and the
                // evicted slot becomes the new bottom line.
                var willBeRecycled = _length >= _capacity;
                ResetSlot(PushSlot(), BlankFill(), isWrapped);
                if (willBeRecycled)
                    _trimmedLines++;
                else
                    _yBase++;

                if (_yDisp + 1 >= _yBase)
                    _yDisp = _yBase;
            }
            else
            {
                // Partial region: the top line's slot moves to the bottom of the region, and the lines between
                // move up one, by moving slot numbers.
                var top = _yBase + _scrollTop;
                var bottom = _yBase + _scrollBottom;
                var slot = SlotAt(top);
                for (var line = top; line < bottom; line++)
                    _ring[RingIndex(line)] = _ring[RingIndex(line + 1)];
                _ring[RingIndex(bottom)] = slot;
                ResetSlot(slot, BlankFill(), isWrapped);
            }
        }
    }

    public void ScrollDown(int lines)
    {
        for (var i = 0; i < lines; i++)
        {
            var top = _yBase + _scrollTop;
            var bottom = _yBase + _scrollBottom;
            var slot = SlotAt(bottom);
            for (var line = bottom; line > top; line--)
                _ring[RingIndex(line)] = _ring[RingIndex(line - 1)];
            _ring[RingIndex(top)] = slot;
            ResetSlot(slot, BlankFill(), isWrapped: false);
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

    // ---- Resize: the same steps as the baseline, on slots. ----

    public void Resize(int newCols, int newRows)
    {
        ArgumentOutOfRangeException.ThrowIfNegativeOrZero(newCols);
        ArgumentOutOfRangeException.ThrowIfNegativeOrZero(newRows);

        var newMaxLength = newRows + (_capacity - _rows);

        // Grow capacity and widen lines in one move (the baseline does both before adding lines).
        if (newMaxLength > _capacity || newCols > _stride)
            Relayout(Math.Max(newMaxLength, _capacity), Math.Max(newCols, _stride));

        while (_length < newRows)
            ResetSlot(PushSlot(), BufferCell.Space, isWrapped: false);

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
                if (belowCursor && !HasSnapshotContent(SlotAt(_length - 1)))
                {
                    _length--;
                }
                else if (_y > 0)
                {
                    _yBase++;
                    _y--;
                }
                else
                {
                    _length--;
                }
            }

            _yDisp = wasFollowing ? _yBase : Math.Min(_yDisp, _yBase);
        }

        // Narrowing lines (the baseline truncates them here) waits for the single relayout at the end: nothing in
        // between reads cells past the new width.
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
                _start = (_start + amountToTrim) % _capacity;
                _length -= amountToTrim;
                _trimmedLines += amountToTrim;
                _yBase = Math.Max(0, _length - _rows);
                _yDisp = wasFollowingBottom
                    ? _yBase
                    : Math.Clamp(_yDisp - amountToTrim, 0, _yBase);
            }
        }

        // One relayout for both a smaller ring and narrower lines.
        var finalCapacity = Math.Min(newMaxLength, _capacity);
        if (finalCapacity != _capacity || newCols != _stride)
            Relayout(finalCapacity, newCols);
    }

    // ---- Cursor and write API (the same as the baseline's). ----

    public void CarriageReturn() => _x = 0;

    public void SetCursor(int x, int y)
    {
        _x = Math.Clamp(x, 0, _cols - 1);
        _y = Math.Clamp(y, 0, _rows - 1);
    }

    /// <summary>
    /// Prints single-width ASCII at the cursor, wrapping onto the next line (and scrolling) when it reaches the
    /// right edge. The cursor may rest one past the last column, as a pending wrap.
    /// </summary>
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
            var slot = SlotAt(_yBase + _y);

            // count is within both the row and the text, so the loop needs no bounds checks.
            var cell = Row(slot) + _x;
            fixed (byte* text = ascii)
            {
                for (var i = 0; i < count; i++, cell++)
                {
                    cell->CodePoint = text[i];
                    cell->Width = 1;
                    cell->Attributes = attributes;
                }
            }

            _info[slot].Version++;
            _x += count;
            ascii = ascii[count..];
        }
    }

    /// <summary>Puts one cell at a viewport position (for wide characters and anything Print doesn't cover).</summary>
    public void SetCell(int x, int y, BufferCell cell)
    {
        if (x < 0 || x >= _stride)
            return;

        var slot = SlotAt(_yBase + y);
        if (cell.Width == 2)
            _info[slot].HasWideCells = true;

        Row(slot)[x] = cell;
        _info[slot].Version++;
    }

    /// <summary>Moves down a line, scrolling the region when the cursor is on its bottom line.</summary>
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
                _info[SlotAt(_yBase + _y)].IsWrapped = true;
        }
    }

    /// <summary>EL: 0 erases from the cursor to the end of the line, 1 from the start to the cursor, 2 the whole line.</summary>
    public void EraseInLine(int mode)
    {
        var slot = SlotAt(_yBase + _y);
        var x = Math.Min(_x, _cols - 1);
        switch (mode)
        {
            case 0:
                Fill(slot, BlankFill(), x, _cols);
                break;
            case 1:
                Fill(slot, BlankFill(), 0, x + 1);
                break;
            case 2:
                Fill(slot, BlankFill(), 0, _cols);
                break;
        }
    }

    /// <summary>ED: 0 erases from the cursor to the end of the screen, 1 from the start to the cursor, 2 everything.</summary>
    public void EraseInDisplay(int mode)
    {
        switch (mode)
        {
            case 0:
                EraseInLine(0);
                for (var row = _y + 1; row < _rows; row++)
                    Fill(SlotAt(_yBase + row), BlankFill(), 0, _stride);
                break;
            case 1:
                for (var row = 0; row < _y; row++)
                    Fill(SlotAt(_yBase + row), BlankFill(), 0, _stride);
                EraseInLine(1);
                break;
            case 2:
                for (var row = 0; row < _rows; row++)
                    Fill(SlotAt(_yBase + row), BlankFill(), 0, _stride);
                break;
        }
    }

    /// <summary>Frees the grid's native memory. Safe to call twice.</summary>
    public void Dispose()
    {
        var wasAllocated = _cells != null;

        // NativeMemory.Free(null) does nothing, so each block is released on every path.
        NativeMemory.Free(_cells);
        NativeMemory.Free(_info);
        NativeMemory.Free(_ring);
        _cells = null;
        _info = null;
        _ring = null;
        _capacity = 0;
        _length = 0;
        if (wasAllocated)
            Interlocked.Decrement(ref s_live);
    }

    // ---- Internals ----

    /// <summary>Per-slot line state, next to the cells rather than in a line object.</summary>
    private struct LineInfo
    {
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

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private readonly int RingIndex(int line)
    {
        var index = _start + line;
        return index >= _capacity ? index - _capacity : index;
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private readonly int SlotAt(int line) => _ring[RingIndex(line)];

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private readonly BufferCell* Row(int slot) => _cells + ((nint)slot * _stride);

    private readonly void CheckLine(int y)
    {
        if ((uint)y >= (uint)_length)
            ThrowLineOutOfRange();
    }

    /// <summary>The slot for a new last line: a free one, or at capacity the oldest line's, advancing the start.</summary>
    private int PushSlot()
    {
        if (_length == _capacity)
        {
            var slot = _ring[_start];
            _start = _start + 1 == _capacity ? 0 : _start + 1;
            return slot;
        }

        return _ring[RingIndex(_length++)];
    }

    private readonly void ResetSlot(int slot, BufferCell fill, bool isWrapped)
    {
        new Span<BufferCell>(Row(slot), _stride).Fill(fill);
        ref var info = ref _info[slot];
        info.IsWrapped = isWrapped;
        info.HasWideCells = fill.Width == 2;
        info.Version++;
    }

    /// <summary>The baseline's BufferLine.Fill: widens the range to cover a wide cell it would split.</summary>
    private readonly void Fill(int slot, BufferCell fill, int startCol, int endCol)
    {
        var cells = Row(slot);
        ref var info = ref _info[slot];
        if (info.HasWideCells)
        {
            if (startCol > 0 && startCol < _stride && cells[startCol - 1].Width == 2)
                startCol--;

            if (endCol < _stride && endCol > 0 && cells[endCol - 1].Width == 2)
                endCol++;
        }

        var end = Math.Min(endCol, _stride);
        if (end > startCol)
            new Span<BufferCell>(cells + startCol, end - startCol).Fill(fill);

        info.Version++;
    }

    private readonly bool HasSnapshotContent(int slot)
    {
        var defaultAttributes = AttributeData.Default;
        var cells = Row(slot);
        for (var i = _stride - 1; i >= 0; i--)
        {
            ref var cell = ref cells[i];
            if ((!cell.IsSpace() && !cell.IsEmpty()) || cell.Attributes != defaultAttributes || cell.Width > 1)
                return true;
        }

        return _info[slot].IsWrapped;
    }

    private void Allocate(int capacity, int stride)
    {
        _cells = (BufferCell*)NativeMemory.Alloc((nuint)capacity * (nuint)stride, (nuint)sizeof(BufferCell));
        _info = (LineInfo*)NativeMemory.AllocZeroed((nuint)capacity, (nuint)sizeof(LineInfo));
        _ring = (int*)NativeMemory.Alloc((nuint)capacity, sizeof(int));
        for (var i = 0; i < capacity; i++)
            _ring[i] = i;

        _capacity = capacity;
        _stride = stride;
        _allocatedCells = (nint)capacity * stride;
        _start = 0;
        _length = 0;
    }

    /// <summary>
    /// Changes the ring to <paramref name="capacity"/> lines of <paramref name="stride"/> cells, keeping the newest
    /// lines that fit, oldest first. Works inside the current cell block when the new layout fits there (a resize
    /// back and forth then allocates nothing), and moves to a fresh block only when it grows past it.
    /// </summary>
    private void Relayout(int capacity, int stride)
    {
        if ((nint)capacity * stride > _allocatedCells)
            Reallocate(capacity, stride);
        else
            RelayoutInPlace(capacity, stride);
    }

    private void RelayoutInPlace(int capacity, int stride)
    {
        var oldCapacity = _capacity;
        var oldStride = _stride;
        var count = Math.Min(_length, capacity);
        var used = (byte*)NativeMemory.AllocZeroed((nuint)Math.Max(oldCapacity, capacity));
        var slots = (int*)NativeMemory.Alloc((nuint)Math.Max(count, 1), sizeof(int));
        try
        {
            // The surviving lines are the last 'count'. Each keeps its slot when that slot still exists.
            var first = _length - count;
            for (var line = 0; line < count; line++)
            {
                var slot = SlotAt(first + line);
                slots[line] = slot;
                if (slot < capacity)
                    used[slot] = 1;
            }

            // A shrinking ring: move lines whose slot is past the new capacity into free slots below it.
            var free = 0;
            for (var line = 0; line < count; line++)
            {
                var slot = slots[line];
                if (slot < capacity)
                    continue;

                while (used[free] != 0)
                    free++;

                new Span<BufferCell>(Row(slot), oldStride).CopyTo(new Span<BufferCell>(Row(free), oldStride));
                _info[free] = _info[slot];
                used[free] = 1;
                slots[line] = free;
            }

            // Re-stride the used rows: narrowing walks up (each row moves down or stays), widening walks down (each
            // row moves up or stays), so no row is overwritten before it moves. Span.CopyTo handles the overlap.
            if (stride < oldStride)
            {
                for (var slot = 0; slot < capacity; slot++)
                {
                    if (used[slot] != 0)
                        new Span<BufferCell>(_cells + ((nint)slot * oldStride), stride).CopyTo(new Span<BufferCell>(_cells + ((nint)slot * stride), stride));
                }
            }
            else if (stride > oldStride)
            {
                for (var slot = capacity - 1; slot >= 0; slot--)
                {
                    if (used[slot] == 0)
                        continue;

                    var target = new Span<BufferCell>(_cells + ((nint)slot * stride), stride);
                    new Span<BufferCell>(_cells + ((nint)slot * oldStride), oldStride).CopyTo(target);
                    target[oldStride..].Fill(BufferCell.Space);
                }
            }

            // New ring: the surviving lines in order, then every free slot. New info: carried over per slot.
            var ring = (int*)NativeMemory.Alloc((nuint)capacity, sizeof(int));
            var info = (LineInfo*)NativeMemory.AllocZeroed((nuint)capacity, (nuint)sizeof(LineInfo));
            for (var line = 0; line < count; line++)
            {
                var slot = slots[line];
                ring[line] = slot;
                info[slot] = _info[slot];
                if (stride != oldStride)
                    info[slot].Version++;
            }

            var next = count;
            for (var slot = 0; slot < capacity; slot++)
            {
                if (used[slot] == 0)
                    ring[next++] = slot;
            }

            NativeMemory.Free(_ring);
            NativeMemory.Free(_info);
            _ring = ring;
            _info = info;
            _capacity = capacity;
            _stride = stride;
            _start = 0;
            _length = count;
        }
        finally
        {
            NativeMemory.Free(used);
            NativeMemory.Free(slots);
        }
    }

    /// <summary>
    /// Moves the lines into fresh memory of <paramref name="capacity"/> lines × <paramref name="stride"/> cells,
    /// oldest first, truncating or padding each line with spaces. Keeps at most <paramref name="capacity"/> lines.
    /// </summary>
    private void Reallocate(int capacity, int stride)
    {
        var oldCells = _cells;
        var oldInfo = _info;
        var oldRing = _ring;
        var oldStart = _start;
        var oldCapacity = _capacity;
        var oldStride = _stride;
        var count = Math.Min(_length, capacity);

        Allocate(capacity, stride);
        var copy = Math.Min(oldStride, stride);
        for (var line = 0; line < count; line++)
        {
            var index = oldStart + line;
            var oldSlot = oldRing[index >= oldCapacity ? index - oldCapacity : index];
            var source = new Span<BufferCell>(oldCells + ((nint)oldSlot * oldStride), copy);
            var target = new Span<BufferCell>(Row(line), stride);
            source.CopyTo(target);
            if (stride > copy)
                target[copy..].Fill(BufferCell.Space);

            _info[line] = oldInfo[oldSlot];
            if (stride != oldStride)
                _info[line].Version++;
        }

        _length = count;
        NativeMemory.Free(oldCells);
        NativeMemory.Free(oldInfo);
        NativeMemory.Free(oldRing);
    }

    private static void ThrowLineOutOfRange() => throw new ArgumentOutOfRangeException("y");

    private static void ThrowDestinationTooSmall() => throw new ArgumentException("Destination is too small for the line's text.", "destination");
}
