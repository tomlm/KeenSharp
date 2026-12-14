using System;
using System.Diagnostics.CodeAnalysis;
using System.Runtime.CompilerServices;
using Patina;

namespace KeenSharp;

/// <summary>
/// An arena of reusable <typeparamref name="T"/> objects: values that die together (a tree, a request, a frame) are
/// handed out by <see cref="New"/> and all taken back at once by <see cref="Reset"/>, which makes every object the
/// arena holds available again. After warm-up, a build-and-reset cycle makes no GC allocations: the objects are
/// ordinary GC objects, but they are reused rather than churned.
/// </summary>
/// <remarks>
/// <para>
/// This is the managed lowering target for Keen#'s owned classes allocated from a block-scoped arena
/// (<c>using new Arena(); var node = new TreeNode(...);</c>): <c>new C(args)</c> becomes <see cref="New"/> followed
/// by the constructor body run on the object it returns. <see cref="Arena"/> serves <c>unmanaged</c> values from byte
/// chunks; this type serves classes, which hold references the GC must see.
/// </para>
/// <para>
/// <b>Reuse, not reconstruction.</b> <see cref="New"/> returns an object exactly as its last user left it (or freshly
/// constructed, while the arena grows). The caller must set every field, the way a constructor run on recycled
/// memory would. References a recycled object still holds keep their targets alive until they are overwritten or
/// the arena is disposed.
/// </para>
/// <para>
/// <b>Ownership.</b> An owned value: <see cref="Reset"/> and <see cref="Dispose"/> take back every object handed out,
/// so none may be used afterwards. The objects themselves are not owned by whoever called <see cref="New"/>: they are
/// released in bulk, never one by one, which is why <see cref="New"/> carries no <c>[return: AllocatedFrom]</c> (that
/// would make each object an owned value its caller must release). Copies share the arena (it holds a reference),
/// and the second dispose is a no-op. Not thread-safe: give each thread its own arena.
/// </para>
/// <para>
/// Growing the arena creates objects with <c>new T()</c> and doubles its list of them; both are GC allocations, made
/// only until the arena holds as many objects as the largest batch needs. The arena lives on the GC heap, so the
/// verifier rejects it in a <c>[assembly: NoGC]</c> assembly; use KeenSharp.Native's <c>NativeArena</c> with struct
/// nodes there.
/// </para>
/// </remarks>
/// <typeparam name="T">The object type: a class with a public parameterless constructor.</typeparam>
[Owned]
public struct ObjectArena<T> : IDisposable
    where T : class, new()
{
    /// <summary>The number of objects an arena has room for before its list first grows.</summary>
    public const int DefaultCapacity = 64;

    private ObjectArenaState<T>? _state;

    /// <summary>Creates an arena with room for <see cref="DefaultCapacity"/> objects before its list grows.</summary>
    /// <remarks>
    /// Declared explicitly: for a struct, <c>new ObjectArena&lt;T&gt;()</c> would otherwise skip a constructor whose
    /// parameters are all optional and produce an arena with no state.
    /// </remarks>
    public ObjectArena()
        : this(DefaultCapacity)
    {
    }

    /// <summary>
    /// Creates an arena with room for <paramref name="capacity"/> objects before its list grows. No objects are
    /// created up front.
    /// </summary>
    [AllowGC("arena setup: its state object and list, created once per arena")]
    public ObjectArena(int capacity)
    {
        ArgumentOutOfRangeException.ThrowIfNegativeOrZero(capacity);
        _state = new ObjectArenaState<T>(capacity);
    }

    /// <summary>Whether the arena can hand out objects (false for a default or disposed arena).</summary>
    public readonly bool IsAllocated => _state is { Disposed: false };

    /// <summary>The objects handed out since creation or the last <see cref="Reset"/>.</summary>
    public readonly int Count => IsAllocated ? _state!.Used : 0;

    /// <summary>The objects the arena holds for reuse, handed out or not.</summary>
    public readonly int Created => IsAllocated ? _state!.Created : 0;

    /// <summary>
    /// Hands out an object: the next one the arena holds, as its last user left it, or a new <typeparamref name="T"/>
    /// when every held object is in use. Set every field before using it.
    /// </summary>
    /// <exception cref="ObjectDisposedException">The arena is disposed.</exception>
    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public readonly T New()
    {
        var state = _state;
        if (state is null || state.Disposed)
        {
            ThrowDisposed();
        }

        var used = state.Used;
        var items = state.Items;
        if ((uint)used < (uint)state.Created)
        {
            state.Used = used + 1;
            return items[used];
        }

        return state.Grow();
    }

    /// <summary>
    /// Takes back every object handed out, keeping them all for reuse. Nothing handed out before may be used
    /// afterwards. Patina reports a borrow of the arena used after a reset (PAT002/PAT003).
    /// </summary>
    /// <exception cref="ObjectDisposedException">The arena is disposed.</exception>
    [InvalidatesBorrows]
    public readonly void Reset()
    {
        var state = _state;
        if (state is null || state.Disposed)
        {
            ThrowDisposed();
        }

        state.Used = 0;
    }

    /// <summary>
    /// Lets go of every object, for the GC to reclaim. Nothing from the arena may be used afterwards. Safe to call
    /// twice.
    /// </summary>
    public void Dispose()
    {
        var state = _state;
        _state = null;
        state?.Dispose();
    }

    [DoesNotReturn]
    private static void ThrowDisposed() => throw new ObjectDisposedException(nameof(ObjectArena<T>));
}

/// <summary>The arena's objects: <see cref="Items"/>[0, <see cref="Created"/>) exist, and [0, <see cref="Used"/>) are handed out.</summary>
internal sealed class ObjectArenaState<T>
    where T : class, new()
{
    [AllowGC("arena setup: the object list, created once per arena")]
    public ObjectArenaState(int capacity)
    {
        Items = new T[capacity];
    }

    public T[] Items { get; private set; }

    public int Created { get; private set; }

    public int Used { get; set; }

    public bool Disposed { get; private set; }

    /// <summary>Every held object is in use: create one more (doubling the list when it is full) and hand it out.</summary>
    [AllowGC("arena growth: objects and list space created until the arena holds the largest batch, then reused")]
    [MethodImpl(MethodImplOptions.NoInlining)]
    public T Grow()
    {
        if (Created == Items.Length)
        {
            var larger = new T[checked(Items.Length * 2)];
            Items.AsSpan().CopyTo(larger);
            Items = larger;
        }

        var item = new T();
        Items[Created++] = item;
        Used = Created;
        return item;
    }

    public void Dispose()
    {
        Items = [];
        Created = 0;
        Used = 0;
        Disposed = true;
    }
}
