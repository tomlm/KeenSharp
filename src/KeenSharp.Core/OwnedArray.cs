using System;
using System.Buffers;
using System.Diagnostics.CodeAnalysis;
using System.Runtime.CompilerServices;
using System.Runtime.InteropServices;
using Patina;

namespace KeenSharp;

/// <summary>
/// An owned array: what a Keen# <c>T[]</c> lowers to when its elements are not owned (Keen# lowering rule 6). It holds
/// a buffer from a <see cref="Pool{T}"/> lease, and disposing it gives the buffer back; or, when no allocator was in
/// scope, an ordinary GC array (<see cref="New"/>), which disposing simply lets go of, as in C#.
/// </summary>
/// <remarks>
/// <para>
/// It reads like an array: <see cref="Length"/>, a <c>ref</c> indexer, <see cref="Span"/>, <see cref="AsSpan(int, int)"/>,
/// ranges (<c>a[1..3]</c>, through <see cref="Slice"/>) and <c>foreach</c> (by <c>ref</c> too). A pool's buffer may be
/// longer than <see cref="Length"/>; only the first <see cref="Length"/> elements are reachable, and they start zeroed,
/// like a new array.
/// </para>
/// <para>
/// An owned value: dispose it exactly once, and move it rather than copying it (Patina reports copies, PAT010). A
/// pool-backed array is guarded against a double return like any <see cref="Lease{T}"/>. It implements <see cref="IMemoryOwner{T}"/>,
/// so <see cref="Memory{T}"/>-based APIs can borrow it, and code that takes an <see cref="IMemoryOwner{T}"/> can own it.
/// </para>
/// </remarks>
/// <typeparam name="T">The element type.</typeparam>
[Owned]
public struct OwnedArray<T> : IMemoryOwner<T>
{
    [Owns]
    private T[]? _array;

    // The pool the array came from, with its lease bookkeeping; null for a GC array from New or a shared lease.
    private PoolState<T>? _pool;

    // Whether the array came from ArrayPool<T>.Shared (a lease from Lease<T>.Rent) and goes back there.
    private bool _shared;
    private int _length;
    private int _slot;
    private int _generation;

    /// <summary>Takes over a lease's buffer: what <c>new T[n]</c> lowers to with a <see cref="Pool{T}"/> serving <c>T[]</c>.</summary>
    /// <param name="lease">The lease, from <see cref="Pool{T}.New(int)"/>. It is empty afterwards.</param>
    public OwnedArray([Owns] Lease<T> lease)
    {
        _array = lease.Detach(out _pool, out _length, out _slot, out _generation);
        _shared = _array is not null && _pool is null;
        lease.Dispose(); // empty now: satisfies the analyzer, does nothing
    }

    private OwnedArray([Owns] T[] array, int length)
    {
        _array = array;
        _length = length;
    }

    /// <summary>
    /// A new GC array of <paramref name="length"/> zeroed elements: what <c>new T[n]</c> lowers to when no allocator in
    /// scope serves <c>T[]</c>. It allocates on the GC heap, exactly like the C# it replaces; disposing it lets go of
    /// the array and the GC reclaims it.
    /// </summary>
    /// <exception cref="ArgumentOutOfRangeException"><paramref name="length"/> is negative.</exception>
    public static OwnedArray<T> New(int length)
    {
        ArgumentOutOfRangeException.ThrowIfNegative(length);
        return new OwnedArray<T>(new T[length], length);
    }

    /// <summary>Whether the array holds memory (false for a default or disposed array).</summary>
    public readonly bool IsAllocated => _array is not null;

    /// <summary>The number of elements.</summary>
    public readonly int Length => _length;

    /// <summary>The elements, borrowed for as long as the array is held.</summary>
    public readonly Span<T> Span => new(_array, 0, _length);

    /// <summary>The elements as <see cref="Memory{T}"/>, borrowed like <see cref="Span"/>.</summary>
    public readonly Memory<T> Memory => new(_array, 0, _length);

    /// <summary>An element, by reference.</summary>
    /// <exception cref="IndexOutOfRangeException"><paramref name="index"/> is outside the array.</exception>
    public readonly ref T this[int index]
    {
        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        get
        {
            if ((uint)index >= (uint)_length)
            {
                ThrowIndexOutOfRange();
            }

            return ref Unsafe.Add(ref MemoryMarshal.GetArrayDataReference(_array!), index);
        }
    }

    /// <summary>The elements, as a span.</summary>
    public readonly Span<T> AsSpan() => Span;

    /// <summary>The elements from <paramref name="start"/> on.</summary>
    public readonly Span<T> AsSpan(int start) => Span[start..];

    /// <summary><paramref name="length"/> elements from <paramref name="start"/>.</summary>
    public readonly Span<T> AsSpan(int start, int length) => Span.Slice(start, length);

    /// <summary><paramref name="length"/> elements from <paramref name="start"/>; what a range (<c>a[1..3]</c>) calls.</summary>
    public readonly Span<T> Slice(int start, int length) => Span.Slice(start, length);

    /// <summary>Enumerates the elements, by reference, with no allocation.</summary>
    public readonly Span<T>.Enumerator GetEnumerator() => Span.GetEnumerator();

