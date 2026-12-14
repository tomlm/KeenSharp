using System;
using System.Buffers;
using System.Diagnostics.CodeAnalysis;
using System.Runtime.CompilerServices;
using System.Runtime.InteropServices;
using Patina;

namespace KeenSharp;

/// <summary>
/// The managed arena: values and objects that die together (a request, a frame, a parse, a tree) come from one arena
/// and are released all at once by <see cref="Reset"/> or <see cref="Dispose"/>. Values are bump-allocated in byte chunks
/// rented from <see cref="ArrayPool{T}.Shared"/>, and objects of any number of classes are recycled instances, so after
/// warm-up an allocate-and-reset cycle makes no GC allocations.
/// </summary>
/// <remarks>
/// <para>
/// Allocations are handed out as <c>ref</c> and <see cref="Span{T}"/> borrows into a chunk, zeroed. They are not freed
/// one by one. Chunks hold at least <see cref="ChunkSize"/> bytes, and an allocation larger than that gets a chunk of its
/// own. <see cref="Reset"/> returns every chunk but the first to the pool and keeps the first for reuse.
/// </para>
/// <para>
/// <b>Alignment.</b> Allocations start at multiples of 8 bytes from the start of a chunk's data. A <c>byte[]</c>'s data
/// is 8-aligned on 64-bit runtimes and the GC keeps it so when it moves the array, so values up to 8-byte alignment are
/// naturally aligned. Stricter alignment (SIMD vectors, cache lines) can't be promised for memory the GC may move; use
/// KeenSharp.Native's <c>NativeArena</c> for that. For the same reason the arena hands out <c>ref</c>s and spans, which
/// the GC tracks and updates, and never raw pointers: a pointer into a chunk would go stale when the chunk moves.
/// </para>
/// <para>
/// <b>Ownership.</b> An owned value: disposing it returns every chunk, so nothing from the arena may be used afterwards,
/// or after <see cref="Reset"/> (Patina reports both: PAT021 for a borrow escaping the arena, PAT002 for one used
/// after <see cref="Reset"/>). Copies share the arena (it holds a reference), and the second dispose is a no-op. Not
/// thread-safe.
/// </para>
/// <para>
/// <b>Values and objects.</b> <see cref="New{T}"/> and <see cref="NewArray{T}"/> serve <c>unmanaged</c> values from
/// the chunks, which the GC does not scan for references. <see cref="NewObject{T}"/> serves classes: one list of reusable
/// objects per class beside the chunks, so a mixed object graph (a JSON tree with several node classes) lives in one
/// arena and goes with one <see cref="Reset"/>. The chunks and objects live on the GC heap; for memory outside it, use
/// KeenSharp.Native's <c>NativeArena</c>.
/// </para>
/// <para>
/// <b>No shared arena.</b> There is no <c>Arena.Shared</c>: an arena that never drops never frees anything, and the
/// escape check needs a region that ends. Create one where its objects' lifetime starts and let it drop where it ends.
/// </para>
/// </remarks>
[Owned]
public struct Arena : IArena, IDisposable
{
    /// <summary>The default chunk size: 64 KiB.</summary>
    public const int DefaultChunkSize = 64 * 1024;

    private const int Alignment = 8;

    private ArenaState? _state;

    /// <summary>Creates an arena that takes memory in chunks of <see cref="DefaultChunkSize"/> bytes.</summary>
    /// <remarks>
    /// Declared explicitly: for a struct, <c>new Arena()</c> would otherwise skip a constructor whose parameters are
    /// all optional and produce an arena with no memory.
    /// </remarks>
    public Arena()
        : this(DefaultChunkSize)
    {
    }

    /// <summary>Creates an arena that takes memory in chunks of at least <paramref name="chunkSize"/> bytes.</summary>
    public Arena(int chunkSize)
    {
        ArgumentOutOfRangeException.ThrowIfLessThan(chunkSize, Alignment);
        _state = new ArenaState(AlignUp(chunkSize));
    }

    /// <summary>Whether the arena can allocate (false for a default or disposed arena).</summary>
    public readonly bool IsAllocated => _state is { Disposed: false };

    /// <summary>The smallest size of a chunk, in bytes.</summary>
    public readonly int ChunkSize => IsAllocated ? _state!.ChunkSize : 0;

    /// <summary>Bytes handed out since creation or the last <see cref="Reset"/>, including alignment padding.</summary>
    public readonly long Allocated => IsAllocated ? _state!.Allocated : 0;

    /// <summary>Bytes of chunk memory the arena holds from the pool (rented arrays may be longer than asked for).</summary>
    public readonly long Reserved => IsAllocated ? _state!.Reserved : 0;

