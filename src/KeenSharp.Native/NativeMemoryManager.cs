using System;
using System.Buffers;
using System.Threading;

namespace KeenSharp.Native;

/// <summary>
/// Lends native memory to <see cref="Memory{T}"/>-based APIs (<c>Stream.ReadAsync(Memory&lt;byte&gt;)</c>,
/// pipelines, sockets): a <see cref="MemoryManager{T}"/> over a native block or a <see cref="NativeLease{T}"/>'s slot.
/// </summary>
/// <remarks>
/// <para>
/// <b>The one GC allocation.</b> <see cref="MemoryManager{T}"/> is an abstract class, so a manager is a GC object.
/// Create it once, with <see cref="Create()"/> (the boundary, marked <c>[AllowGC]</c>), and re-point it at each
/// buffer with <see cref="Retarget(in NativeLease{T})"/> or <see cref="Retarget(T*, int)"/>; nothing after creation touches
/// the GC heap.
/// </para>
/// <para>
/// <b>Lifetime.</b> The manager borrows the memory; it never frees it. A <see cref="Memory{T}"/> from it, and anything
/// derived from it (a slice, a <see cref="MemoryHandle"/>), must not outlive the native buffer, and must not be used
/// after the manager is re-targeted. In practice: await the operation the memory was lent to, then retarget or free.
/// <see cref="Retarget(T*, int)"/> and <see cref="IDisposable.Dispose"/> throw while the memory is pinned.
/// </para>
/// <para>
/// <b>Pinning.</b> Native memory never moves, so <see cref="Pin"/> just returns the address; the pin count only
/// guards against re-targeting while an operation still holds a pin. Not otherwise thread-safe: retarget from one
/// thread at a time.
/// </para>
/// </remarks>
/// <typeparam name="T">The element type.</typeparam>
public sealed unsafe class NativeMemoryManager<T> : MemoryManager<T>
    where T : unmanaged
{
    private T* _pointer;
    private int _length;
    private int _pins;

    private NativeMemoryManager()
    {
    }

    /// <summary>The elements the manager currently lends; 0 when it has no target.</summary>
    public int Length => _length;

    /// <summary>Whether a <see cref="MemoryHandle"/> from <see cref="Pin"/> is still undisposed.</summary>
    public bool IsPinned => Volatile.Read(ref _pins) != 0;

    /// <summary>
    /// Creates a manager with no target; point it at memory with <see cref="Retarget(T*, int)"/> or
    /// <see cref="Retarget(in NativeLease{T})"/>. This is a GC allocation: create managers once and reuse them.
    /// </summary>
    [AllowGC("MemoryManager<T> is an abstract class: one manager per reusable bridge")]
    public static NativeMemoryManager<T> Create() => new();

    /// <summary>Creates a manager over <paramref name="length"/> elements at <paramref name="pointer"/>. A GC allocation.</summary>
    [AllowGC("MemoryManager<T> is an abstract class: one manager per reusable bridge")]
    public static NativeMemoryManager<T> Create(T* pointer, int length)
    {
        var manager = new NativeMemoryManager<T>();
        manager.Retarget(pointer, length);
        return manager;
    }

    /// <summary>
    /// Points the manager at <paramref name="length"/> elements of native memory at <paramref name="pointer"/>, which
    /// must stay allocated for as long as any <see cref="Memory{T}"/> from the manager is in use. Earlier
    /// <see cref="Memory{T}"/> values from this manager now see the new memory.
    /// </summary>
    /// <exception cref="ArgumentOutOfRangeException"><paramref name="length"/> is negative.</exception>
    /// <exception cref="ArgumentNullException"><paramref name="pointer"/> is null and <paramref name="length"/> is not 0.</exception>
    /// <exception cref="InvalidOperationException">The current memory is still pinned.</exception>
    public void Retarget(T* pointer, int length)
    {
        ArgumentOutOfRangeException.ThrowIfNegative(length);
        if (pointer == null && length != 0)
        {
            ThrowNullPointer();
        }

        ThrowIfPinned();
        _pointer = pointer;
        _length = length;
    }

    /// <summary>
    /// Points the manager at a lease's slot, which must not be returned while any <see cref="Memory{T}"/> from the
    /// manager is in use. The lease stays with the caller.
    /// </summary>
    /// <exception cref="InvalidOperationException">The current memory is still pinned.</exception>
    public void Retarget(in NativeLease<T> lease) => Retarget(lease.Pointer, lease.Length);

    /// <summary>Drops the target, leaving the manager empty. The memory itself is not freed.</summary>
    /// <exception cref="InvalidOperationException">The current memory is still pinned.</exception>
    public void Clear() => Retarget(null, 0);

    /// <inheritdoc/>
    public override Span<T> GetSpan() => new(_pointer, _length);

    /// <summary>
    /// Returns the address of element <paramref name="elementIndex"/>. Native memory never moves, so this only counts
    /// the pin; dispose the handle to release it.
    /// </summary>
    /// <exception cref="ArgumentOutOfRangeException"><paramref name="elementIndex"/> is outside 0..<see cref="Length"/>.</exception>
    public override MemoryHandle Pin(int elementIndex = 0)
    {
        ArgumentOutOfRangeException.ThrowIfNegative(elementIndex);
        ArgumentOutOfRangeException.ThrowIfGreaterThan(elementIndex, _length);
        Interlocked.Increment(ref _pins);
        return new MemoryHandle(_pointer + elementIndex, default, this);
    }

    /// <inheritdoc/>
    public override void Unpin() => Interlocked.Decrement(ref _pins);

    /// <summary>Drops the target (the memory is borrowed, so nothing is freed).</summary>
    protected override void Dispose(bool disposing)
    {
        if (disposing)
        {
            Clear();
        }
    }

    private void ThrowIfPinned()
    {
        if (Volatile.Read(ref _pins) != 0)
        {
            ThrowPinned();
        }
    }

    private static void ThrowPinned()
        => throw new InvalidOperationException("The native memory is still pinned; dispose its MemoryHandle before retargeting.");

    private static void ThrowNullPointer() => throw new ArgumentNullException("pointer");
}
