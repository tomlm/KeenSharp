using System;

namespace KeenSharp;

/// <summary>
/// Marks an assembly whose code makes no GC allocations. The KeenSharp IL verifier checks every method body in
/// the assembly at build time and fails the build on any allocation not covered by <see cref="AllowGCAttribute"/>.
/// </summary>
/// <remarks>
/// The process still has a GC; NoGC code just never feeds it. Packages carrying this marker use the
/// <c>.NoGC</c> package-name suffix and the <c>nogc</c> NuGet tag.
/// </remarks>
[AttributeUsage(AttributeTargets.Assembly, AllowMultiple = false)]
public sealed class NoGCAttribute : Attribute
{
}
