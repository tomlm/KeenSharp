using System;
using System.Collections.Generic;
using System.Globalization;
using System.Text;

[assembly: CollectionBehavior(DisableTestParallelization = true)]

namespace CellBuffer.Tests.Infrastructure;

/// <summary>A cell as plain numbers, so cells from every implementation compare directly.</summary>
public readonly record struct CellView(int CodePoint, int Width, int Fg, int Bg, int Extended);

/// <summary>One surface over every buffer, so every test and the fuzzer run the same steps against each.</summary>
public interface IBufferUnderTest : IDisposable
{
    string Name { get; }
    int Cols { get; }
    int Rows { get; }
    int Length { get; }
    int MaxLength { get; }
    int YBase { get; }
    int YDisp { get; }
    int X { get; }
    int Y { get; }
    int ScrollTop { get; }
    int ScrollBottom { get; }
    long TrimmedLines { get; }
    int ViewportY { get; set; }

    void SetEraseAttributes(int fg, int bg, int extended);
    void Print(string ascii, int fg = 256, int bg = 257, int extended = 0);
    void SetCell(int x, int y, int codePoint, int width);
    void LineFeed(bool isWrapped = false);
    void CarriageReturn();
    void SetCursor(int x, int y);
    void SetScrollRegion(int top, int bottom);
    void ResetScrollRegion();
    void ScrollUp(int lines, bool isWrapped = false);
    void ScrollDown(int lines);
    void EraseInLine(int mode);
    void EraseInDisplay(int mode);
    void Resize(int cols, int rows);

    int LineWidth(int line);
    bool IsWrapped(int line);
    CellView Cell(int line, int col);
    string Text(int line, bool trimRight = true);
}

public static class Buffers
{
    public const string Baseline = "Baseline";
    public const string NoGC = "NoGC";
    public const string Pooled = "Pooled";
    public const string NativePooled = "NativePooled";
    public const string Keen = "Keen";

    /// <summary>Every implementation: the baseline, the three hand-written rewrites, and the Keen# port of Pooled.</summary>
    public static TheoryData<string> All => new() { Baseline, NoGC, Pooled, NativePooled, Keen };

    /// <summary>The rewrites, each checked against the baseline.</summary>
    public static readonly string[] Rewrites = [NoGC, Pooled, NativePooled, Keen];

    public static IBufferUnderTest Create(string name, int cols, int rows, int scrollback) => name switch
    {
        Baseline => new BaselineBuffer(cols, rows, scrollback),
        NoGC => new NoGCBuffer(cols, rows, scrollback),
        Pooled => new PooledBuffer(cols, rows, scrollback),
        NativePooled => new NativePooledBuffer(cols, rows, scrollback),
        Keen => new KeenBuffer(cols, rows, scrollback),
        _ => throw new ArgumentOutOfRangeException(nameof(name)),
    };

    /// <summary>Everything observable about a buffer, as text, for whole-state comparison.</summary>
    public static string Snapshot(IBufferUnderTest buffer)
    {
        var sb = new StringBuilder();
        sb.Append(CultureInfo.InvariantCulture,
            $"cols={buffer.Cols} rows={buffer.Rows} len={buffer.Length} max={buffer.MaxLength} ybase={buffer.YBase} ydisp={buffer.YDisp} ");
        sb.Append(CultureInfo.InvariantCulture,
            $"x={buffer.X} y={buffer.Y} region={buffer.ScrollTop}..{buffer.ScrollBottom} trimmed={buffer.TrimmedLines}\n");
        for (var line = 0; line < buffer.Length; line++)
        {
            sb.Append(CultureInfo.InvariantCulture, $"{line,3} w={buffer.LineWidth(line)} {(buffer.IsWrapped(line) ? 'W' : '-')} |");
            for (var col = 0; col < buffer.LineWidth(line); col++)
            {
                var cell = buffer.Cell(line, col);
                sb.Append(cell.CodePoint is >= 0x20 and < 0x7F ? (char)cell.CodePoint : '?');
                if (cell.Width != 1 || cell.Fg != 256 || cell.Bg != 257 || cell.Extended != 0)
                    sb.Append(CultureInfo.InvariantCulture, $"{{{cell.CodePoint},{cell.Width},{cell.Fg},{cell.Bg},{cell.Extended}}}");
            }

            sb.Append("|\n");
        }

        return sb.ToString();
    }
}

