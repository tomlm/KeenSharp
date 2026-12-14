// Trimmed copy of XTerm.NET src/XTerm.NET/Buffer/TerminalBuffer.cs (MIT, Copyright (c) 2025 Tom Laird-McConnell).
// Margins, reflow, sized runs, images, the saved cursor and the viewport events are cut. The write API at the
// end (Print, LineFeed, EraseInLine, EraseInDisplay) is added, following XTerm.NET's input handler.
using System;
using System.Text;

namespace CellBuffer.Baseline;

/// <summary>The terminal's screen plus scrollback, as a ring of <see cref="BufferLine"/> objects.</summary>
public class TerminalBuffer
{
    private readonly CircularList<BufferLine> _lines;
    private int _yDisp;
    private int _yBase;
    private int _y;
    private int _x;
    private int _scrollBottom;
    private int _scrollTop;
    private int _cols;
    private int _rows;
    private long _trimmedLines;

    public TerminalBuffer(int cols, int rows, int scrollback)
    {
        _cols = cols;
        _rows = rows;
        _lines = new CircularList<BufferLine>(rows + scrollback);
        _scrollTop = 0;
        _scrollBottom = rows - 1;

        for (int i = 0; i < rows; i++)
        {
            _lines.Push(new BufferLine(cols, BufferCell.Space));
        }
    }

    public int ViewportY
    {
        get => _yDisp;
        set => _yDisp = Math.Clamp(value, 0, _yBase);
    }

    public int Length => _lines.Length;
    public int Cols => _cols;
    public int Rows => _rows;
    public int YDisp => _yDisp;
    public int YBase => _yBase;
    public int Y => _y;
    public int X => _x;
    public int ScrollTop => _scrollTop;
    public int ScrollBottom => _scrollBottom;
    public int MaxLength => _lines.MaxLength;

    /// <summary>Lines dropped off the top of a full scrollback.</summary>
    public long TrimmedLines => _trimmedLines;

    /// <summary>Reuse the line a full ring evicts when scrolling, rather than allocating a new one.</summary>
    public bool RecycleScrolledLines { get; set; } = true;

    /// <summary>The attributes blank lines and erased cells get (the current SGR background, in a terminal).</summary>
    public Func<AttributeData>? EraseAttributesProvider { get; set; }

    public BufferLine? GetLine(int y)
    {
        if (y < 0 || y >= _lines.Length)
            return null;
        return _lines[y];
    }

    public BufferLine GetBlankLine(AttributeData attr, bool isWrapped = false)
    {
        var fillCell = BufferCell.Space;
        fillCell.Attributes = attr;
        return new BufferLine(_cols, fillCell) { IsWrapped = isWrapped };
    }

    public void ScrollUp(int lines, bool isWrapped = false)
    {
        for (int i = 0; i < lines; i++)
        {
            BufferLine newLine;

            // Only the full-screen scroll region contributes to scrollback.
            if (_scrollTop == 0 && _scrollBottom == _rows - 1 && _lines.MaxLength > _rows)
            {
                // Reuse the line the ring is about to drop, rather than allocating a replacement.
                if (RecycleScrolledLines
                    && _lines.TryPeekEvictionCandidate(out var recycled)
                    && recycled.Length == _cols)
                {
                    var fill = BufferCell.Space;
                    fill.Attributes = EraseAttributes();
                    recycled.ResetInPlace(fill, isWrapped);
                    newLine = recycled;
                }
                else
                {
                    newLine = GetBlankLine(EraseAttributes(), isWrapped);
                }

                var willBeRecycled = _lines.Length >= _lines.MaxLength;
                _lines.Push(newLine);
                if (willBeRecycled)
                {
                    _trimmedLines++;
                }
                else
                {
                    _yBase++;
                }

                if (_yDisp + 1 >= _yBase)
                {
                    _yDisp = _yBase;
                }
            }
            else
            {
                // A partial scroll region drops a line from the middle of the ring: nothing safe to recycle.
                newLine = GetBlankLine(EraseAttributes(), isWrapped);
                var scrollRegionStart = _yBase + _scrollTop;
                var scrollRegionEnd = _yBase + _scrollBottom;
                _lines.Splice(scrollRegionStart, 1);
                _lines.Splice(scrollRegionEnd, 0, newLine);
            }
        }
    }

