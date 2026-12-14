using System;
using Mono.Cecil;

namespace KeenSharp.Analyzers.Allocations;

/// <summary>
/// The allocators and pools the analyzer recognizes, managed and native, read from the embedded
/// <c>recognized-pools.txt</c>. Calls into them are allowed (they reuse memory) and counted in
/// <see cref="AllocationAnalysis.PoolCalls"/>; a pool member that allocates on every call is also listed in
/// <c>allocating-members.txt</c>, so KS004 still reports it.
/// </summary>
internal sealed class RecognizedPools
{
    private readonly MemberList _members;

    private RecognizedPools(MemberList members)
    {
        _members = members;
    }

    public static RecognizedPools Default { get; } = new(MemberList.Load("recognized-pools.txt"));

    /// <summary>
    /// Whether <paramref name="method"/> belongs to a recognized pool: declared on a listed type, or on a type derived
    /// from one (a pool subclass, or a call bound to a derived pool type).
    /// </summary>
    public bool IsPoolMember(MethodReference method, Func<TypeReference, TypeDefinition?> resolve)
    {
        TypeReference? type = method.DeclaringType;
        for (var depth = 0; type is not null && depth < 16; depth++)
        {
            if (_members.Contains(type.GetElementType().FullName, method.Name))
            {
                return true;
            }

            type = resolve(type)?.BaseType;
        }

        return false;
    }
}