internal sealed class BaselineBuffer : IBufferUnderTest
{
    private readonly Baseline.TerminalBuffer _buffer;
    private Baseline.AttributeData _erase = Baseline.AttributeData.Default;

    public BaselineBuffer(int cols, int rows, int scrollback)
    {
        _buffer = new Baseline.TerminalBuffer(cols, rows, scrollback);
        _buffer.EraseAttributesProvider = () => _erase;
    }

    public Baseline.TerminalBuffer Inner => _buffer;
    public string Name => Buffers.Baseline;
    public int Cols => _buffer.Cols;
    public int Rows => _buffer.Rows;
    public int Length => _buffer.Length;
    public int MaxLength => _buffer.MaxLength;
    public int YBase => _buffer.YBase;
    public int YDisp => _buffer.YDisp;
    public int X => _buffer.X;
    public int Y => _buffer.Y;
    public int ScrollTop => _buffer.ScrollTop;
    public int ScrollBottom => _buffer.ScrollBottom;
    public long TrimmedLines => _buffer.TrimmedLines;

    public int ViewportY
    {
        get => _buffer.ViewportY;
        set => _buffer.ViewportY = value;
    }

    public void SetEraseAttributes(int fg, int bg, int extended) => _erase = new Baseline.AttributeData(fg, bg, extended);
    public void Print(string ascii, int fg = 256, int bg = 257, int extended = 0)
        => _buffer.Print(Encoding.ASCII.GetBytes(ascii), new Baseline.AttributeData(fg, bg, extended));
    public void SetCell(int x, int y, int codePoint, int width)
        => _buffer.SetCell(x, y, new Baseline.BufferCell(codePoint, width, Baseline.AttributeData.Default));
    public void LineFeed(bool isWrapped = false) => _buffer.LineFeed(isWrapped);
    public void CarriageReturn() => _buffer.CarriageReturn();
    public void SetCursor(int x, int y) => _buffer.SetCursor(x, y);
    public void SetScrollRegion(int top, int bottom) => _buffer.SetScrollRegion(top, bottom);
    public void ResetScrollRegion() => _buffer.ResetScrollRegion();
    public void ScrollUp(int lines, bool isWrapped = false) => _buffer.ScrollUp(lines, isWrapped);
    public void ScrollDown(int lines) => _buffer.ScrollDown(lines);
    public void EraseInLine(int mode) => _buffer.EraseInLine(mode);
    public void EraseInDisplay(int mode) => _buffer.EraseInDisplay(mode);
    public void Resize(int cols, int rows) => _buffer.Resize(cols, rows);

    public int LineWidth(int line) => _buffer.GetLine(line)!.Length;
    public bool IsWrapped(int line) => _buffer.GetLine(line)!.IsWrapped;

    public CellView Cell(int line, int col)
    {
        var cell = _buffer.GetLine(line)![col];
        return new CellView(cell.CodePoint, cell.Width, cell.Attributes.Fg, cell.Attributes.Bg, cell.Attributes.Extended);
    }

    public string Text(int line, bool trimRight = true) => _buffer.GetLine(line)!.TranslateToString(trimRight);

    public void Dispose()
    {
    }
}

internal sealed class NoGCBuffer : IBufferUnderTest
{
    private NoGC.TerminalGrid _grid;

    public NoGCBuffer(int cols, int rows, int scrollback) => _grid = new NoGC.TerminalGrid(cols, rows, scrollback);

    public ref NoGC.TerminalGrid Grid => ref _grid;
    public string Name => Buffers.NoGC;
    public int Cols => _grid.Cols;
    public int Rows => _grid.Rows;
    public int Length => _grid.Length;
    public int MaxLength => _grid.MaxLength;
    public int YBase => _grid.YBase;
    public int YDisp => _grid.YDisp;
    public int X => _grid.X;
    public int Y => _grid.Y;
    public int ScrollTop => _grid.ScrollTop;
    public int ScrollBottom => _grid.ScrollBottom;
    public long TrimmedLines => _grid.TrimmedLines;

