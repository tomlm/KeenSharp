using System;
using System.Runtime.CompilerServices;
using System.Threading;

namespace KeenSharp;

/// <summary>
/// A class whose objects an arena can hold and hand out again: the Keen# compiler implements it on an owned <c>.ks</c>
/// class allocated from an arena (<c>using new Arena(); var n = new TreeNode(...);</c>).
/// </summary>
/// <remarks>
/// The arena creates objects with <see cref="CreateForArena"/> only while it grows, and hands each one out again after
/// every <see cref="Arena.Reset"/>. The compiler lowers <c>new C(args)</c> from an arena to "take an object from the
/// arena, then run the constructor body on it", and that body sets every field (the ones the source constructor leaves
/// alone are reset to their initializers or defaults), so a reused object behaves like a new one.
/// </remarks>
/// <typeparam name="TSelf">The class itself.</typeparam>
public interface IArenaObject<TSelf>
    where TSelf : class, IArenaObject<TSelf>
{
    /// <summary>A blank object for the arena to hold. Its fields are set each time the arena hands it out.</summary>
    static abstract TSelf CreateForArena();
}

/// <summary>
/// An allocator that hands out objects of classes (<see cref="IArenaObject{TSelf}"/>), as KeenSharp.Core's managed
/// <see cref="Arena"/> does. A Keen# method marked <c>uses allocator</c> takes its caller's allocator as a hidden
/// <c>ref</c> parameter of a type constrained to this interface, so each backing gets its own specialized code.
/// </summary>
public interface IObjectAllocator
{
    /// <summary>
    /// Hands out an object of <typeparamref name="T"/> that the allocator holds: reused (as its last user left it) or
    /// newly created. The caller sets every field before using it. It is released with everything else the allocator
    /// holds, never on its own: it lives in the allocator's region (Patina's <c>[return: RegionOf]</c>, PAT032).
    /// </summary>
    [return: Patina.RegionOf]
    T NewObject<T>()
        where T : class, IArenaObject<T>;

    /// <summary>
    /// The allocator's current generation, which moves on whenever it releases what it handed out: the debug-build check
    /// on arena objects (<see cref="ArenaGeneration"/>) records it in each object.
    /// </summary>
    ArenaGeneration Generation { get; }
}

/// <summary>
/// The parameter of the constructor the Keen# compiler writes for <see cref="IArenaObject{TSelf}.CreateForArena"/>: it
/// creates a blank object without running any constructor of the source.
/// </summary>
public readonly struct ArenaObjectTag
{
}

/// <summary>The slot each class gets in an arena's table of object lists: one number per class, process-wide.</summary>
internal static class ArenaObjectSlot
{
    private static int s_next = -1;

    public static int Next() => Interlocked.Increment(ref s_next);
}

/// <summary>The slot of <typeparamref name="T"/>'s object list in every arena.</summary>
internal static class ArenaObjectSlot<T>
{
    public static readonly int Index = ArenaObjectSlot.Next();
}

/// <summary>The objects of one class an arena holds, without the element type, so a reset can walk every list.</summary>
internal abstract class ArenaObjectList
{
    /// <summary>The objects handed out since creation or the last reset: [0, <see cref="Used"/>) of the list.</summary>
    public int Used;

    /// <summary>The objects that exist: [0, <see cref="Created"/>) of the list.</summary>
    public int Created;
}

/// <summary>
/// An arena's objects of class <typeparamref name="T"/>: <see cref="Items"/>[0, <see cref="ArenaObjectList.Created"/>)
/// exist, and [0, <see cref="ArenaObjectList.Used"/>) are handed out. A reset sets <c>Used</c> back to 0.
/// </summary>
internal sealed class ArenaObjectList<T> : ArenaObjectList
    where T : class, IArenaObject<T>
{
    public const int InitialCapacity = 64;

    public T[] Items = new T[InitialCapacity];

    /// <summary>Every held object is in use: create one more (doubling the list when it is full) and hand it out.</summary>
    [MethodImpl(MethodImplOptions.NoInlining)]
    public T Grow()
    {
        if (Created == Items.Length)
        {
            var larger = new T[checked(Items.Length * 2)];
            Items.AsSpan().CopyTo(larger);
            Items = larger;
        }

        var item = T.CreateForArena();
        Items[Created++] = item;
        Used = Created;
        return item;
    }
}
