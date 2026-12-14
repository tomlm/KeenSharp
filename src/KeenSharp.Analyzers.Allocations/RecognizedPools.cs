using System;
using Mono.Cecil;

namespace KeenSharp.Analyzers.Allocations;

/// <summary>
/// The managed pools the verifier recognizes, read from the embedded <c>recognized-pools.txt</c>: calls into them are
/// allowed at the <c>PooledGC</c> level and rejected at the <c>NoGC</c> level (KS006).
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
