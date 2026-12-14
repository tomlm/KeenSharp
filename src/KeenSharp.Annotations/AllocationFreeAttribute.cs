using System;

namespace KeenSharp;

/// <summary>
/// Marks code that should make no GC allocations, for the optional allocation check (KeenSharp.Analyzers.Allocations,
/// turned on with <c>&lt;KeenSharpCheckAllocations&gt;true&lt;/KeenSharpCheckAllocations&gt;</c>). The check reads the
/// compiled IL of every marked member, including the compiler-generated code for it (lambdas, iterators, async state
/// machines), and reports each allocation as a warning. Allocating through an allocator or pool is fine, as is
/// <c>throw new ...</c>.
/// </summary>
/// <remarks>
/// <para>
/// On a member it marks that member; on a type, every member of the type and its nested types; on the assembly
/// (<c>[assembly: AllocationFree]</c>), every type. The nearest marker wins, so <c>[AllocationFree(false)]</c> leaves a
/// member or type out of a marked type or assembly: one-time setup, growth, output.
/// </para>
/// <para>
/// The attribute changes nothing at run time and nothing in the language: unmarked code may allocate, as in any C#.
/// </para>
/// </remarks>
[AttributeUsage(
    AttributeTargets.Assembly | AttributeTargets.Class | AttributeTargets.Struct | AttributeTargets.Method
    | AttributeTargets.Constructor | AttributeTargets.Property | AttributeTargets.Event,
    AllowMultiple = false,
    Inherited = false)]
public sealed class AllocationFreeAttribute : Attribute
{
    /// <summary>Marks the target as allocation-free.</summary>
    public AllocationFreeAttribute()
        : this(true)
    {
    }

    /// <summary>Marks the target as allocation-free, or, with <see langword="false"/>, leaves it out of an enclosing marker.</summary>
    /// <param name="isAllocationFree">Whether the allocation check should check the target.</param>
    public AllocationFreeAttribute(bool isAllocationFree)
    {
        IsAllocationFree = isAllocationFree;
    }

    /// <summary>Whether the allocation check checks the target.</summary>
    public bool IsAllocationFree { get; }
}
