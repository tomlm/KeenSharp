// binary-trees with native backing: binarytrees.ks with its arenas created as `new NativeArena()`, lowered by hand as
// the Keen# compiler should lower it for a native arena. Comments name the Keen# construct each piece comes from.
//
// How it allocates: design.md's "owned class with a native allocator in scope → struct handle over native memory".
// TreeNode becomes an unmanaged struct, a node handle is a TreeNode* into a KeenSharp.Native NativeArena (chunks of
// native memory that never move), and `new TreeNode(l, r)` lowers to Allocator.New<TreeNode, NativeArena>(ref arena),
// design.md's lowering target for `new` from an allocator, plus the constructor body. The block-scoped arena inside
// the worker's loop is hoisted to one arena per worker, with the block's end lowered to Reset(). Nothing touches the
// GC heap outside Run's setup and output.

using System;
using System.IO;
using System.Threading.Tasks;
using KeenSharp;
using KeenSharp.Native;

namespace BinaryTrees.NoGC;

/// <summary>
/// Lowered from <c>class TreeNode</c>: a struct in native memory, reached through <c>TreeNode*</c> handles. Every node
/// comes from an arena, whose drop is a no-op, so no drop code is written for it.
/// </summary>
internal unsafe struct TreeNode
{
    private TreeNode* _left;
    private TreeNode* _right;

    /// <summary><c>new TreeNode(left, right)</c>: a zeroed node from the arena, then the constructor body.</summary>
    internal static TreeNode* New(ref NativeArena alloc, TreeNode* left, TreeNode* right)
    {
        var node = Allocator.New<TreeNode, NativeArena>(ref alloc);
        node->_left = left;
        node->_right = right;
        return node;
    }

    internal static int ItemCheck(TreeNode* node)
        => node->_left == null ? 1 : 1 + ItemCheck(node->_left) + ItemCheck(node->_right);

    /// <summary>
    /// <c>BottomUpTree&lt;TArena&gt;(ref TArena a, int depth)</c>, with the concrete arena: the caller's arena arrives as a
    /// <c>ref</c> parameter. The arguments are evaluated before the node is allocated, as <c>new(a) TreeNode(l, r)</c>
    /// evaluates them first.
    /// </summary>
    internal static TreeNode* BottomUpTree(ref NativeArena alloc, int depth)
    {
        if (depth > 0)
        {
            var left = BottomUpTree(ref alloc, depth - 1);
            var right = BottomUpTree(ref alloc, depth - 1);
            return New(ref alloc, left, right);
        }

        return New(ref alloc, null, null);
    }
}

public static unsafe class Program
{
    private const int MinDepth = BenchHost.MinDepth;

    [AllocationFree(false)] // process entry: the harness delegate
    public static int Main(string[] args) => BenchHost.Execute("nogc", args, Run);

    /// <summary>
    /// Main's body: thread setup and output, once per run, so it may allocate and is left out of the allocation check.
    /// The trees are built by <see cref="StretchCheck"/>, <see cref="Worker"/> and <see cref="LongLivedTree"/>,
    /// which the allocation check covers.
    /// </summary>
    [AllocationFree(false)]
    public static void Run(int n, int workers, TextWriter output)
    {
        int maxDepth = BenchHost.MaxDepth(n);

        BenchHost.WriteLine(output, BenchHost.Stretch(maxDepth + 1, StretchCheck(maxDepth + 1)));

        // `var longLived = new NativeArena();` at Run's scope: the long-lived tree's nodes, freed when Run returns.
        var longLivedArena = new NativeArena();
        try
        {
            var longLivedTree = LongLivedTree(ref longLivedArena, maxDepth);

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

            var longLivedCheck = TreeNode.ItemCheck(longLivedTree);
            BenchHost.WriteLine(output, BenchHost.LongLived(maxDepth, longLivedCheck));
        }
        finally
        {
            longLivedArena.Dispose();
        }
    }

    /// <summary><c>{ var stretch = new NativeArena(); stretchCheck = TreeNode.BottomUpTree(ref stretch, depth).ItemCheck(); }</c></summary>
    internal static int StretchCheck(int depth)
    {
        var arena = new NativeArena();
        try
        {
            return TreeNode.ItemCheck(TreeNode.BottomUpTree(ref arena, depth));
        }
        finally
        {
            arena.Dispose();
        }
    }

    /// <summary>The long-lived tree, from the arena Main owns.</summary>
    internal static TreeNode* LongLivedTree(ref NativeArena arena, int depth) => TreeNode.BottomUpTree(ref arena, depth);

    /// <summary>
    /// One worker's trees: every <paramref name="workers"/>-th tree of every depth. The loop body's
    /// <c>var arena = new NativeArena();</c> is hoisted to one arena for the worker, reset where the body ends.
    /// </summary>
    internal static void Worker(int worker, int workers, int maxDepth, Span<int> checks)
    {
        var arena = new NativeArena();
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
                        check += TreeNode.ItemCheck(TreeNode.BottomUpTree(ref arena, depth));
                    }
                    finally
                    {
                        arena.Reset();   // the end of the block: this tree's nodes are freed at once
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
