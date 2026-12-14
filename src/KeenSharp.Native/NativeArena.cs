using System;
using System.Runtime.CompilerServices;
using System.Runtime.InteropServices;
using Patina;

namespace KeenSharp.Native;

/// <summary>
/// Bump allocation in native memory: values that die together (a request, a frame, a parse) come from one arena and
/// are freed all at once by <see cref="Reset"/> or <see cref="Dispose"/>. Nothing it does touches the GC heap.
/// </summary>
/// <remarks>
/// <para>
/// Allocations are handed out as <c>ref</c> and <see cref="Span{T}"/> borrows into the arena, zeroed and aligned to
/// 16 bytes. They are not freed one by one. Memory comes in chunks of <see cref="ChunkSize"/> bytes, and an
/// allocation larger than that gets a chunk of its own. <see cref="Reset"/> keeps the first chunk for reuse.
/// </para>
/// <para>
/// An owned value: disposing it frees every allocation, so nothing from the arena may be used afterwards, or after
/// <see cref="Reset"/>. Not thread-safe.
/// </para>
/// <para>
/// As an <see cref="IAllocator"/> it hands out raw blocks at any power-of-two alignment, and
/// <see cref="Free"/> does nothing: blocks go back at <see cref="Reset"/> or <see cref="Dispose"/>.
/// </para>
/// </remarks>
[Owned]
public unsafe struct NativeArena : IAllocator, IDisposable
{
    /// <summary>The default chunk size: 64 KiB.</summary>
    public const int DefaultChunkSize = 64 * 1024;

    private const int Alignment = 16;

    [Owns]
    private ArenaState* _state;

    /// <summary>Creates an arena that takes memory in chunks of <see cref="DefaultChunkSize"/> bytes.</summary>
    /// <remarks>
    /// Declared explicitly: for a struct, <c>new NativeArena()</c> would otherwise skip a constructor whose parameters are
    /// all optional and produce an arena with no memory.
    /// </remarks>
    public NativeArena()
        : this(DefaultChunkSize)
    {
    }

    /// <summary>Creates an arena that takes memory in chunks of <paramref name="chunkSize"/> bytes.</summary>
    public NativeArena(int chunkSize)
    {
        ArgumentOutOfRangeException.ThrowIfLessThan(chunkSize, Alignment);
        _state = (ArenaState*)NativeMemory.AllocZeroed((nuint)sizeof(ArenaState));
        _state->ChunkSize = AlignUp((nuint)chunkSize);
    }

    /// <summary>Whether the arena holds memory (false for a default or disposed arena).</summary>
    public readonly bool IsAllocated => _state != null;

    /// <summary>The size of each regular chunk, in bytes.</summary>
    public readonly int ChunkSize => _state == null ? 0 : (int)_state->ChunkSize;

    /// <summary>Bytes handed out since creation or the last <see cref="Reset"/>, including alignment padding.</summary>
    public readonly long Allocated => _state == null ? 0 : (long)_state->Allocated;

    /// <summary>Bytes of chunk memory the arena holds from the system.</summary>
    public readonly long Reserved => _state == null ? 0 : (long)_state->Reserved;

    /// <summary>Allocates one <typeparamref name="T"/>, zeroed, and returns a reference to it.</summary>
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
    /// Frees every allocation at once and keeps the first chunk for reuse. Everything allocated before must no longer
    /// be in use. With debug guards on, the freed memory is poisoned. Patina reports a span from the arena used after
    /// a reset (PAT002/PAT003).
    /// </summary>
    [InvalidatesBorrows]
    public readonly void Reset()
    {
        ThrowIfDisposed();
        var state = _state;
        var first = state->First;
        if (first == null)
        {
            return;
        }

        FreeChunks(first->Next, state);
        first->Next = null;
        if (DebugGuards.IsEnabled)
        {
            new Span<byte>(Chunk.Data(first), (int)first->Used).Fill(DebugGuards.PoisonByte);
        }

        first->Used = 0;
        state->Current = first;
        state->Allocated = 0;
        state->Reserved = first->Size;
    }

    /// <summary>Frees every chunk. Nothing from the arena may be used afterwards. Safe to call twice.</summary>
    public void Dispose()
    {
        if (_state == null)
        {
            return;
        }

        FreeChunks(_state->First, _state);
        NativeMemory.Free(_state);
        _state = null;
    }

    /// <summary>Always false: an arena frees everything at once, never one block.</summary>
    public readonly bool FreesIndividually => false;

    /// <summary>
    /// Allocates a raw block of <paramref name="size"/> bytes, zeroed, aligned to <paramref name="alignment"/> (at
    /// least 16). It lives until <see cref="Reset"/> or <see cref="Dispose"/>.
    /// </summary>
    /// <exception cref="ArgumentException"><paramref name="alignment"/> is not a power of two.</exception>
    /// <exception cref="ObjectDisposedException">The arena is disposed.</exception>
    public readonly void* Allocate(nuint size, nuint alignment)
    {
        Allocator.ThrowIfNotPowerOfTwo(alignment);
        return Bump(size, alignment);
    }

    /// <summary>Does nothing: arena memory is freed all at once by <see cref="Reset"/> or <see cref="Dispose"/>.</summary>
    public readonly void Free(void* block)
    {
    }

    private readonly byte* Bump(nuint bytes, nuint alignment)
    {
        ThrowIfDisposed();
        var state = _state;
        var size = AlignUp(bytes == 0 ? 1 : bytes);
        var chunk = state->Current;
        var padding = chunk == null ? 0 : Padding(Chunk.Data(chunk) + chunk->Used, alignment);
        if (chunk == null || chunk->Size - chunk->Used < size + padding)
        {
            // Chunk data is 16-aligned, so a stricter alignment needs at most alignment - 16 bytes of padding.
            var slack = alignment > Alignment ? alignment - Alignment : 0;
            chunk = AddChunk(state, size + slack);
            padding = Padding(Chunk.Data(chunk), alignment);
        }

        var result = Chunk.Data(chunk) + chunk->Used + padding;
        chunk->Used += padding + size;
        state->Allocated += padding + size;
        NativeMemory.Clear(result, size);
        return result;
    }

    /// <summary>
    /// The bytes to skip from <paramref name="address"/> (16-aligned) to reach <paramref name="alignment"/>: a multiple
    /// of 16, so chunk offsets stay 16-aligned.
    /// </summary>
    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static nuint Padding(byte* address, nuint alignment)
        => alignment <= Alignment ? 0 : (alignment - ((nuint)address & (alignment - 1))) & (alignment - 1);

    /// <summary>
    /// A chunk with room for <paramref name="size"/> bytes: the next regular chunk, or one sized to fit an allocation
    /// bigger than a regular chunk.
    /// </summary>
    private static Chunk* AddChunk(ArenaState* state, nuint size)
    {
        var capacity = size > state->ChunkSize ? size : state->ChunkSize;
        var chunk = (Chunk*)NativeMemory.AlignedAlloc((nuint)Chunk.HeaderSize + capacity, Alignment);
        chunk->Size = capacity;
        chunk->Used = 0;
        chunk->Next = null;

        if (state->Current == null)
        {
            state->First = chunk;
        }
        else
        {
            // Link after the current chunk, keeping any chunks already past it (after a Reset there are none).
            chunk->Next = state->Current->Next;
            state->Current->Next = chunk;
        }

        state->Current = chunk;
        state->Reserved += capacity;
        return chunk;
    }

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
        public Chunk* First;
        public Chunk* Current;
        public nuint ChunkSize;
        public nuint Allocated;
        public nuint Reserved;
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