    public int ViewportY
    {
        get => _grid.ViewportY;
        set => _grid.ViewportY = value;
    }

    public void SetEraseAttributes(int fg, int bg, int extended) => _grid.EraseAttributes = new NoGC.AttributeData(fg, bg, extended);
    public void Print(string ascii, int fg = 256, int bg = 257, int extended = 0)
        => _grid.Print(Encoding.ASCII.GetBytes(ascii), new NoGC.AttributeData(fg, bg, extended));
    public void SetCell(int x, int y, int codePoint, int width)
        => _grid.SetCell(x, y, new NoGC.BufferCell(codePoint, width, NoGC.AttributeData.Default));
    public void LineFeed(bool isWrapped = false) => _grid.LineFeed(isWrapped);
    public void CarriageReturn() => _grid.CarriageReturn();
    public void SetCursor(int x, int y) => _grid.SetCursor(x, y);
    public void SetScrollRegion(int top, int bottom) => _grid.SetScrollRegion(top, bottom);
    public void ResetScrollRegion() => _grid.ResetScrollRegion();
    public void ScrollUp(int lines, bool isWrapped = false) => _grid.ScrollUp(lines, isWrapped);
    public void ScrollDown(int lines) => _grid.ScrollDown(lines);
    public void EraseInLine(int mode) => _grid.EraseInLine(mode);
    public void EraseInDisplay(int mode) => _grid.EraseInDisplay(mode);
    public void Resize(int cols, int rows) => _grid.Resize(cols, rows);

    public int LineWidth(int line) => _grid.GetLine(line).Length;
    public bool IsWrapped(int line) => _grid.IsWrapped(line);

    public CellView Cell(int line, int col)
    {
        var cell = _grid.GetLine(line)[col];
        return new CellView(cell.CodePoint, cell.Width, cell.Attributes.Fg, cell.Attributes.Bg, cell.Attributes.Extended);
    }

    public string Text(int line, bool trimRight = true)
    {
        Span<char> text = stackalloc char[LineWidth(line) * 2];
        return new string(text[.._grid.WriteText(line, text, trimRight)]);
    }

    public void Dispose() => _grid.Dispose();
}

/// <summary>The pooled rewrites, managed and native: each holds one lease per line.</summary>
public interface IPooledBuffer
{
    int Length { get; }
    int LeasesInUse { get; }
}

internal sealed class PooledBuffer : IBufferUnderTest, IPooledBuffer
{
    private Pooled.PooledTerminal _terminal;

    public PooledBuffer(int cols, int rows, int scrollback) => _terminal = new Pooled.PooledTerminal(cols, rows, scrollback);

    public ref Pooled.PooledTerminal Terminal => ref _terminal;
    public string Name => Buffers.Pooled;
    public int Cols => _terminal.Cols;
    public int Rows => _terminal.Rows;
    public int Length => _terminal.Length;
    public int MaxLength => _terminal.MaxLength;
    public int YBase => _terminal.YBase;
    public int YDisp => _terminal.YDisp;
    public int X => _terminal.X;
    public int Y => _terminal.Y;
    public int ScrollTop => _terminal.ScrollTop;
    public int ScrollBottom => _terminal.ScrollBottom;
    public long TrimmedLines => _terminal.TrimmedLines;
    public int LeasesInUse => _terminal.LeasesInUse;

    public int ViewportY
    {
        get => _terminal.ViewportY;
        set => _terminal.ViewportY = value;
    }