    /// <summary>Allocates one <typeparamref name="T"/>, zeroed, and returns a reference to it.</summary>
    /// <exception cref="ObjectDisposedException">The arena is disposed.</exception>
    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public readonly ref T New<T>()
        where T : unmanaged
        => ref MemoryMarshal.AsRef<T>(State.Bump(Unsafe.SizeOf<T>()));

    /// <summary>Allocates <paramref name="count"/> zeroed elements of <typeparamref name="T"/>.</summary>
    /// <exception cref="ArgumentOutOfRangeException"><paramref name="count"/> is negative.</exception>
    /// <exception cref="ObjectDisposedException">The arena is disposed.</exception>
    public readonly Span<T> NewArray<T>(int count)
        where T : unmanaged
    {
        ArgumentOutOfRangeException.ThrowIfNegative(count);
        var state = State;
        if (count == 0)
        {
            return default;
        }

        return MemoryMarshal.Cast<byte, T>(state.Bump(checked(count * Unsafe.SizeOf<T>())));
    }

    /// <summary>
    /// Hands out an object of the class <typeparamref name="T"/>: one the arena holds, as its last user left it, or a
    /// new one while the arena grows. The caller sets every field; the Keen# compiler's lowering of <c>new T(...)</c>
    /// from an arena runs the constructor body on it. The object is released with everything else at
    /// <see cref="Reset"/> or <see cref="Dispose"/>, and kept for reuse until <see cref="Dispose"/>.
    /// </summary>
    /// <remarks>
    /// <para>
    /// The chunks hold only <c>unmanaged</c> values, which the GC does not scan, so objects live beside them: one list
    /// of reusable <typeparamref name="T"/> objects per class (an internal object arena). After warm-up a
    /// build-and-reset cycle makes no GC allocations. A reset makes every object available again; references a reused
    /// object still holds keep their targets alive until they are overwritten or the arena is disposed.
    /// </para>
    /// <para>
    /// Any number of classes share one arena: each class gets a process-wide slot number, and the arena keeps a table of
    /// lists indexed by it, so <c>NewObject&lt;Element&gt;()</c>, <c>NewObject&lt;Text&gt;()</c> and <c>New&lt;int&gt;()</c>
    /// all come back at the same <see cref="Reset"/>.
    /// </para>
    /// <para>
    /// <c>[return: RegionOf]</c>, not <c>[return: AllocatedFrom]</c>: the object is not owned by the caller, and is never
    /// released on its own (the arena is). It lives in the arena's region, and Patina reports it leaving that region
    /// (PAT032) when its class is <c>[ArenaObject]</c>, as the Keen# compiler marks arena classes.
    /// </para>
    /// </remarks>
    /// <exception cref="ObjectDisposedException">The arena is disposed.</exception>
    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    [return: RegionOf]
    public readonly T NewObject<T>()
        where T : class, IArenaObject<T>
    {
        var state = State;
        var lists = state.Objects;
        var slot = ArenaObjectSlot<T>.Index;
        if ((uint)slot < (uint)lists.Length && lists[slot] is { } held)
        {
            var list = Unsafe.As<ObjectArena<T>>(held);
            var used = list.Used;
            var items = list.Items;
            if ((uint)used < (uint)list.Created && (uint)used < (uint)items.Length)
            {
                list.Used = used + 1;
                return items[used];
            }

            return list.Grow();
        }

        return state.AddObjectList<T>(slot).Grow();
    }

    /// <summary>
    /// Releases every allocation at once: returns every chunk but the first to the pool and keeps the first for reuse,
    /// and makes every object from <see cref="NewObject{T}"/> available again.
    /// Everything allocated before must no longer be in use. With debug guards on, the first chunk's used bytes are
    /// poisoned. Patina reports a span from the arena used after a reset (PAT002/PAT003), and an arena object (PAT035).
    /// </summary>
    /// <exception cref="ObjectDisposedException">The arena is disposed.</exception>
    [InvalidatesBorrows]
    public readonly void Reset() => State.Reset();

    /// <summary>
    /// The arena's current generation, which every <see cref="Reset"/> and <see cref="Dispose"/> moves on: what the
    /// debug-build check on arena objects compares against (<see cref="ArenaGeneration"/>).
    /// </summary>
    /// <exception cref="ObjectDisposedException">The arena is disposed.</exception>
    public readonly ArenaGeneration Generation => State.Generation;

    /// <summary>Returns every chunk to the pool. Nothing from the arena may be used afterwards. Safe to call twice.</summary>
    public void Dispose()
    {
        var state = _state;
        _state = null;
        if (state is { Disposed: false })
        {
            state.Dispose();
        }
    }

