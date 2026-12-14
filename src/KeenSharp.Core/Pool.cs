using System;
using System.Buffers;
using System.Diagnostics.CodeAnalysis;
using System.Runtime.CompilerServices;
using System.Runtime.InteropServices;
using Patina;

namespace KeenSharp;

/// <summary>
/// A bounded pool of fixed-length <typeparamref name="T"/> buffers, backed by .NET's <see cref="ArrayPool{T}"/>.
/// <see cref="New()"/> hands out a buffer as a <see cref="Lease{T}"/>, and disposing the lease returns it. This is Keen#'s
/// default backing: after warm-up, taking and returning leases makes no GC allocations.
/// </summary>
/// <remarks>
/// <para>
/// <b>Backing.</b> Each pool rents from a private <see cref="ArrayPool{T}.Create(int, int)"/> instance sized to it
/// (arrays up to <see cref="SlotLength"/> elements, <see cref="Capacity"/> arrays per size), not from
/// <see cref="ArrayPool{T}.Shared"/>. The private pool keeps every array returned to it, so a steady state with up to
/// <see cref="Capacity"/> leases out never allocates, however large the capacity; the shared pool keeps only a few
/// arrays per size and core, and would drop the rest. A private pool also keeps a bug elsewhere in the process (a
/// double return to the shared pool) from handing one of these arrays to a stranger. The price is the private pool's
/// bookkeeping, created once with the pool: one array of <see cref="Capacity"/> references per power-of-two size from
/// 16 up to <see cref="SlotLength"/>.
/// </para>
/// <para>
/// <b>Ownership.</b> The pool is an owned value. Disposing it releases its arrays to the GC, so every lease should be
/// returned first; with debug guards on, disposing a pool with leases out throws. A lease returned after its pool is
/// disposed is dropped rather than pooled. Copying the struct shares the pool (it holds a reference), but pass it by
/// <c>ref</c> or move it anyway: Patina reports copies (PAT010).
/// </para>
/// <para>
/// Not thread-safe: create and dispose leases on one thread, or synchronize around the pool.
/// </para>
/// <para>
/// Unlike KeenSharp.Native's <c>NativePool&lt;T&gt;</c>, <typeparamref name="T"/> may be any type, and a lease's
/// <see cref="Lease{T}.Memory"/> works with <see cref="Memory{T}"/>-based APIs directly. The arrays live on the GC heap.
/// </para>
/// </remarks>
/// <typeparam name="T">The element type of a buffer.</typeparam>
[Owned]
public struct Pool<T> : IBufferPool<T>, IDisposable
{
    private PoolState<T>? _state;

    /// <summary>Creates a pool of up to <paramref name="capacity"/> buffers, each <paramref name="slotLength"/> elements long.</summary>
    /// <param name="capacity">The most leases that can be out at once.</param>
    /// <param name="slotLength">The elements in each buffer: 1 for one value, or a buffer size such as 4096.</param>
    public Pool(int capacity, int slotLength = 1)
    {
        ArgumentOutOfRangeException.ThrowIfNegativeOrZero(capacity);
        ArgumentOutOfRangeException.ThrowIfNegativeOrZero(slotLength);
        _state = new PoolState<T>(capacity, slotLength);
    }

    /// <summary>Whether the pool can hand out leases (false for a default or disposed pool).</summary>
    public readonly bool IsAllocated => _state is { Disposed: false };

    /// <summary>The most leases that can be out at once.</summary>
    public readonly int Capacity => IsAllocated ? _state!.Capacity : 0;

    /// <summary>The elements in each buffer.</summary>
    public readonly int SlotLength => IsAllocated ? _state!.SlotLength : 0;

    /// <summary>The leases currently out.</summary>
    public readonly int InUse => IsAllocated ? _state!.Capacity - _state.FreeCount : 0;

    /// <summary>The leases that can still be taken.</summary>
    public readonly int Available => IsAllocated ? _state!.FreeCount : 0;

