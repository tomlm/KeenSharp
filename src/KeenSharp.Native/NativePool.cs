using System;
using System.Runtime.CompilerServices;
using System.Runtime.InteropServices;
using Patina;

namespace KeenSharp.Native;

/// <summary>
/// A fixed number of fixed-length slots of <typeparamref name="T"/> in native memory. <see cref="New"/> hands out
/// a slot as a <see cref="NativeLease{T}"/>, and disposing the lease returns the slot. Nothing it does touches the GC heap.
/// </summary>
/// <remarks>
/// <para>
/// The pool is an owned value: <see cref="Dispose"/> frees its memory, so every lease must be returned first. Copying
/// the struct would alias that memory; pass it by <c>ref</c> (Patina reports copies, PAT010).
/// </para>
/// <para>
/// Not thread-safe: create and dispose leases on one thread, or synchronize around the pool.
/// </para>
/// <para>
/// As an <see cref="IAllocator"/> it hands out whole slots as raw blocks: a request must fit in a slot
/// (<see cref="SlotBytes"/> bytes, 16-byte aligned), and <see cref="Free"/> finds the slot from the block's address.
/// Raw blocks and leases share the same slots, so <see cref="InUse"/> counts both.
/// </para>
/// </remarks>
/// <typeparam name="T">The element type of a slot.</typeparam>
[Owned]
public unsafe struct NativePool<T> : IBufferPool<T>, IAllocator, IDisposable
    where T : unmanaged
{
    [Owns]
    private PoolState* _state;

    /// <summary>Creates a pool of <paramref name="capacity"/> slots, each <paramref name="slotLength"/> elements long.</summary>
    /// <param name="capacity">The number of slots; the most leases that can be out at once.</param>
    /// <param name="slotLength">The elements in each slot: 1 for one value, or a buffer size such as 4096.</param>
    public NativePool(int capacity, int slotLength = 1)
    {
        ArgumentOutOfRangeException.ThrowIfNegativeOrZero(capacity);
        ArgumentOutOfRangeException.ThrowIfNegativeOrZero(slotLength);
        _state = PoolState.Create(capacity, slotLength, sizeof(T));
    }

    /// <summary>Whether the pool holds memory (false for a default or disposed pool).</summary>
    public readonly bool IsAllocated => _state != null;

    /// <summary>The number of slots.</summary>
    public readonly int Capacity => _state == null ? 0 : _state->Capacity;

    /// <summary>The elements in each slot.</summary>
    public readonly int SlotLength => _state == null ? 0 : _state->SlotLength;

    /// <summary>The bytes in each slot: the slot length times the element size, rounded up to 16.</summary>
    public readonly int SlotBytes => _state == null ? 0 : _state->SlotBytes;

    /// <summary>The leases (and raw blocks) currently out.</summary>
    public readonly int InUse => _state == null ? 0 : _state->Capacity - _state->FreeCount;

    /// <summary>The slots still free.</summary>
    public readonly int Available => _state == null ? 0 : _state->FreeCount;

    /// <summary>Takes a free slot, zeroed, as a lease. Throws when every slot is in use; use <see cref="TryNew"/> to handle that.</summary>
    /// <exception cref="InvalidOperationException">Every slot is in use.</exception>
    // AllocatedFrom: the lease is owned, and Patina reports it outliving this pool (PAT025).
    [return: AllocatedFrom]
    public readonly NativeLease<T> New()
    {
        if (!TryNew(out var lease))
        {
            ThrowExhausted(Capacity);
        }

        return lease;
    }

    /// <summary>Takes a free slot, zeroed, as a lease, or returns false when every slot is in use.</summary>
    public readonly bool TryNew([OwnsWhen(true)] out NativeLease<T> lease)
    {
        ThrowIfDisposed();
        var slot = PoolState.Take(_state);
        if (slot < 0)
        {
            lease = default;
            return false;
        }

        var data = (T*)PoolState.SlotAddress(_state, slot);
        new Span<T>(data, _state->SlotLength).Clear();
        lease = new NativeLease<T>(_state, slot, data);
        return true;
    }

    /// <summary>
    /// Takes a free slot and hands back its first <paramref name="length"/> elements, zeroed, and a token: what Keen#'s
    /// <c>Span&lt;T&gt; buf = new(pool) T[n];</c> lowers to, with the compiler writing <see cref="Return"/> at the end of the
    /// block. From C#, prefer <see cref="New"/>, whose lease Patina tracks.
    /// </summary>
    /// <exception cref="ArgumentOutOfRangeException"><paramref name="length"/> is negative or longer than a slot.</exception>
    /// <exception cref="InvalidOperationException">Every slot is in use.</exception>
    public readonly Span<T> Rent(int length, out PoolToken token)
    {
        ThrowIfDisposed();
        var state = _state;
        if ((uint)length > (uint)state->SlotLength)
        {
            ThrowLengthOutOfRange(length, state->SlotLength);
        }

        var slot = PoolState.Take(state);
        if (slot < 0)
        {
            ThrowExhausted(state->Capacity);
        }

        var data = (T*)PoolState.SlotAddress(state, slot);
        var span = new Span<T>(data, length);
        span.Clear();
        token = new PoolToken(slot, generation: 0);
        return span;
    }

    /// <summary>Gives back a slot from <see cref="Rent"/>. The default token is ignored; returning a slot twice throws.</summary>
    /// <exception cref="InvalidOperationException">The slot was already returned.</exception>
    public readonly void Return(PoolToken token)
    {
        if (!token.IsAllocated)
        {
            return;
        }

        ThrowIfDisposed();
        var slot = token.Slot - 1;
        if ((uint)slot >= (uint)_state->Capacity)
        {
            ThrowNotFromThisPool();
        }

        PoolState.Return(_state, slot);
    }

    /// <summary>Always true: a block's slot goes back to the pool when it is freed.</summary>
    public readonly bool FreesIndividually => true;

    /// <summary>
    /// Takes a free slot, zeroed, as a raw block. The request must fit a slot: <paramref name="size"/> at most
    /// <see cref="SlotBytes"/> and <paramref name="alignment"/> at most 16. Give it back with <see cref="Free"/>.
    /// </summary>
    /// <exception cref="ArgumentException">The alignment is not a power of two, or the request doesn't fit a slot.</exception>
    /// <exception cref="InvalidOperationException">Every slot is in use.</exception>
    public readonly void* Allocate(nuint size, nuint alignment)
    {
        ThrowIfDisposed();
        Allocator.ThrowIfNotPowerOfTwo(alignment);
        var state = _state;
        if (size > (nuint)state->SlotBytes || alignment > PoolState.SlotAlignment)
        {
            ThrowDoesNotFit(size, alignment, state->SlotBytes);
        }

        var slot = PoolState.Take(state);
        if (slot < 0)
        {
            ThrowExhausted(state->Capacity);
        }

        var block = PoolState.SlotAddress(state, slot);
        NativeMemory.Clear(block, (nuint)state->SlotBytes);
        return block;
    }

    /// <summary>Returns a block from <see cref="Allocate"/> to its slot. Null is ignored.</summary>
    /// <exception cref="ArgumentException">The block is not the start of a slot of this pool.</exception>
    /// <exception cref="InvalidOperationException">The slot was already returned.</exception>
    public readonly void Free(void* block)
    {
        if (block == null)
        {
            return;
        }

        ThrowIfDisposed();
        PoolState.Return(_state, PoolState.SlotOf(_state, (byte*)block));
    }

    /// <summary>
    /// Frees the pool's memory. Every lease must already be returned: with debug guards on, disposing a pool with
    /// leases out throws, and without them those leases point at freed memory. Safe to call twice.
    /// </summary>
    /// <exception cref="InvalidOperationException">Debug guards are on and leases are still out.</exception>
    public void Dispose()
    {
        if (_state == null)
        {
            return;
        }

        var outstanding = _state->Capacity - _state->FreeCount;
        PoolState.Free(_state);
        _state = null;
        if (outstanding != 0 && DebugGuards.IsEnabled)
        {
            ThrowLeasesOutstanding(outstanding);
        }
    }

    private readonly void ThrowIfDisposed()
    {
        if (_state == null)
        {
            ThrowDisposed();
        }
    }

    private static void ThrowDisposed() => throw new ObjectDisposedException(nameof(NativePool<T>));

    // Panics: formatting the message allocates, which is fine on the way out.
    private static void ThrowExhausted(int capacity)
        => throw new InvalidOperationException($"All {capacity} slots of the NativePool<{typeof(T).Name}> are in use.");

    private static void ThrowNotFromThisPool()
        => throw new ArgumentException($"The token doesn't name a slot of this NativePool<{typeof(T).Name}>.", "token");

    private static void ThrowLengthOutOfRange(int length, int slotLength)
        => throw new ArgumentOutOfRangeException(
            nameof(length), length, $"A NativePool<{typeof(T).Name}> hands out buffers of up to {slotLength} elements.");

    private static void ThrowDoesNotFit(nuint size, nuint alignment, int slotBytes)
        => throw new ArgumentException(
            $"A block of {size} bytes aligned to {alignment} doesn't fit a {slotBytes}-byte, 16-aligned slot of the NativePool<{typeof(T).Name}>.",
            nameof(size));

    private static void ThrowLeasesOutstanding(int outstanding)
        => throw new InvalidOperationException(
            $"A NativePool<{typeof(T).Name}> was disposed with {outstanding} lease(s) still out. Return every lease before disposing its pool.");
}

