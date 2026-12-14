using System;
using System.Runtime.CompilerServices;

namespace KeenSharp.Native;

/// <summary>
/// Typed allocation: over any <see cref="IAllocator"/> (raw native memory, freed one block at a time or all at once), and
/// over any <see cref="IArena"/> for Keen#'s native classes (<see cref="NewObject{T, TArena}"/>).
/// </summary>
/// <remarks>
/// <code>
/// var heap = new NativeHeap();
/// Point* p = Allocator.New&lt;Point, NativeHeap&gt;(ref heap);   // a zeroed Point from the native heap
/// p->X = 3;
/// Allocator.Drop(ref heap, p);                                  // end of p's scope
/// </code>
/// The allocator is passed by <c>ref</c> and constrained by generic, so a struct allocator is neither copied nor
/// boxed and the calls are specialized per allocator type. From C#, assign through the pointer; for a Keen# native class
/// the compiler runs the constructor on the zeroed struct <see cref="NewObject{T, TArena}"/> returns.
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
    /// A native <c>.ks</c> class's struct from an arena, either backing's (<see cref="IArena"/>): what
    /// <c>new(arena) C(args)</c> lowers to for a class in native memory, before the constructor body runs on the zeroed
    /// struct. It must not outlive the arena's region (Patina's PAT032; the struct is <c>[ArenaObject]</c>).
    /// </summary>
    /// <remarks>
    /// Only a <see cref="NativeArena"/> really serves native classes: the Keen# compiler reports a class that is allocated
    /// from both backings (KEEN010), since a managed <see cref="Arena"/>'s chunks can move and a pointer into one would go stale.
    /// </remarks>
    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    [return: Patina.RegionOf(nameof(arena))]
    public static T* NewObject<T, TArena>(ref TArena arena)
        where T : unmanaged
        where TArena : struct, IArena
        => (T*)Unsafe.AsPointer(ref arena.New<T>());

    /// <summary>
    /// <see cref="NewObject{T, TArena}"/> for the debug-build arena check: the struct is followed by the arena's
    /// <see cref="ArenaGeneration"/>, which <see cref="GenerationOf{T}"/> reads back. Only Debug builds of Keen# code
    /// allocate this way.
    /// </summary>
    [return: Patina.RegionOf(nameof(arena))]
    public static T* NewObjectWithGeneration<T, TArena>(ref TArena arena)
        where T : unmanaged
        where TArena : struct, IArena
    {
        ref var block = ref arena.New<WithGeneration<T>>();
        block.Generation = arena.Generation;
        return (T*)Unsafe.AsPointer(ref block.Value);
    }

    /// <summary>The generation a struct from <see cref="NewObjectWithGeneration{T, TArena}"/> was allocated in.</summary>
    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public static ArenaGeneration GenerationOf<T>([Patina.Borrowed] T* value)
        where T : unmanaged
        => ((WithGeneration<T>*)value)->Generation;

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

    /// <summary>A struct and, after it, the generation it was allocated in: the value comes first, so a pointer to it is a pointer to the block.</summary>
    private struct WithGeneration<T>
        where T : unmanaged
    {
        public T Value;
        public ArenaGeneration Generation;
    }

    private struct AlignmentProbe<T>
        where T : unmanaged
    {
#pragma warning disable CS0649 // Never assigned: only its layout is used.
        public byte Pad;
        public T Value;
#pragma warning restore CS0649
    }
}
