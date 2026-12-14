using System;
using System.Diagnostics;
using System.Globalization;
using System.IO;
using KeenSharp;

namespace BinaryTrees;

/// <summary>
/// What every C# variant shares outside the benchmark itself: the command line, LF-terminated output, and the
/// <c>--stats</c> line on stderr that run-binarytrees.ps1 reads. Linked into each variant's project.
/// </summary>
/// <remarks>
/// Usage: <c>BinaryTrees.&lt;Variant&gt; [n] [--workers N] [--stats]</c>.
/// <list type="bullet">
/// <item><c>n</c>: the maximum depth (default 10, as the published programs; the benchmark uses 21).</item>
/// <item><c>--workers N</c>: worker tasks (default 4, the published C# program's <c>NoTasks</c> on the game's quad-core
/// machine; 0 means <see cref="Environment.ProcessorCount"/>).</item>
/// <item><c>--stats</c>: print one <c>binarytrees-stats</c> line of GC and process numbers to stderr at exit.</item>
/// </list>
/// The output is written with <c>\n</c> line endings on every OS so it matches the reference byte for byte
/// (<c>Console.WriteLine</c> would write <c>\r\n</c> on Windows).
/// </remarks>
[AllocationFree(false)] // the benchmark harness: command line, output and the --stats line, outside the measured kernel
internal static class BenchHost
{
    public const int MinDepth = 4;
    public const int DefaultWorkers = 4;

    public static (int N, int Workers, bool Stats) Parse(string[] args)
    {
        var n = 10;
        var workers = DefaultWorkers;
        var stats = false;
        for (var i = 0; i < args.Length; i++)
        {
            switch (args[i])
            {
                case "--workers":
                    workers = int.Parse(args[++i], CultureInfo.InvariantCulture);
                    break;
                case "--stats":
                    stats = true;
                    break;
                default:
                    n = int.Parse(args[i], CultureInfo.InvariantCulture);
                    break;
            }
        }

        if (workers <= 0)
        {
            workers = Environment.ProcessorCount;
        }

        return (n, workers, stats);
    }

    /// <summary>The benchmark's maximum depth for <paramref name="n"/>: at least <see cref="MinDepth"/> + 2.</summary>
    public static int MaxDepth(int n) => Math.Max(MinDepth + 2, n);

    /// <summary>How many of <paramref name="iterations"/> trees worker <paramref name="worker"/> of <paramref name="workers"/> builds.</summary>
    public static int Share(int iterations, int worker, int workers)
        => iterations / workers + (worker < iterations % workers ? 1 : 0);

    public static void WriteLine(TextWriter output, string line)
    {
        output.Write(line);
        output.Write('\n');
    }

    public static string Stretch(int depth, int check)
        => string.Concat("stretch tree of depth ", depth.ToString(CultureInfo.InvariantCulture), "\t check: ", check.ToString(CultureInfo.InvariantCulture));

    public static string Trees(int iterations, int depth, int check)
        => string.Concat(
            iterations.ToString(CultureInfo.InvariantCulture), "\t trees of depth ", depth.ToString(CultureInfo.InvariantCulture),
            "\t check: ", check.ToString(CultureInfo.InvariantCulture));

    public static string LongLived(int depth, int check)
        => string.Concat("long lived tree of depth ", depth.ToString(CultureInfo.InvariantCulture), "\t check: ", check.ToString(CultureInfo.InvariantCulture));

    /// <summary>Runs <paramref name="run"/> on stdout, then prints the stats line if asked. Returns the exit code.</summary>
    public static int Execute(string variant, string[] args, Action<int, int, TextWriter> run)
    {
        var (n, workers, stats) = Parse(args);
        var start = Stopwatch.GetTimestamp();
        var output = new StreamWriter(Console.OpenStandardOutput()) { AutoFlush = false, NewLine = "\n" };
        run(n, workers, output);
        output.Flush();
        if (stats)
        {
            WriteStats(variant, workers, Stopwatch.GetElapsedTime(start));
        }

        return 0;
    }

    private static void WriteStats(string variant, int workers, TimeSpan elapsed)
    {
        using var process = Process.GetCurrentProcess();
        var line = string.Create(
            CultureInfo.InvariantCulture,
            $"binarytrees-stats variant={variant} workers={workers} elapsed_ms={elapsed.TotalMilliseconds:F1} " +
            $"gen0={GC.CollectionCount(0)} gen1={GC.CollectionCount(1)} gen2={GC.CollectionCount(2)} " +
            $"alloc_bytes={GC.GetTotalAllocatedBytes(precise: true)} pause_ms={GC.GetTotalPauseDuration().TotalMilliseconds:F1} " +
            $"server_gc={System.Runtime.GCSettings.IsServerGC.ToString().ToLowerInvariant()} " +
            $"peak_ws_bytes={process.PeakWorkingSet64} cpu_ms={process.TotalProcessorTime.TotalMilliseconds:F0}");
        Console.Error.WriteLine(line);
    }
}
