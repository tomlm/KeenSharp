using System;
using System.Runtime.CompilerServices;
using System.Runtime.InteropServices;
using Patina;

namespace KeenSharp.Native;

/// <summary>
/// The native arena: values and objects that die together (a request, a frame, a parse, a tree) come from one arena and
/// are freed all at once by <see cref="Reset"/> or <see cref="Dispose"/>. Nothing it does touches the GC heap.
/// </summary>
/// <remarks>
/// <para>
/// Allocations are handed out as <c>ref</c> and <see cref="Span{T}"/> borrows into the arena, zeroed and aligned to
/// 16 bytes (or more, through <see cref="IAllocator"/>). They are not freed one by one.
/// </para>
/// <para>
/// The hot path is a pointer bump: one capacity check, then the pointer moves, as in Rust's <c>bumpalo</c>. Memory
/// comes in chunks that start at <see cref="ChunkSize"/> bytes and double as the arena grows (up to 16 MiB each), and
/// an allocation larger than a chunk gets one of its own. <see cref="Reset"/> keeps every chunk and rewinds to the
/// first, so an arena reset in a loop allocates from the system only while it grows; <see cref="Trim"/> gives all
/// but the first chunk back.
/// </para>
/// <para>
/// An owned value: disposing it frees every allocation, so nothing from the arena may be used afterwards, or after
/// <see cref="Reset"/>. Not thread-safe.
/// </para>
/// <para>
/// As an <see cref="IAllocator"/> it hands out raw blocks at any power-of-two alignment, and
/// <see cref="Free"/> does nothing: blocks go back at <see cref="Reset"/> or <see cref="Dispose"/>.
/// </para>
/// <para>
/// As an <see cref="IArena"/> it is interchangeable with KeenSharp.Core's managed <see cref="Arena"/> in generic Keen#
/// code: a <c>.ks</c> class allocated from it is an unmanaged struct in native memory, from <see cref="New{T}"/> (through
/// <see cref="Allocator.NewObject{T, TArena}"/>). It doesn't hand out managed objects (<see cref="NewObject{T}"/> throws).
/// </para>
/// </remarks>
[Owned]
public unsafe struct NativeArena : IArena, IAllocator, IDisposable
{
    /// <summary>The default size of the first chunk: 64 KiB.</summary>
    public const int DefaultChunkSize = 64 * 1024;

    /// <summary>The largest regular chunk; growth doubles chunk sizes up to this.</summary>
    public const int MaxChunkSize = 16 * 1024 * 1024;

    private const int Alignment = 16;

    [Owns]
    private ArenaState* _state;

    /// <summary>Creates an arena whose first chunk is <see cref="DefaultChunkSize"/> bytes.</summary>
    /// <remarks>
    /// Declared explicitly: for a struct, <c>new NativeArena()</c> would otherwise skip a constructor whose parameters are
    /// all optional and produce an arena with no memory.
    /// </remarks>
    public NativeArena()
        : this(DefaultChunkSize)
    {
    }

    /// <summary>Creates an arena whose first chunk is <paramref name="chunkSize"/> bytes.</summary>
    public NativeArena(int chunkSize)
    {
        ArgumentOutOfRangeException.ThrowIfLessThan(chunkSize, Alignment);
        _state = (ArenaState*)NativeMemory.AllocZeroed((nuint)sizeof(ArenaState));
        _state->ChunkSize = AlignUp((nuint)chunkSize);
        _state->NextChunkSize = _state->ChunkSize;
    }

    /// <summary>Whether the arena holds memory (false for a default or disposed arena).</summary>
    public readonly bool IsAllocated => _state != null;

    /// <summary>The size of the first chunk, in bytes.</summary>
    public readonly int ChunkSize => _state == null ? 0 : (int)_state->ChunkSize;

    /// <summary>Bytes handed out since creation or the last <see cref="Reset"/>, including alignment padding.</summary>
    public readonly long Allocated
        => _state == null || _state->Current == null
            ? 0
            : (long)(_state->AllocatedBefore + (nuint)(_state->Ptr - Chunk.Data(_state->Current)));

    /// <summary>Bytes of chunk memory the arena holds from the system.</summary>
    public readonly long Reserved => _state == null ? 0 : (long)_state->Reserved;

    /// <summary>Allocates one <typeparamref name="T"/>, zeroed, and returns a reference to it.</summary>
    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public readonly ref T New<T>()
        where T : unmanaged
        => ref *(T*)Bump((nuint)sizeof(T), Allocator.AlignOf<T>());

