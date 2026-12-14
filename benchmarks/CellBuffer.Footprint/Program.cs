using System;
using System.Diagnostics;
using System.Globalization;
using System.Runtime;

namespace CellBuffer.Footprint;

/// <summary>
/// Runs one implementation through a fixed, deterministic terminal workload and prints one CSV line.
/// </summary>
/// <remarks>
/// <code>
/// CellBuffer.Footprint &lt;baseline|nogc|pooled|nativepooled&gt; [--seconds N | --iterations N] [--header] [--no-header]
/// CellBuffer.Footprint --header-only
///
/// dotnet run -c Release --project benchmarks/CellBuffer.Footprint -- nogc --seconds 10 --header
/// dotnet publish benchmarks/CellBuffer.Footprint -c Release -r win-x64
/// </code>
/// The default is 10 seconds. A run in one process measures one implementation, so the process-wide numbers (peak
/// working set, private bytes, GC counts) belong to it alone.
/// </remarks>
internal static class Program
{
    private const int Cols = 240;
    private const int Rows = 67;
    private const int SmallCols = 200;
    private const int SmallRows = 50;
    private const int Scrollback = 10_000;

    /// <summary>Steps between resizes: 240x67 to 200x50 on one, back on the next.</summary>
    private const int ResizeEvery = 64;

    /// <summary>Unmeasured steps before the run: one 240x67 to 200x50 to 240x67 cycle.</summary>
    private const int WarmupSteps = 2 * ResizeEvery;

    private const string Header =
        "mode,impl,steps,elapsed_s,steps_per_s,gc_alloc_total_bytes,gc_alloc_workload_bytes,gen0,gen1,gen2,peak_working_set_bytes,private_bytes";

    /// <summary>One screen of printable ASCII at 240x67: a wrap at every line end and a scroll per row.</summary>
    private static readonly byte[] s_fullScreenText = BuildText(Cols * Rows);

    public static int Main(string[] args)
    {
        string? impl = null;
        double seconds = 10;
        long iterations = 0;
        var header = false;
        for (var i = 0; i < args.Length; i++)
        {
            switch (args[i])
            {
                case "--seconds" when i + 1 < args.Length:
                    seconds = double.Parse(args[++i], CultureInfo.InvariantCulture);
                    iterations = 0;
                    break;
                case "--iterations" when i + 1 < args.Length:
                    iterations = long.Parse(args[++i], CultureInfo.InvariantCulture);
                    break;
                case "--header":
                    header = true;
                    break;
                case "--no-header":
                    header = false;
                    break;
                case "--header-only":
                    Console.WriteLine(Header);
                    return 0;
                case "-h" or "--help":
                    return Usage(null);
                default:
                    if (impl != null || args[i].StartsWith('-'))
                    {
                        return Usage($"Unexpected argument '{args[i]}'.");
                    }

                    impl = args[i].ToLowerInvariant();
                    break;
            }
        }

        if (impl == null)
        {
            return Usage("Name an implementation.");
        }

        Result result;
        switch (impl)
        {
            case "baseline":
                var baseline = new BaselineTerminal(Cols, Rows, Scrollback);
                result = Run(ref baseline, seconds, iterations);
                break;
            case "nogc":
                var grid = new NoGCTerminal(Cols, Rows, Scrollback);
                result = Run(ref grid, seconds, iterations);
                break;
            case "pooled":
                var pooled = new PooledTerminal(Cols, Rows, Scrollback);
                result = Run(ref pooled, seconds, iterations);
                break;
            case "nativepooled":
                var nativePooled = new NativePooledTerminal(Cols, Rows, Scrollback);
                result = Run(ref nativePooled, seconds, iterations);
                break;
            default:
                return Usage($"Unknown implementation '{impl}'.");
        }

        using var process = Process.GetCurrentProcess();
        process.Refresh();
        // Not RuntimeFeature.IsDynamicCodeSupported: PublishAot sets that switch to false for JIT runs too.
        var mode = JitInfo.GetCompiledMethodCount() > 0 ? "jit" : "aot";
        if (header)
        {
            Console.WriteLine(Header);
        }

        Console.WriteLine(string.Join(
            ',',
            mode,
            impl,
            result.Steps.ToString(CultureInfo.InvariantCulture),
            result.Elapsed.TotalSeconds.ToString("F3", CultureInfo.InvariantCulture),
            (result.Steps / result.Elapsed.TotalSeconds).ToString("F1", CultureInfo.InvariantCulture),
            GC.GetTotalAllocatedBytes(precise: true).ToString(CultureInfo.InvariantCulture),
            result.WorkloadAllocated.ToString(CultureInfo.InvariantCulture),
            GC.CollectionCount(0).ToString(CultureInfo.InvariantCulture),
            GC.CollectionCount(1).ToString(CultureInfo.InvariantCulture),
            GC.CollectionCount(2).ToString(CultureInfo.InvariantCulture),
            process.PeakWorkingSet64.ToString(CultureInfo.InvariantCulture),
            process.PrivateMemorySize64.ToString(CultureInfo.InvariantCulture)));
        return 0;
    }

