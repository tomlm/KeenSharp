using System;
using System.Runtime.InteropServices;

namespace KeenSharp.Native;

/// <summary>
/// The default heap tier: each block allocated and freed on its own, through
/// <see cref="NativeMemory.AlignedAlloc"/> and <see cref="NativeMemory.AlignedFree"/> (the C runtime's aligned
/// malloc and free). For independent, long-lived owners.
/// </summary>
/// <remarks>
/// <para>
/// A stateless struct: every <see cref="NativeHeap"/> is the same process-wide heap, so <c>default</c> is ready to
/// use, copies are harmless, and there is nothing to dispose. It owns no memory itself; whoever holds a block owns it
/// and frees it with <see cref="Free"/>.
/// </para>
/// <para>
/// As thread-safe as the C runtime allocator: blocks may be allocated and freed on any thread, including a block
/// freed on a different thread from the one that allocated it.
/// </para>
/// </remarks>
public readonly unsafe struct NativeHeap : IAllocator
{
    /// <summary>Always true: every block is freed individually.</summary>
    public bool FreesIndividually => true;

    /// <inheritdoc/>
    public void* Allocate(nuint size, nuint alignment)
    {
        Allocator.ThrowIfNotPowerOfTwo(alignment);
        var block = NativeMemory.AlignedAlloc(size == 0 ? 1 : size, alignment);
        NativeMemory.Clear(block, size);
        return block;
    }

    /// <inheritdoc/>
    public void Free(void* block) => NativeMemory.AlignedFree(block);
}