    /// <summary>Allocates <paramref name="count"/> zeroed elements of <typeparamref name="T"/>.</summary>
    public readonly Span<T> NewArray<T>(int count)
        where T : unmanaged
    {
        ArgumentOutOfRangeException.ThrowIfNegative(count);
        if (count == 0)
        {
            ThrowIfDisposed();
            return default;
        }

        return new Span<T>(Bump(checked((nuint)count * (nuint)sizeof(T)), Allocator.AlignOf<T>()), count);
    }

    /// <summary>
    /// Frees every allocation at once. The chunks are kept and reused from the first one, so a reset arena allocates
    /// nothing from the system until it outgrows what it held. Everything allocated before must no longer be in use.
    /// With debug guards on, the freed memory is poisoned. Patina reports a span from the arena used after a reset
    /// (PAT002/PAT003).
    /// </summary>
    [InvalidatesBorrows]
    public readonly void Reset()
    {
        ThrowIfDisposed();
        var state = _state;
        if (state->GenerationSlot != 0)
        {
            ArenaGenerations.Advance(state->GenerationSlot);
        }

        if (state->Current == null)
        {
            return;
        }

        // The current chunk's fill lives in Ptr; the chunks before it recorded theirs when the arena moved on.
        state->Current->Used = (nuint)(state->Ptr - Chunk.Data(state->Current));
        for (var chunk = state->First; chunk != null; chunk = chunk->Next)
        {
            if (DebugGuards.IsEnabled)
            {
                new Span<byte>(Chunk.Data(chunk), (int)chunk->Used).Fill(DebugGuards.PoisonByte);
            }

            chunk->Used = 0;
        }

        Enter(state, state->First);
        state->AllocatedBefore = 0;
    }

    /// <summary>
    /// <see cref="Reset"/>, then frees every chunk but the first, giving the memory a large burst needed back to the
    /// system. Growth starts again from <see cref="ChunkSize"/>.
    /// </summary>
    [InvalidatesBorrows]
    public readonly void Trim()
    {
        Reset();
        var state = _state;
        var first = state->First;
        if (first == null)
        {
            return;
        }

        FreeChunks(first->Next, state);
        first->Next = null;
        state->NextChunkSize = state->ChunkSize;
    }

    /// <summary>Frees every chunk. Nothing from the arena may be used afterwards. Safe to call twice.</summary>
    public void Dispose()
    {
        if (_state == null)
        {
            return;
        }

        if (_state->GenerationSlot != 0)
        {
            ArenaGenerations.Release(_state->GenerationSlot);
        }

        FreeChunks(_state->First, _state);
        NativeMemory.Free(_state);
        _state = null;
    }

    /// <summary>
    /// The arena's current generation, which every <see cref="Reset"/>, <see cref="Trim"/> and <see cref="Dispose"/> moves
    /// on: what the debug-build check on native classes compares against (<see cref="ArenaGeneration"/>, in a header
    /// word after each struct; <see cref="Allocator.NewObjectWithGeneration{T, TArena}"/>).
    /// </summary>
    /// <exception cref="ObjectDisposedException">The arena is disposed.</exception>
    public readonly ArenaGeneration Generation
    {
        get
        {
            ThrowIfDisposed();
            return ArenaGenerations.Of(ref _state->GenerationSlot);
        }
    }

    /// <summary>
    /// Not supported: a native arena holds unmanaged values only, and a <c>.ks</c> class allocated from it is a struct in
    /// native memory (<see cref="Allocator.NewObject{T, TArena}"/>), not a managed object. Use KeenSharp.Core's
    /// <see cref="Arena"/> for managed objects.
    /// </summary>
    /// <exception cref="NotSupportedException">Always.</exception>
    [return: RegionOf]
    public readonly T NewObject<T>()
        where T : class, IArenaObject<T>
        => throw new NotSupportedException($"A NativeArena doesn't hold managed objects: '{typeof(T).Name}' needs KeenSharp's managed Arena.");

    /// <summary>Always false: an arena frees everything at once, never one block.</summary>
    public readonly bool FreesIndividually => false;

    /// <summary>
    /// Allocates <paramref name="size"/> zeroed bytes aligned to <paramref name="alignment"/>, a power of two. Freed at
    /// <see cref="Reset"/> or <see cref="Dispose"/>.
    /// </summary>
    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public readonly void* Allocate(nuint size, nuint alignment)
    {
        Allocator.ThrowIfNotPowerOfTwo(alignment);
        return Bump(size, alignment);
    }

    /// <summary>Does nothing: arena memory is freed all at once by <see cref="Reset"/> or <see cref="Dispose"/>.</summary>
    public readonly void Free(void* block)
    {
    }

