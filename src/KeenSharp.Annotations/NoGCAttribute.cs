using System;

namespace KeenSharp;

/// <summary>
/// Marks an assembly whose code makes no GC allocations at all: the strict, opt-in level. The KeenSharp IL verifier
/// checks every method body in the assembly at build time and fails the build on any allocation not covered by
/// <see cref="AllowGCAttribute"/>, including calls into managed pools (rule KS006): memory comes from native backings
/// such as KeenSharp.Native.
/// </summary>
/// <remarks>
/// The process still has a GC; NoGC code just never feeds it. Packages carrying this marker use the
/// <c>.NoGC</c> package-name suffix and the <c>nogc</c> NuGet tag. <see cref="PooledGCAttribute"/> is the default
/// level, which allows recognized managed pools; an assembly carries one of the two, never both.
/// </remarks>
[AttributeUsage(AttributeTargets.Assembly, AllowMultiple = false)]
public sealed class NoGCAttribute : Attribute
{
}
