// Trimmed copy of XTerm.NET src/XTerm.NET/Buffer/BufferLine.cs and BufferLine.Version.cs
// (MIT, Copyright (c) 2025 Tom Laird-McConnell). Images, sixel, links, marks, sized runs, the render cache
// and LineAttribute are cut; the cell core is unchanged.
using System;
using System.Text;

namespace CellBuffer.Baseline;

/// <summary>One line of the buffer: a class holding its own cell array.</summary>
public class BufferLine
{
    private BufferCell[] _cells;
    private int _length;
    private bool _isWrapped;
    private long _version;

    public int Length => _length;

    public bool IsWrapped
    {
        get => _isWrapped;
        set => _isWrapped = value;
    }

    /// <summary>Incremented on every change, so a renderer can tell a line changed.</summary>
    public long Version => _version;

    public bool HasWideCells { get; private set; }

    public BufferLine(int cols, BufferCell? fillCell = null)
    {
        _length = cols;
        _cells = new BufferCell[cols];
        _isWrapped = false;

        var fill = fillCell ?? BufferCell.Space;
        if (fill.Width == 2)
            HasWideCells = true;

        for (int i = 0; i < cols; i++)
        {
            _cells[i] = fill;
        }
    }

    public BufferCell this[int index]
    {
        get
        {
            if (index < 0 || index >= _length)
                return BufferCell.Empty;
            return _cells[index];
        }
        set
        {
            if (index >= 0 && index < _length)
            {
                if (value.Width == 2)
                    HasWideCells = true;

                _cells[index] = value;
                MarkChanged();
            }
        }
    }

    public void SetCell(int index, ref BufferCell cell)
    {
        if (index >= 0 && index < _length)
        {
            if (cell.Width == 2)
                HasWideCells = true;

            _cells[index] = cell;
            MarkChanged();
        }
    }

    public void SetSingleWidthRun(int index, ReadOnlySpan<byte> ascii, AttributeData attributes)
    {
        if (index < 0 || ascii.Length == 0 || index + ascii.Length > _length)
            return;

        var cells = _cells.AsSpan(index, ascii.Length);
        for (var i = 0; i < ascii.Length; i++)
        {
            cells[i].CodePoint = ascii[i];
            cells[i].Width = 1;
            cells[i].Attributes = attributes;
        }

        MarkChanged();
    }

    public int GetCodePoint(int index)
    {
        if (index >= 0 && index < _length)
            return _cells[index].CodePoint;
        return 0;
    }

    public void Resize(int cols, BufferCell fillCell)
    {
        if (cols == _length)
            return;

        if (cols > _length)
        {
            var newCells = new BufferCell[cols];
            Array.Copy(_cells, newCells, _length);
            for (int i = _length; i < cols; i++)
            {
                newCells[i] = fillCell;
            }
            _cells = newCells;
        }
        else
        {
            var newCells = new BufferCell[cols];
            Array.Copy(_cells, newCells, cols);
            _cells = newCells;
        }
        MarkChanged();
        _length = cols;
    }

    public void Fill(BufferCell fillCell, int startCol = 0, int endCol = -1)
    {
        if (endCol == -1)
            endCol = _length;

        if (HasWideCells)
        {
            if (startCol > 0 && startCol < _length && GetWidth(startCol - 1) == 2)
                startCol--;

            if (endCol < _length && endCol > 0 && GetWidth(endCol - 1) == 2)
                endCol++;
        }

        for (int i = startCol; i < endCol && i < _length; i++)
        {
            _cells[i] = fillCell;
        }

        MarkChanged();
    }

    public void CopyCellsFrom(BufferLine src, int srcCol, int destCol, int length, bool applyInReverse)
    {
        if (ReferenceEquals(src, this) && destCol > srcCol && destCol < srcCol + length)
            applyInReverse = true;

        HasWideCells |= src.HasWideCells;

        if (applyInReverse)
        {
            for (int i = length - 1; i >= 0; i--)
            {
                if (destCol + i < _length && srcCol + i < src._length)
                {
                    _cells[destCol + i] = src._cells[srcCol + i];
                }
            }
        }
        else
        {
            for (int i = 0; i < length; i++)
            {
                if (destCol + i < _length && srcCol + i < src._length)
                {
                    _cells[destCol + i] = src._cells[srcCol + i];
                }
            }
        }

        MarkChanged();
    }

    public string TranslateToString(bool trimRight = false, int startCol = 0, int endCol = -1)
    {
        if (endCol == -1)
            endCol = _length;

        var sb = new StringBuilder();
        for (int i = startCol; i < endCol && i < _length; i++)
        {
            AppendCodePoint(sb, _cells[i].CodePoint);
        }

        if (trimRight)
        {
            return sb.ToString().TrimEnd();
        }

        return sb.ToString();
    }

    public int GetWidth(int index)
    {
        if (index < 0 || index >= _length)
            return 1;
        return _cells[index].Width;
    }

    public bool HasContent(int index)
    {
        if (index < 0 || index >= _length)
            return false;
        var cell = _cells[index];
        return !cell.IsSpace() && !cell.IsEmpty();
    }

    public void ReplaceCells(int startCol, int endCol, BufferCell fillCell)
    {
        if (startCol > 0 && GetWidth(startCol - 1) == 2)
        {
            _cells[startCol - 1] = fillCell;
        }
        if (endCol < _length && GetWidth(endCol - 1) == 2)
        {
            _cells[endCol] = fillCell;
        }
        while (startCol < endCol && startCol < _length)
        {
            _cells[startCol++] = fillCell;
        }
        MarkChanged();
    }

    public int GetTrimmedLength()
    {
        for (int i = _length - 1; i >= 0; i--)
        {
            if (!_cells[i].IsSpace() && !_cells[i].IsEmpty())
                return i + Math.Max(_cells[i].Width, 1);
        }
        return 0;
    }

    /// <summary>Whether the line holds anything a snapshot would show (text, attributes, wide cells, wrap).</summary>
    internal bool HasSnapshotContent()
    {
        var defaultAttributes = AttributeData.Default;
        for (var i = _length - 1; i >= 0; i--)
        {
            ref var cell = ref _cells[i];
            if ((!cell.IsSpace() && !cell.IsEmpty())
                || cell.Attributes != defaultAttributes || cell.Width > 1)
                return true;
        }

        return IsWrapped;
    }

    /// <summary>Refills this line in place, as if just constructed with <paramref name="fillCell"/>.</summary>
    public void ResetInPlace(BufferCell fillCell, bool isWrapped = false)
    {
        Array.Fill(_cells, fillCell);
        _isWrapped = isWrapped;
        MarkChanged();
    }

    private void MarkChanged() => _version++;

    internal static void AppendCodePoint(StringBuilder sb, int codePoint)
    {
        if (codePoint == 0)
            return;

        if (codePoint <= 0xFFFF)
        {
            sb.Append((char)codePoint);
        }
        else
        {
            var value = codePoint - 0x10000;
            sb.Append((char)(0xD800 + (value >> 10)));
            sb.Append((char)(0xDC00 + (value & 0x3FF)));
        }
    }
}