    /// <summary>Takes a buffer, zeroed, as a lease. Throws when <see cref="Capacity"/> leases are out; use <see cref="TryNew(out Lease{T})"/> to handle that.</summary>
    /// <exception cref="InvalidOperationException">Every lease is in use.</exception>
    /// <exception cref="ObjectDisposedException">The pool is disposed.</exception>
    // AllocatedFrom: the lease is owned, and Patina reports it outliving this pool (PAT025).
    [return: AllocatedFrom]
    public readonly Lease<T> New()
    {
        if (!TryNew(out var lease))
        {
            ThrowExhausted(Capacity);
        }

        return lease;
    }

    /// <summary>
    /// Takes a buffer of <paramref name="length"/> elements, zeroed, as a lease: what a Keen# <c>new T[n]</c> lowers to
    /// when this pool serves <c>T[]</c>. The buffer is a slot, so <paramref name="length"/> may not exceed
    /// <see cref="SlotLength"/>. Throws when <see cref="Capacity"/> leases are out.
    /// </summary>
    /// <param name="length">The elements the lease exposes, from 0 to <see cref="SlotLength"/>.</param>
    /// <exception cref="ArgumentOutOfRangeException"><paramref name="length"/> is negative or longer than a slot.</exception>
    /// <exception cref="InvalidOperationException">Every lease is in use.</exception>
    /// <exception cref="ObjectDisposedException">The pool is disposed.</exception>
    [return: AllocatedFrom]
    public readonly Lease<T> New(int length)
    {
        if (!TryNew(length, out var lease))
        {
            ThrowExhausted(Capacity);
        }

        return lease;
    }

    /// <summary>Takes a buffer, zeroed, as a lease, or returns false when <see cref="Capacity"/> leases are out.</summary>
    /// <exception cref="ObjectDisposedException">The pool is disposed.</exception>
    public readonly bool TryNew([OwnsWhen(true)] out Lease<T> lease)
    {
        var state = _state;
        if (state is null || state.Disposed)
        {
            ThrowDisposed();
        }

        return state.TryTake(state.SlotLength, out lease);
    }

    /// <summary>
    /// Takes a buffer of <paramref name="length"/> elements (at most <see cref="SlotLength"/>), zeroed, as a lease, or
    /// returns false when <see cref="Capacity"/> leases are out.
    /// </summary>
    /// <exception cref="ArgumentOutOfRangeException"><paramref name="length"/> is negative or longer than a slot.</exception>
    /// <exception cref="ObjectDisposedException">The pool is disposed.</exception>
    public readonly bool TryNew(int length, [OwnsWhen(true)] out Lease<T> lease)
    {
        var state = _state;
        if (state is null || state.Disposed)
        {
            ThrowDisposed();
        }

        if ((uint)length > (uint)state.SlotLength)
        {
            ThrowLengthOutOfRange(length, state.SlotLength);
        }

        return state.TryTake(length, out lease);
    }

    /// <summary>
    /// Takes a buffer of <paramref name="length"/> elements (at most <see cref="SlotLength"/>), zeroed, and hands back its
    /// span and a token: what Keen#'s <c>Span&lt;T&gt; buf = new(pool) T[n];</c> lowers to, with the compiler writing
    /// <see cref="Return"/> at the end of the block. From C#, prefer <see cref="New(int)"/>, whose lease Patina tracks.
    /// </summary>
    /// <exception cref="ArgumentOutOfRangeException"><paramref name="length"/> is negative or longer than a slot.</exception>
    /// <exception cref="InvalidOperationException">Every buffer is in use.</exception>
    /// <exception cref="ObjectDisposedException">The pool is disposed.</exception>
    public readonly Span<T> Rent(int length, out PoolToken token)
    {
        var state = _state;
        if (state is null || state.Disposed)
        {
            ThrowDisposed();
        }

        if ((uint)length > (uint)state.SlotLength)
        {
            ThrowLengthOutOfRange(length, state.SlotLength);
        }

        if (!state.TryRent(length, out var span, out token))
        {
            ThrowExhausted(state.Capacity);
        }

        return span;
    }