    private readonly ArenaState State
    {
        get
        {
            var state = _state;
            if (state is null || state.Disposed)
            {
                ThrowDisposed();
            }

            return state;
        }
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static int AlignUp(int value) => (value + Alignment - 1) & ~(Alignment - 1);

    [DoesNotReturn]
    private static void ThrowDisposed() => throw new ObjectDisposedException(nameof(Arena));

    /// <summary>The arena's chunks: a list rented from the pool, the current chunk and how much of it is used.</summary>
    private sealed class ArenaState(int chunkSize)
    {
        private static readonly ArrayPool<byte> Chunks = ArrayPool<byte>.Shared;
        private static readonly ArrayPool<byte[]> Lists = ArrayPool<byte[]>.Shared;

        // The chunks held, in order; [0, _count) are rented. The list itself is rented too, and grows by renting.
        private byte[][] _chunks = Lists.Rent(4);

        // The object lists for NewObject<T>, indexed by each class's ArenaObjectSlot<T>.Index; null where a class has none.
        private ObjectArena?[] _objects = [];
        private int _count;
        private int _current;
        private int _used;

        // The arena's slot in the generation table, taken the first time a debug check asks (0 until then).
        private int _generationSlot;

        public int ChunkSize { get; } = chunkSize;

        public long Allocated { get; private set; }

        public long Reserved { get; private set; }

        public bool Disposed { get; private set; }

        public ObjectArena?[] Objects => _objects;

        public ArenaGeneration Generation => ArenaGenerations.Of(ref _generationSlot);

        /// <summary>The first object of class <typeparamref name="T"/> from this arena: a list for its slot.</summary>
        [MethodImpl(MethodImplOptions.NoInlining)]
        public ObjectArena<T> AddObjectList<T>(int slot)
            where T : class, IArenaObject<T>
        {
            if (slot >= _objects.Length)
            {
                var larger = new ObjectArena?[Math.Max(slot + 1, _objects.Length * 2)];
                _objects.AsSpan().CopyTo(larger);
                _objects = larger;
            }

            var list = new ObjectArena<T>();
            _objects[slot] = list;
            return list;
        }

        /// <summary>Hands out <paramref name="bytes"/> zeroed bytes at an 8-byte-aligned offset.</summary>
        public Span<byte> Bump(int bytes)
        {
            var size = AlignUp(bytes == 0 ? 1 : bytes);
            if (_count == 0 || _chunks[_current].Length - _used < size)
            {
                AddChunk(size);
            }

            var result = _chunks[_current].AsSpan(_used, bytes);
            _used += size;
            Allocated += size;
            result.Clear();
            return result;
        }

        public void Reset()
        {
            if (_generationSlot != 0)
            {
                ArenaGenerations.Advance(_generationSlot);
            }

            foreach (var list in _objects)
            {
                if (list is not null)
                {
                    list.Used = 0;
                }
            }

            if (_count == 0)
            {
                return;
            }

            ReturnChunks(from: 1);
            if (DebugGuards.IsEnabled)
            {
                _chunks[0].AsSpan(0, _used).Fill(DebugGuards.PoisonByte);
            }

            _current = 0;
            _used = 0;
            Allocated = 0;
        }

        public void Dispose()
        {
            if (_generationSlot != 0)
            {
                ArenaGenerations.Release(_generationSlot);
                _generationSlot = 0;
            }

            ReturnChunks(from: 0);
            Lists.Return(_chunks, clearArray: true);
            _chunks = [];
            _objects = [];
            Disposed = true;
        }

        /// <summary>
        /// Rents a chunk with room for <paramref name="size"/> bytes (a regular chunk, or one sized to fit an allocation
        /// bigger than a regular chunk) and makes it current. After a <see cref="Reset"/> only the first chunk is held,
        /// so new chunks always go at the end.
        /// </summary>
        private void AddChunk(int size)
        {
            if (_count == _chunks.Length)
            {
                var larger = Lists.Rent(_count * 2);
                _chunks.AsSpan(0, _count).CopyTo(larger);
                Lists.Return(_chunks, clearArray: true);
                _chunks = larger;
            }

            var chunk = Chunks.Rent(Math.Max(size, ChunkSize));
            Reserved += chunk.Length;
            // The list owns its chunks; ReturnChunks gives them back. Patina doesn't track owners in array elements.
            _chunks[_count] = Own.Escape(chunk);
            _current = _count++;
            _used = 0;
        }

        private void ReturnChunks(int from)
        {
            for (var i = from; i < _count; i++)
            {
                var chunk = _chunks[i];
                Reserved -= chunk.Length;
                _chunks[i] = null!;
                Chunks.Return(chunk);
            }

            _count = Math.Min(_count, from);
        }
    }
}
