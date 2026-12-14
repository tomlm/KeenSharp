using System;
using Patina;

namespace KeenSharp;

/// <summary>
/// An arena: memory for values and objects that die together, freed all at once by <see cref="Reset"/> or when the
/// arena drops. Objects from it are shared freely inside it and can't leave it (Patina's region rules, PAT032 and PAT035).
/// KeenSharp.Core's <see cref="Arena"/> (managed) and KeenSharp.Native's <c>NativeArena</c> implement it.
/// </summary>
/// <remarks>
/// <para>
/// Keen# code takes an arena as a generic struct parameter, <c>M&lt;TArena&gt;(ref TArena arena) where TArena : struct,
/// IArena</c>, and allocates from it with <c>new(arena) C(...)</c>. CoreCLR and NativeAOT specialize the method for each
/// arena type, so the same <c>.ks</c> code runs on either backing with no interface dispatch and no boxing.
/// </para>
/// <para>
/// A <c>.ks</c> class allocated from a managed arena is an object the arena recycles (<see cref="NewObject{T}"/>); one
/// allocated from a native arena is an unmanaged struct in native memory (<see cref="New{T}"/>). A class has one
/// representation per compilation, so each backing implements the member it serves: <c>NativeArena</c> doesn't hand
/// out managed objects, and <see cref="Arena"/>'s values are <c>ref</c>s into chunks the GC may move.
/// </para>
/// </remarks>
public interface IArena
{
    /// <summary>Allocates one <typeparamref name="T"/>, zeroed, and returns a reference to it. Freed with the arena.</summary>
    ref T New<T>()
        where T : unmanaged;

    /// <summary>Allocates <paramref name="count"/> zeroed elements of <typeparamref name="T"/>. Freed with the arena.</summary>
    Span<T> NewArray<T>(int count)
        where T : unmanaged;

    /// <summary>
    /// Hands out an object of the class <typeparamref name="T"/> that the arena holds: reused (as its last user left it)
    /// or newly created. The caller sets every field before using it. It is released with everything else the arena
    /// holds, never on its own: it lives in the arena's region (Patina's <c>[return: RegionOf]</c>, PAT032).
    /// </summary>
    [return: RegionOf]
    T NewObject<T>()
        where T : class, IArenaObject<T>;

    /// <summary>
    /// Frees everything the arena handed out, keeping its memory for reuse. Nothing allocated before may be used
    /// afterwards: Patina reports a span (PAT002/PAT003) or an arena object (PAT035) used after it.
    /// </summary>
    [InvalidatesBorrows]
    void Reset();

    /// <summary>
    /// The arena's current generation, which moves on at every <see cref="Reset"/> and at disposal: the debug-build
    /// check on arena objects (<see cref="ArenaGeneration"/>) records it in each object.
    /// </summary>
    ArenaGeneration Generation { get; }
}

/// <summary>
/// A pool of buffers, each returned on its own: KeenSharp.Core's <see cref="Pool{T}"/> (managed) and KeenSharp.Native's
/// <c>NativePool&lt;T&gt;</c>. Keen#'s <c>Span&lt;T&gt; buf = new(pool) T[n];</c> lowers to <see cref="Rent"/>, and the
/// compiler writes the <see cref="Return"/> at the end of the block, on every path out of it.
/// </summary>
/// <remarks>
/// From C#, prefer the pools' own leases (<c>pool.New(n)</c>), which Patina tracks as owned values. The token form is
/// what lets generic Keen# code (<c>M&lt;TPool&gt;(ref TPool pool) where TPool : struct, IBufferPool&lt;byte&gt;</c>)
/// take either backing.
/// </remarks>
/// <typeparam name="T">The element type of a buffer.</typeparam>
public interface IBufferPool<T>
{
    /// <summary>The most elements a buffer from this pool can have.</summary>
    int SlotLength { get; }

    /// <summary>The buffers currently out.</summary>
    int InUse { get; }

    /// <summary>
    /// Takes a buffer of <paramref name="length"/> zeroed elements (at most <see cref="SlotLength"/>). Give it back
    /// with <see cref="Return"/> and <paramref name="token"/>, exactly once; the span must not be used afterwards.
    /// </summary>
    /// <exception cref="ArgumentOutOfRangeException"><paramref name="length"/> is negative or longer than a slot.</exception>
    /// <exception cref="InvalidOperationException">Every buffer is in use.</exception>
    /// <exception cref="ObjectDisposedException">The pool is disposed.</exception>
    Span<T> Rent(int length, out PoolToken token);

    /// <summary>Gives back a buffer from <see cref="Rent"/>. The default token is ignored.</summary>
    /// <exception cref="InvalidOperationException">The buffer was already returned.</exception>
    void Return(PoolToken token);
}

/// <summary>
/// What <see cref="IBufferPool{T}.Rent"/> hands out beside the span: which buffer to return. A copy returning the same
/// buffer again throws, as a lease's does.
/// </summary>
public readonly struct PoolToken
{
    internal PoolToken(int slot, int generation)
    {
        Slot = slot + 1;
        Generation = generation;
    }

    /// <summary>The buffer's slot, plus one: 0 for the default token, which returns nothing.</summary>
    internal int Slot { get; }

    /// <summary>The slot's return count when the buffer was taken (managed pools), for the double-return check.</summary>
    internal int Generation { get; }

    /// <summary>Whether the token names a buffer (false for the default token).</summary>
    public bool IsAllocated => Slot != 0;
}

/// <summary>
/// A pool of objects of one class, each individually owned and returned when its owner drops it:
/// <see cref="InstancePool{T}"/>. Keen#'s <c>new(pool) C(args)</c> takes an object from it and runs the constructor on it.
/// </summary>
/// <typeparam name="T">The class: a <c>.ks</c> class the compiler made poolable (<see cref="IPoolObject{TSelf}"/>).</typeparam>
public interface IInstancePool<T>
    where T : class, IPoolObject<T>
{
    /// <summary>
    /// Hands out an object: a returned one, as its last user left it, or a new one. The caller owns it and sets every
    /// field before using it; dropping it returns it here (<see cref="InstancePool{T}.ReturnToPool"/>).
    /// </summary>
    T NewObject();
}

/// <summary>
/// A class whose objects an <see cref="InstancePool{T}"/> can hand out again: the Keen# compiler implements it on an owned
/// <c>.ks</c> class allocated with <c>new(pool) C(...)</c>, and ends the class's drop with
/// <see cref="InstancePool{T}.ReturnToPool"/>.
/// </summary>
/// <typeparam name="TSelf">The class itself.</typeparam>
public interface IPoolObject<TSelf>
    where TSelf : class, IPoolObject<TSelf>
{
    /// <summary>A blank object for the pool to hand out. Its fields are set each time the pool hands it out.</summary>
    static abstract TSelf CreateForPool();

    /// <summary>
    /// The pool the object goes back to when it drops: set by the pool when it hands the object out, cleared when the
    /// object is returned. Null for an object that didn't come from a pool. Only the pool reads it.
    /// </summary>
    object? PoolHome { get; set; }
}
