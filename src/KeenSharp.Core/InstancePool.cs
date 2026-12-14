using System;
using System.Diagnostics.CodeAnalysis;
using System.Runtime.CompilerServices;
using Patina;

namespace KeenSharp;

/// <summary>
/// A pool of objects of one class, each individually owned: <c>new(pool) Message(args)</c> takes an object the pool holds
/// (or a new one) and runs the constructor on it, and when its owner drops it, the object's cleanup runs and it goes back
/// to the pool. After warm-up, taking and dropping objects makes no GC allocations.
/// </summary>
/// <remarks>
/// <para>
/// <b>Not an arena.</b> An arena frees everything at once and its objects can't leave it. A pool object is an ordinary
/// owned value: it moves (into a queue, to another method, to another thread), is checked like any owned value, and
/// returns on its own when its last owner drops it, wherever that is. Classes with real cleanup (owned buffers, a
/// <c>Dispose</c>) are fine: the drop runs the cleanup first.
/// </para>
/// <para>
/// <b><see cref="Shared"/></b> is one thread-safe pool per class, designed like <see cref="System.Buffers.ArrayPool{T}.Shared"/>:
/// each thread keeps a few objects of its own, and a bounded store behind a lock holds the rest, so
/// <c>new(InstancePool&lt;Message&gt;.Shared) Message(...)</c> works anywhere and an object may be dropped on a different
/// thread from the one that took it. A pool created with <c>new InstancePool&lt;T&gt;(capacity)</c> is single-threaded and
/// drops (letting go of the objects it holds) like any owned value.
/// </para>
/// <para>
/// <b>Bounded.</b> A pool keeps at most its capacity of returned objects; an object returned to a full pool, or to a
/// disposed one, is left to the GC. An object outliving its pool is therefore harmless.
/// </para>
/// <para>
/// The name avoids <c>Microsoft.Extensions.ObjectPool.ObjectPool&lt;T&gt;</c>, a policy-based pool of GC objects with
/// explicit <c>Get</c>/<c>Return</c>; this one serves Keen#'s owned classes, whose drop returns them.
/// </para>
/// </remarks>
/// <typeparam name="T">A <c>.ks</c> class allocated with <c>new(pool)</c>; the compiler implements <see cref="IPoolObject{TSelf}"/> on it.</typeparam>
[Owned]
public struct InstancePool<T> : IInstancePool<T>, IDisposable
    where T : class, IPoolObject<T>
{
    /// <summary>The returned objects a pool keeps by default.</summary>
    public const int DefaultCapacity = 64;

    [Owns]
    private static InstancePool<T> s_shared = new(new InstancePoolState<T>(SharedCapacity(), shared: true));

    private InstancePoolState<T>? _state;

    /// <summary>Creates a single-threaded pool that keeps up to <see cref="DefaultCapacity"/> returned objects.</summary>
    /// <remarks>
    /// Declared explicitly: for a struct, <c>new InstancePool&lt;T&gt;()</c> would otherwise skip a constructor whose
    /// parameters are all optional and produce a pool with no state.
    /// </remarks>
    public InstancePool()
        : this(DefaultCapacity)
    {
    }

    /// <summary>Creates a single-threaded pool that keeps up to <paramref name="capacity"/> returned objects.</summary>
    public InstancePool(int capacity)
    {
        ArgumentOutOfRangeException.ThrowIfNegativeOrZero(capacity);
        _state = new InstancePoolState<T>(capacity, shared: false);
    }

    private InstancePool(InstancePoolState<T> state)
    {
        _state = state;
    }

    /// <summary>
    /// The process-wide, thread-safe pool of <typeparamref name="T"/>: per-thread caches in front of a bounded store.
    /// It never drops; disposing it does nothing. Returned by reference so it can be passed as <c>ref</c> to generic
    /// code (<c>M(ref InstancePool&lt;T&gt;.Shared)</c>).
    /// </summary>
    public static ref InstancePool<T> Shared => ref s_shared;

    /// <summary>Whether the pool can hand out objects (false for a default or disposed pool).</summary>
    public readonly bool IsAllocated => _state is { Disposed: false };

    /// <summary>The returned objects the pool keeps, at most.</summary>
    public readonly int Capacity => _state?.Capacity ?? 0;

    /// <summary>
    /// The returned objects the pool holds now, ready to hand out again. For <see cref="Shared"/>, those in the shared
    /// store and the calling thread's cache.
    /// </summary>
    public readonly int Idle => _state?.Idle ?? 0;

    /// <summary>
    /// Hands out an object: a returned one, as its last user left it, or a new one from
    /// <see cref="IPoolObject{TSelf}.CreateForPool"/>. The caller owns it and sets every field before using it (the Keen#
    /// compiler's lowering of <c>new(pool) C(args)</c> runs the constructor on it); its drop returns it here.
    /// </summary>
    /// <exception cref="ObjectDisposedException">The pool is disposed.</exception>
    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    [return: Owned]
    public readonly T NewObject()
    {
        var state = _state;
        if (state is null || state.Disposed)
        {
            ThrowDisposed();
        }

        var item = state.Take() ?? T.CreateForPool();
        item.PoolHome = state;
        return item;
    }

    /// <summary>
    /// Gives an object back to the pool that handed it out: the last step of a pooled class's drop, after its cleanup.
    /// Does nothing for an object that didn't come from a pool (or was already returned), and lets the GC have an object
    /// whose pool is full or disposed.
    /// </summary>
    public static void ReturnToPool([Borrowed] T item)
    {
        if (item.PoolHome is not InstancePoolState<T> home)
        {
            return;
        }

        item.PoolHome = null;
        home.Return(item);
    }

    /// <summary>
    /// Lets go of the returned objects the pool holds, for the GC to reclaim. Objects still out are dropped as usual and
    /// then left to the GC. Disposing <see cref="Shared"/> does nothing. Safe to call twice.
    /// </summary>
    public void Dispose()
    {
        var state = _state;
        if (state is null || state.IsShared)
        {
            return;
        }

        _state = null;
        state.Dispose();
    }

    private static int SharedCapacity() => Math.Max(DefaultCapacity, 16 * Environment.ProcessorCount);

    [DoesNotReturn]
    private static void ThrowDisposed() => throw new ObjectDisposedException(nameof(InstancePool<T>));
}

