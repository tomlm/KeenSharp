using BenchmarkDotNet.Attributes;
using BenchmarkDotNet.Engines;
using B = CellBuffer.Baseline;
using K = CellBuffer.Keen;
using N = CellBuffer.NoGC;
using NP = CellBuffer.NativePooled;
using P = CellBuffer.Pooled;

namespace CellBuffer.Benchmarks;

/// <summary>Sizes shared by every benchmark: XTerm.NET's ParseBenchmarks screen.</summary>
internal static class Screen
{
    public const int Cols = 240;
    public const int Rows = 67;
    public const int Scrollback = 1000;

    /// <summary>One screen of printable ASCII, so a write wraps every line and scrolls once per row.</summary>
    public static readonly byte[] FullScreenText = BuildText(Cols * Rows);

    private static byte[] BuildText(int length)
    {
        var text = new byte[length];
        const string Source = "The quick brown fox jumps over the lazy dog 0123456789 ";
        for (var i = 0; i < length; i++)
            text[i] = (byte)Source[i % Source.Length];
        return text;
    }
}

/// <summary>
/// Base for a baseline, NoGC, pooled (managed), native-pooled and Keen# comparison: all five buffers live for the whole
/// run, so each benchmark measures the steady state of one operation. Keen is CellBuffer.Pooled written in Keen#
/// (spike/CellBuffer.Keen), so its rows sit next to Pooled's.
/// </summary>
[MemoryDiagnoser]
public abstract class PairBenchmark
{
    protected B.TerminalBuffer Baseline = null!;
    protected N.TerminalGrid Grid;
    protected P.PooledTerminal Pooled;
    protected NP.NativePooledTerminal NativePooled;
    protected K.KeenTerminal Keen;

    [GlobalSetup]
    public virtual void Setup()
    {
        Baseline = new B.TerminalBuffer(Screen.Cols, Screen.Rows, Screen.Scrollback);
        Grid = new N.TerminalGrid(Screen.Cols, Screen.Rows, Screen.Scrollback);
        Pooled = new P.PooledTerminal(Screen.Cols, Screen.Rows, Screen.Scrollback);
        NativePooled = new NP.NativePooledTerminal(Screen.Cols, Screen.Rows, Screen.Scrollback);
        Keen = new K.KeenTerminal(Screen.Cols, Screen.Rows, Screen.Scrollback);
    }

    [GlobalCleanup]
    public void Cleanup()
    {
        Grid.Dispose();
        Pooled.Dispose();
        NativePooled.Dispose();
        Keen.Dispose();
    }
}

/// <summary>Printing a full screen of text: a wrap at every line end and a scroll per row, at scrollback capacity.</summary>
public class WriteScreen : PairBenchmark
{
    [Benchmark(Baseline = true)]
    public void Baseline_Print() => Baseline.Print(Screen.FullScreenText, B.AttributeData.Default);

    [Benchmark]
    public void NoGC_Print() => Grid.Print(Screen.FullScreenText, N.AttributeData.Default);

    [Benchmark]
    public void Pooled_Print() => Pooled.Print(Screen.FullScreenText, P.AttributeData.Default);

    [Benchmark]
    public void Keen_Print() => Keen.Print(Screen.FullScreenText, K.AttributeData.Default);

    [Benchmark]
    public void NativePooled_Print() => NativePooled.Print(Screen.FullScreenText, NP.AttributeData.Default);
}

/// <summary>Scrolling the full screen once scrollback is full: the baseline's recycling path.</summary>
public class ScrollAtCapacity : PairBenchmark
{
    public override void Setup()
    {
        base.Setup();
        Baseline.ScrollUp(Screen.Scrollback + Screen.Rows);
        Grid.ScrollUp(Screen.Scrollback + Screen.Rows);
        Pooled.ScrollUp(Screen.Scrollback + Screen.Rows);
        NativePooled.ScrollUp(Screen.Scrollback + Screen.Rows);
        Keen.ScrollUp(Screen.Scrollback + Screen.Rows);
    }

    [Benchmark(Baseline = true)]
    public void Baseline_ScrollUp() => Baseline.ScrollUp(1);

    [Benchmark]
    public void NoGC_ScrollUp() => Grid.ScrollUp(1);

    [Benchmark]
    public void Pooled_ScrollUp() => Pooled.ScrollUp(1);

    [Benchmark]
    public void Keen_ScrollUp() => Keen.ScrollUp(1);

    [Benchmark]
    public void NativePooled_ScrollUp() => NativePooled.ScrollUp(1);
}

/// <summary>
/// Scrolling the full screen while scrollback is still filling: every line is new. Each iteration starts from an
/// empty buffer and scrolls until scrollback is full.
/// </summary>
[SimpleJob(RunStrategy.Monitoring, iterationCount: 20, invocationCount: 1)]
public class ScrollBeforeCapacity : PairBenchmark
{
    private const int Lines = 2000;