    public void SetEraseAttributes(int fg, int bg, int extended) => _terminal.EraseAttributes = new Pooled.AttributeData(fg, bg, extended);
    public void Print(string ascii, int fg = 256, int bg = 257, int extended = 0)
        => _terminal.Print(Encoding.ASCII.GetBytes(ascii), new Pooled.AttributeData(fg, bg, extended));
    public void SetCell(int x, int y, int codePoint, int width)
        => _terminal.SetCell(x, y, new Pooled.BufferCell(codePoint, width, Pooled.AttributeData.Default));
    public void LineFeed(bool isWrapped = false) => _terminal.LineFeed(isWrapped);
    public void CarriageReturn() => _terminal.CarriageReturn();
    public void SetCursor(int x, int y) => _terminal.SetCursor(x, y);
    public void SetScrollRegion(int top, int bottom) => _terminal.SetScrollRegion(top, bottom);
    public void ResetScrollRegion() => _terminal.ResetScrollRegion();
    public void ScrollUp(int lines, bool isWrapped = false) => _terminal.ScrollUp(lines, isWrapped);
    public void ScrollDown(int lines) => _terminal.ScrollDown(lines);
    public void EraseInLine(int mode) => _terminal.EraseInLine(mode);
    public void EraseInDisplay(int mode) => _terminal.EraseInDisplay(mode);
    public void Resize(int cols, int rows) => _terminal.Resize(cols, rows);

    public int LineWidth(int line) => _terminal.GetLine(line).Length;
    public bool IsWrapped(int line) => _terminal.IsWrapped(line);

    public CellView Cell(int line, int col)
    {
        var cell = _terminal.GetLine(line)[col];
        return new CellView(cell.CodePoint, cell.Width, cell.Attributes.Fg, cell.Attributes.Bg, cell.Attributes.Extended);
    }

    public string Text(int line, bool trimRight = true)
    {
        Span<char> text = stackalloc char[LineWidth(line) * 2];
        return new string(text[.._terminal.WriteText(line, text, trimRight)]);
    }

    public void Dispose() => _terminal.Dispose();
}

internal sealed class NativePooledBuffer : IBufferUnderTest, IPooledBuffer
{
    private NativePooled.NativePooledTerminal _terminal;

    public NativePooledBuffer(int cols, int rows, int scrollback) => _terminal = new NativePooled.NativePooledTerminal(cols, rows, scrollback);

    public ref NativePooled.NativePooledTerminal Terminal => ref _terminal;
    public string Name => Buffers.NativePooled;
    public int Cols => _terminal.Cols;
    public int Rows => _terminal.Rows;
    public int Length => _terminal.Length;
    public int MaxLength => _terminal.MaxLength;
    public int YBase => _terminal.YBase;
    public int YDisp => _terminal.YDisp;
    public int X => _terminal.X;
    public int Y => _terminal.Y;
    public int ScrollTop => _terminal.ScrollTop;
    public int ScrollBottom => _terminal.ScrollBottom;
    public long TrimmedLines => _terminal.TrimmedLines;
    public int LeasesInUse => _terminal.LeasesInUse;

    public int ViewportY
    {
        get => _terminal.ViewportY;
        set => _terminal.ViewportY = value;
    }

    public void SetEraseAttributes(int fg, int bg, int extended) => _terminal.EraseAttributes = new NativePooled.AttributeData(fg, bg, extended);
    public void Print(string ascii, int fg = 256, int bg = 257, int extended = 0)
        => _terminal.Print(Encoding.ASCII.GetBytes(ascii), new NativePooled.AttributeData(fg, bg, extended));
    public void SetCell(int x, int y, int codePoint, int width)
        => _terminal.SetCell(x, y, new NativePooled.BufferCell(codePoint, width, NativePooled.AttributeData.Default));
    public void LineFeed(bool isWrapped = false) => _terminal.LineFeed(isWrapped);
    public void CarriageReturn() => _terminal.CarriageReturn();
    public void SetCursor(int x, int y) => _terminal.SetCursor(x, y);
    public void SetScrollRegion(int top, int bottom) => _terminal.SetScrollRegion(top, bottom);
    public void ResetScrollRegion() => _terminal.ResetScrollRegion();
    public void ScrollUp(int lines, bool isWrapped = false) => _terminal.ScrollUp(lines, isWrapped);
    public void ScrollDown(int lines) => _terminal.ScrollDown(lines);
    public void EraseInLine(int mode) => _terminal.EraseInLine(mode);
    public void EraseInDisplay(int mode) => _terminal.EraseInDisplay(mode);
    public void Resize(int cols, int rows) => _terminal.Resize(cols, rows);

    public int LineWidth(int line) => _terminal.GetLine(line).Length;
    public bool IsWrapped(int line) => _terminal.IsWrapped(line);

