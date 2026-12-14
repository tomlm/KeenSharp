using System;
using B = CellBuffer.Baseline;
using N = CellBuffer.NoGC;
using NP = CellBuffer.NativePooled;
using P = CellBuffer.Pooled;

namespace CellBuffer.Footprint;

/// <summary>
/// The operations the workload drives, over each implementation's public API. Implemented by structs and used
/// through constrained generics, so the harness adds no dispatch or allocation of its own.
/// </summary>
internal interface ITerminal : IDisposable
{
    int Rows { get; }

    void Print(ReadOnlySpan<byte> ascii);

    void ScrollUp(int lines);

    void ScrollDown(int lines);

    void SetScrollRegion(int top, int bottom);

    void ResetScrollRegion();

    void EraseInDisplay(int mode);

    void Resize(int cols, int rows);
}

internal struct BaselineTerminal(int cols, int rows, int scrollback) : ITerminal
{
    private readonly B.TerminalBuffer _buffer = new(cols, rows, scrollback);

    public readonly int Rows => _buffer.Rows;

    public readonly void Print(ReadOnlySpan<byte> ascii) => _buffer.Print(ascii, B.AttributeData.Default);

    public readonly void ScrollUp(int lines) => _buffer.ScrollUp(lines);

    public readonly void ScrollDown(int lines) => _buffer.ScrollDown(lines);

    public readonly void SetScrollRegion(int top, int bottom) => _buffer.SetScrollRegion(top, bottom);

    public readonly void ResetScrollRegion() => _buffer.ResetScrollRegion();

    public readonly void EraseInDisplay(int mode) => _buffer.EraseInDisplay(mode);

    public readonly void Resize(int cols, int rows) => _buffer.Resize(cols, rows);

    public readonly void Dispose()
    {
    }
}

internal struct NoGCTerminal(int cols, int rows, int scrollback) : ITerminal
{
    private N.TerminalGrid _grid = new(cols, rows, scrollback);

    public readonly int Rows => _grid.Rows;

    public void Print(ReadOnlySpan<byte> ascii) => _grid.Print(ascii, N.AttributeData.Default);

    public void ScrollUp(int lines) => _grid.ScrollUp(lines);

    public void ScrollDown(int lines) => _grid.ScrollDown(lines);

    public void SetScrollRegion(int top, int bottom) => _grid.SetScrollRegion(top, bottom);

    public void ResetScrollRegion() => _grid.ResetScrollRegion();

    public void EraseInDisplay(int mode) => _grid.EraseInDisplay(mode);

    public void Resize(int cols, int rows) => _grid.Resize(cols, rows);

    public void Dispose() => _grid.Dispose();
}

internal struct PooledTerminal(int cols, int rows, int scrollback) : ITerminal
{
    private P.PooledTerminal _terminal = new(cols, rows, scrollback);

    public readonly int Rows => _terminal.Rows;

    public void Print(ReadOnlySpan<byte> ascii) => _terminal.Print(ascii, P.AttributeData.Default);

    public void ScrollUp(int lines) => _terminal.ScrollUp(lines);

    public void ScrollDown(int lines) => _terminal.ScrollDown(lines);

    public void SetScrollRegion(int top, int bottom) => _terminal.SetScrollRegion(top, bottom);

    public void ResetScrollRegion() => _terminal.ResetScrollRegion();

    public void EraseInDisplay(int mode) => _terminal.EraseInDisplay(mode);

    public void Resize(int cols, int rows) => _terminal.Resize(cols, rows);

    public void Dispose() => _terminal.Dispose();
}

internal struct NativePooledTerminal(int cols, int rows, int scrollback) : ITerminal
{
    private NP.NativePooledTerminal _terminal = new(cols, rows, scrollback);

    public readonly int Rows => _terminal.Rows;

    public void Print(ReadOnlySpan<byte> ascii) => _terminal.Print(ascii, NP.AttributeData.Default);

    public void ScrollUp(int lines) => _terminal.ScrollUp(lines);

    public void ScrollDown(int lines) => _terminal.ScrollDown(lines);

    public void SetScrollRegion(int top, int bottom) => _terminal.SetScrollRegion(top, bottom);

    public void ResetScrollRegion() => _terminal.ResetScrollRegion();

    public void EraseInDisplay(int mode) => _terminal.EraseInDisplay(mode);

    public void Resize(int cols, int rows) => _terminal.Resize(cols, rows);

    public void Dispose() => _terminal.Dispose();
}