    /// <summary>
    /// Gives back a buffer from <see cref="Rent"/>. The default token is ignored; returning a buffer twice (through a copy
    /// of the token) throws. A buffer returned after the pool is disposed is dropped rather than pooled.
    /// </summary>
    /// <exception cref="InvalidOperationException">The buffer was already returned.</exception>
    public readonly void Return(PoolToken token)
    {
        if (token.IsAllocated && _state is { } state)
        {
            state.Return(token);
        }
    }

    /// <summary>
    /// Releases the pool's arrays to the GC. Every lease should already be returned: with debug guards on, disposing a
    /// pool with leases out throws. Safe to call twice, and through a copy.
    /// </summary>
    /// <exception cref="InvalidOperationException">Debug guards are on and leases are still out.</exception>
    public void Dispose()
    {
        var state = _state;
        _state = null;
        if (state is null || state.Disposed)
        {
            return;
        }

        var outstanding = state.Capacity - state.FreeCount;
        state.Disposed = true;
        if (outstanding != 0 && DebugGuards.IsEnabled)
        {
            ThrowLeasesOutstanding(outstanding);
        }
    }

    [DoesNotReturn]
    private static void ThrowDisposed() => throw new ObjectDisposedException(nameof(Pool<T>));

    // Panics: formatting the message allocates, which is fine on the way out.
    [DoesNotReturn]
    private static void ThrowExhausted(int capacity)
        => throw new InvalidOperationException($"All {capacity} leases of the Pool<{typeof(T).Name}> are in use.");

    [DoesNotReturn]
    private static void ThrowLengthOutOfRange(int length, int slotLength)
        => throw new ArgumentOutOfRangeException(
            nameof(length), length, $"A Pool<{typeof(T).Name}> hands out buffers of up to {slotLength} elements.");

    private static void ThrowLeasesOutstanding(int outstanding)
        => throw new InvalidOperationException(
            $"A Pool<{typeof(T).Name}> was disposed with {outstanding} lease(s) still out. Return every lease before disposing its pool.");
}

/// <summary>
/// A buffer taken from a <see cref="Pool{T}"/> by <see cref="Pool{T}.New()"/>, or rented from
/// <see cref="ArrayPool{T}.Shared"/> by <see cref="Rent"/>. It remembers where it came from, so disposing it returns
/// the buffer wherever the lease has been moved to. Returning a pool's buffer twice, through a copy of the lease,
/// throws.
/// </summary>
/// <remarks>
/// <para>
/// An owned value: dispose it exactly once, and move it with <c>Own.Move</c> rather than copying it. It must not
/// outlive its pool.
/// </para>
/// <para>
/// <b>Double returns.</b> Every buffer the pool hands out takes a numbered slot, and each slot counts how many times it
/// has been returned. A lease carries the slot and the count it was taken at; returning it checks the count and bumps
/// it. A copy of a lease that was already returned holds a stale count, so its return throws instead of giving the
/// array back to <see cref="ArrayPool{T}"/> a second time (which would later hand one array to two renters). The check
/// is two integer reads and a write, always on, and allocates nothing.
/// </para>
/// </remarks>
/// <typeparam name="T">The element type of the buffer.</typeparam>
[Owned]
public struct Lease<T> : IDisposable
{
    // Borrowed: the pool owns its state; a lease points back at it to return its buffer.
    private PoolState<T>? _pool;

    [Owns]
    private T[]? _array;

    private int _length;
    private int _slot;
    private int _generation;

    // pool is null for a buffer rented from ArrayPool<T>.Shared (Rent).
    internal Lease(PoolState<T>? pool, [Owns] T[] array, int length, int slot, int generation)
    {
        _pool = pool;
        _array = array;
        _length = length;
        _slot = slot;
        _generation = generation;
    }

