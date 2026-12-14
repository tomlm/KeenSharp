// binary-trees with managed Arena/ObjectArena backing: binarytrees.keen, lowered by hand as the Keen# compiler should
// lower it with the managed backing. Comments name the Keen# construct each piece comes from.
//
// How it allocates: `using new Arena()` serving an owned class lowers to KeenSharp.Core's ObjectArena<TreeNode>
// (the managed Arena serves only unmanaged values; a class needs a typed object arena). `new TreeNode(l, r)` lowers
// to arena.New() plus the constructor body run on the recycled object. The block-scoped arena inside the worker's
// loop is hoisted to one arena per worker, with the block's end lowered to Reset(): every tree after the first of
// the largest size reuses the same objects, so the steady state makes no GC allocations.

using System;
using System.IO;
using System.Threading.Tasks;
using KeenSharp;

namespace BinaryTrees.PooledGC;

/// <summary>
/// Lowered from <c>class TreeNode</c>. Every node it allocates comes from an arena, whose drop is a no-op (the arena
/// releases in bulk), so the compiler writes no Dispose and the class is not IDisposable.
/// </summary>
internal sealed class TreeNode
{
    private TreeNode? _left;
    private TreeNode? _right;

    /// <summary>The constructor body, run on the object the arena hands out: it assigns every field.</summary>
    internal TreeNode Init(TreeNode? left, TreeNode? right)
    {
        _left = left;
        _right = right;
        return this;
    }

    internal int ItemCheck() => _left is null ? 1 : 1 + _left.ItemCheck() + _right!.ItemCheck();

    /// <summary>
    /// <c>BottomUpTree(int depth) uses allocator</c>: the caller's arena arrives as a hidden <c>ref</c> parameter.
    /// The arguments are evaluated before the node is taken, as <c>new TreeNode(a, b)</c> evaluates them first.
    /// </summary>
    internal static TreeNode BottomUpTree(ref ObjectArena<TreeNode> alloc, int depth)
    {
        if (depth > 0)
        {
            var left = BottomUpTree(ref alloc, depth - 1);
            var right = BottomUpTree(ref alloc, depth - 1);
            return alloc.New().Init(left, right);
        }

        return alloc.New().Init(null, null);
    }
}

public static class Program
{
    private const int MinDepth = BenchHost.MinDepth;

    [AllocationFree(false)] // process entry: the harness delegate
    public static int Main(string[] args) => BenchHost.Execute("pooledgc", args, Run);

    /// <summary>
    /// Main's body: thread setup and output, once per run, so it may allocate and is left out of the allocation check.
    /// The trees are built by <see cref="StretchCheck"/>, <see cref="Worker"/> and <see cref="BuildLongLived"/>,
    /// which the allocation check covers.
    /// </summary>
    [AllocationFree(false)]
    public static void Run(int n, int workers, TextWriter output)
    {
        int maxDepth = BenchHost.MaxDepth(n);

        BenchHost.WriteLine(output, BenchHost.Stretch(maxDepth + 1, StretchCheck(maxDepth + 1)));

        // `using new Arena();` at Main's scope: the long-lived tree's nodes, released when Main returns.
        var longLivedArena = new ObjectArena<TreeNode>();
        try
        {
            var longLivedTree = BuildLongLived(ref longLivedArena, maxDepth);

            int depths = (maxDepth - MinDepth) / 2 + 1;
            var checks = new int[workers * depths];
            var tasks = new Task[workers];
            for (int w = 0; w < workers; w++)
            {
                int worker = w;
                tasks[w] = Task.Run(() => Worker(worker, workers, maxDepth, checks.AsSpan(worker * depths, depths)));
            }

            Task.WaitAll(tasks);

            for (int d = 0; d < depths; d++)
            {
                int depth = MinDepth + 2 * d, check = 0;
                for (int w = 0; w < workers; w++)
                {
                    check += checks[w * depths + d];
                }

                BenchHost.WriteLine(output, BenchHost.Trees(1 << (maxDepth - depth + MinDepth), depth, check));
            }

            BenchHost.WriteLine(output, BenchHost.LongLived(maxDepth, longLivedTree.ItemCheck()));
        }
        finally
        {
            longLivedArena.Dispose();
        }
    }

    /// <summary><c>{ using new Arena(); stretchCheck = TreeNode.BottomUpTree(depth).ItemCheck(); }</c></summary>
    internal static int StretchCheck(int depth)
    {
        var arena = new ObjectArena<TreeNode>();
        try
        {
            return TreeNode.BottomUpTree(ref arena, depth).ItemCheck();
        }
        finally
        {
            arena.Dispose();
        }
    }

    /// <summary>The long-lived tree, from the arena Main owns.</summary>
    internal static TreeNode BuildLongLived(ref ObjectArena<TreeNode> arena, int depth)
        => TreeNode.BottomUpTree(ref arena, depth);

    /// <summary>
    /// One worker's trees: every <paramref name="workers"/>-th tree of every depth. The loop body's
    /// <c>using new Arena();</c> is hoisted to one arena for the worker, reset where the block ends.
    /// </summary>
    internal static void Worker(int worker, int workers, int maxDepth, Span<int> checks)
    {
        var arena = new ObjectArena<TreeNode>();
        try
        {
            for (int depth = MinDepth, d = 0; depth <= maxDepth; depth += 2, d++)
            {
                int iterations = 1 << (maxDepth - depth + MinDepth);
                int check = 0;
                for (int i = worker; i < iterations; i += workers)
                {
                    try
                    {
                        check += TreeNode.BottomUpTree(ref arena, depth).ItemCheck();
                    }
                    finally
                    {
                        arena.Reset();   // the end of the block: this tree's nodes go back to the arena
                    }
                }

                checks[d] = check;
            }
        }
        finally
        {
            arena.Dispose();
        }
    }
}
