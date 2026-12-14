// binarytrees.ks: the Computer Language Benchmarks Game "binary-trees", written as Keen# users should write it.
//
// BinaryTrees.Keen compiles this file with the Keen# compiler (milestone 2, phase 3). BinaryTrees.PooledGC and
// BinaryTrees.NoGC are the same program lowered by hand, once per backing, for comparison.
//
// Rules (https://benchmarksgame-team.pages.debian.net/benchmarksgame/description/binarytrees.html): every node is
// allocated individually; a program may not write its own arena, pool or free list, but may use a library's.
// `Arena` is KeenSharp.Core's, the way the fastest Rust entry uses the bumpalo crate.
//
// Managed or native is chosen where memory is allocated, and nowhere else: `using new Arena()` gives nodes that are
// recycled GC objects; change each one to `using new NativeArena()` (KeenSharp.Native) and the nodes live in native
// memory. Nothing else in the program changes. Main is plain C#: thread setup and output allocate, as in any C#.
//
// Main is the program as published. Run is its body with the depth, the worker count and the output as parameters, so
// BinaryTrees.Keen's harness (BenchHost: "\n" line endings, a --workers option, a --stats line) and the tests can
// call it; Worker is internal for the tests. Otherwise the projects run this file as written.

using System;
using System.IO;
using System.Threading.Tasks;
using KeenSharp;

namespace BinaryTrees;

// An owned class: each node owns its two children, so dropping a node drops its subtree. When the node came from an
// arena, that drop does nothing; the arena releases every node at once at the end of its block.
class TreeNode
{
    TreeNode? left, right;

    // By-value parameters take ownership: the children move into the new node.
    public TreeNode(TreeNode? left, TreeNode? right)
    {
        this.left = left;
        this.right = right;
    }

    // `this` is borrowed, and so are the children it recurses into: checking a tree consumes nothing.
    public int ItemCheck() => left is null ? 1 : 1 + left.ItemCheck() + right!.ItemCheck();

    // Plain `new`, served by whatever arena the caller has in scope. `uses allocator` is design.md's candidate
    // syntax for its open question "should a method be able to opt in to its caller's allocator?"; without it, `new`
    // in a method with no allocator of its own would fall back to the heap. The results are temporaries, so they
    // move into the new node with no `move`.
    public static TreeNode BottomUpTree(int depth) uses allocator
        => depth > 0
            ? new TreeNode(BottomUpTree(depth - 1), BottomUpTree(depth - 1))
            : new TreeNode(null, null);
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
            using new Arena();                   // block-scoped: the stretch tree's nodes, freed at the closing brace
            stretchCheck = TreeNode.BottomUpTree(maxDepth + 1).ItemCheck();
        }
        output.WriteLine($"stretch tree of depth {maxDepth + 1}\t check: {stretchCheck}");

        using new Arena();                       // the long-lived tree's nodes, freed when Run returns
        var longLivedTree = TreeNode.BottomUpTree(maxDepth);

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

    // One worker's trees. After warm-up nothing here allocates on the GC heap: every node comes from the arena.
    internal static void Worker(int worker, int workers, int maxDepth, Span<int> checks)
    {
        for (int depth = MinDepth, d = 0; depth <= maxDepth; depth += 2, d++)
        {
            int iterations = 1 << (maxDepth - depth + MinDepth);
            int check = 0;
            for (int i = worker; i < iterations; i += workers)
            {
                using new Arena();               // block-scoped: this tree's nodes, freed at the closing brace
                check += TreeNode.BottomUpTree(depth).ItemCheck();
            }

            checks[d] = check;
        }
    }
}