    /// <summary>
    /// The hot path: when the current chunk has room and the alignment is the arena's own, bump the pointer and zero
    /// the block. With a constant size (as from <c>Allocator.New&lt;T&gt;</c>) the JIT folds the size arithmetic and
    /// unrolls the zeroing.
    /// </summary>
    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private readonly byte* Bump(nuint bytes, nuint alignment)
    {
        var state = _state;
        if (state == null)
        {
            ThrowDisposed();
        }

        var size = AlignUp(bytes == 0 ? 1 : bytes);
        if (alignment <= Alignment)
        {
            var result = state->Ptr;
            if ((nuint)(state->End - result) >= size)
            {
                state->Ptr = result + size;
                Unsafe.InitBlockUnaligned(result, 0, (uint)size);
                return result;
            }
        }

        return BumpSlow(state, size, alignment);
    }

    /// <summary>The cold path: a stricter alignment, or the current chunk is full.</summary>
    [MethodImpl(MethodImplOptions.NoInlining)]
    private static byte* BumpSlow(ArenaState* state, nuint size, nuint alignment)
    {
        var padding = state->Current == null ? 0 : Padding(state->Ptr, alignment);
        if (state->Current == null || (nuint)(state->End - state->Ptr) < size + padding)
        {
            // Chunk data is 16-aligned, so a stricter alignment needs at most alignment - 16 bytes of padding.
            var needed = size + (alignment > Alignment ? alignment - Alignment : 0);
            Advance(state, needed);
            padding = Padding(state->Ptr, alignment);
        }

        var result = state->Ptr + padding;
        state->Ptr = result + size;
        NativeMemory.Clear(result, size);
        return result;
    }

    /// <summary>
    /// Moves to a chunk with at least <paramref name="needed"/> free bytes: the next chunk kept from before a reset if
    /// it fits, otherwise a new one linked after the current chunk (so the kept ones stay available).
    /// </summary>
    private static void Advance(ArenaState* state, nuint needed)
    {
        var current = state->Current;
        if (current != null)
        {
            current->Used = (nuint)(state->Ptr - Chunk.Data(current));
            state->AllocatedBefore += current->Used;
            var next = current->Next;
            if (next != null && next->Size >= needed)
            {
                Enter(state, next);
                return;
            }
        }

        var capacity = needed > state->NextChunkSize ? needed : state->NextChunkSize;
        var chunk = (Chunk*)NativeMemory.AlignedAlloc((nuint)Chunk.HeaderSize + capacity, Alignment);
        chunk->Size = capacity;
        chunk->Used = 0;
        chunk->Next = null;
        if (current == null)
        {
            state->First = chunk;
        }
        else
        {
            chunk->Next = current->Next;
            current->Next = chunk;
        }

        state->Reserved += capacity;
        if (state->NextChunkSize < MaxChunkSize)
        {
            state->NextChunkSize *= 2;
        }

        Enter(state, chunk);
    }

    private static void Enter(ArenaState* state, Chunk* chunk)
    {
        state->Current = chunk;
        state->Ptr = Chunk.Data(chunk);
        state->End = state->Ptr + chunk->Size;
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static nuint Padding(byte* address, nuint alignment)
        => alignment <= Alignment ? 0 : (alignment - ((nuint)address & (alignment - 1))) & (alignment - 1);

    private static void FreeChunks(Chunk* chunk, ArenaState* state)
    {
        while (chunk != null)
        {
            var next = chunk->Next;
            state->Reserved -= chunk->Size;
            NativeMemory.AlignedFree(chunk);
            chunk = next;
        }
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static nuint AlignUp(nuint value) => (value + Alignment - 1) & ~(nuint)(Alignment - 1);

    private readonly void ThrowIfDisposed()
    {
        if (_state == null)
        {
            ThrowDisposed();
        }
    }

    private static void ThrowDisposed() => throw new ObjectDisposedException(nameof(NativeArena));

    private struct ArenaState
    {
        // The bump window over the current chunk: the next free byte and the end of the chunk's data.
        public byte* Ptr;
        public byte* End;
        public Chunk* First;
        public Chunk* Current;
        public nuint ChunkSize;
        public nuint NextChunkSize;
        public nuint AllocatedBefore;
        public nuint Reserved;

        // The arena's slot in the generation table (KeenSharp.ArenaGeneration), taken the first time a debug check asks.
        public int GenerationSlot;
    }

    private struct Chunk
    {
        public Chunk* Next;
        public nuint Size;
        public nuint Used;

        public static int HeaderSize => (sizeof(Chunk) + Alignment - 1) & ~(Alignment - 1);

        public static byte* Data(Chunk* chunk) => (byte*)chunk + HeaderSize;
    }
}