    /// <summary>
    /// Gives a pool's buffer back to its pool, or lets go of a GC array. Safe to call twice on the same value.
    /// </summary>
    /// <exception cref="InvalidOperationException">A pool-backed buffer was already returned through a copy.</exception>
    public void Dispose()
    {
        var array = _array;
        if (array is null)
        {
            return;
        }

        var pool = _pool;
        _array = null;
        _pool = null;
        _length = 0;
        if (pool is not null)
        {
            pool.Return(_slot, _generation, array);
        }
        else if (_shared)
        {
            _shared = false;
            ArrayPool<T>.Shared.Return(array, clearArray: RuntimeHelpers.IsReferenceOrContainsReferences<T>());
        }
    }

    [DoesNotReturn]
    private static void ThrowIndexOutOfRange() => throw new IndexOutOfRangeException();
}

/// <summary>
/// An owned array of owned values: what a Keen# <c>T[]</c> lowers to when <typeparamref name="T"/> is owned (Keen#
/// lowering rule 6). Like <see cref="OwnedArray{T}"/>, and disposing it drops every element first, in index order.
/// </summary>
/// <remarks>
/// <para>
/// Elements are dropped through a constrained <see cref="IDisposable.Dispose"/> call, so an owned struct element is not
/// boxed, and an empty element (<see langword="null"/>, or a <see langword="default"/> struct) drops nothing. Overwriting an
/// element should drop the old value: Keen# lowers <c>a[i] = value</c> to <see cref="Drop.Replace{T}"/>.
/// </para>
/// <para>
/// Unlike <see cref="OwnedArray{T}"/> it is not an <see cref="IMemoryOwner{T}"/>: a <see cref="Memory{T}"/> of owned
/// values would let them be copied. <typeparamref name="T"/> is <see cref="MoveSafeAttribute"/>: elements are only moved.
/// </para>
/// </remarks>
/// <typeparam name="T">The element type: owned, so disposable.</typeparam>
[Owned]
public struct OwnerArray<[MoveSafe] T> : IDisposable
    where T : IDisposable?
{
    // OwnedArray<T> and Lease<T> hold the array; they never copy an element, so they are safe for move-only T even
    // though their type parameters aren't marked [MoveSafe] (they expose Memory<T>, which is for copyable T).
#pragma warning disable PAT026
    [Owns]
    private OwnedArray<T> _items;

    /// <summary>Takes over a lease's buffer: what <c>new T[n]</c> lowers to with a <see cref="Pool{T}"/> serving <c>T[]</c>.</summary>
    /// <param name="lease">The lease, from <see cref="Pool{T}.New(int)"/>. It is empty afterwards.</param>
    public OwnerArray([Owns] Lease<T> lease)
    {
        _items = new OwnedArray<T>(Own.Move(lease));
    }

    private OwnerArray([Owns] OwnedArray<T> items)
    {
        _items = items;
    }
#pragma warning restore PAT026

    /// <summary>
    /// A new GC array of <paramref name="length"/> empty elements: what <c>new T[n]</c> lowers to when no allocator in
    /// scope serves <c>T[]</c>. Disposing it drops the elements and lets go of the array.
    /// </summary>
    /// <exception cref="ArgumentOutOfRangeException"><paramref name="length"/> is negative.</exception>
#pragma warning disable PAT026 // see _items
    public static OwnerArray<T> New(int length) => new(OwnedArray<T>.New(length));
#pragma warning restore PAT026

    /// <summary>Whether the array holds memory (false for a default or disposed array).</summary>
    public readonly bool IsAllocated => _items.IsAllocated;

    /// <summary>The number of elements.</summary>
    public readonly int Length => _items.Length;

    /// <summary>The elements, borrowed for as long as the array is held.</summary>
    public readonly Span<T> Span => _items.Span;

    /// <summary>An element, by reference.</summary>
    /// <exception cref="IndexOutOfRangeException"><paramref name="index"/> is outside the array.</exception>
    public readonly ref T this[int index]
    {
        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        get => ref _items[index];
    }

    /// <summary>The elements, as a span.</summary>
    public readonly Span<T> AsSpan() => _items.Span;

    /// <summary>The elements from <paramref name="start"/> on.</summary>
    public readonly Span<T> AsSpan(int start) => _items.AsSpan(start);

    /// <summary><paramref name="length"/> elements from <paramref name="start"/>.</summary>
    public readonly Span<T> AsSpan(int start, int length) => _items.AsSpan(start, length);

    /// <summary><paramref name="length"/> elements from <paramref name="start"/>; what a range (<c>a[1..3]</c>) calls.</summary>
    public readonly Span<T> Slice(int start, int length) => _items.AsSpan(start, length);

    /// <summary>Enumerates the elements, by reference, with no allocation.</summary>
    public readonly Span<T>.Enumerator GetEnumerator() => _items.Span.GetEnumerator();

    /// <summary>Drops every element, in index order, then gives the array back (or lets go of a GC array). Safe to call twice on the same value.</summary>
    public void Dispose()
    {
        var items = _items.Span;
        for (var i = 0; i < items.Length; i++)
        {
            Drop.Replace(ref items[i], default!);
        }

        _items.Dispose();
    }
}