    [IterationSetup]
    public void Fresh()
    {
        Grid.Dispose();
        Pooled.Dispose();
        NativePooled.Dispose();
        Keen.Dispose();
        Baseline = new B.TerminalBuffer(Screen.Cols, Screen.Rows, Lines);
        Grid = new N.TerminalGrid(Screen.Cols, Screen.Rows, Lines);
        Pooled = new P.PooledTerminal(Screen.Cols, Screen.Rows, Lines);
        NativePooled = new NP.NativePooledTerminal(Screen.Cols, Screen.Rows, Lines);
        Keen = new K.KeenTerminal(Screen.Cols, Screen.Rows, Lines);
    }

    [Benchmark(Baseline = true, OperationsPerInvoke = Lines)]
    public void Baseline_ScrollUp() => Baseline.ScrollUp(Lines);

    [Benchmark(OperationsPerInvoke = Lines)]
    public void NoGC_ScrollUp() => Grid.ScrollUp(Lines);

    [Benchmark(OperationsPerInvoke = Lines)]
    public void Pooled_ScrollUp() => Pooled.ScrollUp(Lines);

    [Benchmark(OperationsPerInvoke = Lines)]
    public void Keen_ScrollUp() => Keen.ScrollUp(Lines);

    [Benchmark(OperationsPerInvoke = Lines)]
    public void NativePooled_ScrollUp() => NativePooled.ScrollUp(Lines);
}

/// <summary>Scrolling inside a DECSTBM region (rows 1-65), the tmux and status-line shape.</summary>
public class ScrollRegion : PairBenchmark
{
    public override void Setup()
    {
        base.Setup();
        Baseline.SetScrollRegion(1, Screen.Rows - 2);
        Grid.SetScrollRegion(1, Screen.Rows - 2);
        Pooled.SetScrollRegion(1, Screen.Rows - 2);
        NativePooled.SetScrollRegion(1, Screen.Rows - 2);
        Keen.SetScrollRegion(1, Screen.Rows - 2);
    }

    [Benchmark(Baseline = true)]
    public void Baseline_ScrollUp() => Baseline.ScrollUp(1);

    [Benchmark]
    public void NoGC_ScrollUp() => Grid.ScrollUp(1);

    [Benchmark]
    public void Pooled_ScrollUp() => Pooled.ScrollUp(1);

    [Benchmark]
    public void Keen_ScrollUp() => Keen.ScrollUp(1);

    [Benchmark]
    public void NativePooled_ScrollUp() => NativePooled.ScrollUp(1);
}

/// <summary>Reverse scrolling (RI at the top, CSI T): always a splice in the baseline.</summary>
public class ScrollDown : PairBenchmark
{
    [Benchmark(Baseline = true)]
    public void Baseline_ScrollDown() => Baseline.ScrollDown(1);

    [Benchmark]
    public void NoGC_ScrollDown() => Grid.ScrollDown(1);

    [Benchmark]
    public void Pooled_ScrollDown() => Pooled.ScrollDown(1);

    [Benchmark]
    public void Keen_ScrollDown() => Keen.ScrollDown(1);

    [Benchmark]
    public void NativePooled_ScrollDown() => NativePooled.ScrollDown(1);
}

/// <summary>Clearing the screen (ED 2).</summary>
public class EraseScreen : PairBenchmark
{
    [Benchmark(Baseline = true)]
    public void Baseline_EraseInDisplay() => Baseline.EraseInDisplay(2);

    [Benchmark]
    public void NoGC_EraseInDisplay() => Grid.EraseInDisplay(2);

    [Benchmark]
    public void Pooled_EraseInDisplay() => Pooled.EraseInDisplay(2);

    [Benchmark]
    public void Keen_EraseInDisplay() => Keen.EraseInDisplay(2);

    [Benchmark]
    public void NativePooled_EraseInDisplay() => NativePooled.EraseInDisplay(2);
}

/// <summary>A window resize and back: 240x67 to 200x50 to 240x67, with full scrollback.</summary>
public class Resize : PairBenchmark
{
    public override void Setup()
    {
        base.Setup();
        Baseline.ScrollUp(Screen.Scrollback);
        Grid.ScrollUp(Screen.Scrollback);
        Pooled.ScrollUp(Screen.Scrollback);
        NativePooled.ScrollUp(Screen.Scrollback);
        Keen.ScrollUp(Screen.Scrollback);
    }

    [Benchmark(Baseline = true)]
    public void Baseline_Resize()
    {
        Baseline.Resize(200, 50);
        Baseline.Resize(Screen.Cols, Screen.Rows);
    }

    [Benchmark]
    public void NoGC_Resize()
    {
        Grid.Resize(200, 50);
        Grid.Resize(Screen.Cols, Screen.Rows);
    }

    [Benchmark]
    public void Pooled_Resize()
    {
        Pooled.Resize(200, 50);
        Pooled.Resize(Screen.Cols, Screen.Rows);
    }

    [Benchmark]
    public void Keen_Resize()
    {
        Keen.Resize(200, 50);
        Keen.Resize(Screen.Cols, Screen.Rows);
    }

    [Benchmark]
    public void NativePooled_Resize()
    {
        NativePooled.Resize(200, 50);
        NativePooled.Resize(Screen.Cols, Screen.Rows);
    }
}
