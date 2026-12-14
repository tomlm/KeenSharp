extern alias keen;
extern alias keennative;

using System;
using System.Globalization;
using System.IO;
using System.Text;

namespace BinaryTrees.Tests;

/// <summary>
/// Every variant must print the reference output byte for byte. n = 10 is checked against the Benchmarks Game's own
/// output file; the n = 21 fixture (what run-binarytrees.ps1 diffs full runs against) is checked against the closed
/// form, so the expensive run isn't needed here.
/// </summary>
public class OutputTests
{
    public static TheoryData<string, int> Variants()
    {
        var data = new TheoryData<string, int>();
        foreach (var variant in new[] { "csharpgc", "pooledgc", "nogc", "keen", "keennative" })
        {
            foreach (var workers in new[] { 1, 3, 4, 8 })
            {
                data.Add(variant, workers);
            }
        }

        return data;
    }

    [Theory]
    [MemberData(nameof(Variants))]
    public void N10_Matches_The_Reference_Output(string variant, int workers)
        => Assert.Equal(Fixture("n10.txt"), RunVariant(variant, 10, workers));

    [Theory]
    [InlineData("csharpgc")]
    [InlineData("pooledgc")]
    [InlineData("nogc")]
    [InlineData("keen")]
    [InlineData("keennative")]
    public void N14_Matches_The_Closed_Form(string variant)
        => Assert.Equal(Expected(14), RunVariant(variant, 14, 4));

    [Theory]
    [InlineData("csharpgc")]
    [InlineData("pooledgc")]
    [InlineData("nogc")]
    [InlineData("keen")]
    [InlineData("keennative")]
    public void Small_N_Is_Raised_To_The_Minimum_Depth(string variant)
        => Assert.Equal(Expected(6), RunVariant(variant, 1, 2));

    [Fact]
    public void Fixtures_Match_The_Closed_Form()
    {
        Assert.Equal(Expected(10), Fixture("n10.txt"));
        Assert.Equal(Expected(21), Fixture("n21.txt"));
    }

    [Fact]
    public void NoGC_Worker_Allocates_Nothing()
    {
        Span<int> checks = stackalloc int[4];
        global::BinaryTrees.NoGC.Program.Worker(0, 1, 10, checks);   // warm up: JIT, statics
        var before = GC.GetAllocatedBytesForCurrentThread();
        global::BinaryTrees.NoGC.Program.Worker(0, 1, 10, checks);
        Assert.Equal(before, GC.GetAllocatedBytesForCurrentThread());
        Assert.Equal(1024 * 31, checks[0]);
    }

    [Fact]
    public void PooledGC_Worker_Allocates_Only_While_Its_Arena_Grows()
    {
        // The worker's arena grows to the largest tree (depth 10: 2047 nodes) and is then reused: the allocation is
        // bounded by that tree, not by the 1024 + 256 + 64 + 16 trees built.
        Span<int> checks = stackalloc int[4];
        global::BinaryTrees.PooledGC.Program.Worker(0, 1, 10, checks);   // warm up: JIT, statics
        var before = GC.GetAllocatedBytesForCurrentThread();
        global::BinaryTrees.PooledGC.Program.Worker(0, 1, 10, checks);
        var bytes = GC.GetAllocatedBytesForCurrentThread() - before;
        Assert.InRange(bytes, 1, 2047 * 64 + 64 * 1024);
        Assert.Equal(16 * 2047, checks[3]);
    }

    [Fact]
    public void Keen_Worker_Allocates_Only_While_Its_Arena_Grows()
    {
        // The compiled binarytrees.ks: the worker's hoisted arena grows to the largest tree (depth 10: 2047 nodes) and
        // is then reused, as in PooledGC. Each worker run makes its own arena, so the bound is one tree's objects.
        Span<int> checks = stackalloc int[4];
        keen::BinaryTrees.BinaryTrees.Worker(0, 1, 10, checks);   // warm up: JIT, statics
        var before = GC.GetAllocatedBytesForCurrentThread();
        keen::BinaryTrees.BinaryTrees.Worker(0, 1, 10, checks);
        var bytes = GC.GetAllocatedBytesForCurrentThread() - before;
        Assert.InRange(bytes, 1, 2047 * 64 + 64 * 1024);
        Assert.Equal(16 * 2047, checks[3]);
    }

    [Fact]
    public void KeenNative_Worker_Allocates_Nothing()
    {
        // The compiled binarytrees.ks with the native backing: TreeNode is a struct in a NativeArena, as in NoGC.
        Span<int> checks = stackalloc int[4];
        keennative::BinaryTrees.BinaryTrees.Worker(0, 1, 10, checks);   // warm up: JIT, statics
        var before = GC.GetAllocatedBytesForCurrentThread();
        keennative::BinaryTrees.BinaryTrees.Worker(0, 1, 10, checks);
        Assert.Equal(before, GC.GetAllocatedBytesForCurrentThread());
        Assert.Equal(1024 * 31, checks[0]);
    }

    private static string RunVariant(string variant, int n, int workers)
    {
        // BenchHost writes "\n" line endings; the compiled .ks writes through output.WriteLine, so give it the same.
        var output = new StringWriter(CultureInfo.InvariantCulture) { NewLine = "\n" };
        switch (variant)
        {
            case "csharpgc":
                global::BinaryTrees.CSharpGC.Program.Run(n, workers, output);
                break;
            case "pooledgc":
                global::BinaryTrees.PooledGC.Program.Run(n, workers, output);
                break;
            case "nogc":
                global::BinaryTrees.NoGC.Program.Run(n, workers, output);
                break;
            case "keen":
                keen::BinaryTrees.BinaryTrees.Run(n, workers, output);
                break;
            case "keennative":
                keennative::BinaryTrees.BinaryTrees.Run(n, workers, output);
                break;
            default:
                throw new ArgumentOutOfRangeException(nameof(variant));
        }

        return output.ToString();
    }

    private static string Fixture(string name)
        => File.ReadAllText(Path.Combine(AppContext.BaseDirectory, "expected", name), Encoding.ASCII);

    /// <summary>The output for <paramref name="n"/>, computed: a tree of depth d has 2^(d+1) - 1 nodes.</summary>
    private static string Expected(int n)
    {
        const int minDepth = 4;
        var maxDepth = Math.Max(minDepth + 2, n);
        static long Nodes(int depth) => (1L << (depth + 1)) - 1;

        var text = new StringBuilder();
        text.Append(CultureInfo.InvariantCulture, $"stretch tree of depth {maxDepth + 1}\t check: {Nodes(maxDepth + 1)}\n");
        for (var depth = minDepth; depth <= maxDepth; depth += 2)
        {
            var iterations = 1L << (maxDepth - depth + minDepth);
            text.Append(CultureInfo.InvariantCulture, $"{iterations}\t trees of depth {depth}\t check: {iterations * Nodes(depth)}\n");
        }

        text.Append(CultureInfo.InvariantCulture, $"long lived tree of depth {maxDepth}\t check: {Nodes(maxDepth)}\n");
        return text.ToString();
    }
}