    public CellView Cell(int line, int col)
    {
        var cell = _terminal.GetLine(line)[col];
        return new CellView(cell.CodePoint, cell.Width, cell.Attributes.Fg, cell.Attributes.Bg, cell.Attributes.Extended);
    }

    public string Text(int line, bool trimRight = true)
    {
        Span<char> text = stackalloc char[LineWidth(line) * 2];
        return new string(text[.._terminal.WriteText(line, text, trimRight)]);
    }

    public void Dispose() => _terminal.Dispose();
}

/// <summary>The Keen# port of the pooled terminal (spike/CellBuffer.Keen, compiled from KeenTerminal.keen).</summary>
internal sealed class KeenBuffer : IBufferUnderTest, IPooledBuffer
{
    private CellBuffer.Keen.KeenTerminal _terminal;

    public KeenBuffer(int cols, int rows, int scrollback) => _terminal = new CellBuffer.Keen.KeenTerminal(cols, rows, scrollback);

    public ref CellBuffer.Keen.KeenTerminal Terminal => ref _terminal;
    public string Name => Buffers.Keen;
    public int Cols => _terminal.Cols;
    public int Rows => _terminal.Rows;
    public int Length => _terminal.Length;
    public int MaxLength => _terminal.MaxLength;
    public int YBase => _terminal.YBase;
    public int YDisp => _terminal.YDisp;
    public int X => _terminal.X;
    public int Y => _terminal.Y;
    public int ScrollTop => _terminal.ScrollTop;
    public int ScrollBottom => _terminal.ScrollBottom;
    public long TrimmedLines => _terminal.TrimmedLines;
    public int LeasesInUse => _terminal.LeasesInUse;

    public int ViewportY
    {
        get => _terminal.ViewportY;
        set => _terminal.ViewportY = value;
    }

    public void SetEraseAttributes(int fg, int bg, int extended) => _terminal.EraseAttributes = new CellBuffer.Keen.AttributeData(fg, bg, extended);
    public void Print(string ascii, int fg = 256, int bg = 257, int extended = 0)
        => _terminal.Print(Encoding.ASCII.GetBytes(ascii), new CellBuffer.Keen.AttributeData(fg, bg, extended));
    public void SetCell(int x, int y, int codePoint, int width)
        => _terminal.SetCell(x, y, new CellBuffer.Keen.BufferCell(codePoint, width, CellBuffer.Keen.AttributeData.Default));
    public void LineFeed(bool isWrapped = false) => _terminal.LineFeed(isWrapped);
    public void CarriageReturn() => _terminal.CarriageReturn();
    public void SetCursor(int x, int y) => _terminal.SetCursor(x, y);
    public void SetScrollRegion(int top, int bottom) => _terminal.SetScrollRegion(top, bottom);
    public void ResetScrollRegion() => _terminal.ResetScrollRegion();
    public void ScrollUp(int lines, bool isWrapped = false) => _terminal.ScrollUp(lines, isWrapped);
    public void ScrollDown(int lines) => _terminal.ScrollDown(lines);
    public void EraseInLine(int mode) => _terminal.EraseInLine(mode);
    public void EraseInDisplay(int mode) => _terminal.EraseInDisplay(mode);
    public void Resize(int cols, int rows) => _terminal.Resize(cols, rows);

    public int LineWidth(int line) => _terminal.GetLine(line).Length;
    public bool IsWrapped(int line) => _terminal.IsWrapped(line);

    public CellView Cell(int line, int col)
    {
        var cell = _terminal.GetLine(line)[col];
        return new CellView(cell.CodePoint, cell.Width, cell.Attributes.Fg, cell.Attributes.Bg, cell.Attributes.Extended);
    }

    public string Text(int line, bool trimRight = true)
    {
        Span<char> text = stackalloc char[LineWidth(line) * 2];
        return new string(text[.._terminal.WriteText(line, text, trimRight)]);
    }

    public void Dispose() => _terminal.Dispose();
}

internal static class Extensions
{
    public static IEnumerable<string> Lines(this IBufferUnderTest buffer)
    {
        for (var i = 0; i < buffer.Length; i++)
            yield return buffer.Text(i);
    }
}