    /// <summary>
    /// Fills scrollback, warms up, then runs workload steps until the time or step budget is spent. The terminal is disposed
    /// before returning, so the process numbers read afterwards reflect the peak, not what is still held.
    /// </summary>
    private static Result Run<T>(ref T terminal, double seconds, long iterations)
        where T : struct, ITerminal
    {
        try
        {
            // Start at capacity: 10,000 lines of scrollback behind the screen.
            terminal.ScrollUp(Scrollback + Rows);

            // Warm up through one full resize cycle, outside the measurement: one-time static initialization (the
            // text, AppContext switches read by debug guards, runtime type setup under NativeAOT) would otherwise
            // count as workload allocation.
            var text = s_fullScreenText;
            long step = 0;
            while (step < WarmupSteps)
            {
                Step(ref terminal, text, step++);
            }

            var budget = TimeSpan.FromSeconds(seconds);
            _ = Stopwatch.GetElapsedTime(Stopwatch.GetTimestamp());

            // This thread only: under the JIT, tiered compilation allocates on a background thread.
            var allocatedBefore = GC.GetAllocatedBytesForCurrentThread();
            var started = Stopwatch.GetTimestamp();
            iterations = iterations > 0 ? WarmupSteps + iterations : 0;
            while (iterations > 0 ? step < iterations : Stopwatch.GetElapsedTime(started) < budget)
            {
                Step(ref terminal, text, step++);
            }

            var elapsed = Stopwatch.GetElapsedTime(started);
            return new Result(step - WarmupSteps, elapsed, GC.GetAllocatedBytesForCurrentThread() - allocatedBefore);
        }
        finally
        {
            terminal.Dispose();
        }
    }

    /// <summary>
    /// One step of the mix, chosen by the step number so every run and every implementation does the same work:
    /// three full-screen prints, region scrolls up and down (DECSTBM rows 1 to rows-2, the tmux shape), reverse
    /// scrolls, two erases, and a resize between 240x67 and 200x50 every <see cref="ResizeEvery"/> steps.
    /// </summary>
    private static void Step<T>(ref T terminal, byte[] text, long step)
        where T : struct, ITerminal
    {
        switch (step & 7)
        {
            case 0:
            case 3:
            case 5:
                terminal.Print(text);
                break;
            case 1:
                terminal.SetScrollRegion(1, terminal.Rows - 2);
                terminal.ScrollUp(8);
                terminal.ResetScrollRegion();
                break;
            case 2:
                terminal.ScrollDown(4);
                break;
            case 4:
                terminal.EraseInDisplay(0);
                break;
            case 6:
                terminal.SetScrollRegion(1, terminal.Rows - 2);
                terminal.ScrollDown(8);
                terminal.ResetScrollRegion();
                break;
            default:
                terminal.EraseInDisplay(2);
                break;
        }

        if (step % ResizeEvery == ResizeEvery - 1)
        {
            if ((step / ResizeEvery & 1) == 0)
            {
                terminal.Resize(SmallCols, SmallRows);
            }
            else
            {
                terminal.Resize(Cols, Rows);
            }
        }
    }

    private static int Usage(string? error)
    {
        if (error != null)
        {
            Console.Error.WriteLine(error);
        }

        Console.Error.WriteLine("usage: CellBuffer.Footprint <baseline|nogc|pooled|nativepooled> [--seconds N | --iterations N] [--header]");
        Console.Error.WriteLine("       CellBuffer.Footprint --header-only");
        return error == null ? 0 : 2;
    }

    private static byte[] BuildText(int length)
    {
        var text = new byte[length];
        const string Source = "The quick brown fox jumps over the lazy dog 0123456789 ";
        for (var i = 0; i < length; i++)
        {
            text[i] = (byte)Source[i % Source.Length];
        }

        return text;
    }

    private readonly record struct Result(long Steps, TimeSpan Elapsed, long WorkloadAllocated);
}
