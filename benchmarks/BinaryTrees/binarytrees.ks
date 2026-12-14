// binarytrees.ks: the Computer Language Benchmarks Game "binary-trees", written as Keen# users should write it.
//
// THIS FILE DOES NOT COMPILE YET, and no project builds it (it is a None item in BinaryTrees.PooledGC.csproj).
// The compiler doesn't yet allocate owned classes from an arena, own self-referential fields, or let a method
// allocate from its caller's arena (milestone 2, phase 3; README.md, "What the compiler needs", lists every gap).
// Until it does, BinaryTrees.PooledGC and BinaryTrees.NoGC are this program lowered by hand, once per backing.
//
// Rules (https://benchmarksgame-team.pages.debian.net/benchmarksgame/description/binarytrees.html): every node is
// allocated individually; a program may not write its own arena, pool or free list, but may use a library's.
// `Arena` is KeenSharp.Core's, the way the fastest Rust entry uses the bumpalo crate.
//
// Managed or native is chosen where memory is allocated, and nowhere else: `using new Arena()` gives nodes that are
// recycled GC objects; change each one to `using new NativeArena()` (KeenSharp.Native) and the nodes live in native
// memory. Nothing else in the program changes. Main is plain C#: thread setup and output allocate, as in any C#.
//
// The hand-lowered projects differ from this file only where the language can't be lowered yet, plus harness
// plumbing (BenchHost: "\n" line endings, a --workers option, a --stats line).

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

    public static void Main(string[] args)
    {
        int maxDepth = args.Length == 0 ? 10 : Math.Max(MinDepth + 2, int.Parse(args[0]));
        int workers = 4;

        int stretchCheck;
        {
            using new Arena();                   // block-scoped: the stretch tree's nodes, freed at the closing brace
            stretchCheck = TreeNode.BottomUpTree(maxDepth + 1).ItemCheck();
        }
        Console.WriteLine($"stretch tree of depth {maxDepth + 1}\t check: {stretchCheck}");

        using new Arena();                       // the long-lived tree's nodes, freed when Main returns
        var longLivedTree = TreeNode.BottomUpTree(maxDepth);

        // Each worker takes every workers-th tree of every depth, the published C# program's split, and writes one
        // row of checks.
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
            for (int w = 0; w < workers; w++) check += checks[w * depths + d];
            Console.WriteLine($"{1 << (maxDepth - depth + MinDepth)}\t trees of depth {depth}\t check: {check}");
        }

        Console.WriteLine($"long lived tree of depth {maxDepth}\t check: {longLivedTree.ItemCheck()}");
    }

    // One worker's trees. After warm-up nothing here allocates on the GC heap: every node comes from the arena.
    static void Worker(int worker, int workers, int maxDepth, Span<int> checks)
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
