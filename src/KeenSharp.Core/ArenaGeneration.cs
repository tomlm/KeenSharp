using System;
using System.Diagnostics.CodeAnalysis;
using System.Runtime.CompilerServices;
using System.Runtime.InteropServices;
using System.Threading;

namespace KeenSharp;

/// <summary>
/// The generation an arena was at when it handed out an object: the debug-build check that catches an arena object used
/// after its arena was reset or disposed. Each <c>Reset()</c> and <c>Dispose()</c> starts a new generation.
/// </summary>
/// <remarks>
/// <para>
/// The Keen# compiler writes the check in Debug builds (<c>&lt;KeenSharpArenaChecks&gt;</c>, on by default in Debug, off in
/// Release): an arena class gets a field of this type, and a native class a header word before each struct, both set when
/// the arena hands the object out; every member access through a reference to one checks it with
/// <see cref="ThrowIfStale"/>. Release builds have neither the field, the header nor the check.
/// </para>
/// <para>
/// It catches a stale access until the memory is handed out again: an arena reuses its objects (and its native blocks)
/// after a reset, and a reused object carries the new generation. Patina's PAT032 is the static rule; this is the
/// net under it, for what the rule can't see (code it doesn't analyze, an unsafe cast). Objects allocated outside an
/// arena have the default value, which is always current.
/// </para>
/// </remarks>
[StructLayout(LayoutKind.Sequential)]
public readonly struct ArenaGeneration : IEquatable<ArenaGeneration>
{
    internal ArenaGeneration(int slot, int value)
    {
        Slot = slot;
        Value = value;
    }

    /// <summary>The arena's slot in the process-wide generation table; 0 for an object not from an arena.</summary>
    public int Slot { get; }

    /// <summary>The arena's generation when the object was handed out.</summary>
    public int Value { get; }

    /// <summary>Whether the arena is still at this generation (always true for the default value).</summary>
    public bool IsCurrent
    {
        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        get => Slot == 0 || ArenaGenerations.IsCurrent(Slot, Value);
    }

    /// <summary>Throws <see cref="StaleArenaObjectException"/> when the arena has been reset or disposed since.</summary>
    /// <param name="typeName">The object's class, for the message.</param>
    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public void ThrowIfStale(string typeName)
    {
        if (!IsCurrent)
        {
            Throw(typeName);
        }
    }

    [DoesNotReturn]
    [MethodImpl(MethodImplOptions.NoInlining)]
    private void Throw(string typeName) => throw new StaleArenaObjectException(typeName, Value, ArenaGenerations.TryCurrent(Slot));

    /// <inheritdoc/>
    public bool Equals(ArenaGeneration other) => Slot == other.Slot && Value == other.Value;

    /// <inheritdoc/>
    public override bool Equals(object? obj) => obj is ArenaGeneration other && Equals(other);

    /// <inheritdoc/>
    public override int GetHashCode() => HashCode.Combine(Slot, Value);

    /// <summary>Whether two generations are the same.</summary>
    public static bool operator ==(ArenaGeneration left, ArenaGeneration right) => left.Equals(right);

    /// <summary>Whether two generations differ.</summary>
    public static bool operator !=(ArenaGeneration left, ArenaGeneration right) => !left.Equals(right);
}

/// <summary>An arena object was used after its arena was reset or disposed (the debug-build generation check).</summary>
public sealed class StaleArenaObjectException : InvalidOperationException
{
    /// <summary>
    /// Creates the exception for an object of <paramref name="typeName"/> allocated in generation
    /// <paramref name="allocatedIn"/>, whose arena is now at <paramref name="current"/> (null when unknown).
    /// </summary>
    public StaleArenaObjectException(string typeName, int allocatedIn, int? current)
        : base($"This {typeName} came from an arena that has been reset or disposed since"
            + (current is { } now ? $": it was allocated in generation {allocatedIn}, and the arena is at generation {now}. " : " (its memory has been overwritten). ")
            + "An arena object can't be used after its arena's block ends or the arena is reset; copy what must live longer to the heap with new(heap).")
    {
        TypeName = typeName;
    }

    /// <summary>The class of the stale object.</summary>
    public string TypeName { get; }
}

/// <summary>
/// The process-wide table of arena generations behind <see cref="ArenaGeneration"/>. An arena takes a slot the first
/// time it is asked for its generation (so arenas in code without checks never do), moves it on at every reset, and
/// gives it back at dispose; the next arena to take the slot continues its count, so an object from the old arena never
/// matches again.
/// </summary>
internal static class ArenaGenerations
{
    private const int ChunkBits = 10;
    private const int ChunkSize = 1 << ChunkBits;

    private static readonly Lock s_lock = new();

    // Chunks are never freed or moved, so readers need no lock: a slot's chunk exists before the slot is handed out.
    private static int[][] s_chunks = [new int[ChunkSize]];
    private static int[] s_free = new int[16];
    private static int s_freeCount;
    private static int s_next = 1;   // slot 0 means "not from an arena"

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public static int Current(int slot) => Volatile.Read(ref s_chunks[slot >> ChunkBits][slot & (ChunkSize - 1)]);

    /// <summary>
    /// Whether the arena in <paramref name="slot"/> is at <paramref name="value"/>. A slot no arena ever had (a native
    /// header that was overwritten, or poisoned by the debug guards) is stale.
    /// </summary>
    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public static bool IsCurrent(int slot, int value)
    {
        var chunks = Volatile.Read(ref s_chunks);
        var chunk = (uint)slot >> ChunkBits;
        return (uint)slot < (uint)Volatile.Read(ref s_next) && chunk < (uint)chunks.Length
            && Volatile.Read(ref chunks[chunk][slot & (ChunkSize - 1)]) == value;
    }

    /// <summary>The arena's generation, or null for a slot no arena ever had.</summary>
    public static int? TryCurrent(int slot)
        => slot > 0 && slot < Volatile.Read(ref s_next) ? Current(slot) : null;

    /// <summary>A slot for a new arena.</summary>
    public static int Acquire()
    {
        lock (s_lock)
        {
            if (s_freeCount > 0)
            {
                return s_free[--s_freeCount];
            }

            var slot = s_next++;
            var chunk = slot >> ChunkBits;
            if (chunk == s_chunks.Length)
            {
                var larger = new int[chunk * 2][];
                s_chunks.AsSpan().CopyTo(larger);
                for (var i = chunk; i < larger.Length; i++)
                {
                    larger[i] = new int[ChunkSize];
                }

                Volatile.Write(ref s_chunks, larger);
            }

            return slot;
        }
    }

    /// <summary>The arena in <paramref name="slot"/> was reset: everything it handed out is stale.</summary>
    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public static void Advance(int slot) => Interlocked.Increment(ref s_chunks[slot >> ChunkBits][slot & (ChunkSize - 1)]);

    /// <summary>The arena in <paramref name="slot"/> was disposed: everything it handed out is stale, and the slot is free.</summary>
    public static void Release(int slot)
    {
        Advance(slot);
        lock (s_lock)
        {
            if (s_freeCount == s_free.Length)
            {
                Array.Resize(ref s_free, s_free.Length * 2);
            }

            s_free[s_freeCount++] = slot;
        }
    }

    /// <summary>The generation of the arena in <paramref name="slot"/> (taking one first when <paramref name="slot"/> is 0).</summary>
    public static ArenaGeneration Of(ref int slot)
    {
        if (slot == 0)
        {
            slot = Acquire();
        }

        return new ArenaGeneration(slot, Current(slot));
    }
}
