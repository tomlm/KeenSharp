using System.Runtime.CompilerServices;

[assembly: InternalsVisibleTo("BinaryTrees.Tests")]

namespace BinaryTrees.Keen;

/// <summary>
/// The benchmark harness for the compiled binarytrees.ks, as in the other variants: the command line
/// (<c>[n] [--workers N] [--stats]</c>), <c>\n</c> line endings and the stats line come from BenchHost. The program
/// itself is <c>global::BinaryTrees.BinaryTrees.Run</c>, compiled from the .ks file.
/// </summary>
public static class Program
{
    public static int Main(string[] args) => BenchHost.Execute("keen", args, global::BinaryTrees.BinaryTrees.Run);
}
