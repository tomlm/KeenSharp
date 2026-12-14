using System;
using System.Collections.Generic;
using Mono.Cecil;

namespace KeenSharp.Analyzers.Allocations;

/// <summary>The BCL members KS004 rejects, read from the embedded <c>allocating-members.txt</c>.</summary>
internal sealed class AllocatingMembers
{
    // Allocate whenever they return a reference type, whatever type declares them.
    private static readonly HashSet<string> AllocatingByName = new(StringComparer.Ordinal) { "ToString", "ToArray", "ToList" };

    private readonly MemberList _members;

    private AllocatingMembers(MemberList members)
    {
        _members = members;
    }

    public static AllocatingMembers Default { get; } = new(MemberList.Load("allocating-members.txt"));

    /// <summary>Whether a call to <paramref name="method"/> allocates.</summary>
    public bool Allocates(MethodReference method, Func<TypeReference, bool?> isValueType)
    {
        if (_members.Contains(method.DeclaringType.GetElementType().FullName, method.Name))
        {
            return true;
        }

        return AllocatingByName.Contains(method.Name) && isValueType(method.ReturnType) == false;
    }
}
