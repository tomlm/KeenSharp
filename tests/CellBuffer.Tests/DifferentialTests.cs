using System;
using System.Collections.Generic;
using CellBuffer.Tests.Infrastructure;

namespace CellBuffer.Tests;

/// <summary>
/// Runs seeded random operation sequences against the baseline and each rewrite and compares their entire observable state after
/// every step. The baseline is the oracle: any difference is a bug in the rewrite.
/// </summary>
public class DifferentialTests
{
    private const int OperationsPerRun = 500;

    public static TheoryData<string, int> Runs()
    {
        var runs = new TheoryData<string, int>();
        foreach (var rewrite in Buffers.Rewrites)
        {
            for (var seed = 1; seed <= 40; seed++)
                runs.Add(rewrite, seed);
        }

        return runs;
    }

    [Theory, MemberData(nameof(Runs))]
    public void Random_Operations_Match_Baseline(string rewrite, int seed)
    {
        var random = new Random(seed);
        var cols = random.Next(2, 16);
        var rows = random.Next(1, 8);
        var scrollback = random.Next(0, 12);
        using var baseline = Buffers.Create(Buffers.Baseline, cols, rows, scrollback);
        using var actual = Buffers.Create(rewrite, cols, rows, scrollback);

        var log = new List<string> { $"new({cols}, {rows}, {scrollback})" };
        AssertSame(baseline, actual, log);
        for (var step = 0; step < OperationsPerRun; step++)
        {
            var operation = NextOperation(random, baseline);
            log.Add(operation.Name);
            operation.Apply(baseline);
            operation.Apply(actual);
            AssertSame(baseline, actual, log);
        }
    }

    private static void AssertSame(IBufferUnderTest expected, IBufferUnderTest actual, List<string> log)
    {
        var want = Buffers.Snapshot(expected);
        var got = Buffers.Snapshot(actual);
        var recent = log.GetRange(Math.Max(0, log.Count - 12), Math.Min(12, log.Count));
        if (want != got)
        {
            Assert.Fail($"Diverged after {log.Count - 1} operations. Last: {string.Join("; ", recent)}\n--- baseline\n{want}--- {actual.Name}\n{got}");
        }

        // The pooled rewrites hold exactly one lease per line: anything else is a leaked or double-returned buffer.
        if (actual is IPooledBuffer pooled && pooled.LeasesInUse != pooled.Length)
        {
            Assert.Fail($"{actual.Name}: {pooled.LeasesInUse} leases out for {pooled.Length} lines after {log.Count - 1} operations. Last: {string.Join("; ", recent)}");
        }
    }

    private readonly record struct Operation(string Name, Action<IBufferUnderTest> Apply);

    private static Operation NextOperation(Random random, IBufferUnderTest shape)
    {
        var cols = shape.Cols;
        var rows = shape.Rows;
        switch (random.Next(15))
        {
            case 0:
            case 1:
            case 2:
            {
                var length = random.Next(1, cols * 2 + 2);
                var chars = new char[length];
                for (var i = 0; i < length; i++)
                    chars[i] = (char)random.Next('!', '~' + 1);
                var text = new string(chars);
                var fg = random.Next(3) == 0 ? random.Next(0, 16) : 256;
                return new($"print \"{text}\" fg={fg}", b => b.Print(text, fg));
            }

            case 3:
            {
                var wrapped = random.Next(4) == 0;
                return new($"lf wrapped={wrapped}", b => b.LineFeed(wrapped));
            }

            case 4:
                return new("cr", b => b.CarriageReturn());
            case 5:
            {
                var x = random.Next(-1, cols + 1);
                var y = random.Next(-1, rows + 1);
                return new($"cursor({x},{y})", b => b.SetCursor(x, y));
            }

            case 6:
            {
                var top = random.Next(0, rows);
                var bottom = random.Next(top, rows);
                return new($"region({top},{bottom})", b => b.SetScrollRegion(top, bottom));
            }

            case 7:
                return new("reset-region", b => b.ResetScrollRegion());
            case 8:
            {
                var lines = random.Next(1, 4);
                var wrapped = random.Next(4) == 0;
                return new($"scroll-up({lines}, {wrapped})", b => b.ScrollUp(lines, wrapped));
            }

            case 9:
            {
                var lines = random.Next(1, 4);
                return new($"scroll-down({lines})", b => b.ScrollDown(lines));
            }

            case 10:
            {
                var mode = random.Next(3);
                return new($"el({mode})", b => b.EraseInLine(mode));
            }

            case 11:
            {
                var mode = random.Next(3);
                return new($"ed({mode})", b => b.EraseInDisplay(mode));
            }

            case 12:
            {
                var fg = random.Next(0, 300);
                var bg = random.Next(0, 300);
                return new($"erase-attr({fg},{bg})", b => b.SetEraseAttributes(fg, bg, 0));
            }

            case 13:
            {
                var x = random.Next(0, Math.Max(1, cols - 1));
                var y = random.Next(0, rows);
                return new($"wide({x},{y})", b =>
                {
                    b.SetCell(x, y, 0x4E00 + x, 2);
                    b.SetCell(x + 1, y, 0, 0);
                });
            }

            default:
            {
                var newCols = Math.Max(1, cols + random.Next(-4, 5));
                var newRows = Math.Max(1, rows + random.Next(-3, 4));
                return new($"resize({newCols},{newRows})", b => b.Resize(newCols, newRows));
            }
        }
    }
}
