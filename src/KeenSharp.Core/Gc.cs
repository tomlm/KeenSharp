using System.Runtime.CompilerServices;

namespace KeenSharp;

/// <summary>
/// The markers a Keen# <c>gc { ... }</c> block lowers to: its statements run between <see cref="Begin"/> and
/// <see cref="End"/>. Both are empty and inlined, so they cost nothing at run time. The IL verifier exempts the code
/// between them from its allocation rules, the block form of <see cref="AllowGCAttribute"/>, and counts each region
/// as an <c>[AllowGC]</c> site.
/// </summary>
/// <remarks>
/// The region is the IL between the two calls, in instruction order, within one method. A lambda or local function
/// declared inside the block is compiled to its own method and is not covered; mark it <c>[AllowGC]</c> or move the
/// allocation out of it.
/// </remarks>
public static class Gc
{
    /// <summary>Starts a region that may allocate on the GC heap.</summary>
    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public static void Begin()
    {
    }

    /// <summary>Ends the region started by the matching <see cref="Begin"/>.</summary>
    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public static void End()
    {
    }
}
