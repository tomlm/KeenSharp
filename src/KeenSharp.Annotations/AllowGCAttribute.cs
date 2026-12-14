using System;

namespace KeenSharp;

/// <summary>
/// Permits GC allocations in a member or type of a <see cref="PooledGCAttribute"/> or <see cref="NoGCAttribute"/> assembly, for allocation that is
/// unavoidable (calling an object-returning .NET API, one-time static setup). It covers the member's body and any
/// compiler-generated code for it (lambdas, iterators, async state machines). On a type it covers every member.
/// </summary>
/// <remarks>
/// This is the attribute form of Keen#'s <c>gc { }</c> block. The verifier counts every use, so allocation stays
/// visible in review.
/// </remarks>
[AttributeUsage(
    AttributeTargets.Method | AttributeTargets.Constructor | AttributeTargets.Property | AttributeTargets.Event
    | AttributeTargets.Class | AttributeTargets.Struct,
    AllowMultiple = false,
    Inherited = false)]
public sealed class AllowGCAttribute : Attribute
{
    /// <summary>Permits allocation without a stated reason.</summary>
    public AllowGCAttribute()
    {
    }

    /// <summary>Permits allocation, recording why it is needed.</summary>
    /// <param name="justification">Why this code must allocate.</param>
    public AllowGCAttribute(string justification)
    {
        Justification = justification;
    }

    /// <summary>Why this code must allocate, if given.</summary>
    public string? Justification { get; }
}