/// <summary>
/// A pool's store of returned objects: a bounded stack. The shared pool puts a small per-thread cache in front of it and
/// takes a lock for the stack itself, as <see cref="System.Buffers.ArrayPool{T}.Shared"/> does per size.
/// </summary>
internal sealed class InstancePoolState<T>
    where T : class, IPoolObject<T>
{
    /// <summary>The objects each thread's cache holds for the shared pool.</summary>
    private const int ThreadCacheSize = 8;

    [ThreadStatic]
    private static T?[]? t_cache;

    [ThreadStatic]
    private static int t_count;

    private readonly T?[] _items;
    private int _count;

    public InstancePoolState(int capacity, bool shared)
    {
        Capacity = capacity;
        IsShared = shared;
        _items = new T?[capacity];
    }

    public int Capacity { get; }

    public bool IsShared { get; }

    public bool Disposed { get; private set; }

    public int Idle
    {
        get
        {
            if (!IsShared)
            {
                return _count;
            }

            lock (_items)
            {
                return _count + (t_cache is null ? 0 : t_count);
            }
        }
    }

    /// <summary>A returned object, or null when the pool holds none.</summary>
    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public T? Take()
    {
        if (!IsShared)
        {
            if (_count == 0)
            {
                return null;
            }

            var item = _items[--_count];
            _items[_count] = null;
            return item;
        }

        var cache = t_cache;
        if (cache is not null && t_count > 0)
        {
            var count = --t_count;
            var cached = cache[count];
            cache[count] = null;
            return cached;
        }

        return TakeShared();
    }

    public void Return(T item)
    {
        if (Disposed)
        {
            return;
        }

        if (!IsShared)
        {
            if (_count < _items.Length)
            {
                _items[_count++] = item;
            }

            return;
        }

        var cache = t_cache ??= new T?[ThreadCacheSize];
        if (t_count < cache.Length)
        {
            cache[t_count++] = item;
            return;
        }

        lock (_items)
        {
            if (_count < _items.Length)
            {
                _items[_count++] = item;
            }
        }
    }

    public void Dispose()
    {
        Disposed = true;
        Array.Clear(_items);
        _count = 0;
    }

    [MethodImpl(MethodImplOptions.NoInlining)]
    private T? TakeShared()
    {
        lock (_items)
        {
            if (_count == 0)
            {
                return null;
            }

            var item = _items[--_count];
            _items[_count] = null;
            return item;
        }
    }
}
