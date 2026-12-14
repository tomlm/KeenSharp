using System.Linq;
using Microsoft.CodeAnalysis;
using Microsoft.CodeAnalysis.CSharp.Syntax;

namespace KeenSharp.Compiler;

/// <summary>Which backings an arena serving objects has: managed objects (<c>Arena</c>), native structs (<c>NativeArena</c>), or both.</summary>
[System.Flags]
internal enum Backings
{
    None = 0,

    /// <summary>Reusable GC objects: <c>KeenSharp.Arena</c>.</summary>
    Managed = 1,

    /// <summary>Native memory: <c>KeenSharp.Native.NativeArena</c>, which serves an owned class as a struct behind a pointer.</summary>
    Native = 2,
}

/// <summary>What an allocator named in <c>new(x)</c> is.</summary>
internal enum AllocatorKind
{
    /// <summary>Not an allocator.</summary>
    None,

    /// <summary>An arena (<c>KeenSharp.IArena</c>): values, spans and arena objects, freed all at once.</summary>
    Arena,

    /// <summary>A pool of buffers (<c>KeenSharp.IBufferPool&lt;T&gt;</c>): <c>new(x) T[n]</c>, each buffer returned on its own.</summary>
    BufferPool,

    /// <summary>A pool of objects (<c>KeenSharp.IInstancePool&lt;C&gt;</c>): <c>new(x) C(...)</c>, each object owned and returned when dropped.</summary>
    InstancePool,
}

/// <summary>
/// Allocators: the types <c>new(x)</c> can name, and what they serve. Every allocation names its allocator; there is no
/// scope routing, so this is only about types. Shared by <see cref="OwnershipFacts"/> (which classes are arena or pooled
/// classes) and the lowering.
/// </summary>
internal static class Allocators
{
    /// <summary>The allocator parameter of the compiler-written <c>__KeenNew</c>.</summary>
    public const string AllocatorParameter = "__keenAlloc";

    /// <summary>The type parameter of <see cref="AllocatorParameter"/>.</summary>
    public const string AllocatorTypeParameter = "__TKeenAlloc";

    /// <summary>The arena interface: what <c>__KeenNew</c> of an arena class (managed or native) is constrained to.</summary>
    public const string ArenaInterface = "global::KeenSharp.IArena";

    /// <summary>The object pool interface (open): what <c>__KeenNew</c> of a pooled class is constrained to.</summary>
    public const string InstancePoolInterface = "global::KeenSharp.IInstancePool";

    /// <summary>What an allocator of <paramref name="type"/> is: an arena, a buffer pool, an object pool, or none.</summary>
    public static AllocatorKind KindOf(ITypeSymbol? type)
    {
        if (type is null)
        {
            return AllocatorKind.None;
        }

        if (Implements(type, "IArena", 0))
        {
            return AllocatorKind.Arena;
        }

        if (Implements(type, "IInstancePool", 1))
        {
            return AllocatorKind.InstancePool;
        }

        return Implements(type, "IBufferPool", 1) ? AllocatorKind.BufferPool : AllocatorKind.None;
    }

    /// <summary>Whether <paramref name="type"/> is an allocator: an arena or a pool, of either backing, or a type parameter constrained to one.</summary>
    public static bool IsAllocatorType(ITypeSymbol? type) => KindOf(type) != AllocatorKind.None;

    /// <summary>The element type a buffer pool of <paramref name="type"/> serves (<c>IBufferPool&lt;E&gt;</c>), or null.</summary>
    public static ITypeSymbol? ServedElementType(ITypeSymbol? type) => Interface(type, "IBufferPool", 1)?.TypeArguments[0];

    /// <summary>The class an object pool of <paramref name="type"/> serves (<c>IInstancePool&lt;C&gt;</c>), or null.</summary>
    public static ITypeSymbol? ServedClass(ITypeSymbol? type) => Interface(type, "IInstancePool", 1)?.TypeArguments[0];

    /// <summary>
    /// What an arena of <paramref name="type"/> serves objects as: <c>NativeArena</c> native structs, any other arena
    /// managed objects, and a type parameter whatever its callers give it (<see cref="Backings.None"/> here; see
    /// <see cref="OwnershipFacts.BackingOf"/>).
    /// </summary>
    public static Backings BackingOf(ITypeSymbol? type)
    {
        if (type is null or ITypeParameterSymbol || KindOf(type) != AllocatorKind.Arena)
        {
            return Backings.None;
        }

        return type is INamedTypeSymbol { Name: "NativeArena", Arity: 0, ContainingNamespace: { Name: "Native", ContainingNamespace: { Name: "KeenSharp", ContainingNamespace.IsGlobalNamespace: true } } }
            ? Backings.Native
            : Backings.Managed;
    }

    /// <summary>Whether <paramref name="creation"/> is the object of an explicit <c>new(x) C(...)</c> (desugared to a marker call).</summary>
    public static bool IsInNewObjectIn(ExpressionSyntax creation)
        => NewObjectInMarker(creation) is not null;

    /// <summary>The <c>NewObjectIn(x, new C(...))</c> marker call <paramref name="creation"/> is the object of, or null.</summary>
    public static InvocationExpressionSyntax? NewObjectInMarker(ExpressionSyntax creation)
        => creation.Parent is ArgumentSyntax { Parent.Parent: InvocationExpressionSyntax call } && OwnershipFacts.MarkerName(call) == "NewObjectIn"
            ? call
            : null;

    /// <summary>The allocator expression of a <c>NewIn</c>/<c>NewObjectIn</c> marker call: the <c>x</c> of <c>new(x)</c>.</summary>
    public static ExpressionSyntax AllocatorOf(InvocationExpressionSyntax marker) => marker.ArgumentList.Arguments[0].Expression;

    private static bool Implements(ITypeSymbol type, string name, int arity) => Interface(type, name, arity) is not null;

    /// <summary>
    /// The KeenSharp interface <paramref name="name"/> that <paramref name="type"/> is or implements, or that it is
    /// constrained to when it is a type parameter.
    /// </summary>
    private static INamedTypeSymbol? Interface(ITypeSymbol? type, string name, int arity)
    {
        switch (type)
        {
            case null:
                return null;
            case ITypeParameterSymbol parameter:
                return parameter.ConstraintTypes.Select(c => Interface(c, name, arity)).FirstOrDefault(i => i is not null);
            case INamedTypeSymbol named when IsKeenSharpInterface(named, name, arity):
                return named;
            default:
                return type.AllInterfaces.FirstOrDefault(i => IsKeenSharpInterface(i, name, arity));
        }
    }

    private static bool IsKeenSharpInterface(INamedTypeSymbol type, string name, int arity)
        => type is { TypeKind: TypeKind.Interface, ContainingNamespace: { Name: "KeenSharp", ContainingNamespace.IsGlobalNamespace: true } }
            && type.Name == name && type.Arity == arity;
}
