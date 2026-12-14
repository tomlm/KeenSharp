using System;

namespace KeenSharp;

/// <summary>
/// Marks an assembly whose code makes no new GC allocations in steady state: memory comes from recognized pools
/// (<c>ArrayPool&lt;T&gt;</c>, KeenSharp's <c>Pool&lt;T&gt;</c> and <c>Arena</c>, <c>ObjectPool&lt;T&gt;</c>, Patina.Runtime,
/// CommunityToolkit), and anything else that allocates is covered by <see cref="AllowGCAttribute"/>. The KeenSharp IL
/// verifier checks every method body at build time.
/// </summary>
/// <remarks>
/// This is Keen#'s default level. <see cref="NoGCAttribute"/> is the strict, opt-in level: no GC allocations at all, so
/// managed pools are rejected too and memory comes from native backings (KeenSharp.Native). An assembly carries one
/// of the two, never both.
/// </remarks>
[AttributeUsage(AttributeTargets.Assembly, AllowMultiple = false)]
public sealed class PooledGCAttribute : Attribute
{
}