    /// <summary>
    /// Rents <paramref name="length"/> zeroed elements from <see cref="ArrayPool{T}.Shared"/>, for a buffer whose size
    /// varies (a request body, a line of text) where a <see cref="Pool{T}"/>'s fixed slot length doesn't fit.
    /// <see cref="Length"/> is exactly <paramref name="length"/>, though the rented array may be longer; disposing the
    /// lease returns the array to the shared pool.
    /// </summary>
    /// <remarks>
    /// Unlike a <see cref="Pool{T}"/>'s lease, a double return through a copy is not detected at run time: the shared
    /// pool keeps no per-array bookkeeping. Patina's ownership rules (no copies, PAT010) are what prevent it.
    /// </remarks>
    /// <exception cref="ArgumentOutOfRangeException"><paramref name="length"/> is negative.</exception>
    public static Lease<T> Rent(int length)
    {
        ArgumentOutOfRangeException.ThrowIfNegative(length);
        var array = ArrayPool<T>.Shared.Rent(length);
        array.AsSpan(0, length).Clear();
        return new Lease<T>(null, array, length, 0, 0);
    }

    /// <summary>Whether the lease holds a buffer (false for a default or returned lease).</summary>
    public readonly bool IsAllocated => _array is not null;

    /// <summary>The elements in the buffer: the pool's slot length, or the length passed to <see cref="Pool{T}.New(int)"/> (the rented array may be longer).</summary>
    public readonly int Length => _length;

    /// <summary>The buffer's elements, borrowed for as long as the lease is held.</summary>
    public readonly Span<T> Span => new(_array, 0, _length);

    /// <summary>
    /// The buffer as <see cref="Memory{T}"/>, for <see cref="Memory{T}"/>-based APIs (<c>Stream.ReadAsync</c>, sockets,
    /// pipelines) with no wrapper. Borrowed like <see cref="Span"/>: await the operation, then return the lease.
    /// </summary>
    public readonly Memory<T> Memory => new(_array, 0, _length);

    /// <summary>The buffer's first element: the value, for a pool of single values.</summary>
    /// <exception cref="InvalidOperationException">The lease holds no buffer.</exception>
    public readonly ref T Value
    {
        get
        {
            if (_array is null)
            {
                ThrowNotAllocated();
            }

            return ref MemoryMarshal.GetArrayDataReference(_array);
        }
    }

    /// <summary>An element of the buffer.</summary>
    public readonly ref T this[int index] => ref Span[index];

    /// <summary>
    /// Returns the buffer to its pool, or to <see cref="ArrayPool{T}.Shared"/>. Safe to call twice on the same lease; a
    /// copy returning a pool's buffer again throws.
    /// </summary>
    /// <exception cref="InvalidOperationException">The buffer was already returned through a copy of this lease.</exception>
    public void Dispose()
    {
        var pool = _pool;
        var array = _array;
        if (array is null)
        {
            return;
        }

        _pool = null;
        _array = null;
        _length = 0;
        if (pool is null)
        {
            ArrayPool<T>.Shared.Return(array, clearArray: RuntimeHelpers.IsReferenceOrContainsReferences<T>());
            return;
        }

        pool.Return(_slot, _generation, array);
    }

    /// <summary>
    /// Empties the lease and hands its buffer and bookkeeping to the caller (an <see cref="OwnedArray{T}"/>), which then
    /// returns the buffer through <see cref="PoolState{T}.Return(int, int, T[])"/>. Returns null for an empty lease.
    /// </summary>
    internal T[]? Detach(out PoolState<T>? pool, out int length, out int slot, out int generation)
    {
        pool = _pool;
        length = _length;
        slot = _slot;
        generation = _generation;
        var array = _array;
        _pool = null;
        _array = null;
        _length = 0;
        return array;
    }

    [DoesNotReturn]
    private static void ThrowNotAllocated() => throw new InvalidOperationException("The lease holds no buffer.");
}

