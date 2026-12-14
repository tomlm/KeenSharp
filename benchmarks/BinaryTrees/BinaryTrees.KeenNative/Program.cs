// The backing switch: in this project `Arena` is KeenSharp.Native's NativeArena, so binarytrees.ks's
// `using new Arena()` is `using new NativeArena()`. An alias wins over the KeenSharp.Arena the .ks file imports.
global using Arena = KeenSharp.Native.NativeArena;

using System.Runtime.CompilerServices;

[assembly: InternalsVisibleTo("BinaryTrees.Tests")]

namespace BinaryTrees.KeenNative;

/// <summary>
/// The benchmark harness for binarytrees.ks compiled with the native backing, as in the other variants: the command
/// line (<c>[n] [--workers N] [--stats]</c>), <c>\n</c> line endings and the stats line come from BenchHost.
/// </summary>
public static class Program
{
    public static int Main(string[] args) => BenchHost.Execute("keennative", args, global::BinaryTrees.BinaryTrees.Run);
}
