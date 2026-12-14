using System;
using System.Threading;

namespace KeenSharp;

/// <summary>
/// A class whose objects an arena can hold and hand out again: the Keen# compiler implements it on an owned <c>.ks</c>
/// class allocated from an arena (<c>var arena = new Arena(); var n = new(arena) TreeNode(...);</c>).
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
/// The parameter of the constructor the Keen# compiler writes for <see cref="IArenaObject{TSelf}.CreateForArena"/> and
/// <see cref="IPoolObject{TSelf}.CreateForPool"/>: it creates a blank object without running any constructor of the source.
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
