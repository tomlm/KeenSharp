namespace KeenSharp.Native;

/// <summary>
/// A source of raw native memory: the one shape every Keen# allocator kind (heap, arena, pool) presents, so
/// <c>new(x) T()</c> has a single lowering target, <see cref="Allocator.New{T, TAlloc}(ref TAlloc)"/>.
/// </summary>
/// <remarks>
/// <para>
/// Use it through a constrained generic and pass the allocator by <c>ref</c>
/// (<c>void M&lt;TAlloc&gt;(ref TAlloc alloc) where TAlloc : IAllocator</c>). For a struct allocator the JIT then
/// specializes the code: no boxing, no interface dispatch. Converting a struct allocator to <see cref="IAllocator"/>
/// boxes it, which is a GC allocation and, for an owned allocator, a copy that aliases its memory.
/// </para>
/// <para>
/// A block belongs to the allocator that returned it and must not outlive it. Pass a block to
/// <see cref="Free"/> on that same allocator, at most once.
/// </para>
/// </remarks>
public unsafe interface IAllocator
{
    /// <summary>
    /// Whether <see cref="Free"/> gives a block's memory back. False for an allocator that frees everything at once
    /// (an <see cref="NativeArena"/>), where <see cref="Free"/> does nothing and memory goes back on reset or dispose.
    /// </summary>
    bool FreesIndividually { get; }

    /// <summary>
    /// Allocates <paramref name="size"/> bytes, zeroed, at an address that is a multiple of
    /// <paramref name="alignment"/>. Never returns null: an allocator that can't satisfy the request throws.
    /// </summary>
    /// <param name="size">The bytes wanted. Zero is allowed and returns a valid, distinct block.</param>
    /// <param name="alignment">The required alignment: a power of two.</param>
    /// <exception cref="System.ArgumentException"><paramref name="alignment"/> is not a power of two, or the
    /// allocator can't serve a block of that size or alignment (a pool slot is too small).</exception>
    /// <exception cref="System.OutOfMemoryException">The system is out of memory.</exception>
    /// <exception cref="System.InvalidOperationException">A fixed-capacity allocator is exhausted.</exception>
    void* Allocate(nuint size, nuint alignment);

    /// <summary>
    /// Frees a block from <see cref="Allocate"/>. Null is ignored. A no-op when <see cref="FreesIndividually"/> is
    /// false.
    /// </summary>
    void Free(void* block);
}