/// <summary>
/// A slot taken from a <see cref="NativePool{T}"/> by <see cref="NativePool{T}.New"/>. It remembers its pool, so disposing it returns the slot wherever the
/// lease has been moved to. Returning a slot twice throws.
/// </summary>
/// <remarks>
/// An owned value: dispose it exactly once, and move it with <c>Own.Move</c> rather than copying it.
/// It must not outlive its pool.
/// </remarks>
/// <typeparam name="T">The element type of the slot.</typeparam>
[Owned]
public unsafe struct NativeLease<T> : IDisposable
    where T : unmanaged
{
    // Borrowed: the pool owns its state, a lease only points back at it to return its slot.
    private PoolState* _pool;
    private T* _data;
    private int _slot;

    internal NativeLease(PoolState* pool, int slot, T* data)
    {
        _pool = pool;
        _slot = slot;
        _data = data;
    }

    /// <summary>Whether the lease holds a slot (false for a default or returned lease).</summary>
    public readonly bool IsAllocated => _pool != null;

    /// <summary>The elements in the slot.</summary>
    public readonly int Length => _pool == null ? 0 : _pool->SlotLength;

    /// <summary>The slot's first element, or null for a default or returned lease.</summary>
    internal readonly T* Pointer => _pool == null ? null : _data;

    /// <summary>The slot's elements, borrowed for as long as the lease is held.</summary>
    public readonly Span<T> Span => _pool == null ? default : new Span<T>(_data, _pool->SlotLength);

    /// <summary>The slot's first element: the value, for a pool of single values.</summary>
    public readonly ref T Value
    {
        get
        {
            if (_pool == null)
            {
                ThrowNotAllocated();
            }

            return ref *_data;
        }
    }

    /// <summary>An element of the slot.</summary>
    public readonly ref T this[int index] => ref Span[index];

    /// <summary>Returns the slot to its pool. Safe to call twice on the same lease; a copy returning it again throws.</summary>
    /// <exception cref="InvalidOperationException">The slot was already returned through a copy of this lease.</exception>
    public void Dispose()
    {
        var pool = _pool;
        if (pool == null)
        {
            return;
        }

        _pool = null;
        _data = null;
        PoolState.Return(pool, _slot);
    }

    private static void ThrowNotAllocated() => throw new InvalidOperationException("The lease holds no slot.");
}