    public void ScrollDown(int lines)
    {
        for (int i = 0; i < lines; i++)
        {
            var scrollRegionStart = _yBase + _scrollTop;
            var scrollRegionEnd = _yBase + _scrollBottom;
            _lines.Splice(scrollRegionEnd, 1);
            var newLine = GetBlankLine(EraseAttributes());
            _lines.Splice(scrollRegionStart, 0, newLine);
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

    public void Resize(int newCols, int newRows)
    {
        var nullCell = BufferCell.Space;
        var newMaxLength = newRows + (_lines.MaxLength - _rows);
        if (newMaxLength > _lines.MaxLength)
        {
            _lines.Resize(newMaxLength);
        }

        if (_lines.Length > 0 && _cols < newCols)
        {
            for (int i = 0; i < _lines.Length; i++)
            {
                _lines[i]?.Resize(newCols, nullCell);
            }
        }

        while (_lines.Length < newRows)
        {
            _lines.Push(new BufferLine(newCols, nullCell));
        }

        var yBaseBefore = _yBase;
        _yBase = Math.Min(_yBase, Math.Max(0, _lines.Length - newRows));
        _y += yBaseBefore - _yBase;
        _yDisp = Math.Clamp(_yDisp, 0, _yBase);

        var keepRows = Math.Max(1, newRows);
        if (_lines.Length > _yBase + keepRows)
        {
            var wasFollowing = _yDisp == _yBase;
            while (_lines.Length > _yBase + keepRows)
            {
                var belowCursor = _lines.Length > _yBase + _y + 1;
                if (belowCursor && _lines[_lines.Length - 1]?.HasSnapshotContent() != true)
                {
                    _lines.Pop();
                }
                else if (_y > 0)
                {
                    _yBase++;
                    _y--;
                }
                else
                {
                    _lines.Pop();
                }
            }

            _yDisp = wasFollowing ? _yBase : Math.Min(_yDisp, _yBase);
        }

        if (_lines.Length > 0 && _cols > newCols)
        {
            for (int i = 0; i < _lines.Length; i++)
            {
                _lines[i]?.Resize(newCols, nullCell);
            }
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
            var room = Math.Max(0, _lines.Length - newRows - _yBase);
            var wasFollowing = _yDisp == _yBase;
            var shift = Math.Min(room, wasFollowing ? _y : overflow);
            _yBase += shift;
            _y -= shift;
            if (wasFollowing)
                _yDisp = _yBase;
        }

        _y = Math.Clamp(_y, 0, newBottom);

        if (newMaxLength < _lines.MaxLength)
        {
            var amountToTrim = _lines.Length - newMaxLength;
            if (amountToTrim > 0)
            {
                var wasFollowingBottom = _yDisp == _yBase;
                _lines.TrimStart(amountToTrim);
                _trimmedLines += amountToTrim;
                _yBase = Math.Max(0, _lines.Length - _rows);
                _yDisp = wasFollowingBottom
                    ? _yBase
                    : Math.Clamp(_yDisp - amountToTrim, 0, _yBase);
            }

            _lines.Resize(newMaxLength);
        }
    }

    public void CarriageReturn() => _x = 0;

    public void SetCursor(int x, int y)
    {
        _x = Math.Clamp(x, 0, _cols - 1);
        _y = Math.Clamp(y, 0, _rows - 1);
    }

    // ---- Write API (added): what XTerm.NET's input handler does for printable ASCII, LF, EL and ED. ----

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
            _lines[_yBase + _y]!.SetSingleWidthRun(_x, ascii[..count], attributes);
            _x += count;
            ascii = ascii[count..];
        }
    }

    /// <summary>Puts one cell at a viewport position (for wide characters and anything Print doesn't cover).</summary>
    public void SetCell(int x, int y, BufferCell cell)
        => _lines[_yBase + y]!.SetCell(x, ref cell);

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
                _lines[_yBase + _y]!.IsWrapped = true;
        }
    }

    /// <summary>EL: 0 erases from the cursor to the end of the line, 1 from the start to the cursor, 2 the whole line.</summary>
    public void EraseInLine(int mode)
    {
        var line = _lines[_yBase + _y]!;
        var x = Math.Min(_x, _cols - 1);
        switch (mode)
        {
            case 0:
                line.Fill(BlankFill(), x, _cols);
                break;
            case 1:
                line.Fill(BlankFill(), 0, x + 1);
                break;
            case 2:
                line.Fill(BlankFill(), 0, _cols);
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
                    _lines[_yBase + row]!.Fill(BlankFill());
                break;
            case 1:
                for (var row = 0; row < _y; row++)
                    _lines[_yBase + row]!.Fill(BlankFill());
                EraseInLine(1);
                break;
            case 2:
                for (var row = 0; row < _rows; row++)
                    _lines[_yBase + row]!.Fill(BlankFill());
                break;
        }
    }

    /// <summary>The viewport as text, one line per row.</summary>
    public string PrintViewport()
    {
        var sb = new StringBuilder();
        for (var row = 0; row < _rows; row++)
        {
            sb.AppendLine(_lines[_yDisp + row]?.TranslateToString(trimRight: true));
        }

        return sb.ToString();
    }

    private BufferCell BlankFill()
    {
        var cell = BufferCell.Space;
        cell.Attributes = EraseAttributes();
        return cell;
    }

    private AttributeData EraseAttributes() => EraseAttributesProvider?.Invoke() ?? AttributeData.Default;
}
