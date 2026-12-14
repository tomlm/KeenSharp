// binarytrees.ks: the Computer Language Benchmarks Game "binary-trees", written as Keen# users should write it.
//
// BinaryTrees.Keen compiles this file with the Keen# compiler (milestone 2, phase 3). BinaryTrees.PooledGC and
// BinaryTrees.NoGC are the same program lowered by hand, once per backing, for comparison.
//
// Rules (https://benchmarksgame-team.pages.debian.net/benchmarksgame/description/binarytrees.html): every node is
// allocated individually; a program may not write its own arena, pool or free list, but may use a library's.
// `Arena` is KeenSharp.Core's, the way the fastest Rust entry uses the bumpalo crate.
//
// Every node says where its memory comes from: `new(arena) TreeNode(...)`. Managed or native is chosen where an arena is
// created, and nowhere else: `new Arena()` gives nodes that are recycled GC objects; change each one to
// `new NativeArena()` (KeenSharp.Native) and the nodes live in native memory. BottomUpTree takes the arena as a generic
// struct parameter, so it is the same code for both, specialized per arena type. Main is plain C#: thread setup and
// output allocate, as in any C#.
//
// Main is the program as published. Run is its body with the depth, the worker count and the output as parameters, so
// BinaryTrees.Keen's harness (BenchHost: "\n" line endings, a --workers option, a --stats line) and the tests can
// call it; Worker is internal for the tests. Otherwise the projects run this file as written.

using System;
using System.IO;
using System.Threading.Tasks;
using KeenSharp;

namespace BinaryTrees;

// A class allocated from an arena: the arena frees every node at once when it drops (or is reset), so a node has no
// drop of its own. Nodes are shared freely inside their arena and can't leave it.
class TreeNode
{
    TreeNode? left, right;

    // The children belong to the same arena as the new node.
    public TreeNode(TreeNode? left, TreeNode? right)
    {
        this.left = left;
        this.right = right;
    }

    // `this` is borrowed, and so are the children it recurses into: checking a tree consumes nothing.
    public int ItemCheck() => left is null ? 1 : 1 + left.ItemCheck() + right!.ItemCheck();

    // The caller's arena, as a generic struct parameter: Arena or NativeArena, each with its own specialized code. The
    // tree is built in it, and belongs to it.
    public static TreeNode BottomUpTree<TArena>(ref TArena arena, int depth)
        where TArena : struct, IArena
        => depth > 0
            ? new(arena) TreeNode(BottomUpTree(ref arena, depth - 1), BottomUpTree(ref arena, depth - 1))
            : new(arena) TreeNode(null, null);
}

static class BinaryTrees
{
    const int MinDepth = 4;

    public static void Main(string[] args) => Run(args.Length == 0 ? 10 : int.Parse(args[0]), workers: 4, Console.Out);

    public static void Run(int n, int workers, TextWriter output)
    {
        int maxDepth = Math.Max(MinDepth + 2, n);

        int stretchCheck;
        {
            var stretch = new Arena();           // the stretch tree's nodes, freed at the closing brace
            stretchCheck = TreeNode.BottomUpTree(ref stretch, maxDepth + 1).ItemCheck();
        }
        output.WriteLine($"stretch tree of depth {maxDepth + 1}\t check: {stretchCheck}");

        var longLived = new Arena();             // the long-lived tree's nodes, freed when Run returns
        var longLivedTree = TreeNode.BottomUpTree(ref longLived, maxDepth);

        // Each worker takes every workers-th tree of every depth, the published C# program's split, and writes one
        // row of checks. Parallel.For returns once every worker has, so the workers borrow 'checks' only for the call.
        int depths = (maxDepth - MinDepth) / 2 + 1;
        var checks = new int[workers * depths];
        Parallel.For(0, workers, new ParallelOptions { MaxDegreeOfParallelism = workers },
            worker => Worker(worker, workers, maxDepth, checks.AsSpan(worker * depths, depths)));

        for (int d = 0; d < depths; d++)
        {
            int depth = MinDepth + 2 * d, check = 0;
            for (int w = 0; w < workers; w++) check += checks[w * depths + d];
            output.WriteLine($"{1 << (maxDepth - depth + MinDepth)}\t trees of depth {depth}\t check: {check}");
        }

        output.WriteLine($"long lived tree of depth {maxDepth}\t check: {longLivedTree.ItemCheck()}");
    }

    // One worker's trees. After warm-up nothing here allocates on the GC heap: every node comes from the arena, which
    // the compiler hoists out of the loops and resets at the end of each iteration.
    internal static void Worker(int worker, int workers, int maxDepth, Span<int> checks)
    {
        for (int depth = MinDepth, d = 0; depth <= maxDepth; depth += 2, d++)
        {
            int iterations = 1 << (maxDepth - depth + MinDepth);
            int check = 0;
            for (int i = worker; i < iterations; i += workers)
            {
                var arena = new Arena();         // this tree's nodes, freed at the end of the iteration
                check += TreeNode.BottomUpTree(ref arena, depth).ItemCheck();
            }

            checks[d] = check;
        }
    }
}
