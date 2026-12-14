// The Computer Language Benchmarks Game
// https://benchmarksgame-team.pages.debian.net/benchmarksgame/
//
// based Jarkko Miettinen Java #2 and Anthony Lloyd C#
// contributed by Isaac Gouy
//
// Source: binary-trees "C# naot #2", the fastest C# entry when this was written (6.22 s, tied with #7):
// https://benchmarksgame-team.pages.debian.net/benchmarksgame/program/binarytrees-csharpaot-2.html
// (3-Clause BSD License). Built there with .NET 9, ServerGarbageCollection, ConcurrentGarbageCollection, PublishAot,
// OptimizationPreference=Speed and IlcInstructionSet=native; BinaryTrees.props copies those settings.
//
// Changes for this repo, none of which touch how trees are built or checked:
//   - NoTasks is the --workers option (default 4, the published constant), and a depth's trees are split among the
//     tasks with the remainder spread out, so any task count prints the right totals (the published code divides
//     2^k by 4 exactly).
//   - Output goes through BenchHost: "\n" line endings on every OS, and an optional --stats line on stderr.
//   - Main is split into Run(n, workers, output) so tests can call it.
//   - Nullable annotations on the child fields (this repo builds with nullable warnings as errors).

using System.IO;
using System.Threading.Tasks;

namespace BinaryTrees.CSharpGC;

public static class Program
{
    const int MinDepth = BenchHost.MinDepth;

    public static int Main(string[] args) => BenchHost.Execute("csharpgc", args, Run);

    public static void Run(int n, int noTasks, TextWriter output)
    {
        int maxDepth = BenchHost.MaxDepth(n);

        BenchHost.WriteLine(output, BenchHost.Stretch(maxDepth + 1,
            (TreeNode.bottomUpTree(maxDepth + 1)).itemCheck()));

        var longLivedTree = TreeNode.bottomUpTree(maxDepth);

        var results = new string[(maxDepth - MinDepth) / 2 + 1];

        for (int i = 0; i < results.Length; i++)
        {
            int depth = i * 2 + MinDepth;
            int iterations = 1 << maxDepth - depth + MinDepth;
            var tasks = new Task<int>[noTasks];
            for (int t = 0; t < tasks.Length; t++)
            {
                int count = BenchHost.Share(iterations, t, noTasks);
                tasks[t] = Task.Run(() =>
                {
                    var check = 0;
                    for (int i = count; i > 0; i--)
                        check += (TreeNode.bottomUpTree(depth)).itemCheck();
                    return check;
                });
            }
            var check = tasks[0].Result;
            for (int t = 1; t < tasks.Length; t++)
                check += tasks[t].Result;
            results[i] = BenchHost.Trees(iterations, depth, check);
        }
        for (int i = 0; i < results.Length; i++)
            BenchHost.WriteLine(output, results[i]);

        BenchHost.WriteLine(output, BenchHost.LongLived(maxDepth, longLivedTree.itemCheck()));
    }

    private class TreeNode
    {
        readonly TreeNode? left, right;

        internal static TreeNode bottomUpTree(int depth)
        {
            if (depth > 0) {
                return new TreeNode(
                    bottomUpTree(depth - 1),
                        bottomUpTree(depth - 1));
            } else {
                return new TreeNode(null, null);
            }
        }

        internal TreeNode(TreeNode? left, TreeNode? right)
        {
            this.left = left;
            this.right = right;
        }

        internal int itemCheck()
        {
            if (left == null) return 1;
            else return 1 + left.itemCheck() + right!.itemCheck();
        }
    }
}