/// <summary>
/// A pool's bookkeeping: the private <see cref="ArrayPool{T}"/>, a stack of free slot numbers, and a return count per
/// slot that catches a double return however it happens.
/// </summary>
internal sealed class PoolState<T>
{
    private readonly ArrayPool<T> _arrays;
    private readonly int[] _freeStack;
    private readonly int[] _generations;

    // The array each slot rented through a token (Rent), so Return(token) can find it; null for a lease's slot.
    private readonly T[]?[] _rented;

    public PoolState(int capacity, int slotLength)
    {
        Capacity = capacity;
        SlotLength = slotLength;
        _arrays = ArrayPool<T>.Create(maxArrayLength: slotLength, maxArraysPerBucket: capacity);
        _freeStack = new int[capacity];
        _generations = new int[capacity];
        _rented = new T[]?[capacity];
        FreeCount = capacity;

        // Lowest slot on top, so slots are handed out in order.
        for (var i = 0; i < capacity; i++)
        {
            _freeStack[i] = capacity - 1 - i;
        }
    }

    public int Capacity { get; }

    public int SlotLength { get; }

    public int FreeCount { get; private set; }

    public bool Disposed { get; set; }

    public bool TryTake(int length, [OwnsWhen(true)] out Lease<T> lease)
    {
        if (FreeCount == 0)
        {
            lease = default;
            return false;
        }

        var slot = _freeStack[--FreeCount];
        var array = _arrays.Rent(SlotLength);
        Array.Clear(array, 0, length);
        lease = new Lease<T>(this, array, length, slot, _generations[slot]);
        return true;
    }

    /// <summary>Takes a slot and its array for <see cref="Pool{T}.Rent"/>: the array stays here until the token comes back.</summary>
    public bool TryRent(int length, out Span<T> span, out PoolToken token)
    {
        if (FreeCount == 0)
        {
            span = default;
            token = default;
            return false;
        }

        var slot = _freeStack[--FreeCount];
        var array = _arrays.Rent(SlotLength);
        Array.Clear(array, 0, length);
        span = new Span<T>(array, 0, length);
        _rented[slot] = Own.Escape(array);   // held until the token comes back; Return(token) gives it to the ArrayPool
        token = new PoolToken(slot, _generations[slot]);
        return true;
    }

    /// <summary>Returns the array a token's slot holds.</summary>
    public void Return(PoolToken token)
    {
        var slot = token.Slot - 1;
        if ((uint)slot >= (uint)_rented.Length || _rented[slot] is not { } array || _generations[slot] != token.Generation)
        {
            ThrowDoubleReturn();
            return;
        }

        _rented[slot] = null;
        Return(slot, token.Generation, array);
    }

    public void Return(int slot, int generation, [Owns] T[] array)
    {
        if (_generations[slot] != generation)
        {
            ThrowDoubleReturn();
        }

        _generations[slot] = generation + 1;
        _freeStack[FreeCount++] = slot;
        if (DebugGuards.IsEnabled)
        {
            Poison(array);
        }

        if (Disposed)
        {
            // The pool is gone: let the GC have the array rather than pooling it.
            Own.Forget(array);
            return;
        }

        _arrays.Return(array, clearArray: RuntimeHelpers.IsReferenceOrContainsReferences<T>());
    }

    /// <summary>Fills a returned buffer with <see cref="DebugGuards.PoisonByte"/>, so a stale read shows up as garbage.</summary>
    private static void Poison(T[] array)
    {
        if (RuntimeHelpers.IsReferenceOrContainsReferences<T>())
        {
            // Bytes can't be written over references; clearing drops them instead.
            Array.Clear(array);
            return;
        }

        MemoryMarshal.CreateSpan(
                ref Unsafe.As<T, byte>(ref MemoryMarshal.GetArrayDataReference(array)),
                checked(array.Length * Unsafe.SizeOf<T>()))
            .Fill(DebugGuards.PoisonByte);
    }

    [DoesNotReturn]
    private static void ThrowDoubleReturn()
        => throw new InvalidOperationException(
            "A pooled buffer was returned twice. A copy of a lease was disposed after the original (see Patina rule PAT010).");
}