/// <summary>
/// A pool's bookkeeping, in the same native block as its slots: a stack of free slot numbers and a rented flag per
/// slot, so a double return is caught however it happens.
/// </summary>
internal unsafe struct PoolState
{
    public int Capacity;
    public int SlotLength;
    public int SlotBytes;
    public int FreeCount;
    public int* FreeStack;
    public byte* Rented;
    public byte* Slots;

    public const int SlotAlignment = 16;

    [return: Owned]
    public static PoolState* Create(int capacity, int slotLength, int elementSize)
    {
        var slotBytes = checked(AlignUp(checked(slotLength * elementSize), SlotAlignment));
        var headerBytes = AlignUp(sizeof(PoolState), SlotAlignment);
        var freeBytes = AlignUp(checked(capacity * sizeof(int)), SlotAlignment);
        var rentedBytes = AlignUp(capacity, SlotAlignment);
        var total = checked((nuint)headerBytes + (nuint)freeBytes + (nuint)rentedBytes + ((nuint)capacity * (nuint)slotBytes));

        // One block: the header, then the free stack, the rented flags and the slots.
        var state = (PoolState*)NativeMemory.AlignedAlloc(total, SlotAlignment);
        state->Capacity = capacity;
        state->SlotLength = slotLength;
        state->SlotBytes = slotBytes;
        state->FreeCount = capacity;
        state->FreeStack = (int*)((byte*)state + headerBytes);
        state->Rented = (byte*)state + headerBytes + freeBytes;
        state->Slots = (byte*)state + headerBytes + freeBytes + rentedBytes;
        new Span<byte>(state->Rented, capacity).Clear();

        // Lowest slot on top, so slots are handed out in address order.
        for (var i = 0; i < capacity; i++)
        {
            state->FreeStack[i] = capacity - 1 - i;
        }

        return state;
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public static byte* SlotAddress(PoolState* state, int slot) => state->Slots + ((nint)slot * state->SlotBytes);

    /// <summary>The slot that starts at <paramref name="block"/>; throws if no slot of this pool does.</summary>
    public static int SlotOf(PoolState* state, byte* block)
    {
        var offset = (nuint)block - (nuint)state->Slots;
        var slotBytes = (nuint)state->SlotBytes;
        if ((nuint)block < (nuint)state->Slots || offset >= (nuint)state->Capacity * slotBytes || offset % slotBytes != 0)
        {
            ThrowNotASlot();
        }

        return (int)(offset / slotBytes);
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public static int Take(PoolState* state)
    {
        if (state->FreeCount == 0)
        {
            return -1;
        }

        var slot = state->FreeStack[--state->FreeCount];
        state->Rented[slot] = 1;
        return slot;
    }

    public static void Return(PoolState* state, int slot)
    {
        if (state->Rented[slot] == 0)
        {
            ThrowDoubleReturn();
        }

        state->Rented[slot] = 0;
        if (DebugGuards.IsEnabled)
        {
            new Span<byte>(SlotAddress(state, slot), state->SlotBytes).Fill(DebugGuards.PoisonByte);
        }

        state->FreeStack[state->FreeCount++] = slot;
    }

    [Releases(nameof(state))]
    public static void Free(PoolState* state) => NativeMemory.AlignedFree(state);

    private static int AlignUp(int value, int alignment) => (value + alignment - 1) & ~(alignment - 1);

    private static void ThrowNotASlot()
        => throw new ArgumentException("The block is not the start of a slot of this pool.", "block");

    private static void ThrowDoubleReturn()
        => throw new InvalidOperationException(
            "A pool slot was returned twice. A copy of a lease was disposed after the original (see Patina rule PAT010).");
}
