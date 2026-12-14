using System;
using System.Runtime.CompilerServices;

namespace KeenSharp.Native;

/// <summary>
/// Typed allocation over any <see cref="IAllocator"/>: what Keen#'s <c>new(x) T()</c> lowers to for an unmanaged
/// <c>T</c>, and the matching drop.
/// </summary>
/// <remarks>
/// <code>
/// var heap = new NativeHeap();
/// Point* p = Allocator.New&lt;Point, NativeHeap&gt;(ref heap);   // new(heap) Point()
/// p->X = 3;
/// Allocator.Drop(ref heap, p);                                  // end of p's scope
/// </code>
/// The allocator is passed by <c>ref</c> and constrained by generic, so a struct allocator is neither copied nor
/// boxed and the calls are specialized per allocator type. The compiler runs the constructor on the zeroed value
/// <see cref="New{T, TAlloc}"/> returns; from C#, assign through the pointer.
/// </remarks>
public static unsafe class Allocator
{
    /// <summary>
    /// Allocates one <typeparamref name="T"/>, zeroed and aligned for <typeparamref name="T"/>, from
    /// <paramref name="allocator"/>. Free it with <see cref="Drop{T, TAlloc}"/> on the same allocator; it must not
    /// outlive the allocator: for an <c>[ArenaObject]</c> struct (a Keen# native class), Patina reports a pointer that
    /// leaves the allocator's region (PAT032).
    /// </summary>
    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    [return: Patina.RegionOf(nameof(allocator))]
    public static T* New<T, TAlloc>(ref TAlloc allocator)
        where T : unmanaged
        where TAlloc : IAllocator
        => (T*)allocator.Allocate((nuint)sizeof(T), AlignOf<T>());

    /// <summary>
    /// <see cref="New{T, TAlloc}"/> for the debug-build arena check: the block starts with a header holding the arena's
    /// <see cref="ArenaGeneration"/> (the default value for an allocator other than a <see cref="NativeArena"/>), and the
    /// struct follows it. <see cref="GenerationOf{T}"/> reads it back. Only Debug builds of Keen# code allocate this way.
    /// </summary>
    [return: Patina.RegionOf(nameof(allocator))]
    public static T* NewWithGeneration<T, TAlloc>(ref TAlloc allocator)
        where T : unmanaged
        where TAlloc : IAllocator
    {
        var alignment = AlignOf<T>() > (nuint)sizeof(ArenaGeneration) ? AlignOf<T>() : (nuint)sizeof(ArenaGeneration);
        var header = alignment;   // sizeof(ArenaGeneration) is 8, a power of two, so the header keeps T aligned
        var value = (T*)((byte*)allocator.Allocate(header + (nuint)sizeof(T), alignment) + header);
        ((ArenaGeneration*)value)[-1] = typeof(TAlloc) == typeof(NativeArena)
            ? ((NativeArena*)Unsafe.AsPointer(ref allocator))->Generation   // a no-op cast once the JIT specializes TAlloc
            : default;
        return value;
    }

    /// <summary>The generation a struct from <see cref="NewWithGeneration{T, TAlloc}"/> was allocated in.</summary>
    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public static ArenaGeneration GenerationOf<T>([Patina.Borrowed] T* value)
        where T : unmanaged
        => ((ArenaGeneration*)value)[-1];

    /// <summary>
    /// Frees a value from <see cref="New{T, TAlloc}"/>. Null is ignored; for an allocator that doesn't free
    /// individually (an <see cref="NativeArena"/>) this does nothing and the memory goes back with the allocator.
    /// </summary>
    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public static void Drop<T, TAlloc>(ref TAlloc allocator, T* value)
        where T : unmanaged
        where TAlloc : IAllocator
        => allocator.Free(value);

    /// <summary>
    /// The alignment the runtime gives a <typeparamref name="T"/> field: its offset after a single byte. A constant
    /// once the JIT specializes it.
    /// </summary>
    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public static nuint AlignOf<T>()
        where T : unmanaged
        => (nuint)(sizeof(AlignmentProbe<T>) - sizeof(T));

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    internal static void ThrowIfNotPowerOfTwo(nuint alignment)
    {
        if (alignment == 0 || (alignment & (alignment - 1)) != 0)
        {
            ThrowBadAlignment();
        }
    }

    private static void ThrowBadAlignment()
        => throw new ArgumentException("The alignment must be a power of two.", "alignment");

    private struct AlignmentProbe<T>
        where T : unmanaged
    {
#pragma warning disable CS0649 // Never assigned: only its layout is used.
        public byte Pad;
        public T Value;
#pragma warning restore CS0649
    }
}
